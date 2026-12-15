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
            // Simulate a crash partway through rolling back the last client.
            var last = items[^1];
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
            }
            Json.Write(layout.TransactionFile, transaction with { Phase = "committed" });
            var foreign = items[^1];
            Json.Write(Path.Combine(foreign.Root, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, foreign.Region, "foreign-game"));
            tests.Run(gameId + " checks all client ownership markers before deleting any backup", () =>
            {
                TestRun.Assert(TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => Directory.Exists(x.Backup)) && File.Exists(layout.TransactionFile));
            });
            Json.Write(Path.Combine(foreign.Root, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, foreign.Region, gameId));
            tests.Run(gameId + " clears only its committed backups after ownership is confirmed", () =>
            {
                engine.Transactions.Recover();
                TestRun.Assert(items.All(x => Directory.Exists(x.Root) && !Directory.Exists(x.Backup)) && !File.Exists(layout.TransactionFile));
            });
        }
        return tests.Passed;
    }
}
