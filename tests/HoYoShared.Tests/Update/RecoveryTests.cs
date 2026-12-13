using HoYoShared.Core;

internal static class RecoveryTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Action check) { check(); passed++; Console.WriteLine("PASS " + name); }
        static void Assert(bool condition) { if (!condition) throw new Exception("Recovery assertion failed"); }
        static bool Rejected(Action action) { try { action(); return false; } catch (IOException) { return true; } }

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
                Test(gameId + " refuses unsupported transactions before directory recovery", () =>
                    Assert(Rejected(engine.Transactions.Recover) && File.ReadAllText(layout.TransactionFile) == before &&
                        items.All(item => Directory.Exists(item.Backup) && !Directory.Exists(item.Stage))));
            }
            Json.Write(layout.TransactionFile, transaction);
            // Simulate a crash partway through rolling back the last client.
            var last = items[^1];
            Directory.Move(last.Root, last.Stage);
            Directory.Move(last.Backup, last.Root);
            Test(gameId + " resumes a partially completed rollback and can recover repeatedly", () =>
            {
                engine.Transactions.Recover();
                engine.Transactions.Recover();
                Assert(items.All(x => Native.Stat(Path.Combine(x.Root, "original.dat")).Id == identities[x.Region]
                    && Directory.Exists(x.Stage) && !Directory.Exists(x.Backup)));
            });
            Test(gameId + " rejects incomplete recovery paths before moving client directories", () =>
            {
                Json.Write(layout.TransactionFile, transaction with { Items = [items[0] with { Root = null! }] });
                Assert(Rejected(engine.Transactions.Recover) && items.All(x => File.Exists(Path.Combine(x.Root, "original.dat"))));
            });
            Test(gameId + " rejects an unreadable transaction item list", () =>
            {
                Json.Write(layout.TransactionFile, transaction with { Items = null! });
                Assert(Rejected(engine.Transactions.Recover) && items.All(x => File.Exists(Path.Combine(x.Root, "original.dat"))));
            });

            foreach (var item in items)
            {
                Directory.Move(item.Root, item.Backup);
                Directory.Move(item.Stage, item.Root);
            }
            Json.Write(layout.TransactionFile, transaction with { Phase = "committed" });
            var foreign = items[^1];
            Json.Write(Path.Combine(foreign.Root, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, foreign.Region, "foreign-game"));
            Test(gameId + " checks all client ownership markers before deleting any backup", () =>
            {
                Assert(Rejected(engine.Transactions.Recover) && items.All(x => Directory.Exists(x.Backup)) && File.Exists(layout.TransactionFile));
            });
            Json.Write(Path.Combine(foreign.Root, WorkspaceLayout.StageMarker), new StageMarker(WorkspaceLayout.MarkerTool, id, foreign.Region, gameId));
            Test(gameId + " clears only its committed backups after ownership is confirmed", () =>
            {
                engine.Transactions.Recover();
                Assert(items.All(x => Directory.Exists(x.Root) && !Directory.Exists(x.Backup)) && !File.Exists(layout.TransactionFile));
            });
        }
        return passed;
    }
}
