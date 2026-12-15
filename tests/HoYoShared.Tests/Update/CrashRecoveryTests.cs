using System.Diagnostics;
using System.Text;
using HoYoShared.Core;

internal static class CrashRecoveryTests
{
    public static int Child(string root, string gameId, string boundary, Official? source = null)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = Workspace.Load(root);
        if (settings.GameId != gameId) throw new IOException("Unexpected crash-test game.");
        using var engine = new Engine(settings, _ => { }, source: source ?? new Source(settings.Game))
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
        engine.Update().GetAwaiter().GetResult();
        throw new Exception("The requested transaction boundary was not reached.");
    }

    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        foreach (string stop in new[] { "backed-up", "switched" })
        {
            var clients = Prepare(Path.Combine(temporaryRoot, "SwitchCancel", stop), "genshin");
            using var cancel = new CancellationTokenSource();
            using var update = new Engine(clients, _ => { }, cancel.Token, new Source(clients.Game))
            {
                Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == stop) cancel.Cancel(); } }
            };
            tests.Check("Cancellation at " + stop + " restores all original clients before returning",
                TestRun.FailsWith<OperationCanceledException>(() => update.Update().GetAwaiter().GetResult())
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
                using (var engine = new Engine(settings, _ => { }, source: new Source(game)) { Context = { IdleCheck = () => { } } }) engine.Update().GetAwaiter().GetResult();
                tests.Check(game.Id + " resumes to a complete shared installation after " + boundary, !File.Exists(settings.Layout.TransactionFile)
                    && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0" && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data"
                        && Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Id == reused[x.Info.Id]
                        && Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Links == 1)
                    && Native.Stat(Resource(settings, "cn")).Id == Native.Stat(Resource(settings, "global")).Id);
            }
        foreach (int code in new[] { 5, 112 })
        {
            var settings = Prepare(Path.Combine(temporaryRoot, "InjectedIoFailure", code.ToString()), "genshin");
            bool failed = false;
            using (var engine = new Engine(settings, _ => { }, source: new Source(settings.Game))
            {
                Context = {
                    IdleCheck = () => { },
                    TransactionBoundary = value => { if (value == "prepared") throw new System.ComponentModel.Win32Exception(code); }
                }
            })
                try { engine.Update().GetAwaiter().GetResult(); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == code) { failed = true; }
            tests.Check("Injected I/O failure " + code + " leaves all original clients intact", failed && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "1.0.0"));
            using (var engine = new Engine(settings, _ => { }, source: new Source(settings.Game)) { Context = { IdleCheck = () => { } } }) engine.Update().GetAwaiter().GetResult();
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
    sealed class Source(GameDefinition game) : Official(game)
    {
        readonly GameDefinition profile = game;
        static readonly byte[] Executable = Encoding.UTF8.GetBytes("new executable fixture"), Resource = Encoding.UTF8.GetBytes("new immutable resource fixture"), Unchanged = Encoding.UTF8.GetBytes("unchanged binary fixture");
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        {
            var client = profile.Client(region);
            return Task.FromResult(new Manifest { Version = "2.0.0", Entries =
            [
                TestFixtures.FileEntry(client.Executable, Executable),
                TestFixtures.FileEntry("unchanged.dll", Unchanged),
                TestFixtures.FileEntry(client.DataDirectory + "/StreamingAssets/test.blk", Resource)
            ] });
        }
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) => Task.FromResult(url.EndsWith(Hashes.Digest(Resource), StringComparison.Ordinal) ? Resource
            : url.EndsWith(Hashes.Digest(Unchanged), StringComparison.Ordinal) ? Unchanged : Executable);
    }
}
