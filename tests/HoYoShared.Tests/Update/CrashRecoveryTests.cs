using System.Diagnostics;
using HoYoShared.Core;

internal static class CrashRecoveryTests
{
    public static async Task<int> Child(string root, string gameId, string boundary, Official? source = null)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = Workspace.Load(root);
        if (settings.GameId != gameId) throw new IOException("Unexpected crash-test game.");
        using var engine = new Engine(settings, _ => { }, source: source ?? Source(settings))
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = value =>
                {
                    if (value != boundary) return;
                    Json.Write(Path.Combine(root, "ready.json"), new { boundary }, durable: true);
                    Thread.Sleep(Timeout.Infinite);
                }
            }
        };
        await engine.Update();
        throw new Exception("The requested transaction boundary was not reached.");
    }

    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        var edited = Prepare(Path.Combine(temporaryRoot, "ChangedSettings"), "genshin");
        using (var engine = new Engine(edited, _ => { }, source: Source(edited))
        {
            Context = { IdleCheck = () => { }, TransactionBoundary = phase =>
            {
                if (phase == "prepared") Json.Write(edited.Layout.ConfigFile, edited.Config with { Languages = ["ja-jp"] });
            } }
        })
            tests.Check("A settings change during preparation stops the switch and preserves the edit",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && Transaction.Read(edited.Layout)?.Phase == "building" && Workspace.Load(edited.Root).Config.Languages.Single() == "ja-jp"
                && edited.Clients.All(x => Paths.Version(x.Directory) == "1.0.0"));

        var replaced = Prepare(Path.Combine(temporaryRoot, "ChangedClient"), "genshin");
        string live = replaced.Clients[0].Directory;
        using (var engine = new Engine(replaced, message =>
        {
            if (!message.StartsWith("切换目录：") || Directory.Exists(live + ".saved")) return;
            Directory.Move(live, live + ".saved");
            Directory.CreateDirectory(live);
            File.WriteAllText(Path.Combine(live, "foreign.txt"), "keep");
        }, source: Source(replaced)) { Context = { IdleCheck = () => { } } })
            tests.Check("A client replaced at the switch notification is never moved into backups",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && File.ReadAllText(Path.Combine(live, "foreign.txt")) == "keep" && Paths.Version(live + ".saved") == "1.0.0"
                && !Directory.EnumerateFileSystemEntries(replaced.BackupDir).Any());

        foreach (string stop in new[] { "backed-up", "switched" })
        {
            var clients = Prepare(Path.Combine(temporaryRoot, "SwitchCancel", stop), "genshin");
            using var cancel = new CancellationTokenSource();
            using var update = new Engine(clients, _ => { }, cancel.Token, Source(clients))
            {
                Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == stop) cancel.Cancel(); } }
            };
            tests.Check("Cancellation at " + stop + " restores all original clients before returning",
                await TestRun.FailsWithAsync(update.Update, e => e is OperationCanceledException)
                && Transaction.Read(clients.Layout)?.Phase == "building"
                && clients.Clients.All(x => Paths.Version(x.Directory) == "1.0.0" && File.Exists(Path.Combine(x.Directory, "keep.txt"))));
        }
        foreach (var game in GameCatalog.All)
            foreach (string boundary in new[] { "building", "prepared", "backed-up", "switched", "committed" })
            {
                var settings = Prepare(Path.Combine(temporaryRoot, "ProcessCrashes", game.Id, boundary), game.Id);
                var identities = settings.ClientsInOrder.ToDictionary(x => x.Info.Id, x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id);
                var reused = settings.Clients.ToDictionary(x => x.Id, x => Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Id);
                Interrupt(settings, boundary);
                using (var engine = new Engine(settings, _ => { })) engine.Transactions.Recover();
                tests.Check(game.Id + " recovers after a real process kill at " + boundary, settings.ClientsInOrder.All(x => boundary == "committed"
                    ? Paths.Version(x.Directory) == "2.0.0"
                    : Paths.Version(x.Directory) == "1.0.0" && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == identities[x.Info.Id])
                    && settings.Clients.All(x => Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Id == reused[x.Id]));
                using (var engine = new Engine(settings, _ => { }, source: Source(settings)) { Context = { IdleCheck = () => { } } }) await engine.Update();
                tests.Check(game.Id + " resumes to a complete shared installation after " + boundary, !File.Exists(settings.Layout.TransactionFile)
                    && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0" && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data"
                        && Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Id == reused[x.Info.Id]
                        && Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Links == 1)
                    && Native.Stat(Resource(settings, "cn")).Id == Native.Stat(Resource(settings, "global")).Id);
            }
        foreach (int code in new[] { 5, 112 })
        {
            var settings = Prepare(Path.Combine(temporaryRoot, "InjectedIoFailure", code.ToString()), "genshin");
            bool failed;
            using (var engine = new Engine(settings, _ => { }, source: Source(settings))
            {
                Context = {
                    IdleCheck = () => { },
                    TransactionBoundary = value => { if (value == "prepared") throw new System.ComponentModel.Win32Exception(code); }
                }
            })
                failed = await TestRun.FailsWithAsync(engine.Update, e => e is System.ComponentModel.Win32Exception error && error.NativeErrorCode == code);
            tests.Check("Injected I/O failure " + code + " leaves all original clients intact", failed && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "1.0.0"));
            using (var engine = new Engine(settings, _ => { }, source: Source(settings)) { Context = { IdleCheck = () => { } } }) await engine.Update();
            tests.Check("An update resumes after injected I/O failure " + code, settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0") && !File.Exists(settings.Layout.TransactionFile));
        }
        return tests.Passed;
    }
    internal static void Interrupt(Workspace settings, string boundary) =>
        Interrupt("--crash-child", settings.Root, 20, settings.GameId, boundary);

    internal static void Interrupt(string command, string root, int timeoutSeconds, params string[] arguments)
    {
        TestDirectory.RequireTestRoot(root);
        string ready = Path.Combine(root, "ready.json");
        File.Delete(ready);
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(typeof(CrashRecoveryTests).Assembly.Location);
        start.ArgumentList.Add(command);
        start.ArgumentList.Add(root);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start crash-test child.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            var timer = Stopwatch.StartNew();
            while (!File.Exists(ready) && !process.HasExited && timer.Elapsed < TimeSpan.FromSeconds(timeoutSeconds)) Thread.Sleep(20);
            if (!File.Exists(ready))
                throw new IOException(command + " did not reach " + string.Join(" ", arguments) + (process.HasExited ? ": " + error.GetAwaiter().GetResult() : " within timeout"));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(10000)) throw new IOException("Crash-test child did not terminate.");
        }
        _ = output.GetAwaiter().GetResult();
        _ = error.GetAwaiter().GetResult();
    }
    static string Resource(Workspace settings, string client) => Path.Combine(settings.ClientDirectory(client), settings.Game.Client(client).DataDirectory, "StreamingAssets", "test.blk");
    internal static Workspace Prepare(string root, string gameId)
    {
        var settings = TestFixtures.Workspace(root, gameId, "cn", "global");
        foreach (var client in settings.ClientsInOrder)
        {
            Directory.CreateDirectory(client.Directory);
            File.WriteAllText(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=1.0.0\nchannel=1\n");
            File.WriteAllText(Path.Combine(client.Directory, client.Info.Executable), "old executable " + client.Info.Id);
            File.WriteAllText(Path.Combine(client.Directory, "unchanged.dll"), "unchanged binary fixture");
            File.WriteAllText(Path.Combine(client.Directory, "keep.txt"), "personal data");
        }
        Json.Write(settings.Layout.ConfigFile, settings.Config);
        return settings;
    }
    static MultiGameOfficial Source(Workspace settings)
    {
        var data = new Dictionary<string, byte[]>();
        var manifests = settings.ClientsInOrder.ToDictionary(client => client.Info.Id, client => new Manifest
        {
            Version = "2.0.0",
            Entries =
            [
                data.AddFile(client.Info.Executable, "new executable fixture"u8.ToArray()),
                data.AddFile("unchanged.dll", "unchanged binary fixture"u8.ToArray()),
                data.AddFile(client.Info.DataDirectory + "/StreamingAssets/test.blk", "new immutable resource fixture"u8.ToArray())
            ]
        });
        return new(settings.Game, manifests, data);
    }
}
