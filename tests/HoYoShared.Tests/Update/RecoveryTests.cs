using HoYoShared.Core;

internal static class RecoveryTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();

        foreach (string gameId in new[] { "genshin", "starrail", "zzz", "honkai3" })
        {
            string root = Path.Combine(temporaryRoot, "Recovery", gameId);
            var settings = TestFixtures.Workspace(root, gameId, "cn", "global");
            var layout = settings.Layout;
            string id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(settings.DataDir);
            Directory.CreateDirectory(settings.BackupDir);
            var items = settings.Clients.Select(x => new SwitchItem(x.Id, x.Directory, layout.Stage(x.Id), layout.Backup(id, x.Id), true)).ToList();
            var identities = new Dictionary<string, string>();
            foreach (var item in items)
            {
                Directory.CreateDirectory(item.Root);
                string original = Path.Combine(item.Root, "original.dat");
                File.WriteAllText(original, item.Region);
                identities.Add(item.Region, Native.Stat(original).Id);
                Directory.CreateDirectory(item.Stage);
                Json.Write(Path.Combine(item.Stage, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, item.Region, gameId));
                Directory.Move(item.Root, item.Backup);
                Directory.Move(item.Stage, item.Root);
            }
            var transaction = new Transaction(id, "switching", items);
            Json.Write(layout.TransactionFile, transaction);
            using var engine = new Engine(settings, _ => { });

            foreach (object invalid in new object[] { new { id, phase = "switching", items }, transaction with { Schema = 3 } })
            {
                Json.Write(layout.TransactionFile, invalid);
                string before = File.ReadAllText(layout.TransactionFile);
                tests.Check(gameId + " refuses unsupported transactions before directory recovery", TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(layout.TransactionFile) == before &&
                        items.All(item => Directory.Exists(item.Backup) && !Directory.Exists(item.Stage)));
            }
            Json.Write(layout.TransactionFile, transaction);
            var first = items[0];
            Json.Write(layout.TransactionFile, new { transaction.Schema, id, transaction.Phase,
                Items = new[] { new { first.Region, first.Root, first.Stage, first.Backup } } });
            tests.Check(gameId + " requires an explicit original-directory flag in recovery records",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && Directory.Exists(first.Root) && Directory.Exists(first.Backup));
            Json.Write(layout.TransactionFile, transaction);
            string displaced = first.Backup + ".saved";
            Directory.Move(first.Backup, displaced);
            tests.Check(gameId + " refuses a missing backup before moving any switched client",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => Directory.Exists(x.Root)
                    && !Directory.Exists(x.Stage)) && File.Exists(layout.TransactionFile));
            Directory.Move(displaced, first.Backup);
            var unexpected = transaction with { Items = [first with { Existed = false }, items[1]] };
            Json.Write(layout.TransactionFile, unexpected);
            tests.Check(gameId + " never restores an unexpected backup for a new client",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x =>
                    Directory.Exists(x.Root) && !Directory.Exists(x.Stage) && Directory.Exists(x.Backup)));
            Json.Write(layout.TransactionFile, transaction);
            // Simulate a crash partway through rolling back the last client.
            var last = items[^1];
            using (var replaced = new Engine(settings, message =>
            {
                if (!message.StartsWith("恢复目录：")) return;
                Directory.Move(last.Backup, displaced);
                Directory.CreateDirectory(last.Backup);
                File.WriteAllText(Path.Combine(last.Backup, "foreign.txt"), "keep");
            }))
                tests.Check(gameId + " rejects a backup replaced after rollback preflight",
                    TestRun.FailsWith<IOException>(replaced.Transactions.Recover)
                    && File.ReadAllText(Path.Combine(last.Backup, "foreign.txt")) == "keep"
                    && items.All(x => Directory.Exists(x.Root) && !Directory.Exists(x.Stage)));
            Directory.Move(last.Backup, last.Backup + ".foreign");
            Directory.Move(displaced, last.Backup);
            Directory.Move(last.Root, last.Stage);
            Directory.Move(last.Backup, last.Root);
            tests.Run(gameId + " resumes a partially completed rollback and can recover repeatedly", () =>
            {
                engine.Transactions.Recover();
                engine.Transactions.Recover();
                TestRun.Assert(items.All(x => Native.Stat(Path.Combine(x.Root, "original.dat")).Id == identities[x.Region]
                    && Directory.Exists(x.Stage) && !Directory.Exists(x.Backup)));
            });
            tests.Run(gameId + " rejects incomplete recovery paths before moving client directories", () =>
            {
                Json.Write(layout.TransactionFile, transaction with { Items = [items[0] with { Root = null! }] });
                TestRun.Assert(TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => File.Exists(Path.Combine(x.Root, "original.dat"))));
            });
            tests.Run(gameId + " rejects an unreadable transaction item list", () =>
            {
                Json.Write(layout.TransactionFile, transaction with { Items = null! });
                TestRun.Assert(TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => File.Exists(Path.Combine(x.Root, "original.dat"))));
            });

            foreach (var item in items)
            {
                Directory.Move(item.Root, item.Backup);
                Directory.Move(item.Stage, item.Root);
                var client = settings.Game.Client(item.Region);
                Directory.CreateDirectory(Path.Combine(item.Root, client.DataDirectory));
                File.WriteAllText(Path.Combine(item.Root, client.DataDirectory, "asset"), "data");
                File.WriteAllText(Path.Combine(item.Root, client.Executable), "program");
                File.WriteAllText(Path.Combine(item.Root, "config.ini"),
                    $"[General]\ngame_version=2.0.0\nchannel={client.Channel}\ngame_biz={client.RecordBiz}\n");
            }
            Json.Write(layout.TransactionFile, transaction with { Phase = "committed" });
            var foreign = items[^1];
            Json.Write(Path.Combine(foreign.Root, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, foreign.Region, "foreign-game"));
            tests.Run(gameId + " checks all client ownership markers before deleting any backup", () =>
            {
                TestRun.Assert(TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => Directory.Exists(x.Backup)) && File.Exists(layout.TransactionFile));
            });
            Json.Write(Path.Combine(foreign.Root, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, foreign.Region, gameId));
            var info = settings.Game.Client(foreign.Region);
            string exe = Path.Combine(foreign.Root, info.Executable), data = Path.Combine(foreign.Root, info.DataDirectory);
            string ini = Path.Combine(foreign.Root, "config.ini"), config = File.ReadAllText(ini);
            void RetainsBackups(string reason) => tests.Check(gameId + " preserves every backup for " + reason,
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(layout.TransactionFile)
                && items.All(x => File.Exists(Path.Combine(x.Backup, "original.dat"))));
            File.Delete(exe);
            RetainsBackups("a missing committed executable");
            File.WriteAllText(exe, "");
            RetainsBackups("an empty committed executable");
            File.WriteAllText(exe, "program");
            Directory.Move(data, data + ".missing");
            RetainsBackups("a missing committed data directory");
            Directory.Move(data + ".missing", data);
            File.WriteAllText(ini, config.Replace("2.0.0", ""));
            RetainsBackups("a missing committed version");
            File.WriteAllText(ini, config.Replace($"channel={info.Channel}", "channel=wrong"));
            RetainsBackups("a changed committed channel");
            File.WriteAllText(ini, config.Replace($"game_biz={info.RecordBiz}", ""));
            RetainsBackups("a missing committed game identifier");
            File.WriteAllText(ini, config);
            Json.Write(layout.TransactionFile, unexpected with { Phase = "committed" });
            RetainsBackups("an unexpected backup for a committed new client");
            Json.Write(layout.TransactionFile, transaction with { Phase = "committed" });
            using (var changed = new Engine(settings, message =>
            {
                if (message.StartsWith("清理本次更新备份")) File.Delete(exe);
            }))
                tests.Check(gameId + " rechecks committed clients after the cleanup notification",
                    TestRun.FailsWith<IOException>(changed.Transactions.Recover) && !File.Exists(exe)
                    && items.All(x => Directory.Exists(x.Backup)) && File.Exists(layout.TransactionFile));
            File.WriteAllText(exe, "program");
            using (var changed = new Engine(settings, message =>
            {
                if (!message.StartsWith("清理本次更新备份")) return;
                Directory.Move(first.Backup, displaced);
                Directory.CreateDirectory(first.Backup);
                File.WriteAllText(Path.Combine(first.Backup, "keep.txt"), "personal");
            }))
                tests.Check(gameId + " keeps a substituted backup and the remaining originals",
                    TestRun.FailsWith<IOException>(changed.Transactions.Recover)
                    && File.ReadAllText(Path.Combine(first.Backup, "keep.txt")) == "personal"
                    && Directory.Exists(items[1].Backup) && File.Exists(layout.TransactionFile));
            Directory.Move(first.Backup, first.Backup + ".foreign");
            Directory.Move(displaced, first.Backup);
            tests.Run(gameId + " clears only its committed backups after ownership is confirmed", () =>
            {
                engine.Transactions.Recover();
                TestRun.Assert(items.All(x => Directory.Exists(x.Root) && !Directory.Exists(x.Backup)) && !File.Exists(layout.TransactionFile));
            });
        }
        return tests.Passed;
    }
}
