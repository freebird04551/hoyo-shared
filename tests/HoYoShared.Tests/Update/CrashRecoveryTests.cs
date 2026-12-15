using System.Diagnostics;
using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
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
        await CheckRestartIdentity(temporaryRoot, tests);
        await CheckInterruptedRecovery(temporaryRoot, tests);
        await CheckWriteFailures(temporaryRoot, tests);
        return tests.Passed;
    }

    static async Task CheckRestartIdentity(string root, TestRun tests)
    {
        foreach (var (phase, location) in new[] { ("building", "client"), ("prepared", "stage"),
            ("backed-up", "backup"), ("switched", "backup"), ("switched", "client"),
            ("committed", "backup"), ("committed", "client") })
        {
            var settings = Prepare(Path.Combine(root, "RestartIdentity", phase, location), "genshin");
            Interrupt(settings, phase);
            var layout = settings.Layout;
            var transaction = Transaction.Read(layout)!;
            var item = transaction.Items[0];
            string path = location switch { "stage" => item.Stage, "backup" => item.Backup, _ => item.Root };
            string saved = path + ".saved";
            string originalId = Native.Stat(path).Id;
            Directory.Move(path, saved);
            // Keep even the marker and the complete installation structure. Only the physical ID differs.
            Directory.CreateDirectory(path);
            foreach (string dir in Directory.EnumerateDirectories(saved, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(path, Path.GetRelativePath(saved, dir)));
            foreach (string file in Paths.Files(saved))
                File.Copy(file, Path.Combine(path, Path.GetRelativePath(saved, file)));
            string sentinel = Path.Combine(path, "foreign.txt");
            File.WriteAllText(sentinel, "keep");
            string journal = File.ReadAllText(layout.TransactionFile);
            var paths = transaction.Items.SelectMany(x => new[] { x.Root, x.Stage, x.Backup }).ToArray();
            var before = paths.Select(Native.DirectoryId).ToArray();
            using var source = new CountingSource(settings.Game);
            using (var engine = new Engine(Workspace.Load(settings.Root), _ => { }, source: source) { Context = { IdleCheck = () => { } } })
                tests.Check($"Restart after {phase} rejects a substituted {location} before touching any client",
                    await TestRun.FailsWithAsync(engine.Update, error => error is IOException) && source.Calls == 0
                    && File.ReadAllText(sentinel) == "keep" && File.ReadAllText(layout.TransactionFile) == journal
                    && Native.Stat(saved).Id == originalId && paths.Select(Native.DirectoryId).SequenceEqual(before));
            Directory.Move(path, path + ".foreign");
            Directory.Move(saved, path);
            await Resume(settings, tests, $"restoring the original {location} after {phase}", path + ".foreign");
        }
    }

    static async Task CheckInterruptedRecovery(string root, TestRun tests)
    {
        var settings = Prepare(Path.Combine(root, "RepeatedInterruption"), "genshin");
        var original = settings.Clients.ToDictionary(x => x.Id, x => Native.Stat(x.Directory).Id);
        Interrupt(settings, "switched");
        var initial = Transaction.Read(settings.Layout)!;
        var first = initial.Items[0];
        Interrupt(settings, "restaged");
        tests.Check("A second process kill between rollback renames retains both identities",
            !Directory.Exists(first.Root) && Native.Stat(first.Stage).Id == first.StageId
            && Native.Stat(first.Backup).Id == original[first.Region]);
        Interrupt(settings, "restored");
        tests.Check("A third process kill after restoring the original leaves the rollback repeatable",
            Transaction.Read(settings.Layout)?.Phase == "switching"
            && settings.Clients.All(x => Native.Stat(x.Directory).Id == original[x.Id]));
        Interrupt(settings, "committed");
        Interrupt(settings, "backup-removed");
        tests.Check("Restart partway through committed cleanup preserves the remaining backup",
            Transaction.Read(settings.Layout) is { Phase: "committed" } pending && pending.Id == initial.Id
            && pending.Items.Count(x => Directory.Exists(x.Backup)) == 1
            && pending.Items.All(x => Native.Stat(x.Root).Id == x.StageId));
        await Resume(settings, tests, "five consecutive terminations");
    }

    static async Task CheckWriteFailures(string root, TestRun tests)
    {
        foreach (string phase in new[] { "backed-up", "switched", "committed", "backup-removed" })
        {
            var settings = Prepare(Path.Combine(root, "DiskFull", phase), "genshin");
            using var engine = new Engine(settings, _ => { }, source: Source(settings))
            {
                Context = { IdleCheck = () => { }, TransactionBoundary = value =>
                {
                    if (value == phase) throw new Win32Exception(112);
                } }
            };
            bool committed = phase is "committed" or "backup-removed";
            tests.Check("Injected disk full at " + phase + " respects the commit boundary",
                await TestRun.FailsWithAsync(engine.Update, error => error is Win32Exception { NativeErrorCode: 112 })
                && Transaction.Read(settings.Layout)?.Phase == (committed ? "committed" : "building")
                && settings.Clients.All(x => Paths.Version(x.Directory) == (committed ? "2.0.0" : "1.0.0")
                    && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data"));
            await Resume(settings, tests, "disk full at " + phase);
        }

        var blocked = Prepare(Path.Combine(root, "LockedCommit"), "genshin");
        var before = blocked.Clients.Select(x => Native.Stat(x.Directory).Id).ToArray();
        FileStream? held = null;
        try
        {
            int switched = 0;
            using var engine = new Engine(blocked, _ => { }, source: Source(blocked))
            {
                Context = { IdleCheck = () => { }, TransactionBoundary = phase =>
                {
                    if (phase == "switched" && ++switched == blocked.Clients.Count)
                        held = File.Open(blocked.Layout.TransactionFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                } }
            };
            tests.Check("A blocked commit and rollback journal replacement restores the clients and retains switching state",
                await TestRun.FailsWithAsync(engine.Update, e => e is UnauthorizedAccessException
                    or IOException { HResult: unchecked((int)0x80070020) })
                && held != null && Transaction.Read(blocked.Layout) is { Phase: "switching" } pending
                && pending.Items.All(x => Directory.Exists(x.Stage) && !Directory.Exists(x.Backup))
                && blocked.Clients.Select(x => Native.Stat(x.Directory).Id).SequenceEqual(before)
                && !Directory.EnumerateFiles(blocked.DataDir, "transaction.json.*.tmp").Any());
        }
        finally { held?.Dispose(); }
        await Resume(blocked, tests, "unlocking the transaction file");

        var locked = Prepare(Path.Combine(root, "LockedBackup"), "genshin");
        Interrupt(locked, "committed");
        var backup = Transaction.Read(locked.Layout)!.Items[0];
        string file = Path.Combine(backup.Backup, "keep.txt");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var engine = new Engine(locked, _ => { }))
            tests.Check("A real sharing violation during cleanup preserves the locked file and committed journal",
                TestRun.FailsWith(engine.Transactions.Recover, e => e is Win32Exception { NativeErrorCode: 32 })
                && File.ReadAllText(file) == "personal data" && Transaction.Read(locked.Layout)?.Phase == "committed");
        await Resume(locked, tests, "releasing the backup file lock");

        var denied = Prepare(Path.Combine(root, "DeniedSwitch"), "genshin");
        var folder = Directory.CreateDirectory(denied.BackupDir);
        var originalAcl = folder.GetAccessControl();
        bool changed = false;
        try
        {
            using var engine = new Engine(denied, message =>
            {
                if (changed || !message.StartsWith("切换目录：")) return;
                var acl = folder.GetAccessControl();
                using var identity = WindowsIdentity.GetCurrent();
                acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateDirectories, AccessControlType.Deny));
                folder.SetAccessControl(acl);
                changed = true;
            }, source: Source(denied)) { Context = { IdleCheck = () => { } } };
            tests.Check("Revoking permission after preflight prevents the backup rename without losing clients",
                await TestRun.FailsWithAsync(engine.Update, e => e is Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException)
                && changed && !folder.EnumerateFileSystemInfos().Any()
                && denied.Clients.All(x => Paths.Version(x.Directory) == "1.0.0"));
        }
        finally
        {
            var acl = folder.GetAccessControl();
            acl.SetSecurityDescriptorSddlForm(originalAcl.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
            folder.SetAccessControl(acl);
        }
        await Resume(denied, tests, "restoring directory permissions");
    }

    static async Task Resume(Workspace settings, TestRun tests, string scenario, string? foreign = null)
    {
        using var engine = new Engine(Workspace.Load(settings.Root), _ => { }, source: Source(settings)) { Context = { IdleCheck = () => { } } };
        await engine.Update();
        tests.Check("Update completes after " + scenario,
            !File.Exists(settings.Layout.TransactionFile) && Directory.EnumerateFileSystemEntries(settings.BackupDir).All(x => x == foreign)
            && (foreign == null || File.ReadAllText(Path.Combine(foreign, "foreign.txt")) == "keep")
            && settings.Clients.All(x => Paths.Version(x.Directory) == "2.0.0"
                && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data")
            && Native.Stat(Resource(settings, "cn")).Id == Native.Stat(Resource(settings, "global")).Id);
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
