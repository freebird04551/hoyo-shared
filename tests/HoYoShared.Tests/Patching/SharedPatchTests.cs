using System.Text;
using HoYoShared.Core;

internal static class SharedPatchTests
{
    const int BlockSize = 8192;
    static readonly string OldDigest = Hashes.Digest(Source.Bytes(false));
    static readonly string NewDigest = Hashes.Digest(Source.Bytes(true));

    internal sealed class Source(bool updated, bool corrupt = false, bool divergent = false, bool resized = false, bool moved = false, bool wrongDigest = false, bool second = false, bool converge = false) : Official(GameCatalog.Get("genshin"))
    {
        static readonly byte[] sdk = TestFixtures.SdkArchive(
            "YuanShen_Data/Plugins/PCGameSDK.dll", Encoding.UTF8.GetBytes("independent login fixture"));
        readonly byte[] executable = Encoding.UTF8.GetBytes(updated ? "new executable" : "old executable");
        readonly string executableId = updated ? "exe-new" : "exe-old";
        public readonly List<(bool IsResource, string Url)> Requests = [];
        public static byte[] Bytes(bool updated)
        {
            byte[] bytes = new byte[BlockSize * 8];
            new Random(14531).NextBytes(bytes);
            if (updated)
                bytes.AsSpan(BlockSize * 2, BlockSize).Fill(137);
            return bytes;
        }
        byte[] ResourceBytes(string client)
        {
            byte[] resource = Bytes(updated && !(divergent && client == "global"));
            return updated && resized ? [.. resource, 123] : resource;
        }
        public Dictionary<string, Manifest> Manifests(Workspace workspace) =>
            workspace.Clients.ToDictionary(c => c.Id, c => Manifest(c.Id));
        public Manifest Manifest(string client)
        {
            byte[] resource = ResourceBytes(client);
            var chunks = new List<Chunk>();
            int step = updated && moved ? BlockSize / 2 : BlockSize;
            for (int offset = 0; offset < resource.Length; offset += step)
            {
                int size = Math.Min(step, resource.Length - offset);
                string digest = Hashes.DigestMemory(resource.AsMemory(offset, size));
                chunks.Add(new() { Id = "resource-" + digest, Offset = offset, Size = size, Md5 = digest, CompressedSize = size });
            }
            var info = GameCatalog.Get("genshin").Client(client);
            var manifest = new Manifest
            {
                Version = updated ? "2.0.0" : "1.0.0",
                Sdk = info.NeedsChannelSdk ? new() { Version = "1.0.0", Url = "https://fixture.mihoyo.com/sdk.zip", Size = sdk.Length, Md5 = Hashes.Digest(sdk) } : null,
                Entries = [new() { Name = info.DataDirectory + "/StreamingAssets/shared.blk", Size = resource.Length, Md5 = wrongDigest ? new string('a', 32) : Hashes.Digest(resource), Chunks = chunks,
                    Download = new() { UrlPrefix = "https://fixture.mihoyo.com/" + client } },
                    TestFixtures.FileEntry(info.Executable, executable, chunkId: executableId)]
            };
            if (second)
            {
                byte[] bytes = resource.ToArray();
                if (!converge) bytes[0] ^= 71;
                var first = chunks[0];
                string digest = Hashes.DigestMemory(bytes.AsMemory(0, first.Size));
                manifest.Entries.Insert(1, manifest.Entries[0] with
                {
                    Name = info.DataDirectory + "/StreamingAssets/second.blk",
                    Md5 = Hashes.Digest(bytes),
                    Chunks = [first with { Id = "resource-" + digest, Md5 = digest }, .. chunks.Skip(1)]
                });
            }
            return manifest;
        }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(Manifest(region));
        public override Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            string id = url.Split('/').Last();
            lock (Requests) Requests.Add((id.StartsWith("resource-", StringComparison.Ordinal), url));
            if (id == "sdk.zip")
                return Task.FromResult(sdk);
            if (id == executableId) return Task.FromResult(executable);
            foreach (string client in new[] { "cn", "global" })
                foreach (var entry in Manifest(client).Entries)
                    foreach (var chunk in entry.Chunks)
                        if (chunk.Id == id)
                        {
                            byte[] resource = ResourceBytes(client);
                            if (!converge && entry.Name.EndsWith("/second.blk", StringComparison.Ordinal))
                                resource[0] ^= 71;
                            return Task.FromResult(corrupt ? new byte[chunk.Size] : resource.AsSpan((int)chunk.Offset, chunk.Size).ToArray());
                        }
            throw new IOException("Unknown fixture request " + id);
        }
    }
    static string Resource(Workspace settings, string client) => Paths.Safe(settings.ClientDirectory(client), settings.Game.Client(client).DataDirectory + "/StreamingAssets/shared.blk");
    static string Pool(Workspace settings, bool updated) => settings.Layout.ObjectPath(updated ? NewDigest : OldDigest);
    static async Task<Workspace> Prepare(string root, bool second = false, bool bili = false)
    {
        var settings = TestFixtures.Workspace(root, "genshin",
            bili ? ["cn", "global", "bili"] : ["cn", "global"]);
        TestFixtures.InitializeClients(settings, "0.0.0");
        Json.Write(settings.Layout.ConfigFile, settings.Config);
        using var engine = TestFixtures.CreateIdleEngine(settings, new Source(false, second: second));
        await engine.Update();
        return settings;
    }
    static bool Old(Workspace settings, string identity) => settings.Clients.All(client =>
        Native.Stat(Resource(settings, client.Id)).Id == identity && Hashes.Digest(Resource(settings, client.Id)) == OldDigest
        && Paths.Version(client.Directory) == "1.0.0");
    static void Recover(Workspace settings)
    { using var engine = TestFixtures.CreateIdleEngine(settings); engine.Transactions.Recover(); }
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        foreach (string phase in new[] { "patch-written", "committed" })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "FalseFinish", phase));
            Interrupt(fixture, phase);
            string dir = fixture.Layout.Patches, marker = Path.Combine(dir, "journal.finished");
            string undo = Directory.EnumerateFiles(dir, "*.undo").Single();
            string digest = Hashes.Digest(undo), current = Hashes.Digest(Resource(fixture, "cn"));
            File.Move(fixture.Layout.PatchJournal, marker);
            tests.Check("A renamed header cannot certify patch completion at " + phase,
                TestRun.FailsWith<IOException>(() => Recover(fixture)) && File.Exists(marker) && File.Exists(fixture.Layout.PatchRecords)
                && Hashes.Digest(undo) == digest && Hashes.Digest(Resource(fixture, "cn")) == current);
            File.Move(marker, fixture.Layout.PatchJournal);
            Interrupt(fixture, "patch-journal-cleared");
            Recover(fixture);
            tests.Check("The original journal still recovers after a false finish at " + phase,
                !File.Exists(undo) && Hashes.Digest(Resource(fixture, "cn")) == (phase == "committed" ? NewDigest : OldDigest));
        }
        var pending = await Prepare(Path.Combine(temporaryRoot, "UnprovenPending"));
        Interrupt(pending, "patch-pending");
        string scratch = Directory.EnumerateFiles(pending.Layout.Patches, "*.pending").Single();
        File.WriteAllText(scratch, "external edit");
        Recover(pending);
        tests.Check("An unfinished pending backup is isolated without deleting external edits",
            !File.Exists(scratch) && File.ReadAllText(Directory.EnumerateFiles(pending.Layout.Patches, "*.kept").Single()) == "external edit"
            && Hashes.Digest(Resource(pending, "cn")) == OldDigest);

        var orphan = await Prepare(Path.Combine(temporaryRoot, "MissingPendingId"));
        Interrupt(orphan, "patch-pending");
        var layout = orphan.Layout;
        string temp = Directory.EnumerateFiles(layout.Patches, "*.pending").Single();
        string sharedId = Native.Stat(Resource(orphan, "cn")).Id, pendingHash = Hashes.Digest(temp);
        byte[] registration = File.ReadAllBytes(layout.PatchRecords);
        string[] evidence = [temp, layout.TransactionFile, layout.PatchJournal];
        var stamps = evidence.Select(Native.Stat).ToArray();
        foreach (string fault in new[] { "missing", "empty", "truncated" })
        {
            if (fault == "missing") File.Delete(layout.PatchRecords);
            else File.WriteAllBytes(layout.PatchRecords, fault == "empty" ? [] : registration[..^1]);
            var logStamp = Native.TryStamp(layout.PatchRecords);
            tests.Check("An unregistered pending backup gives safe retry instructions after " + fault + " registration",
                TestRun.FailsWith(() => Recover(orphan), e => e is IOException && e.Message.Contains(temp)
                    && e.Message.Contains("transaction.json") && e.Message.Contains("另存") && e.Message.Contains("检查并更新"))
                && Old(orphan, sharedId) && evidence.Select(Native.Stat).SequenceEqual(stamps)
                && Native.TryStamp(layout.PatchRecords) == logStamp);
        }
        string unknown = Path.Combine(layout.Patches, "foreign.undo");
        File.WriteAllText(unknown, "keep");
        tests.Check("Another unknown backup prevents single-file retry advice",
            TestRun.FailsWith(() => Recover(orphan), e => e is IOException && e.Message.Contains(unknown) && !e.Message.Contains("另存"))
            && File.ReadAllText(unknown) == "keep" && File.Exists(temp));
        File.Delete(unknown);
        string copy = Path.Combine(temporaryRoot, "saved.pending");
        File.Move(temp, copy);
        using (var resume = TestFixtures.CreateIdleEngine(orphan, new Source(true))) await resume.Update();
        tests.Check("Setting aside only the unregistered file allows a verified patch retry",
            !File.Exists(layout.TransactionFile) && Native.Stat(copy).Id == stamps[0].Id && Hashes.Digest(copy) == pendingHash
            && orphan.Clients.All(c => Native.Stat(Resource(orphan, c.Id)).Id == sharedId && Hashes.Digest(Resource(orphan, c.Id)) == NewDigest));

        foreach (string step in new[] { "patch-recorded", "patch-backed-up" })
        {
            var guarded = await Prepare(Path.Combine(temporaryRoot, "UndoGuard", step));
            string prior = Native.Stat(Resource(guarded, "cn")).Id;
            bool attempted = false, wrote = false;
            using var update = TestFixtures.CreateIdleEngine(guarded, new Source(true), phase =>
            {
                if (phase == step)
                {
                    string pattern = step == "patch-recorded" ? "*.pending" : "*.undo";
                    string path = Directory.EnumerateFiles(guarded.Layout.Patches, pattern).Single();
                    attempted = true;
                    File.WriteAllText(path, "changed");
                }
                if (phase == "patch-written") wrote = true;
            });
            tests.Check("Undo protection excludes writers at " + step + " before any live change",
                await TestRun.FailsWithAsync(update.Update, e => e is IOException)
                && attempted && !wrote && Old(guarded, prior) && !File.Exists(guarded.Layout.PatchJournal));
        }

        foreach (string phase in new[] { "patch-recorded", "patch-written" })
        {
            var conflict = await Prepare(Path.Combine(temporaryRoot, "ExternalPatch", phase));
            Interrupt(conflict, phase);
            string path = Resource(conflict, "cn");
            var time = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            bytes[2 * BlockSize] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, time);
            tests.Check("Recovery preserves an external edit in the undo range after " + phase,
                TestRun.FailsWith<IOException>(() => Recover(conflict)) && File.ReadAllBytes(path).SequenceEqual(bytes)
                && File.Exists(conflict.Layout.PatchJournal) && File.Exists(conflict.Layout.PatchRecords)
                && Directory.EnumerateFiles(conflict.Layout.Patches, phase == "patch-recorded" ? "*.pending" : "*.undo").Any());
            if (phase == "patch-recorded")
            {
                File.WriteAllBytes(path, Source.Bytes(true));
                tests.Check("A pending backup cannot authorize any live write, even for target content",
                    TestRun.FailsWith<IOException>(() => Recover(conflict)) && Hashes.Digest(path) == NewDigest);
            }
        }
        var collision = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "RollbackCollision"));
        string originalId = Native.Stat(Resource(collision, "cn")).Id;
        Interrupt(collision, "patch-written");
        string replacement = Pool(collision, true);
        using (var recovery = TestFixtures.CreateIdleEngine(collision, null, phase =>
        {
            if (phase != "patch-restored") return;
            Directory.CreateDirectory(Path.GetDirectoryName(replacement)!);
            using var inserted = new FileStream(replacement, FileMode.CreateNew);
            inserted.Write("personal"u8);
        }))
            tests.Check("Rollback never unlinks an unrelated file inserted after undo verification",
                TestRun.FailsWith<IOException>(recovery.Transactions.Recover) && File.Exists(collision.Layout.PatchJournal)
                && File.ReadAllText(replacement) == "personal");
        File.Delete(replacement);
        Recover(collision);
        tests.Check("Rollback can retry after the unrelated pool name is freed", Old(collision, originalId));

        var settings = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Success"));
        string identity = Native.Stat(Resource(settings, "cn")).Id;
        long undoBytes = -1;
        int writes = 0;
        bool pinned = false, retiredPinned = false;
        long committedReads = -1;
        var metrics = new OperationMetrics();
        using (var source = new Source(true))
        using (var engine = TestFixtures.CreateIdleEngine(settings, source, phase =>
        {
            if (phase == "patch-backed-up")
                undoBytes = Directory.EnumerateFiles(settings.Layout.Patches, "*.undo").Sum(path => new FileInfo(path).Length);
            if (phase == "patch-written")
                writes++;
            if (phase == "committed") committedReads = metrics.HashBytes;
            if (phase == "patch-verified") pinned = TestFixtures.WriterBlocked(Resource(settings, "cn"));
            if (phase == "patch-retired") retiredPinned = TestFixtures.WriterBlocked(Resource(settings, "cn"));
        }))
        {
            OperationMetrics.Active.Value = metrics;
            try { await engine.Update(); }
            finally { OperationMetrics.Active.Value = null; }
            tests.Check("Retiring the old pool name still excludes writers until journal completion", retiredPinned);
            tests.Check("A protected patch needs no second full read after commit", committedReads >= 0 && metrics.HashBytes == committedReads);
            tests.Check("A shared patch retains the physical file identity in both clients", settings.Clients.All(client => Native.Stat(Resource(settings, client.Id)).Id == identity));
            tests.Check("Shared patches download only the changed resource block once", source.Requests.Count(r => r.IsResource) == 1);
            tests.Check("Shared patch downloads retain the official CN source preference", source.Requests.Single(r => r.IsResource).Url.Contains("/cn/", StringComparison.Ordinal));
            tests.Check("Undo stores only the overwritten region", undoBytes == BlockSize && writes == 1);
            tests.Check("A verified patch retains a read handle that excludes later writers", pinned);
            tests.Check("A completed patch commits both client versions and full file digests", settings.Clients.All(client => Paths.Version(client.Directory) == "2.0.0"
                && Hashes.Digest(Resource(settings, client.Id)) == NewDigest));
            tests.Check("A patch retires the old pool name and all active undo data", !File.Exists(Pool(settings, false)) && Native.Stat(Pool(settings, true)).Id == identity
                && !File.Exists(settings.Layout.PatchJournal) && !Directory.EnumerateFiles(settings.Layout.Patches, "*.undo").Any());
            var cached = TestDatabase.PhysicalHashes(settings.Layout.VerificationDatabase);
            tests.Check("A completed shared patch retains the current fingerprint in the persistent verification cache", cached.ContainsKey(Native.Stat(Resource(settings, "cn")).Fingerprint));
        }
        var tampered = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "PostCommitEdit"));
        bool edited = false;
        using (var source = new Source(true))
        using (var engine = TestFixtures.CreateIdleEngine(tampered, source, phase =>
        {
            if (phase != "backup-removed" || edited) return;
            string path = Resource(tampered, "cn");
            var write = File.GetLastWriteTimeUtc(path);
            File.WriteAllBytes(path, Source.Bytes(false));
            File.SetLastWriteTimeUtc(path, write);
            edited = true;
        }))
            tests.Check("A timestamp-restored edit between backup removals cannot inherit the patch digest",
                await TestRun.FailsWithAsync(engine.Update, e => e is IOException) && edited);
        var three = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ThreeClients"), bili: true);
        string threeIdentity = Native.Stat(Resource(three, "cn")).Id;
        using (var source = new Source(true))
        using (var engine = TestFixtures.CreateIdleEngine(three, source))
        {
            await engine.Update();
            tests.Check("One patch updates official, global and Bili references together", three.Clients.All(client => Native.Stat(Resource(three, client.Id)).Id == threeIdentity
                && Hashes.Digest(Resource(three, client.Id)) == NewDigest) && source.Requests.Count(r => r.IsResource) == 1);
        }
        foreach (string phase in new[] { "patch-backed-up", "patch-written", "patch-flushed", "patch-verified", "prepared", "backed-up", "switched" })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", phase));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            bool rejected;
            using (var engine = TestFixtures.CreateIdleEngine(fixture, new Source(true), value =>
            {
                if (value == phase) throw new IOException("patch fixture failure");
            }))
                rejected = await TestRun.FailsWithAsync(engine.Update,
                    error => error is IOException { Message: "patch fixture failure" });
            Recover(fixture);
            tests.Check("Failure at " + phase + " restores old shared bytes and both client versions", rejected && Old(fixture, original));
            using var resumed = TestFixtures.CreateIdleEngine(fixture, new Source(true));
            await resumed.Update();
            tests.Check("A restored patch resumes after " + phase, fixture.Clients.All(client => Paths.Version(client.Directory) == "2.0.0") && Native.Stat(Resource(fixture, "cn")).Id == original);
        }
        foreach (string reason in new[] { "unknown-link", "different-target", "different-size", "different-layout", "readonly" })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", reason));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            string? alias = reason == "unknown-link" ? Path.Combine(fixture.Root, "external.blk") : null;
            if (alias != null)
                Native.Link(Resource(fixture, "cn"), alias);
            if (reason == "readonly")
                File.SetAttributes(Resource(fixture, "cn"), File.GetAttributes(Resource(fixture, "cn")) | FileAttributes.ReadOnly);
            bool patched = false;
            var source = new Source(true, divergent: reason == "different-target", resized: reason == "different-size", moved: reason == "different-layout");
            using var engine = TestFixtures.CreateIdleEngine(fixture, source, value => { if (value == "patch-written") patched = true; });
            await engine.Update();
            tests.Check(reason + " uses the normal reconstruction path", !patched && Native.Stat(Resource(fixture, "cn")).Id != original
                && (alias == null || Hashes.Digest(alias) == OldDigest));
        }
        foreach (bool corrupt in new[] { true, false })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", corrupt ? "Corrupt" : "WholeDigest"));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            using var engine = TestFixtures.CreateIdleEngine(fixture, new Source(true, corrupt: corrupt, wrongDigest: !corrupt));
            bool failed = await TestRun.FailsWithAsync(engine.Update, e => e is InvalidDataException);
            tests.Check(corrupt ? "Invalid downloaded patch bytes preserve the original shared file"
                : "Whole-file validation rejects valid patch blocks with an incorrect final digest", failed && Old(fixture, original));
        }
        var cancelled = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Cancelled"));
        string cancelledIdentity = Native.Stat(Resource(cancelled, "cn")).Id;
        using (var cancel = new CancellationTokenSource())
        using (var engine = TestFixtures.CreateIdleEngine(cancelled, new Source(true), value =>
        {
            if (value == "patch-written") cancel.Cancel();
        }, cancel.Token))
        {
            bool stopped = await TestRun.FailsWithAsync(engine.Update, error => error is OperationCanceledException);
            tests.Check("Cancelling a live patch drains writes and restores old shared bytes", stopped && Old(cancelled, cancelledIdentity));
        }
        foreach (string phase in new[] { "patch-pending", "patch-recorded", "patch-backed-up", "patch-written", "patch-flushed", "patch-verified", "backed-up", "switched", "committed", "patch-retired", "patch-journal-cleared" })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "SharedPatchCrash", phase));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            Interrupt(fixture, phase);
            var stamp = Native.TryStamp(Resource(fixture, "cn"));
            Recover(fixture);
            if (phase is "patch-recorded" or "patch-backed-up")
                tests.Check("Recovery leaves untouched shared bytes unwritten after " + phase,
                    stamp != null && Native.TryStamp(Resource(fixture, "cn")) == stamp);
            bool committed = phase is "committed" or "patch-retired" or "patch-journal-cleared";
            tests.Check("A real process kill at " + phase + " recovers the appropriate shared version", committed
                ? fixture.Clients.All(client => Paths.Version(client.Directory) == "2.0.0" && Hashes.Digest(Resource(fixture, client.Id)) == NewDigest)
                : Old(fixture, original));
            using var resumed = TestFixtures.CreateIdleEngine(fixture, new Source(true));
            await resumed.Update();
            tests.Check("Killed patch at " + phase + " resumes without replacing the shared physical file", Native.Stat(Resource(fixture, "cn")).Id == original
                && !File.Exists(fixture.Layout.TransactionFile)
                && !Directory.EnumerateFiles(fixture.Layout.Patches, "*.undo").Any());
        }
        foreach (string fault in new[] { "extra", "pending", "replaced", "edited" })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "FinishedCleanup", fault));
            Interrupt(fixture, "patch-journal-cleared");
            string dir = fixture.Layout.Patches, id = Transaction.Read(fixture.Layout)!.Id;
            string undo = Directory.EnumerateFiles(dir, "*.undo").Single();
            string path = fault == "extra" ? Path.Combine(dir, id + "-91.undo") : fault == "pending" ? Path.Combine(dir, id + ".pending") : undo;
            byte[] saved = File.ReadAllBytes(undo);
            if (fault == "replaced") File.Move(undo, undo + ".saved");
            byte[] injected = fault == "replaced" ? saved : "personal"u8.ToArray();
            File.WriteAllBytes(path, injected);
            tests.Check("Finished patch cleanup preserves " + fault + " recovery files",
                TestRun.FailsWith(() => Recover(fixture), e => e is IOException && !e.Message.Contains("另存"))
                && File.ReadAllBytes(path).SequenceEqual(injected) && File.Exists(undo)
                && File.Exists(fixture.Layout.PatchRecords) && File.Exists(Path.Combine(dir, "journal.finished")));
            if (fault == "edited") File.WriteAllBytes(undo, saved);
            else if (fault == "replaced") File.Move(undo + ".saved", undo, true);
            else File.Delete(path);
            Recover(fixture);
            tests.Check("Finished cleanup resumes after resolving " + fault, !File.Exists(undo) && !File.Exists(fixture.Layout.TransactionFile));
        }
        var late = await Prepare(Path.Combine(temporaryRoot, "FinishedCleanup", "LateSwap"));
        string logPath = late.Layout.PatchRecords;
        using (var update = TestFixtures.CreateIdleEngine(late, new Source(true), phase =>
        {
            if (phase != "patch-journal-cleared") return;
            File.Move(logPath, logPath + ".saved");
            File.WriteAllText(logPath, "personal");
        }))
            tests.Check("A late journal swap stops retirement before deleting undo",
                await TestRun.FailsWithAsync(update.Update, e => e is IOException) && File.ReadAllText(logPath) == "personal"
                && Directory.EnumerateFiles(late.Layout.Patches, "*.undo").Any());
        File.Move(logPath + ".saved", logPath, true);
        File.Delete(Directory.EnumerateFiles(late.Layout.Patches, "*.undo").Single());
        Recover(late);
        tests.Check("Restart after the final undo deletion retires the journal and marker",
            !File.Exists(logPath) && !File.Exists(Path.Combine(late.Layout.Patches, "journal.finished")));

        var twice = await Prepare(Path.Combine(temporaryRoot, "SharedPatchCrash", "Twice"));
        string retryId = Native.Stat(Resource(twice, "cn")).Id;
        Interrupt(twice, "backed-up");
        Interrupt(twice, "committed");
        string next = Pool(twice, true), aliasPath = Resource(twice, "global");
        tests.Check("Retry publishes the new pool name before commit even when all staged links survived",
            Native.Stat(next).Id == retryId && File.Exists(twice.Layout.PatchJournal));
        File.Delete(next);
        File.WriteAllText(next, "foreign");
        tests.Check("Recovery never replaces a foreign pool target", TestRun.FailsWith<IOException>(() => Recover(twice))
            && File.ReadAllText(next) == "foreign" && File.Exists(twice.Layout.PatchJournal));
        File.Delete(next);
        File.Delete(aliasPath);
        File.WriteAllBytes(aliasPath, Source.Bytes(true));
        tests.Check("An independent same-content client prevents patch retirement", TestRun.FailsWith<IOException>(() => Recover(twice))
            && File.Exists(twice.Layout.PatchJournal) && Transaction.Read(twice.Layout)!.Items.All(x => Directory.Exists(x.Backup)));
        Native.Link(Resource(twice, "cn"), aliasPath);
        Recover(twice);
        Recover(twice);
        tests.Check("Repeated recovery repairs a missing pool name only from verified links",
            Native.Stat(next).Id == retryId && Hashes.Digest(next) == NewDigest
            && !File.Exists(twice.Layout.TransactionFile) && !File.Exists(Pool(twice, false)));
        var lost = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "MissingRecords"));
        string lostIdentity = Native.Stat(Resource(lost, "cn")).Id;
        Interrupt(lost, "patch-written");
        string log = lost.Layout.PatchRecords;
        byte[] logBytes = File.ReadAllBytes(log);
        string backup = Directory.EnumerateFiles(lost.Layout.Patches, "*.undo").Single();
        string beforeRecovery = Hashes.Digest(Resource(lost, "cn")), undoHash = Hashes.Digest(backup);
        foreach (string damage in new[] { "missing header", "missing records", "empty records", "truncated records" })
        {
            string header = lost.Layout.PatchJournal;
            if (damage == "missing header") File.Move(header, header + ".saved");
            else if (damage == "missing records") File.Delete(log);
            else File.WriteAllBytes(log, damage == "empty records" ? [] : logBytes[..^1]);
            tests.Check("Recovery preserves all undo data for " + damage, TestRun.FailsWith<IOException>(() => Recover(lost))
                && Hashes.Digest(backup) == undoHash && Hashes.Digest(Resource(lost, "cn")) == beforeRecovery);
            if (damage == "missing header") File.Move(header + ".saved", header);
            else File.WriteAllBytes(log, logBytes);
        }
        Recover(lost);
        tests.Check("Restoring the missing records permits normal rollback", Old(lost, lostIdentity));
        foreach (string damage in new[] { "undo", "journal", "identity", "unknown-link" })
        {
            var fixture = await Prepare(Path.Combine(temporaryRoot, "SharedPatchDamaged", damage));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            Interrupt(fixture, "patch-written");
            string journal = fixture.Layout.PatchJournal;
            string undo = Directory.EnumerateFiles(fixture.Layout.Patches, "*.undo").Single();
            string pool = Pool(fixture, false), parked = Path.Combine(fixture.Root, "parked.asset"), alias = Path.Combine(fixture.Root, "unknown-link.asset");
            byte[] oldUndo = File.ReadAllBytes(undo), oldJournal = File.ReadAllBytes(journal);
            if (damage == "undo")
                File.WriteAllBytes(undo, new byte[oldUndo.Length]);
            if (damage == "journal")
                File.WriteAllText(journal, "{}");
            if (damage == "identity")
            { File.Move(pool, parked); File.WriteAllBytes(pool, new byte[Source.Bytes(false).Length]); }
            if (damage == "unknown-link")
                Native.Link(pool, alias);
            string before = Hashes.Digest(Resource(fixture, "cn"));
            bool rejected = TestRun.FailsWith(() => Recover(fixture), error => error is IOException or System.Text.Json.JsonException);
            tests.Check("Recovery rejects " + damage + " without writing live bytes or deleting undo", rejected && File.Exists(journal) && File.Exists(undo)
                && Hashes.Digest(Resource(fixture, "cn")) == before);
            if (damage == "undo")
                File.WriteAllBytes(undo, oldUndo);
            if (damage == "journal")
                File.WriteAllBytes(journal, oldJournal);
            if (damage == "identity")
            { File.Move(pool, Path.Combine(fixture.Root, "foreign.asset")); File.Move(parked, pool); }
            if (damage == "unknown-link")
                File.Delete(alias);
            Recover(fixture);
            tests.Check("Recovery succeeds after repairing " + damage, Old(fixture, original));
        }
        var interruptedRestore = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "InterruptedRestore"));
        string restoreIdentity = Native.Stat(Resource(interruptedRestore, "cn")).Id;
        Interrupt(interruptedRestore, "patch-written");
        Interrupt(interruptedRestore, "patch-restored");
        bool undoProtected = false;
        using (var recovery = TestFixtures.CreateIdleEngine(interruptedRestore, null, phase =>
        {
            if (phase != "patch-restored")
                return;
            string undo = Directory.EnumerateFiles(interruptedRestore.Layout.Patches, "*.undo").Single();
            undoProtected = TestFixtures.WriterBlocked(undo);
        }))
            recovery.Transactions.Recover();
        Recover(interruptedRestore);
        tests.Check("A real process kill during undo restoration permits repeated recovery", Old(interruptedRestore, restoreIdentity));
        tests.Check("Verified undo handles exclude writers for the duration of restoration", undoProtected);
        var multiple = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Multiple"), second: true);
        string multiIdentity = Native.Stat(Resource(multiple, "cn")).Id;
        string? damagedUndo = null;
        byte[]? savedUndo = null;
        int verified = 0;
        bool recoveryStopped;
        using (var engine = TestFixtures.CreateIdleEngine(multiple, new Source(true, second: true), value =>
        {
            if (value != "patch-verified" || ++verified != 2)
                return;
            damagedUndo = Directory.EnumerateFiles(multiple.Layout.Patches, "*-1.undo").Single();
            savedUndo = File.ReadAllBytes(damagedUndo);
            File.WriteAllBytes(damagedUndo, new byte[savedUndo.Length]);
            throw new IOException("multi fixture failure");
        }))
            recoveryStopped = await TestRun.FailsWithAsync(engine.Update,
                error => error is IOException { InnerException: AggregateException });
        tests.Check("All undo payloads are checked before restoring any file in a multi-file patch", recoveryStopped && verified == 2
            && Hashes.Digest(Resource(multiple, "cn")) == NewDigest);
        File.WriteAllBytes(damagedUndo!, savedUndo!);
        string first = Resource(multiple, "cn");
        string secondPath = Paths.Safe(multiple.ClientDirectory("cn"), "YuanShen_Data/StreamingAssets/second.blk");
        var secondBefore = Hashes.Digest(secondPath);
        var editedBytes = Source.Bytes(true);
        editedBytes[0] ^= 1;
        File.WriteAllBytes(first, editedBytes);
        tests.Check("A change outside patch ranges stops the whole group before the first restore",
            TestRun.FailsWith<IOException>(() => Recover(multiple)) && File.ReadAllBytes(first).SequenceEqual(editedBytes)
            && Hashes.Digest(secondPath) == secondBefore && File.Exists(damagedUndo));
        File.WriteAllBytes(first, Source.Bytes(true));
        Recover(multiple);
        byte[] secondOld = Source.Bytes(false);
        secondOld[0] ^= 71;
        tests.Check("A repaired multi-file undo restores both shared objects", Old(multiple, multiIdentity) && multiple.Clients.All(client =>
            Hashes.Digest(Paths.Safe(client.Directory, multiple.Game.Client(client.Id).DataDirectory + "/StreamingAssets/second.blk")) == Hashes.Digest(secondOld)));
        var cold = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ColdPlan"));
        using (var source = new Source(true))
        using (var hashes = new Hashes(Path.Combine(cold.Root, "EmptyHashes"), progress: (_, _) => throw new Exception("Planning read file contents")))
        {
            var plans = PatchPlanner.Create(cold, new(cold, source.Manifests(cold)), hashes,
                new Transaction(Guid.NewGuid().ToString("N"), "building", []), default);
            tests.Check("Cold-cache patch planning performs metadata checks without reading file contents", plans.Count == 1 && plans[0].SourceKey == null);
            foreach (bool oldName in new[] { false, true })
            {
                var catalog = source.Manifests(cold);
                foreach (var manifest in catalog.Values)
                {
                    var file = manifest.Entries[0];
                    manifest.Entries.Add(file with { Name = file.Name.Replace("shared.blk", "alias.blk"),
                        Md5 = oldName ? plans[0].Previous.Md5 : file.Md5 });
                }
                tests.Check("Patch planning avoids additional references to the " + (oldName ? "old" : "new") + " pool name",
                    PatchPlanner.Create(cold, new(cold, catalog), hashes, new Transaction(Guid.NewGuid().ToString("N"), "building", []), default).Count == 0);
            }
        }
        var merged = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Converging"), second: true);
        using (var source = new Source(true, second: true, converge: true))
        using (var engine = TestFixtures.CreateIdleEngine(merged, source, phase => TestRun.Assert(phase != "patch-written")))
        {
            await engine.Update();
            string pooled = Pool(merged, true);
            tests.Check("Two resources converging on one digest rebuild and share without a conflicting in-place update",
                !File.Exists(merged.Layout.TransactionFile) && Hashes.Digest(pooled) == NewDigest
                && Native.Stat(pooled).Links == 5 && merged.Clients.All(c => source.Manifest(c.Id).Entries.Take(2)
                    .All(e => Native.Stat(Paths.Safe(c.Directory, e.Name)).Id == Native.Stat(pooled).Id)));
        }
        var torn = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "TornRecord"), second: true);
        var limited = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "LimitedBudget"));
        string limitedIdentity = Native.Stat(Resource(limited, "cn")).Id;
        using (var source = new Source(true))
        using (var hashes = new Hashes(limited.DataDir))
        using (var patches = new SharedPatches(limited))
        {
            var io = new IoScheduler();
            using var occupied = io.TryReserve(io.Policy.PayloadBytes - 32 * 1024);
            var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", []);
            var plans = PatchPlanner.Create(limited, new(limited, source.Manifests(limited)), hashes, transaction, default);
            await patches.Apply(plans, transaction.Id, hashes, io, (_, chunk, write, token) =>
                write(0, Source.Bytes(true).AsMemory((int)chunk.Offset, chunk.Size), token), () => { }, _ => { }, new StageProgress(_ => { }), default);
            tests.Check("A constrained aggregate budget retains the full-read patch fallback", Hashes.Digest(Resource(limited, "cn")) == NewDigest);
            patches.Finish(transaction.Id, false, () => { });
            tests.Check("The full-read fallback still restores the original shared bytes", Old(limited, limitedIdentity));
            plans = PatchPlanner.Create(limited, new(limited, source.Manifests(limited)), hashes, transaction, default);
            tests.Check("An interrupted streamed patch leaves a verified prefix", await TestRun.FailsWithAsync(() =>
                patches.Apply(plans, transaction.Id, hashes, io, async (_, chunk, write, token) =>
                {
                    await write(0, Source.Bytes(true).AsMemory((int)chunk.Offset, 4096), token);
                    throw new IOException("partial transfer");
                }, () => { }, _ => { }, new StageProgress(_ => { }), default), e => e.Message == "partial transfer"));
            using var restart = new SharedPatches(limited);
            restart.Finish(transaction.Id, false, () => { });
            tests.Check("A partial streamed write rolls back after reopening the journal", Old(limited, limitedIdentity));
        }
        var coldBad = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ColdDamagedSource"));
        byte[] badBytes = Source.Bytes(false);
        badBytes[0] ^= 51;
        File.WriteAllBytes(Resource(coldBad, "cn"), badBytes);
        using (var source = new Source(true))
        using (var hashes = new Hashes(Path.Combine(coldBad.Root, "EmptyHashes")))
        using (var patches = new SharedPatches(coldBad))
        {
            var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", []);
            var plans = PatchPlanner.Create(coldBad, new(coldBad, source.Manifests(coldBad)), hashes, transaction, default);
            var applied = await patches.Apply(plans, transaction.Id, hashes, new IoScheduler(), (_, chunk, write, token) =>
                write(0, Source.Bytes(true).AsMemory((int)chunk.Offset, chunk.Size), token), () => { }, _ => { }, new StageProgress(_ => { }), default);
            patches.Finish(transaction.Id, false, () => { });
            tests.Check("A cold metadata-only plan never writes a corrupt unverified source", plans.Count == 1 && applied.Count == 0
                && Hashes.Digest(Resource(coldBad, "cn")) == Hashes.Digest(badBytes));
        }
        string tornIdentity = Native.Stat(Resource(torn, "cn")).Id;
        bool interrupted;
        using (var engine = TestFixtures.CreateIdleEngine(torn, new Source(true, second: true), phase =>
        {
            if (phase != "patch-verified")
                return;
            using (var output = new FileStream(torn.Layout.PatchRecords, FileMode.Append))
                output.Write(new byte[] { 32, 0, 0, 0, 17 });
            throw new IOException("torn record fixture");
        }))
            interrupted = await TestRun.FailsWithAsync(engine.Update,
                error => error is IOException { Message: "torn record fixture" });
        tests.Check("An incomplete speculative record permits rollback of all earlier live changes", interrupted && Old(torn, tornIdentity)
            && !File.Exists(torn.Layout.PatchRecords));
        var legacy = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "LegacyJournal"));
        string legacyIdentity = Native.Stat(Resource(legacy, "cn")).Id;
        Interrupt(legacy, "patch-written");
        string legacyHeader = legacy.Layout.PatchJournal;
        string legacyRecords = legacy.Layout.PatchRecords;
        var envelope = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(legacyHeader))!;
        var state = System.Text.Json.Nodes.JsonNode.Parse(envelope["payload"]!.GetValue<string>())!;
        tests.Check("New recovery headers contain no snapshots", state["schema"]!.GetValue<int>() == 2 && state["records"] == null);
        state["schema"] = 1;
        var records = new PatchJournal(legacyRecords, envelope["digest"]!.GetValue<string>()).Read<Dictionary<string, System.Text.Json.JsonElement>>();
        state["records"] = System.Text.Json.JsonSerializer.SerializeToNode(records, Json.Options);
        string payload = state.ToJsonString(Json.Options);
        Json.Write(legacyHeader, new { Payload = payload, Digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(payload))) }, durable: true);
        File.Delete(legacyRecords);
        string legacyBytes = Hashes.Digest(Resource(legacy, "cn"));
        string snapshot = Hashes.Digest(legacyHeader);
        bool legacyRejected = TestRun.FailsWith<IOException>(() => Recover(legacy));
        tests.Check("Snapshot-only journals are rejected with live bytes and undo intact", legacyRejected &&
            Native.Stat(Resource(legacy, "cn")).Id == legacyIdentity && Hashes.Digest(Resource(legacy, "cn")) == legacyBytes &&
            Hashes.Digest(legacyHeader) == snapshot && Directory.EnumerateFiles(legacy.Layout.Patches, "*.undo").Any());
        byte[] expectedSecond = Source.Bytes(true);
        expectedSecond[0] ^= 71;
        string secondDigest = Hashes.Digest(expectedSecond);
        foreach (bool limitedSpace in new[] { false, true })
        {
            var repair = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", limitedSpace ? "ColdRepairSpace" : "ColdRepair"), second: true);
            string firstIdentity = Native.Stat(Resource(repair, "cn")).Id;
            string Second(string client) => Paths.Safe(repair.ClientDirectory(client), repair.Game.Client(client).DataDirectory + "/StreamingAssets/second.blk");
            byte[] damaged = Source.Bytes(false);
            damaged[0] ^= 71;
            damaged[BlockSize] ^= 39;
            File.WriteAllBytes(Second("cn"), damaged);
            File.Delete(repair.Layout.VerificationDatabase);
            var estimates = new List<long>();
            bool spaceRejected;
            using (var engine = TestFixtures.CreateIdleEngine(repair, new Source(true, second: true)))
            {
                engine.Context.SpaceEstimate = estimates.Add;
                engine.Context.AvailableSpace = () => limitedSpace && estimates.Count > 0
                    ? checked(Preflight.Reserve + estimates[0]) : long.MaxValue;
                spaceRejected = await TestRun.FailsWithAsync(engine.Update,
                    error => limitedSpace && error is IOException && error.Message.Contains("暂存空间不足", StringComparison.Ordinal));
            }
            if (limitedSpace)
            {
                tests.Check("Cold-source repair rechecks space and rolls back earlier successful patches", spaceRejected && estimates.Count == 2 && estimates[1] > estimates[0]
                    && Old(repair, firstIdentity) && Hashes.Digest(Second("cn")) == Hashes.Digest(damaged));
                using var retry = TestFixtures.CreateIdleEngine(repair, new Source(true, second: true));
                await retry.Update();
            }
            tests.Check((limitedSpace ? "A rolled-back cold repair retries successfully" : "An older-version cold update repairs a damaged source without a second click"), repair.Clients.All(client =>
                Paths.Version(client.Directory) == "2.0.0" && Native.Stat(Resource(repair, client.Id)).Id == firstIdentity
                && Hashes.Digest(Resource(repair, client.Id)) == NewDigest
                && Hashes.Digest(Second(client.Id)) == secondDigest));
            using (var engine = TestFixtures.CreateIdleEngine(repair, new Source(true, second: true)))
            {
                byte[] corruptCurrent = Source.Bytes(true);
                corruptCurrent[BlockSize] ^= 57;
                File.WriteAllBytes(Resource(repair, "cn"), corruptCurrent);
                await engine.Update();
                tests.Check("Matching client versions still detect and repair corrupted contents", repair.Clients.All(client => Hashes.Digest(Resource(repair, client.Id)) == NewDigest));
            }
        }
        var saveFailure = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ManifestSaveFailure"));
        var failureLayout = saveFailure.Layout;
        string installedManifest = failureLayout.Manifest("cn"), savedManifest = installedManifest + ".test-backup";
        string committedIdentity = Native.Stat(Resource(saveFailure, "cn")).Id;
        bool saveRejected;
        using (var engine = TestFixtures.CreateIdleEngine(saveFailure, new Source(true), phase =>
        {
            if (phase != "committed") return;
            File.Move(installedManifest, savedManifest);
            Directory.CreateDirectory(installedManifest);
        }))
            saveRejected = await TestRun.FailsWithAsync(engine.Update, error => error is IOException or UnauthorizedAccessException);
        var savedTransaction = Json.Read<Transaction>(failureLayout.TransactionFile);
        tests.Check("A failed installed-manifest save preserves committed clients and directory recovery data",
            saveRejected && savedTransaction is { Phase: "committed" } && savedTransaction.Items.All(item => Directory.Exists(item.Backup))
            && saveFailure.Clients.All(client => Paths.Version(client.Directory) == "2.0.0"
                && Hashes.Digest(Resource(saveFailure, client.Id)) == NewDigest
                && Native.Stat(Resource(saveFailure, client.Id)).Id == committedIdentity));
        Directory.Delete(installedManifest);
        File.Move(savedManifest, installedManifest);
        Recover(saveFailure);
        using (var source = new Source(true))
        using (var engine = TestFixtures.CreateIdleEngine(saveFailure, source))
        {
            await engine.Update();
            tests.Check("Post-commit recovery finishes metadata without downloading or rebuilding shared resources",
                source.Requests.Count == 0 && Json.Read<Manifest>(installedManifest)?.Version == "2.0.0"
                && !File.Exists(failureLayout.TransactionFile) && savedTransaction!.Items.All(item => !Directory.Exists(item.Backup))
                && saveFailure.Clients.All(client => Native.Stat(Resource(saveFailure, client.Id)).Id == committedIdentity));
        }
        var changedSource = await Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ChangedSource"));
        using (var source = new Source(true))
        using (var hashes = new Hashes(changedSource.DataDir))
        using (var patches = new SharedPatches(changedSource))
        {
            var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", []);
            var plans = PatchPlanner.Create(changedSource, new(changedSource, source.Manifests(changedSource)), hashes, transaction, default);
            string path = Resource(changedSource, "cn");
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            byte[] damaged = Source.Bytes(false);
            damaged[0] ^= 93;
            File.WriteAllBytes(path, damaged);
            File.SetLastWriteTimeUtc(path, stamp);
            bool requested = false;
            bool rejected = await TestRun.FailsWithAsync(() => patches.Apply(plans, transaction.Id, hashes,
                new IoScheduler(), (_, _, _, _) => { requested = true; return Task.CompletedTask; },
                () => { }, _ => { }, new StageProgress(_ => { }), default), error => error is IOException);
            tests.Check("A changed source with a restored timestamp cannot reuse the planned verification", plans.Count == 1 && rejected && !requested
                && Hashes.Digest(path) == Hashes.Digest(damaged));
            patches.Finish(transaction.Id, false, () => { });
            hashes.Save();
            using var retry = TestFixtures.CreateIdleEngine(changedSource, source);
            await retry.Update();
            tests.Check("A rejected stale source plan repairs through reconstruction on retry", Hashes.Digest(path) == NewDigest);
        }
        return tests.Passed;
    }
    static void Interrupt(Workspace settings, string phase) =>
        CrashRecoveryTests.Interrupt("--patch-child", settings.Root, 20, phase);
}
