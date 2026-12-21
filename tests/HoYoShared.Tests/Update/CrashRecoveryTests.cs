using System.Diagnostics;
using System.ComponentModel;
using System.Security.AccessControl;
using System.Text;
using HoYoShared.Core;

internal static class CrashRecoveryTests
{
    public static async Task<int> Child(string root, string gameId, string boundary, Official? source = null)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = Workspace.Load(root);
        if (settings.GameId != gameId) throw new IOException("Unexpected crash-test game.");
        using var engine = TestFixtures.CreateIdleEngine(settings, source ?? Source(settings), value =>
        {
            if (value != boundary) return;
            Json.Write(Path.Combine(root, "ready.json"), new { boundary }, durable: true);
            Thread.Sleep(Timeout.Infinite);
        });
        await engine.Update();
        throw new Exception("The requested transaction boundary was not reached.");
    }

    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        var adoption = Prepare(Path.Combine(temporaryRoot, "MarkerCollision"), "genshin");
        string marker = Path.Combine(adoption.ClientDirectory("cn"), WorkspaceLayout.StageMarker);
        var owner = new StageMarker(WorkspaceLayout.MarkerTool, Guid.NewGuid().ToString("N"), "cn", adoption.GameId);
        foreach (var (fault, foreign) in new (string, StageMarker?)[]
        {
            ("plain text", null), ("tool", owner with { Tool = "other" }), ("game", owner with { GameId = "zzz" }),
            ("region", owner with { Region = "global" }), ("transaction", owner with { Transaction = "invalid" })
        })
        {
            if (foreign == null) File.WriteAllText(marker, "personal");
            else Json.Write(marker, foreign);
            string original = Hashes.Digest(marker);
            using var engine = TestFixtures.CreateIdleEngine(adoption, Source(adoption));
            tests.Check("Adoption preserves a conflicting client marker " + fault,
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && Hashes.Digest(marker) == original
                && !File.Exists(adoption.Layout.TransactionFile));
        }
        foreach (var (replace, value) in new[] { (false, "external edit"), (true, "external edit"), (true, "personal data") })
        {
            var workspace = Prepare(Path.Combine(temporaryRoot, "RuntimeProof" + replace + value), "genshin");
            string stagedCopy = Path.Combine(workspace.Layout.Stage("cn"), "keep.txt");
            string personal = Path.Combine(workspace.ClientDirectory("cn"), "keep.txt");
            File.WriteAllText(Path.Combine(workspace.ClientDirectory("cn"), "empty.txt"), "");
            bool injected = false;
            using var engine = TestFixtures.CreateIdleEngine(workspace, Source(workspace), report: message =>
            {
                if (injected || !message.StartsWith("写入客户端版本配置") || !File.Exists(stagedCopy)) return;
                injected = true;
                var time = File.GetLastWriteTimeUtc(stagedCopy);
                if (replace) File.Move(stagedCopy, stagedCopy + ".saved");
                File.WriteAllText(stagedCopy, value);
                File.SetLastWriteTimeUtc(stagedCopy, time);
            });
            tests.Check(value == "personal data" ? "Replacing a runtime copy with identical bytes and write time invalidates its proof"
                : "A changed runtime copy cannot become its own proof before configuration, replace=" + replace,
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && injected
                && File.ReadAllText(personal) == "personal data" && File.ReadAllText(stagedCopy) == value
                && Transaction.Read(workspace.Layout)?.Phase == "building");
        }
        foreach (bool managed in new[] { false, true })
            await CheckCopyRedirect(temporaryRoot, tests, managed);
        await CheckRecoveryGuards(temporaryRoot, tests);
        await CheckConfigEncoding(temporaryRoot, tests);
        await CheckBackupStreams(temporaryRoot, tests);
        CheckLinkedBackups(temporaryRoot, tests, managed: true);
        CheckLinkedBackups(temporaryRoot, tests, managed: false);
        CheckLocalAliases(temporaryRoot, tests);
        foreach (bool config in new[] { false, true })
        foreach (string fault in new[] { "normal", "partial", "edited", "stream", "changed-stream", "same-stream" })
        {
            bool existingStream = fault is "changed-stream" or "same-stream";
            if (config && existingStream) continue;
            var settings = Prepare(Path.Combine(temporaryRoot, "Aliases" + config, fault), "genshin");
            string name = config ? "config.ini" : "keep.txt", alias = config ? name : "alias.txt";
            string region = config ? "global" : "cn";
            string liveAlias = Path.Combine(settings.ClientDirectory(region), alias);
            Native.Link(Path.Combine(settings.ClientDirectory("cn"), name), liveAlias);
            if (existingStream) File.WriteAllText(liveAlias + ":notes", "original");
            Interrupt(settings, "committed");
            var items = Transaction.Read(settings.Layout)!.Items;
            string remaining = Path.Combine(items.Single(x => x.Region == region).Backup, alias);
            if (fault != "normal") File.Delete(Path.Combine(items[0].Backup, name));
            using var engine = TestFixtures.CreateIdleEngine(settings);
            if (fault is "edited" or "stream" or "changed-stream")
            {
                var time = File.GetLastWriteTimeUtc(remaining);
                string stream = fault == "edited" ? "" : ":notes";
                using (var file = File.OpenWrite(remaining + stream)) file.WriteByte(42);
                File.SetLastWriteTimeUtc(remaining, time);
                tests.Check("An edited backup alias survives cleanup of " + name + stream + (existingStream ? " (existing)" : ""),
                    TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllBytes(remaining + stream)[0] == 42
                    && File.Exists(settings.Layout.TransactionFile));
                continue;
            }
            engine.Transactions.Recover();
            tests.Check("Linked backup cleanup completes in one pass for " + name + " after " + fault,
                !File.Exists(settings.Layout.TransactionFile) && items.All(x => !Directory.Exists(x.Backup))
                && (config ? items.All(x => Paths.Version(x.Root) == "2.0.0")
                    : File.ReadAllText(liveAlias) == "personal data" && (fault != "same-stream" || File.ReadAllText(liveAlias + ":notes") == "original")));
        }
        await CheckResumedMetadata(temporaryRoot, tests);
        var late = Prepare(Path.Combine(temporaryRoot, "LateRuntime"), "genshin");
        string cn = late.ClientDirectory("cn");
        using (var engine = TestFixtures.CreateIdleEngine(late, Source(late), phase =>
        {
            if (phase == "resources-prepared")
            {
                File.WriteAllText(Path.Combine(cn, "keep.txt"), "new preferences");
                File.WriteAllText(Path.Combine(cn, "photo.png"), "photo");
                File.AppendAllText(Path.Combine(cn, "config.ini"), "custom=1\n");
            }
            if (phase == "prepared") File.WriteAllText(Path.Combine(cn, "late.png"), "late photo");
        }))
            tests.Check("Late additions block backup removal without losing earlier runtime edits",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && File.ReadAllText(Path.Combine(cn, "keep.txt")) == "new preferences"
                && File.ReadAllText(Path.Combine(cn, "photo.png")) == "photo" && Paths.ConfigValue(cn, "custom") == "1");
        var pendingCopy = Transaction.Read(late.Layout)!;
        string originalRoot = pendingCopy.Items.Single(x => x.Region == "cn").Backup;
        using (var engine = TestFixtures.CreateIdleEngine(late))
        {
            foreach (string name in new[] { "late.png", "keep.txt", "config.ini" })
            {
                string path = Path.Combine(originalRoot, name);
                if (name != "late.png") File.AppendAllText(path, "edit");
                tests.Check("Restart preserves late backup changes to " + name, TestRun.FailsWith<IOException>(engine.Transactions.Recover)
                    && File.Exists(late.Layout.TransactionFile) && File.ReadAllText(path).EndsWith(name == "late.png" ? "photo" : "edit"));
                File.Move(path, Path.Combine(late.Root, name));
            }
            File.Delete(Path.Combine(cn, "photo.png"));
            tests.Check("A missing live runtime copy preserves the original on restart",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(Path.Combine(originalRoot, "photo.png")) == "photo");
            File.Move(Path.Combine(originalRoot, "photo.png"), Path.Combine(late.Root, "saved.png"));
            engine.Transactions.Recover();
            tests.Check("Cleanup resumes after conflicting originals are saved separately", !File.Exists(late.Layout.TransactionFile));
        }
        var legacy = Prepare(Path.Combine(temporaryRoot, "LegacyCommitted"), "genshin");
        Interrupt(legacy, "committed");
        var prior = Transaction.Read(legacy.Layout)!;
        foreach (var item in prior.Items)
        {
            string exe = legacy.Game.Client(item.Region).Executable;
            prior.Proofs![item.Region].Originals[exe] = "id:" + Native.Stat(Path.Combine(item.Backup, exe)).Id;
        }
        Json.Write(legacy.Layout.TransactionFile, prior with { Schema = 5, ProofDigest = CatalogSignatures.Digest(prior.Proofs!) });
        using (var engine = TestFixtures.CreateIdleEngine(legacy)) engine.Transactions.Recover();
        tests.Check("Schema 5 publishes manifests but cannot authorize deletion with identity alone",
            !File.Exists(legacy.Layout.TransactionFile) && prior.Items.All(x => Directory.Exists(x.Backup)
                && File.Exists(legacy.Layout.Manifest(x.Region))));
        var oldProofs = prior.Proofs!.ToDictionary(x => x.Key, x => x.Value with { ManifestDigest = null });
        Json.Write(legacy.Layout.TransactionFile, prior with { Schema = 4, Proofs = oldProofs, ProofDigest = CatalogSignatures.Digest(oldProofs) });
        using (var engine = TestFixtures.CreateIdleEngine(legacy)) engine.Transactions.Recover();
        tests.Check("Version 4 proofs without a target manifest never authorize automatic deletion",
            !File.Exists(legacy.Layout.TransactionFile) && prior.Items.All(x => Directory.Exists(x.Backup)));
        Json.Write(legacy.Layout.TransactionFile, prior with { Schema = 3, Proofs = null, ProofDigest = null });
        using (var engine = TestFixtures.CreateIdleEngine(legacy)) engine.Transactions.Recover();
        tests.Check("Legacy committed clients keep backups without cleanup evidence", !File.Exists(legacy.Layout.TransactionFile)
            && prior.Items.All(x => File.ReadAllText(Path.Combine(x.Backup, "keep.txt")) == "personal data"));
        var staged = Prepare(Path.Combine(temporaryRoot, "StageSwap"), "genshin");
        string stage = staged.Layout.Stage("cn");
        bool attempted = false;
        using (var engine = TestFixtures.CreateIdleEngine(staged, Source(staged), report: message =>
        {
            if (attempted || !message.StartsWith("写入客户端版本配置：") || !Directory.Exists(stage)) return;
            attempted = true;
            Directory.Move(stage, stage + ".original");
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, "config.ini"), "personal");
        }))
            tests.Check("A stage swap during preparation cannot overwrite a foreign configuration",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException or UnauthorizedAccessException)
                && attempted && (!Directory.Exists(stage + ".original") || File.ReadAllText(Path.Combine(stage, "config.ini")) == "personal")
                && staged.Clients.All(x => Paths.Version(x.Directory) == "1.0.0"));

        var edited = Prepare(Path.Combine(temporaryRoot, "ChangedSettings"), "genshin");
        using (var engine = TestFixtures.CreateIdleEngine(edited, Source(edited), phase =>
        {
            if (phase == "prepared") Json.Write(edited.Layout.ConfigFile, edited.Config with { Languages = ["ja-jp"] });
        }))
            tests.Check("A settings change during preparation stops the switch and preserves the edit",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && Transaction.Read(edited.Layout)?.Phase == "building" && Workspace.Load(edited.Root).Config.Languages.Single() == "ja-jp"
                && edited.Clients.All(x => Paths.Version(x.Directory) == "1.0.0"));

        var replaced = Prepare(Path.Combine(temporaryRoot, "ChangedClient"), "genshin");
        string live = replaced.Clients[0].Directory;
        using (var engine = TestFixtures.CreateIdleEngine(replaced, Source(replaced), report: message =>
        {
            if (!message.StartsWith("切换目录：") || Directory.Exists(live + ".saved")) return;
            Directory.Move(live, live + ".saved");
            Directory.CreateDirectory(live);
            File.WriteAllText(Path.Combine(live, "foreign.txt"), "keep");
        }))
            tests.Check("A client replaced at the switch notification is never moved into backups",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && File.ReadAllText(Path.Combine(live, "foreign.txt")) == "keep" && Paths.Version(live + ".saved") == "1.0.0"
                && !Directory.EnumerateFileSystemEntries(replaced.BackupDir).Any());

        foreach (string stop in new[] { "backed-up", "switched" })
        {
            var clients = Prepare(Path.Combine(temporaryRoot, "SwitchCancel", stop), "genshin");
            using var cancel = new CancellationTokenSource();
            using var update = TestFixtures.CreateIdleEngine(clients, Source(clients), phase => { if (phase == stop) cancel.Cancel(); }, cancel.Token);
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
                using (var engine = TestFixtures.CreateIdleEngine(settings)) engine.Transactions.Recover();
                tests.Check(game.Id + " recovers after a real process kill at " + boundary, settings.ClientsInOrder.All(x => boundary == "committed"
                    ? Paths.Version(x.Directory) == "2.0.0"
                    : Paths.Version(x.Directory) == "1.0.0" && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == identities[x.Info.Id])
                    && settings.Clients.All(x => Native.Stat(Path.Combine(x.Directory, "unchanged.dll")).Id == reused[x.Id]));
                tests.Check(game.Id + " resumes to a complete shared installation after " + boundary,
                    await Resume(settings) && settings.Clients.All(x =>
                        Native.Stat(Path.Combine(x.Directory, "unchanged.dll")) is { Links: 1 } file && file.Id == reused[x.Id]));
            }
        await CheckRestartIdentity(temporaryRoot, tests);
        await CheckRecoveryEvidence(temporaryRoot, tests);
        await CheckInterruptedRecovery(temporaryRoot, tests);
        await CheckWriteFailures(temporaryRoot, tests);
        return tests.Passed;
    }

    static async Task CheckConfigEncoding(string root, TestRun tests)
    {
        var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        const string source = "[General]\ngame_version=1\ngame_version=2\n[User]\nnote=中文\ngame_version=私人\n";
        foreach (var encoding in new[] { gbk, new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            string label = encoding.WebName + "-" + encoding.Preamble.Length;
            var settings = Prepare(Path.Combine(root, label), "genshin");
            string path = Path.Combine(settings.ClientDirectory("cn"), "config.ini");
            File.WriteAllText(path, source, encoding);
            bool completed = await Resume(settings);
            var bytes = File.ReadAllBytes(path);
            string text = encoding.GetString(bytes, encoding.Preamble.Length, bytes.Length - encoding.Preamble.Length);
            tests.Check("Update preserves config bytes and unrelated duplicate keys in " + label,
                completed && bytes.AsSpan().StartsWith(encoding.Preamble) && text.StartsWith("[General]\r\n")
                && text.EndsWith("[User]\r\nnote=中文\r\ngame_version=私人\r\n") && text.Split("game_version=").Length == 3);
        }
        foreach (var encoding in new[] { gbk, Encoding.UTF8, Encoding.Unicode })
        {
            var invalid = Prepare(Path.Combine(root, "BrokenEncoding", encoding.WebName), "genshin");
            string config = Path.Combine(invalid.ClientDirectory("cn"), "config.ini");
            byte[] broken = [.. encoding.Preamble, .. encoding.GetBytes(source), 0x81];
            File.WriteAllBytes(config, broken);
            using var engine = TestFixtures.CreateIdleEngine(invalid, Source(invalid));
            tests.Check("Invalid config bytes stop the update before switching " + encoding.WebName,
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && File.ReadAllBytes(config).SequenceEqual(broken)
                && Transaction.Read(invalid.Layout)?.Phase == "building");
        }

        var legacy = Prepare(Path.Combine(root, "LossyConfig"), "genshin");
        string live = Path.Combine(legacy.ClientDirectory("cn"), "config.ini");
        File.WriteAllText(live, source, gbk);
        Interrupt(legacy, "committed");
        var prior = Transaction.Read(legacy.Layout)!;
        string backup = Path.Combine(prior.Items.Single(x => x.Region == "cn").Backup, "config.ini");
        File.WriteAllText(live, File.ReadAllText(live)); // Simulate the old UTF-8 conversion and its valid digest.
        prior.Proofs!["cn"] = prior.Proofs["cn"] with { ConfigDigest = ClientProof.ConfigHash(legacy.ClientDirectory("cn")) };
        Json.Write(legacy.Layout.TransactionFile, prior with { ProofDigest = CatalogSignatures.Digest(prior.Proofs) });
        using var recovery = TestFixtures.CreateIdleEngine(legacy);
        tests.Check("A committed lossy conversion cannot retire the original config",
            TestRun.FailsWith<IOException>(recovery.Transactions.Recover) && File.Exists(legacy.Layout.TransactionFile)
            && File.ReadAllText(backup, gbk) == source);
    }

    static async Task CheckBackupStreams(string root, TestRun tests)
    {
        var game = GameCatalog.Get("genshin");
        var cn = game.Client("cn");
        foreach (string name in new[] { "config.ini", cn.DataDirectory + "/" + game.AudioScanPath, cn.Executable, "keep.txt", "unchanged.dll" })
        {
            var settings = Prepare(Path.Combine(root, "Streams", Path.GetFileName(name)), "genshin");
            string live = Path.Combine(settings.ClientDirectory("cn"), name);
            Directory.CreateDirectory(Path.GetDirectoryName(live)!);
            if (!File.Exists(live)) File.WriteAllText(live, "Chinese");
            File.WriteAllText(live + ":notes", "original");
            if (name is "keep.txt" or "unchanged.dll")
            {
                tests.Check("Cleanup accepts a retained stream on " + name,
                    await Resume(settings) && File.ReadAllText(live + ":notes") == "original");
                continue;
            }
            using var engine = TestFixtures.CreateIdleEngine(settings, Source(settings));
            if (name == "config.ini") TestRun.Assert(await TestRun.FailsWithAsync(engine.Update, e => e is IOException));
            else Interrupt(settings, "committed");
            var pending = Transaction.Read(settings.Layout)!;
            string saved = Path.Combine(pending.Items.Single(x => x.Region == "cn").Backup, name);
            tests.Check("Cleanup preserves an untransferred stream on " + name, pending.Phase == "committed"
                && TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(settings.Layout.TransactionFile)
                && File.ReadAllText(saved + ":notes") == "original" && !File.Exists(live + ":notes"));
            File.Move(saved, Path.Combine(settings.Root, "saved"));
            engine.Transactions.Recover();
            tests.Check("Cleanup can resume after saving " + name, !File.Exists(settings.Layout.TransactionFile));
        }
        var many = Prepare(Path.Combine(root, "ManyStreams"), "genshin");
        string file = Path.Combine(many.ClientDirectory("cn"), "keep.txt");
        for (int i = 0; i < 100; i++) File.WriteAllText(file + ":notes" + i, "keep");
        Interrupt(many, "committed");
        string original = Path.Combine(Transaction.Read(many.Layout)!.Items.Single(x => x.Region == "cn").Backup, "keep.txt");
        using var stop = new CancellationTokenSource();
        using (var cancelled = TestFixtures.CreateIdleEngine(many, token: stop.Token, report: message =>
            { if (message.StartsWith("核对备份文件")) stop.Cancel(); }))
            tests.Check("Cancellation before stream checks preserves the original",
                TestRun.FailsWith<OperationCanceledException>(cancelled.Transactions.Recover) && File.ReadAllText(original + ":notes0") == "keep");
        using var recovery = TestFixtures.CreateIdleEngine(many);
        tests.Check("An incomplete stream inventory never authorizes deletion",
            TestRun.FailsWith<IOException>(recovery.Transactions.Recover) && File.ReadAllText(original + ":notes99") == "keep"
            && File.Exists(many.Layout.TransactionFile));
    }

    static async Task CheckRecoveryGuards(string root, TestRun tests)
    {
        foreach (var (phase, next) in new[] { ("prepared", "backed-up"), ("backed-up", "switched"), ("switched", "committed") })
        foreach (string fault in new[] { "missing", "edited", "replaced" })
            await CheckRuntimeCommit(root, tests, phase, next, fault);

        foreach (string phase in new[] { "restaged", "restored", "committed" })
        {
            var settings = Prepare(Path.Combine(root, "JournalSwap", phase), "genshin");
            string journal = settings.Layout.TransactionFile;
            string? replacement = null;
            using var engine = TestFixtures.CreateIdleEngine(settings, Source(settings), step =>
            {
                if (phase != "committed" && step == "switched") throw new IOException("force rollback");
                if (step != phase) return;
                Json.Write(journal, Transaction.Read(settings.Layout)!, durable: true);
                replacement = Native.Stat(journal).Id;
            });
            tests.Check("A same-content journal replacement stops " + phase,
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && replacement != null
                && Transaction.Read(settings.Layout) is { } current && current.FileId == replacement
                && (phase == "committed" ? current.Items.All(x => Directory.Exists(x.Backup)) : current.Phase == "switching")
                && (phase != "restaged" || Directory.Exists(current.Items[0].Backup)));
        }

        var edited = Prepare(Path.Combine(root, "RollbackEdit"), "genshin");
        string resource = Resource(edited, "cn");
        using var cancel = new CancellationTokenSource();
        using var update = TestFixtures.CreateIdleEngine(edited, Source(edited), step =>
        {
            if (step != "switched") return;
            var time = File.GetLastWriteTimeUtc(resource);
            using (var file = File.OpenWrite(resource)) file.WriteByte(42);
            File.SetLastWriteTimeUtc(resource, time);
            cancel.Cancel();
        }, cancel.Token);
        tests.Check("Cancellation cannot restage a managed resource edited after switching",
            await TestRun.FailsWithAsync(update.Update, e => e is IOException or OperationCanceledException) && cancel.IsCancellationRequested
            && Transaction.Read(edited.Layout) is { Phase: "switching" } txn && Directory.Exists(txn.Items[0].Backup)
            && File.ReadAllBytes(resource)[0] == 42);
    }

    static async Task CheckRuntimeCommit(string root, TestRun tests, string phase, string next, string fault)
    {
        var settings = Prepare(Path.Combine(root, "RuntimeCommit", phase, fault), "genshin");
        string client = settings.ClientDirectory("cn");
        string target = phase == "switched" ? client : settings.Layout.Stage("cn");
        string copy = Path.Combine(target, "keep.txt"), second = Path.Combine(target, "099.txt");
        bool missing = fault == "missing", replace = fault == "replaced";
        if (replace)
            for (int i = 0; i < 128; i++) File.WriteAllText(Path.Combine(client, $"{i:D3}.txt"), "settings");
        bool injected = false, advanced = false;
        using var engine = TestFixtures.CreateIdleEngine(settings, Source(settings), step =>
        {
            if (step == next) advanced = true;
            if (injected || step != phase) return;
            injected = true;
            if (missing) File.Delete(copy);
            else if (!replace) File.WriteAllText(copy, "late edit");
            else
                foreach (string path in new[] { copy, second })
                {
                    string saved = Path.Combine(settings.Root, Path.GetFileName(path));
                    File.Move(path, saved);
                    File.Copy(saved, path);
                    TestRun.Assert(Native.Stat(saved).Id != Native.Stat(path).Id
                        && File.GetLastWriteTimeUtc(saved) == File.GetLastWriteTimeUtc(path));
                }
        });
        bool stopped = await TestRun.FailsWithAsync(engine.Update, e => e is IOException);
        var pending = Transaction.Read(settings.Layout)!;
        bool conflict = !missing && phase != "prepared";
        string original = conflict ? pending.Items.Single(x => x.Region == "cn").Backup : client;
        tests.Check($"Commit stops for a runtime copy {fault} at {phase} and preserves the original",
            stopped && injected && !advanced && pending.Phase == (conflict ? "switching" : "building")
            && File.ReadAllText(Path.Combine(original, "keep.txt")) == "personal data"
            && (missing || File.ReadAllText(copy) == (replace ? "personal data" : "late edit"))
            && (!replace || File.ReadAllText(second) == "settings"));
        if (!missing) File.Move(copy, Path.Combine(settings.Root, "saved-edit.txt"));
        if (replace) File.Move(second, Path.Combine(settings.Root, "saved-second.txt"));
        tests.Check($"Update resumes after resolving the {fault} copy at {phase}", await Resume(settings)
            && (!replace || File.ReadAllText(Path.Combine(client, "099.txt")) == "settings"));
    }

    static async Task CheckCopyRedirect(string root, TestRun tests, bool managed)
    {
        var settings = Prepare(Path.Combine(root, "CopyRedirect" + managed), "genshin");
        var source = Source(settings);
        string name = managed ? "Plugins/local.dll" : "Plugins/User/save.txt";
        string input = Path.Combine(settings.ClientDirectory(managed ? "global" : "cn"), name);
        FixtureBytes.Write(input, "original");
        if (managed)
            foreach (var client in settings.ClientsInOrder)
                (await source.Metadata(client.Info.Id, [], "", default)).Entries.Add(TestFixtures.FileEntry(name, "original"u8.ToArray()));
        string stage = Path.Combine(settings.Layout.Stage("cn"), "Plugins");
        string outside = Directory.CreateDirectory(Path.Combine(root, "Outside" + managed)).FullName;
        string sentinel = Path.Combine(outside, "local.dll");
        File.WriteAllText(sentinel, "untouched");
        using var engine = TestFixtures.CreateIdleEngine(settings, source, report: message =>
        {
            if (message.EndsWith(managed ? "复制独立文件：local.dll" : "保留运行文件：save.txt"))
                TestDirectory.CreateJunction(stage, outside);
        });
        try
        {
            tests.Check("Copy rejects a redirected stage before writing " + name,
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && new DirectoryInfo(stage).LinkTarget == outside
                && Directory.GetFileSystemEntries(outside).Length == 1 && File.ReadAllText(sentinel) == "untouched"
                && File.ReadAllText(input) == "original" && Transaction.Read(settings.Layout)?.Phase == "building");
        }
        finally
        {
            foreach (var path in new[] { stage, Path.Combine(settings.ClientDirectory("cn"), "Plugins") })
                if (Native.IsReparsePoint(path)) Directory.Delete(path);
        }
    }

    static void CheckLocalAliases(string root, TestRun tests)
    {
        foreach (string fault in new[] { "external", "edited", "replaced", "stream", "no-digest", "partial", "restart" })
        {
            var settings = Prepare(Path.Combine(root, "LocalAliases", fault), "genshin");
            string pool = Path.Combine(settings.Root, "old.asset");
            byte[] bytes = "retired data"u8.ToArray();
            File.WriteAllBytes(pool, bytes);
            foreach (var (client, directory) in settings.ClientsInOrder)
            {
                if (client.Id != "cn" && fault != "restart") continue;
                var manifest = TestFixtures.ClientManifest(client, "1.0.0", "/old.blk", bytes,
                    File.ReadAllBytes(Path.Combine(directory, client.Executable)), "");
                if (client.Id == "cn")
                {
                    manifest.Entries.Add(manifest.Entries[0] with { Name = client.DataDirectory + "/other.blk" });
                    if (fault == "restart") manifest.Entries.Add(manifest.Entries[0] with { Name = client.DataDirectory + "/third.blk" });
                }
                foreach (var file in manifest.Entries.Where(e => e.Name.EndsWith(".blk")))
                    Native.Link(pool, Paths.Safe(directory, file.Name));
                Json.Write(settings.Layout.Manifest(client.Id), manifest);
            }
            if (fault != "external") File.Delete(pool);
            Interrupt(settings, "committed");
            var pending = Transaction.Read(settings.Layout)!;
            string data = Path.Combine(pending.Items.Single(x => x.Region == "cn").Backup, settings.Game.Client("cn").DataDirectory);
            string remaining = Path.Combine(data, "other.blk");
            var stamp = Native.Stat(remaining);
            File.Delete(fault == "external" ? pool : Path.Combine(data, "old.blk"));
            TestRun.Assert(Native.Stat(remaining).Fingerprint != stamp.Fingerprint);
            if (fault == "restart") Interrupt(settings, "backup-removed");
            using var engine = TestFixtures.CreateIdleEngine(settings);
            if (fault is "partial" or "restart")
            {
                engine.Transactions.Recover();
                tests.Check("Recovery finishes interrupted same-client alias cleanup after " + fault,
                    !File.Exists(settings.Layout.TransactionFile) && pending.Items.All(x => !Directory.Exists(x.Backup)));
                continue;
            }
            var time = File.GetLastWriteTimeUtc(remaining);
            if (fault == "edited") bytes[0]++;
            if (fault == "replaced") File.Move(remaining, pool);
            if (fault is "edited" or "replaced") File.WriteAllBytes(remaining, bytes);
            if (fault == "stream") File.WriteAllText(remaining + ":notes", "keep");
            if (fault is "edited" or "replaced" or "stream") File.SetLastWriteTimeUtc(remaining, time);
            if (fault == "no-digest")
            {
                pending.Proofs!["cn"].Retired = null;
                Json.Write(settings.Layout.TransactionFile, pending with { ProofDigest = CatalogSignatures.Digest(pending.Proofs) });
            }
            tests.Check("Recovery retains a same-client alias after " + fault,
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(settings.Layout.TransactionFile)
                && File.ReadAllBytes(remaining).SequenceEqual(bytes)
                && (fault != "stream" || File.ReadAllText(remaining + ":notes") == "keep"));
        }
    }

    static void CheckLinkedBackups(string root, TestRun tests, bool managed)
    {
        string[] faults = managed ? ["removed", "changed", "edited", "partial", "partial-edit", "stream"] : ["none", "edited", "replaced", "live", "unrelated"];
        foreach (string fault in faults)
        {
            var settings = Prepare(Path.Combine(root, managed ? "ManagedAlias" : "LinkedRuntime", fault), "genshin");
            string suffix = managed && fault is "changed" or "edited" ? "/StreamingAssets/test.blk" : "/StreamingAssets/old.blk";
            string pool = Path.Combine(settings.Root, "old.asset");
            byte[] bytes = managed ? "retired data"u8.ToArray() : new byte[131073];
            File.WriteAllBytes(pool, bytes);
            foreach (var (client, directory) in settings.ClientsInOrder)
            {
                if (fault == "unrelated" && client.Id != "global") continue;
                Native.Link(pool, Paths.Safe(directory, client.DataDirectory + suffix));
                if (managed)
                    Json.Write(settings.Layout.Manifest(client.Id), TestFixtures.ClientManifest(client, "1.0.0", suffix,
                        bytes, File.ReadAllBytes(Path.Combine(directory, client.Executable)), ""));
            }
            bool partial = fault is "partial" or "partial-edit";
            Interrupt(settings, partial ? "committed" : "backup-removed");
            var transaction = Transaction.Read(settings.Layout)!;
            var first = transaction.Items[0];
            if (partial) File.Delete(Paths.Safe(first.Backup, settings.Game.Client(first.Region).DataDirectory + suffix));
            var last = transaction.Items[1];
            string name = settings.Game.Client(last.Region).DataDirectory + suffix;
            string backup = Paths.Safe(last.Backup, name), live = Paths.Safe(last.Root, name);
            TestRun.Assert(Directory.Exists(first.Backup) == partial && Native.Stat(backup).Id == Native.Stat(pool).Id);

            using var engine = TestFixtures.CreateIdleEngine(settings);
            if (fault is "none" or "removed" or "changed" or "partial")
            {
                engine.Transactions.Recover();
                tests.Check(managed ? "Restart verifies the remaining managed alias after " + fault
                    : "Restart retires a runtime alias after removing its first backup without touching the old pool",
                    !File.Exists(settings.Layout.TransactionFile) && !Directory.Exists(last.Backup)
                    && File.ReadAllBytes(pool).SequenceEqual(bytes) && (managed || File.ReadAllBytes(live).SequenceEqual(bytes)));
                continue;
            }

            string path = fault == "live" ? live : backup;
            var time = File.GetLastWriteTimeUtc(path);
            if (fault is "replaced" or "live") File.Delete(path);
            if (fault is "edited" or "partial-edit") bytes[managed ? 0 : bytes.Length - 1]++;
            if (fault == "stream") File.WriteAllText(path + ":notes", "new data");
            else File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, time);
            tests.Check(managed ? "Restart verifies the remaining managed alias after " + fault
                : "Runtime alias recovery preserves conflicting evidence after " + fault,
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(settings.Layout.TransactionFile)
                && File.Exists(backup) && File.ReadAllBytes(path).SequenceEqual(bytes)
                && (fault != "stream" || File.ReadAllText(path + ":notes") == "new data")
                && (!managed || File.ReadAllBytes(pool).SequenceEqual(bytes)));
        }
    }

    static async Task CheckRecoveryEvidence(string root, TestRun tests)
    {
        var switched = Prepare(Path.Combine(root, "SwitchedEdits"), "genshin");
        string cn = switched.ClientDirectory("cn");
        File.WriteAllText(Path.Combine(cn, "only.png"), "unique");
        File.Move(Path.Combine(cn, "config.ini"), Path.Combine(cn, "Config.ini"));
        Interrupt(switched, "switched");
        var switching = Transaction.Read(switched.Layout)!;
        var item = switching.Items[0];
        string photo = Path.Combine(item.Root, "late.png"), prefs = Path.Combine(item.Root, "keep.txt");
        Json.Write(switched.Layout.TransactionFile, switching with { Proofs = null, ProofDigest = null });
        tests.Check("A switching journal cannot silently lose its rollback evidence",
            TestRun.FailsWith<IOException>(() => Transaction.Read(switched.Layout)));
        using (var engine = TestFixtures.CreateIdleEngine(switched))
        {
            Json.Write(switched.Layout.TransactionFile, switching with { Schema = 4, Proofs = null, ProofDigest = null });
            tests.Check("A legacy rollback cannot discard files from a previously switched client",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(prefs) && Directory.Exists(item.Backup));
            Json.Write(switched.Layout.TransactionFile, switching);
            string original = Path.Combine(item.Backup, "only.png"), copy = Path.Combine(item.Root, "only.png");
            File.Delete(original);
            tests.Check("Rollback preserves the only surviving photo before moving any directory",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(copy) == "unique"
                && Transaction.Read(switched.Layout)?.ProofDigest == switching.ProofDigest);
            File.WriteAllText(original, "edited");
            tests.Check("Rollback preserves both versions when the original has changed",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(copy) == "unique"
                && File.ReadAllText(original) == "edited");
            File.Move(copy, Path.Combine(switched.Root, "saved-original.png"));
            File.WriteAllText(photo, "photo");
            tests.Check("A switched client with new personal files stays in place during recovery",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(photo) == "photo"
                && Directory.Exists(item.Backup) && Transaction.Read(switched.Layout)?.Phase == "switching");
            File.Move(photo, Path.Combine(switched.Root, "saved.png"));
            File.WriteAllText(prefs, "edited");
            tests.Check("An edited runtime file blocks rollback even after the new file is saved",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(prefs) == "edited");
            File.Move(prefs, Path.Combine(switched.Root, "saved.txt"));
        }
        tests.Check("Saving conflicting copies permits a safe retry", await Resume(switched)
            && File.ReadAllText(Path.Combine(item.Root, "only.png")) == "edited");

        var replaced = Prepare(Path.Combine(root, "ReplacedManagedBackup"), "genshin");
        Interrupt(replaced, "committed");
        item = Transaction.Read(replaced.Layout)!.Items[0];
        string old = Path.Combine(item.Backup, replaced.Game.Client(item.Region).Executable), replacement = Path.Combine(replaced.Root, "replacement");
        File.Copy(old, replacement);
        var before = Native.TryStamp(old)!;
        File.WriteAllText(old, new string('X', (int)before.Length));
        File.SetLastWriteTimeUtc(old, DateTime.FromFileTimeUtc(before.LastWrite));
        using (var engine = TestFixtures.CreateIdleEngine(replaced))
            tests.Check("An in-place backup edit with restored timestamp cannot be discarded",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && Native.TryStamp(old)?.ContentStamp == before.ContentStamp
                && File.ReadAllText(old).StartsWith('X') && Transaction.Read(replaced.Layout)?.Phase == "committed");
        File.Move(replacement, old, true);
        using (var engine = TestFixtures.CreateIdleEngine(replaced))
            tests.Check("Even an identical replacement of a managed backup has a different owner",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.Exists(old)
                && File.Exists(Path.Combine(item.Backup, "keep.txt")) && File.Exists(replaced.Layout.TransactionFile));
        File.Move(old, replacement);
        tests.Check("Removing the conflicting backup permits cleanup", await Resume(replaced));

        var offline = Prepare(Path.Combine(root, "OfflineCommit"), "genshin");
        Interrupt(offline, "committed");
        var pending = Transaction.Read(offline.Layout)!;
        string prepared = offline.Layout.PendingManifest(pending.Items[0].Region);
        File.Move(prepared, prepared + ".saved");
        var source = new CountingSource(offline.Game);
        var messages = new List<string>();
        using var recovery = TestFixtures.CreateIdleEngine(offline, source, report: messages.Add);
        tests.Check("A missing target manifest preserves the journal and all backups",
            TestRun.FailsWith<IOException>(recovery.Transactions.Recover) && File.Exists(offline.Layout.TransactionFile)
            && pending.Items.All(x => Directory.Exists(x.Backup)));
        File.WriteAllText(prepared, File.ReadAllText(prepared + ".saved").Replace("2.0.0", "9.0.0"));
        tests.Check("A substituted target manifest cannot authorize cleanup",
            TestRun.FailsWith<IOException>(recovery.Transactions.Recover) && pending.Items.All(x => Directory.Exists(x.Backup)));
        File.Move(prepared + ".saved", prepared, true);
        using var stop = new CancellationTokenSource();
        using (var cancelled = TestFixtures.CreateIdleEngine(offline, token: stop.Token, report: message =>
        {
            if (message.StartsWith("复核已提交资源")) stop.Cancel();
        }))
            tests.Check("Cancelling committed verification keeps the journal and every backup",
                TestRun.FailsWith<OperationCanceledException>(cancelled.Transactions.Recover)
                && File.Exists(offline.Layout.TransactionFile) && pending.Items.All(x => Directory.Exists(x.Backup)));
        string dll = Path.Combine(pending.Items.Last().Root, "unchanged.dll");
        File.WriteAllText(dll + ".bad", "unchanged binary fixturX");
        File.Move(dll + ".bad", dll, true);
        tests.Check("A damaged non-program file stops offline recovery before retiring any backup",
            await TestRun.FailsWithAsync(recovery.Update, e => e is IOException) && source.Calls == 0
            && pending.Items.All(x => File.ReadAllText(Path.Combine(x.Backup, "unchanged.dll")) == "unchanged binary fixture")
            && File.Exists(offline.Layout.TransactionFile));
        File.Move(dll, dll + ".bad");
        File.WriteAllText(dll, "unchanged binary fixture");
        using (var late = TestFixtures.CreateIdleEngine(offline, report: message =>
        {
            if (message.StartsWith("清理本次更新备份")) File.Move(dll + ".bad", dll, true);
        }))
            tests.Check("A replacement after offline verification blocks deletion of every backup",
                TestRun.FailsWith<IOException>(late.Transactions.Recover) && File.ReadAllText(dll).EndsWith('X')
                && pending.Items.All(x => File.Exists(Path.Combine(x.Backup, "unchanged.dll"))) && File.Exists(offline.Layout.TransactionFile));
        File.WriteAllText(dll, "unchanged binary fixture");
        messages.Clear();
        tests.Check("Offline recovery publishes every target manifest before contacting the network",
            await TestRun.FailsWithAsync(recovery.Update, e => e is InvalidOperationException) && source.Calls == 1
            && !File.Exists(offline.Layout.TransactionFile) && pending.Items.All(x => !Directory.Exists(x.Backup))
            && (await recovery.CheckAsync(true)).Clients.All(x => x.ManifestVersion == "2.0.0" && x.VerifiedFiles == 3));
        int inventory = messages.FindIndex(x => x.StartsWith("核对备份文件"));
        tests.Check("Recovery reports each committed scan before backup inventory and deletion",
            messages.Take(inventory).Count(x => x.StartsWith("复核已提交资源") && x.Contains("3/3 文件") && x.EndsWith("%）")) == pending.Items.Count
            && inventory < messages.FindIndex(x => x.StartsWith("清理本次更新备份")));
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
            using (var engine = TestFixtures.CreateIdleEngine(Workspace.Load(settings.Root), source))
                tests.Check($"Restart after {phase} rejects a substituted {location} before touching any client",
                    await TestRun.FailsWithAsync(engine.Update, error => error is IOException) && source.Calls == 0
                    && File.ReadAllText(sentinel) == "keep" && File.ReadAllText(layout.TransactionFile) == journal
                    && Native.Stat(saved).Id == originalId && paths.Select(Native.DirectoryId).SequenceEqual(before));
            Directory.Move(path, path + ".foreign");
            Directory.Move(saved, path);
            tests.Check($"Update completes after restoring the original {location} after {phase}", await Resume(settings, path + ".foreign"));
        }
    }

    static async Task CheckInterruptedRecovery(string root, TestRun tests)
    {
        foreach (string name in new[] { "late.png", "keep.txt", "unchanged.dll", "config.ini" })
        {
            var workspace = Prepare(Path.Combine(root, "LateRollback", name), "genshin");
            Interrupt(workspace, "switched");
            var switching = Transaction.Read(workspace.Layout)!;
            var item = switching.Items[0];
            string live = Path.Combine(item.Root, name), copy = Path.Combine(item.Stage, name);
            string edit = Path.Combine(workspace.Root, "edit");
            File.WriteAllText(edit, "late edit");
            using var engine = TestFixtures.CreateIdleEngine(workspace);
            engine.Context.IdleCheck = () => { if (File.Exists(edit)) File.Move(edit, live, true); };
            tests.Check("Rollback preserves late writes after preflight to " + name,
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(copy) == "late edit"
                && Transaction.Read(workspace.Layout) is { Phase: "switching" } saved && saved.ProofDigest == switching.ProofDigest);
            File.Move(copy, edit);
            tests.Check("Recovery resumes after saving late changes to " + name, await Resume(workspace));
        }

        var settings = Prepare(Path.Combine(root, "RepeatedInterruption"), "genshin");
        var original = settings.Clients.ToDictionary(x => x.Id, x => Native.Stat(x.Directory).Id);
        Interrupt(settings, "switched");
        var initial = Transaction.Read(settings.Layout)!;
        var first = initial.Items[0];
        Interrupt(settings, "restaged");
        tests.Check("A second process kill between rollback renames retains both identities",
            !Directory.Exists(first.Root) && Native.Stat(first.Stage).Id == first.StageId
            && Native.Stat(first.Backup).Id == original[first.Region]);
        string late = Path.Combine(first.Stage, "late.txt");
        File.WriteAllText(late, "keep");
        using (var engine = TestFixtures.CreateIdleEngine(settings))
            tests.Check("Rollback checks a previously switched directory even after it returned to staging",
                TestRun.FailsWith<IOException>(engine.Transactions.Recover) && File.ReadAllText(late) == "keep"
                && Directory.Exists(first.Backup) && !Directory.Exists(first.Root));
        File.Move(late, Path.Combine(settings.Root, "saved.txt"));
        Interrupt(settings, "restored");
        tests.Check("A third process kill after restoring the original leaves the rollback repeatable",
            Transaction.Read(settings.Layout)?.Phase == "switching"
            && settings.Clients.All(x => Native.Stat(x.Directory).Id == original[x.Id]));
        Interrupt(settings, "committed");
        Interrupt(settings, "manifest-published");
        tests.Check("An interrupted manifest publication leaves every backup available",
            initial.Items.All(x => Directory.Exists(x.Backup))
            && initial.Items.Count(x => File.Exists(settings.Layout.Manifest(x.Region))) == 1);
        Interrupt(settings, "backup-removed");
        tests.Check("Restart partway through committed cleanup preserves the remaining backup",
            Transaction.Read(settings.Layout) is { Phase: "committed" } pending && pending.Id == initial.Id
            && pending.Items.Count(x => Directory.Exists(x.Backup)) == 1
            && pending.Items.All(x => Native.Stat(x.Root).Id == x.StageId));
        tests.Check("Update completes after repeated terminations", await Resume(settings));
    }

    static async Task CheckResumedMetadata(string root, TestRun tests)
    {
        var settings = Prepare(Path.Combine(root, "ResumeMetadata"), "genshin");
        Interrupt(settings, "resources-prepared");
        string path = settings.Layout.TransactionFile;
        var prior = Transaction.Read(settings.Layout)!;
        var hashes = TestDatabase.PhysicalHashes(settings.Layout.VerificationDatabase);
        tests.Check("Both staged executables are indexed before a preparation crash", prior.Items.All(item =>
        {
            string exe = Path.Combine(item.Stage, settings.Game.Client(item.Region).Executable);
            return hashes.GetValueOrDefault(Native.Stat(exe).Fingerprint) == Hashes.Digest(exe);
        }));
        string[] markers = prior.Items.Select(x => Path.Combine(x.Stage, WorkspaceLayout.StageMarker)).ToArray();
        var ids = markers.ToDictionary(p => p, p => Native.Stat(p).Id);
        tests.Check("A repeated interruption republishes the same building plan and retains both markers",
            await TestFixtures.CancelAfterPreparation(settings, Source(settings)) && ids.All(x => Native.Stat(x.Key).Id == x.Value)
            && Transaction.Read(settings.Layout) is { Phase: "building" } resumed && resumed.FileId != prior.FileId
            && resumed.Id == prior.Id && resumed.Items.SequenceEqual(prior.Items));

        string alias = Path.Combine(settings.Root, "foreign");
        using (var engine = TestFixtures.CreateIdleEngine(settings, Source(settings), phase =>
            { if (phase == "building") Native.Link(markers[0], alias); }))
            tests.Check("A stage marker linked after planning stops preparation without replacing either name",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && Native.Stat(alias).Id == ids[markers[0]] && Native.Stat(markers[0]).Id == ids[markers[0]]);
        File.Delete(alias);
        prior = Transaction.Read(settings.Layout)!;
        Json.Write(path, prior, durable: true);
        using (var engine = TestFixtures.CreateIdleEngine(settings))
            tests.Check("A same-content replacement cannot reuse the previous transaction identity",
                TestRun.FailsWith<IOException>(() => engine.Transactions.Begin(new Dictionary<string, bool>(), prior)));
        using (var engine = TestFixtures.CreateIdleEngine(settings, Source(settings), phase =>
            { if (phase == "prepared") Json.Write(path, prior, durable: true); }))
            tests.Check("A same-content swap after building blocks the directory switch",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException)
                && prior.Items.All(x => Native.DirectoryId(x.Root) == x.OriginalId && !Directory.Exists(x.Backup)));
        foreach (var changed in new[] { prior with { Schema = 5 }, prior with { Items = [prior.Items[0]] } })
        {
            Json.Write(path, changed, durable: true);
            string id = Native.Stat(path).Id;
            tests.Check("A changed schema or client list requires a new durable building record " + changed.Schema,
                await TestFixtures.CancelAfterPreparation(settings, Source(settings))
                && Transaction.Read(settings.Layout) is { Schema: Transaction.CurrentSchema } current
                && current.FileId != id && current.Items.SequenceEqual(prior.Items));
        }
        tests.Check("The interrupted clients still commit and retain personal data", await Resume(settings));
    }

    static async Task CheckWriteFailures(string root, TestRun tests)
    {
        foreach (var (phase, code) in new[] { ("prepared", 5), ("prepared", 112), ("backed-up", 112),
                     ("switched", 112), ("committed", 112), ("backup-removed", 112) })
        {
            var settings = Prepare(Path.Combine(root, "WriteFailure", phase, code.ToString()), "genshin");
            bool committed = phase is "committed" or "backup-removed";
            using (var engine = TestFixtures.CreateIdleEngine(settings, Source(settings), value => { if (value == phase) throw new Win32Exception(code); }))
                tests.Check(phase == "prepared" ? $"Injected I/O failure {code} leaves all original clients intact"
                        : $"Injected disk full at {phase} respects the commit boundary",
                    await TestRun.FailsWithAsync(engine.Update, e => e is Win32Exception error && error.NativeErrorCode == code)
                    && Transaction.Read(settings.Layout)?.Phase == (committed ? "committed" : "building")
                    && settings.Clients.All(x => Paths.Version(x.Directory) == (committed ? "2.0.0" : "1.0.0")
                        && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data"));
            tests.Check(phase == "prepared" ? $"An update resumes after injected I/O failure {code}"
                : $"Update completes after disk full at {phase}", await Resume(settings));
        }

        var blocked = Prepare(Path.Combine(root, "LockedCommit"), "genshin");
        var before = blocked.Clients.Select(x => Native.Stat(x.Directory).Id).ToArray();
        FileStream? held = null;
        try
        {
            int switched = 0;
            using var engine = TestFixtures.CreateIdleEngine(blocked, Source(blocked), phase =>
            {
                if (phase == "switched" && ++switched == blocked.Clients.Count)
                    held = File.Open(blocked.Layout.TransactionFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            });
            tests.Check("A blocked commit and rollback journal replacement restores the clients and retains switching state",
                await TestRun.FailsWithAsync(engine.Update, e => e is UnauthorizedAccessException
                    or IOException { HResult: unchecked((int)0x80070020) })
                && held != null && Transaction.Read(blocked.Layout) is { Phase: "switching" } pending
                && pending.Items.All(x => Directory.Exists(x.Stage) && !Directory.Exists(x.Backup))
                && blocked.Clients.Select(x => Native.Stat(x.Directory).Id).SequenceEqual(before)
                && !Directory.EnumerateFiles(blocked.DataDir, "transaction.json.*.tmp").Any());
        }
        finally { held?.Dispose(); }
        tests.Check("Update completes after unlocking the transaction file", await Resume(blocked));

        var locked = Prepare(Path.Combine(root, "LockedBackup"), "genshin");
        foreach (var client in locked.Clients)
            FixtureBytes.Write(Path.Combine(client.Directory, "UserData", "save.txt"), "personal data");
        Interrupt(locked, "committed");
        var backup = Transaction.Read(locked.Layout)!.Items[0];
        string live = Path.Combine(backup.Root, "UserData"), saved = live + ".saved";
        string file = Path.Combine(backup.Backup, "UserData", "save.txt");
        using (File.Open(Path.Combine(live, "save.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var engine = TestFixtures.CreateIdleEngine(locked))
            tests.Check("A concurrent writer on the live runtime copy blocks backup cleanup",
                TestRun.FailsWith(engine.Transactions.Recover, e => e is IOException or Win32Exception { NativeErrorCode: 32 })
                && File.ReadAllText(file) == "personal data" && Transaction.Read(locked.Layout)?.Phase == "committed");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var engine = new Engine(locked, _ => { }))
            tests.Check("A real sharing violation during cleanup preserves the locked file and committed journal",
                TestRun.FailsWith(engine.Transactions.Recover, e => e is Win32Exception { NativeErrorCode: 32 })
                && File.ReadAllText(file) == "personal data" && Transaction.Read(locked.Layout)?.Phase == "committed");
        try
        {
            bool retiring = false;
            using var engine = TestFixtures.CreateIdleEngine(locked, report: message => retiring |= message.StartsWith("清理本次更新备份"));
            engine.Context.IdleCheck = () =>
            {
                if (!retiring || Directory.Exists(saved)) return;
                Directory.Move(live, saved);
                TestDirectory.CreateJunction(live, saved);
            };
            tests.Check("A live parent redirected after inventory preserves the runtime backup and journal",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && Native.IsReparsePoint(live)
                && File.ReadAllText(file) == "personal data" && File.ReadAllText(Path.Combine(saved, "save.txt")) == "personal data"
                && Transaction.Read(locked.Layout)?.Phase == "committed");
        }
        finally { if (Native.IsReparsePoint(live)) Directory.Delete(live); }
        Directory.Move(saved, live);
        tests.Check("Update completes after releasing the backup file lock", await Resume(locked));

        var denied = Prepare(Path.Combine(root, "DeniedSwitch"), "genshin");
        var folder = Directory.CreateDirectory(denied.BackupDir);
        Action? restore = null;
        try
        {
            using var engine = TestFixtures.CreateIdleEngine(denied, Source(denied), report: message =>
            {
                if (restore == null && message.StartsWith("切换目录："))
                    restore = TestDirectory.DenyAccess(folder.GetAccessControl(), folder.SetAccessControl, FileSystemRights.CreateDirectories);
            });
            tests.Check("Revoking permission after preflight prevents the backup rename without losing clients",
                await TestRun.FailsWithAsync(engine.Update, e => e is Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException)
                && restore != null && !folder.EnumerateFileSystemInfos().Any()
                && denied.Clients.All(x => Paths.Version(x.Directory) == "1.0.0"));
        }
        finally { restore?.Invoke(); }
        tests.Check("Update completes after restoring directory permissions", await Resume(denied));
    }

    static async Task<bool> Resume(Workspace settings, string? foreign = null)
    {
        using var engine = TestFixtures.CreateIdleEngine(Workspace.Load(settings.Root), Source(settings));
        await engine.Update();
        return !File.Exists(settings.Layout.TransactionFile) && Directory.EnumerateFileSystemEntries(settings.BackupDir).All(x => x == foreign)
            && (foreign == null || File.ReadAllText(Path.Combine(foreign, "foreign.txt")) == "keep")
            && settings.Clients.All(x => Paths.Version(x.Directory) == "2.0.0"
                && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data")
            && Native.Stat(Resource(settings, "cn")).Id == Native.Stat(Resource(settings, "global")).Id;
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
