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
            Directory.CreateDirectory(settings.BackupDir);
            var identities = new Dictionary<string, string>();
            foreach (var client in settings.Clients)
            {
                Directory.CreateDirectory(client.Directory);
                string original = Path.Combine(client.Directory, "original.dat");
                File.WriteAllText(original, client.Id);
                identities.Add(client.Id, Native.Stat(original).Id);
            }
            var transaction = TestFixtures.InterruptSwitch(settings);
            string id = transaction.Id;
            var items = transaction.Items;
            var first = items[0];
            var last = items[1];
            Directory.Move(last.Stage, last.Root);
            using var engine = TestFixtures.CreateIdleEngine(settings);

            var legacy = items.Select(x => new { x.Region, x.Root, x.Stage, x.Backup, x.Existed }).ToArray();
            foreach (object invalid in new object[] { new { id, phase = "switching", items },
                new { schema = 2, id, transaction.Phase, items = legacy },
                transaction with { Schema = Transaction.CurrentSchema + 1 } })
            {
                Json.Write(layout.TransactionFile, invalid);
                string before = File.ReadAllText(layout.TransactionFile);
                tests.Check(gameId + " refuses unsupported transactions before directory recovery", TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(layout.TransactionFile) == before &&
                        items.All(item => Directory.Exists(item.Backup) && !Directory.Exists(item.Stage)));
            }
            Json.Write(layout.TransactionFile, new { transaction.Schema, id, transaction.Phase, items = legacy });
            tests.Check(gameId + " rejects current transactions missing directory identities",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x =>
                    Directory.Exists(x.Root) && Directory.Exists(x.Backup) && !Directory.Exists(x.Stage)));
            Json.Write(layout.TransactionFile, new { transaction.Schema, id, transaction.Phase,
                Items = new[] { new { first.Region, first.Root, first.Stage, first.Backup, first.OriginalId, first.StageId } } });
            tests.Check(gameId + " requires an explicit original-directory flag in recovery records",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && Directory.Exists(first.Root) && Directory.Exists(first.Backup));
            Json.Write(layout.TransactionFile, transaction);
            string displaced = first.Backup + ".saved";
            Directory.Move(first.Backup, displaced);
            tests.Check(gameId + " refuses a missing backup before moving any switched client",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => Directory.Exists(x.Root)
                    && !Directory.Exists(x.Stage)) && File.Exists(layout.TransactionFile));
            Directory.Move(displaced, first.Backup);
            var unexpected = transaction with { Items = [first with { Existed = false, OriginalId = null }, last] };
            Json.Write(layout.TransactionFile, unexpected);
            tests.Check(gameId + " never restores an unexpected backup for a new client",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x =>
                    Directory.Exists(x.Root) && !Directory.Exists(x.Stage) && Directory.Exists(x.Backup)));
            Json.Write(layout.TransactionFile, transaction);
            bool RefusesReplacedBackup(SwitchItem item, string notification)
            {
                string path = item.Backup;
                using var replaced = new Engine(settings, message =>
                {
                    if (!message.StartsWith(notification)) return;
                    Directory.Move(path, displaced);
                    Directory.CreateDirectory(path);
                    File.WriteAllText(Path.Combine(path, "personal.txt"), "keep");
                });
                if (!TestRun.FailsWith<IOException>(replaced.Transactions.Recover)
                    || File.ReadAllText(Path.Combine(path, "personal.txt")) != "keep") return false;
                Directory.Move(path, path + ".foreign");
                Directory.Move(displaced, path);
                return true;
            }
            tests.Check(gameId + " rejects a backup replaced after rollback preflight",
                RefusesReplacedBackup(last, "恢复目录：") && items.All(x => Directory.Exists(x.Root) && !Directory.Exists(x.Stage)));

            // Simulate a crash partway through rolling back the last client.
            Directory.Move(last.Root, last.Stage);
            Directory.Move(last.Backup, last.Root);
            engine.Transactions.Recover();
            engine.Transactions.Recover();
            tests.Check(gameId + " resumes a partially completed rollback and can recover repeatedly",
                items.All(x => Native.Stat(Path.Combine(x.Root, "original.dat")).Id == identities[x.Region]
                    && Directory.Exists(x.Stage) && !Directory.Exists(x.Backup)));
            Json.Write(layout.TransactionFile, transaction with { Items = [first with { Root = null! }] });
            tests.Check(gameId + " rejects incomplete recovery paths before moving client directories",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => File.Exists(Path.Combine(x.Root, "original.dat"))));
            Json.Write(layout.TransactionFile, transaction with { Items = null! });
            tests.Check(gameId + " rejects an unreadable transaction item list",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => File.Exists(Path.Combine(x.Root, "original.dat"))));

            var proofs = new Dictionary<string, ClientProof>();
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
                var manifest = TestFixtures.ClientManifest(client, "2.0.0", "/asset", "data"u8.ToArray(), "program"u8.ToArray(), "");
                var program = manifest.Entries.Single(e => e.Name == client.Executable);
                proofs.Add(item.Region, new(manifest.Version, program.Size, program.Md5, Native.DirectoryId(Path.Combine(item.Root, client.DataDirectory))!,
                    ClientProof.ConfigHash(item.Root), new() { ["original.dat"] = "id:" + Native.TryStamp(Path.Combine(item.Backup, "original.dat"))!.Fingerprint }, [],
                    Json.WriteIfChanged(layout.Manifest(item.Region), manifest, pending: layout.PendingManifest(item.Region))));
            }
            var committed = transaction with { Schema = Transaction.CurrentSchema, Phase = "committed", Proofs = proofs, ProofDigest = CatalogSignatures.Digest(proofs) };
            Json.Write(layout.TransactionFile, committed);
            string marker = Path.Combine(last.Root, WorkspaceLayout.StageMarker);
            var owner = new StageMarker(WorkspaceLayout.MarkerTool, id, last.Region, gameId);
            Json.Write(marker, owner with { GameId = "foreign-game" });
            tests.Check(gameId + " checks all client ownership markers before deleting any backup",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && items.All(x => Directory.Exists(x.Backup)) && File.Exists(layout.TransactionFile));
            Json.Write(marker, owner);
            var info = settings.Game.Client(last.Region);
            string exe = Path.Combine(last.Root, info.Executable), data = Path.Combine(last.Root, info.DataDirectory);
            string ini = Path.Combine(last.Root, "config.ini"), config = File.ReadAllText(ini);
            void RetainsBackups(string reason) => tests.Check(gameId + " preserves every backup for " + reason,
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(layout.TransactionFile)
                && items.All(x => File.Exists(Path.Combine(x.Backup, "original.dat"))));
            File.Delete(exe);
            RetainsBackups("a missing committed executable");
            File.WriteAllText(exe, "");
            RetainsBackups("an empty committed executable");
            File.WriteAllText(exe, "corrupt");
            RetainsBackups("same-length executable corruption");
            File.WriteAllText(exe, "program");
            Directory.Move(data, data + ".missing");
            RetainsBackups("a missing committed data directory");
            Directory.Move(data + ".missing", data);
            File.WriteAllText(ini, config.Replace("2.0.0", ""));
            RetainsBackups("a missing committed version");
            File.WriteAllText(ini, config.Replace("2.0.0", "1.0.0"));
            RetainsBackups("a wrong nonempty committed version");
            File.WriteAllText(ini, config.Replace($"channel={info.Channel}", "channel=wrong"));
            RetainsBackups("a changed committed channel");
            File.WriteAllText(ini, config.Replace($"game_biz={info.RecordBiz}", ""));
            RetainsBackups("a missing committed game identifier");
            File.WriteAllText(ini, config);
            Json.Write(layout.TransactionFile, committed with { ProofDigest = null });
            RetainsBackups("missing cleanup evidence");
            Json.Write(layout.TransactionFile, committed with { ProofDigest = new string('0', 64) });
            RetainsBackups("corrupt cleanup evidence");
            Json.Write(layout.TransactionFile, committed with { Items = unexpected.Items });
            RetainsBackups("an unexpected backup for a committed new client");
            Json.Write(layout.TransactionFile, committed);
            using (var changed = new Engine(settings, message =>
            {
                if (message.StartsWith("清理本次更新备份")) File.Delete(exe);
            }))
                tests.Check(gameId + " rechecks committed clients after the cleanup notification",
                    TestRun.FailsWith<IOException>(changed.Transactions.Recover) && !File.Exists(exe)
                    && items.All(x => Directory.Exists(x.Backup)) && File.Exists(layout.TransactionFile));
            File.WriteAllText(exe, "program");
            tests.Check(gameId + " keeps a substituted backup and the remaining originals",
                RefusesReplacedBackup(first, "清理本次更新备份") && Directory.Exists(last.Backup) && File.Exists(layout.TransactionFile));
            using (var changed = new Engine(settings, _ => { })
            {
                Context = { TransactionBoundary = phase => { if (phase == "backup-removed") File.Delete(exe); } }
            })
                tests.Check(gameId + " retains the remaining backup if a client disappears between deletions",
                    TestRun.FailsWith<IOException>(changed.Transactions.Recover) && !Directory.Exists(first.Backup)
                    && !File.Exists(exe) && File.Exists(Path.Combine(last.Backup, "original.dat")) && File.Exists(layout.TransactionFile));
            File.WriteAllText(exe, "program");
            bool pinned = false;
            using (var cleanup = new Engine(settings, message =>
            {
                if (message.StartsWith("清理本次更新备份"))
                    pinned = TestRun.FailsWith<IOException>(() => File.OpenWrite(layout.TransactionFile).Dispose());
            })) cleanup.Transactions.Recover();
            tests.Check(gameId + " pins the validated transaction during backup removal", pinned);
            tests.Check(gameId + " clears only its committed backups after ownership is confirmed",
                items.All(x => Directory.Exists(x.Root) && !Directory.Exists(x.Backup)) && !File.Exists(layout.TransactionFile));
        }
        return tests.Passed;
    }
}
