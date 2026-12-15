using System.Text;
using HoYoShared.Core;

internal static class SharedPatchTests
{
    const int BlockSize = 8192;
    internal sealed class Source(bool updated, bool corrupt = false, bool divergent = false, bool resized = false, bool moved = false, bool wrongDigest = false, bool second = false, bool converge = false) : Official(GameCatalog.Get("genshin"))
    {
        static readonly byte[] sdk = TestFixtures.SdkArchive(
            "YuanShen_Data/Plugins/PCGameSDK.dll", Encoding.UTF8.GetBytes("independent login fixture"));
        public readonly List<string> Requests = [];
        public readonly List<string> Urls = [];
        public static byte[] Bytes(bool updated)
        {
            byte[] bytes = new byte[BlockSize * 8];
            new Random(14531).NextBytes(bytes);
            if (updated)
                bytes.AsSpan(BlockSize * 2, BlockSize).Fill(137);
            return bytes;
        }
        public Manifest Manifest(string client)
        {
            byte[] resource = Bytes(updated && !(divergent && client == "global"));
            if (updated && resized)
                resource = [.. resource, 123];
            var chunks = new List<Chunk>();
            int step = updated && moved ? BlockSize / 2 : BlockSize;
            for (int offset = 0; offset < resource.Length; offset += step)
            {
                int size = Math.Min(step, resource.Length - offset);
                string digest = Hashes.Digest(resource.AsSpan(offset, size).ToArray());
                chunks.Add(new() { Id = "resource-" + digest, Offset = offset, Size = size, Md5 = digest, CompressedSize = size });
            }
            byte[] executable = Encoding.UTF8.GetBytes(updated ? "new executable" : "old executable");
            string exeDigest = Hashes.Digest(executable);
            var info = GameCatalog.Get("genshin").Client(client);
            var manifest = new Manifest
            {
                Version = updated ? "2.0.0" : "1.0.0",
                Sdk = info.NeedsChannelSdk ? new() { Version = "1.0.0", Url = "https://fixture.mihoyo.com/sdk.zip", Size = sdk.Length, Md5 = Hashes.Digest(sdk) } : null,
                Entries = [new() { Name = info.DataDirectory + "/StreamingAssets/shared.blk", Size = resource.Length, Md5 = wrongDigest ? new string('a', 32) : Hashes.Digest(resource), Chunks = chunks,
                    Download = new() { UrlPrefix = "https://fixture.mihoyo.com/" + client } },
                    new() { Name = info.Executable, Size = executable.Length, Md5 = exeDigest,
                        Chunks = [new() { Id = "exe-" + exeDigest, Size = executable.Length, Md5 = exeDigest, CompressedSize = executable.Length }],
                        Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } }]
            };
            if (second)
            {
                byte[] bytes = resource.ToArray();
                if (!converge) bytes[0] ^= 71;
                var first = chunks[0];
                string digest = Hashes.Digest(bytes.AsSpan(0, first.Size).ToArray());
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
            lock (Requests)
            { Requests.Add(id); Urls.Add(url); }
            if (id == "sdk.zip")
                return Task.FromResult(sdk);
            foreach (string client in new[] { "cn", "global" })
                foreach (var entry in Manifest(client).Entries)
                    foreach (var chunk in entry.Chunks)
                        if (chunk.Id == id)
                        {
                            byte[] resource = Bytes(updated && !(divergent && client == "global"));
                            if (updated && resized)
                                resource = [.. resource, 123];
                            if (!converge && entry.Name.EndsWith("/second.blk", StringComparison.Ordinal))
                                resource[0] ^= 71;
                            return Task.FromResult(id.StartsWith("exe-", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(updated ? "new executable" : "old executable")
                                : corrupt ? new byte[chunk.Size] : resource.AsSpan((int)chunk.Offset, chunk.Size).ToArray());
                        }
            throw new IOException("Unknown fixture request " + id);
        }
    }
    static string Resource(Workspace settings, string client) => Paths.Safe(settings.ClientDirectory(client), settings.Game.Client(client).DataDirectory + "/StreamingAssets/shared.blk");
    static string Pool(Workspace settings, bool updated) => Paths.Safe(settings.SharedDir, "objects/" + Hashes.Digest(Source.Bytes(updated))[..2] + "/" + Hashes.Digest(Source.Bytes(updated)) + ".asset");
    static Workspace Prepare(string root, bool second = false, bool bili = false)
    {
        var settings = TestFixtures.Workspace(root, "genshin",
            bili ? ["cn", "global", "bili"] : ["cn", "global"]);
        TestFixtures.InitializeClients(settings, "0.0.0");
        Json.Write(settings.Layout.ConfigFile, settings.Config);
        using var source = new Source(false, second: second);
        using var engine = new Engine(settings, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
        engine.Update().GetAwaiter().GetResult();
        return settings;
    }
    static bool Old(Workspace settings, string identity) => settings.Clients.All(client =>
        Native.Stat(Resource(settings, client.Id)).Id == identity && Hashes.Digest(Resource(settings, client.Id)) == Hashes.Digest(Source.Bytes(false))
        && Paths.Version(client.Directory) == "1.0.0");
    static void Recover(Workspace settings)
    { using var engine = new Engine(settings, _ => { }) { Context = { IdleCheck = () => { } } }; engine.Transactions.Recover(); }
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        var settings = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Success"));
        string identity = Native.Stat(Resource(settings, "cn")).Id;
        long undoBytes = -1;
        int writes = 0;
        bool pinned = false;
        using (var source = new Source(true))
        using (var engine = new Engine(settings, _ => { }, source: source)
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = phase =>
                {
                    if (phase == "patch-backed-up")
                        undoBytes = Directory.GetFiles(Path.Combine(settings.DataDir, "patches"), "*.undo").Sum(path => new FileInfo(path).Length);
                    if (phase == "patch-written")
                        writes++;
                    if (phase == "patch-verified")
                        try
                        { using var writer = File.Open(Resource(settings, "cn"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
                        catch (IOException) { pinned = true; }
                }
            }
        })
        {
            engine.Update().GetAwaiter().GetResult();
            tests.Check("A shared patch retains the physical file identity in both clients", settings.Clients.All(client => Native.Stat(Resource(settings, client.Id)).Id == identity));
            tests.Check("Shared patches download only the changed resource block once", source.Requests.Count(request => request.StartsWith("resource-", StringComparison.Ordinal)) == 1);
            tests.Check("Shared patch downloads retain the official CN source preference", source.Urls.Where(url => url.Split('/').Last().StartsWith("resource-", StringComparison.Ordinal)).All(url => url.Contains("/cn/", StringComparison.Ordinal)));
            tests.Check("Undo stores only the overwritten region", undoBytes == BlockSize && writes == 1);
            tests.Check("A verified patch retains a read handle that excludes later writers", pinned);
            tests.Check("A completed patch commits both client versions and full file digests", settings.Clients.All(client => Paths.Version(client.Directory) == "2.0.0"
                && Hashes.Digest(Resource(settings, client.Id)) == Hashes.Digest(Source.Bytes(true))));
            tests.Check("A patch retires the old pool name and all active undo data", !File.Exists(Pool(settings, false)) && Native.Stat(Pool(settings, true)).Id == identity
                && !File.Exists(Path.Combine(settings.DataDir, "patches", "journal.json")) && !Directory.GetFiles(Path.Combine(settings.DataDir, "patches"), "*.undo").Any());
            var cached = TestDatabase.PhysicalHashes(Path.Combine(settings.DataDir, "verification.db"));
            tests.Check("A completed shared patch retains the current fingerprint in the persistent verification cache", cached.ContainsKey(Native.Stat(Resource(settings, "cn")).Fingerprint));
        }
        var three = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ThreeClients"), bili: true);
        string threeIdentity = Native.Stat(Resource(three, "cn")).Id;
        using (var source = new Source(true))
        using (var engine = new Engine(three, _ => { }, source: source) { Context = { IdleCheck = () => { } } })
        {
            engine.Update().GetAwaiter().GetResult();
            tests.Check("One patch updates official, global and Bili references together", three.Clients.All(client => Native.Stat(Resource(three, client.Id)).Id == threeIdentity
                && Hashes.Digest(Resource(three, client.Id)) == Hashes.Digest(Source.Bytes(true))) && source.Requests.Count(id => id.StartsWith("resource-", StringComparison.Ordinal)) == 1);
        }
        foreach (string phase in new[] { "patch-backed-up", "patch-written", "patch-flushed", "patch-verified", "prepared", "backed-up", "switched" })
        {
            var fixture = Prepare(Path.Combine(temporaryRoot, "SharedPatch", phase));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            bool rejected = false;
            using (var source = new Source(true))
            using (var engine = new Engine(fixture, _ => { }, source: source)
            {
                Context = {
                    IdleCheck = () => { },
                    TransactionBoundary = value => { if (value == phase) throw new IOException("patch fixture failure"); }
                }
            })
                try
                { engine.Update().GetAwaiter().GetResult(); }
                catch (IOException error) when (error.Message == "patch fixture failure") { rejected = true; }
            Recover(fixture);
            tests.Check("Failure at " + phase + " restores old shared bytes and both client versions", rejected && Old(fixture, original));
            using var retry = new Source(true);
            using var resumed = new Engine(fixture, _ => { }, source: retry) { Context = { IdleCheck = () => { } } };
            resumed.Update().GetAwaiter().GetResult();
            tests.Check("A restored patch resumes after " + phase, fixture.Clients.All(client => Paths.Version(client.Directory) == "2.0.0") && Native.Stat(Resource(fixture, "cn")).Id == original);
        }
        foreach (string reason in new[] { "unknown-link", "different-target", "different-size", "different-layout", "readonly" })
        {
            var fixture = Prepare(Path.Combine(temporaryRoot, "SharedPatch", reason));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            string? alias = reason == "unknown-link" ? Path.Combine(fixture.Root, "external.blk") : null;
            if (alias != null)
                Native.Link(Resource(fixture, "cn"), alias);
            if (reason == "readonly")
                File.SetAttributes(Resource(fixture, "cn"), File.GetAttributes(Resource(fixture, "cn")) | FileAttributes.ReadOnly);
            bool patched = false;
            using var source = new Source(true, divergent: reason == "different-target", resized: reason == "different-size", moved: reason == "different-layout");
            using var engine = new Engine(fixture, _ => { }, source: source) { Context = { IdleCheck = () => { }, TransactionBoundary = value => { if (value == "patch-written") patched = true; } } };
            engine.Update().GetAwaiter().GetResult();
            tests.Check(reason + " uses the normal reconstruction path", !patched && Native.Stat(Resource(fixture, "cn")).Id != original
                && (alias == null || Hashes.Digest(alias) == Hashes.Digest(Source.Bytes(false))));
        }
        var corrupt = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Corrupt"));
        string corruptIdentity = Native.Stat(Resource(corrupt, "cn")).Id;
        bool failed = false;
        using (var source = new Source(true, corrupt: true))
        using (var engine = new Engine(corrupt, _ => { }, source: source) { Context = { IdleCheck = () => { } } })
            try
            { engine.Update().GetAwaiter().GetResult(); }
            catch (InvalidDataException) { failed = true; }
        tests.Check("Invalid downloaded patch bytes preserve the original shared file", failed && Old(corrupt, corruptIdentity));
        var wrongDigest = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "WholeDigest"));
        string wholeIdentity = Native.Stat(Resource(wrongDigest, "cn")).Id;
        failed = false;
        using (var source = new Source(true, wrongDigest: true))
        using (var engine = new Engine(wrongDigest, _ => { }, source: source) { Context = { IdleCheck = () => { } } })
            try
            { engine.Update().GetAwaiter().GetResult(); }
            catch (InvalidDataException) { failed = true; }
        tests.Check("Whole-file validation rejects valid patch blocks with an incorrect final digest", failed && Old(wrongDigest, wholeIdentity));
        var cancelled = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Cancelled"));
        string cancelledIdentity = Native.Stat(Resource(cancelled, "cn")).Id;
        using (var cancel = new CancellationTokenSource())
        using (var source = new Source(true))
        using (var engine = new Engine(cancelled, _ => { }, cancel.Token, source)
        { Context = { IdleCheck = () => { }, TransactionBoundary = value => { if (value == "patch-written") cancel.Cancel(); } } })
        {
            bool stopped = TestRun.FailsWith<OperationCanceledException>(
                () => engine.Update().GetAwaiter().GetResult());
            tests.Check("Cancelling a live patch drains writes and restores old shared bytes", stopped && Old(cancelled, cancelledIdentity));
        }
        foreach (string phase in new[] { "patch-pending", "patch-recorded", "patch-backed-up", "patch-written", "patch-flushed", "patch-verified", "backed-up", "switched", "committed", "patch-retired", "patch-journal-cleared" })
        {
            var fixture = Prepare(Path.Combine(temporaryRoot, "SharedPatchCrash", phase));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            Interrupt(fixture, phase);
            Recover(fixture);
            bool committed = phase is "committed" or "patch-retired" or "patch-journal-cleared";
            tests.Check("A real process kill at " + phase + " recovers the appropriate shared version", committed
                ? fixture.Clients.All(client => Paths.Version(client.Directory) == "2.0.0" && Hashes.Digest(Resource(fixture, client.Id)) == Hashes.Digest(Source.Bytes(true)))
                : Old(fixture, original));
            using var source = new Source(true);
            using var resumed = new Engine(fixture, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
            resumed.Update().GetAwaiter().GetResult();
            tests.Check("Killed patch at " + phase + " resumes without replacing the shared physical file", Native.Stat(Resource(fixture, "cn")).Id == original
                && !File.Exists(fixture.Layout.TransactionFile)
                && !Directory.GetFiles(Path.Combine(fixture.DataDir, "patches"), "*.undo").Any());
        }
        var lost = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "MissingRecords"));
        string lostIdentity = Native.Stat(Resource(lost, "cn")).Id;
        Interrupt(lost, "patch-written");
        string log = lost.Layout.PatchRecords;
        byte[] logBytes = File.ReadAllBytes(log);
        string backup = Directory.GetFiles(lost.Layout.Patches, "*.undo").Single();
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
            var fixture = Prepare(Path.Combine(temporaryRoot, "SharedPatchDamaged", damage));
            string original = Native.Stat(Resource(fixture, "cn")).Id;
            Interrupt(fixture, "patch-written");
            string journal = Path.Combine(fixture.DataDir, "patches", "journal.json");
            string undo = Directory.GetFiles(Path.GetDirectoryName(journal)!, "*.undo").Single();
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
            bool rejected = false;
            try
            { Recover(fixture); }
            catch (Exception error) when (error is IOException or System.Text.Json.JsonException) { rejected = true; }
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
        var interruptedRestore = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "InterruptedRestore"));
        string restoreIdentity = Native.Stat(Resource(interruptedRestore, "cn")).Id;
        Interrupt(interruptedRestore, "patch-written");
        Interrupt(interruptedRestore, "patch-restored");
        bool undoProtected = false;
        using (var recovery = new Engine(interruptedRestore, _ => { })
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = phase =>
                {
                    if (phase != "patch-restored")
                        return;
                    string undo = Directory.GetFiles(Path.Combine(interruptedRestore.DataDir, "patches"), "*.undo").Single();
                    try
                    { using var writer = File.Open(undo, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
                    catch (IOException) { undoProtected = true; }
                }
            }
        })
            recovery.Transactions.Recover();
        Recover(interruptedRestore);
        tests.Check("A real process kill during undo restoration permits repeated recovery", Old(interruptedRestore, restoreIdentity));
        tests.Check("Verified undo handles exclude writers for the duration of restoration", undoProtected);
        var multiple = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Multiple"), second: true);
        string multiIdentity = Native.Stat(Resource(multiple, "cn")).Id;
        string? damagedUndo = null;
        byte[]? savedUndo = null;
        int verified = 0;
        bool recoveryStopped = false;
        using (var source = new Source(true, second: true))
        using (var engine = new Engine(multiple, _ => { }, source: source)
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = value =>
                {
                    if (value != "patch-verified" || ++verified != 2)
                        return;
                    damagedUndo = Directory.GetFiles(Path.Combine(multiple.DataDir, "patches"), "*-1.undo").Single();
                    savedUndo = File.ReadAllBytes(damagedUndo);
                    File.WriteAllBytes(damagedUndo, new byte[savedUndo.Length]);
                    throw new IOException("multi fixture failure");
                }
            }
        })
            try
            { engine.Update().GetAwaiter().GetResult(); }
            catch (IOException error) when (error.InnerException is AggregateException) { recoveryStopped = true; }
        tests.Check("All undo payloads are checked before restoring any file in a multi-file patch", recoveryStopped && verified == 2
            && Hashes.Digest(Resource(multiple, "cn")) == Hashes.Digest(Source.Bytes(true)));
        File.WriteAllBytes(damagedUndo!, savedUndo!);
        Recover(multiple);
        byte[] secondOld = Source.Bytes(false);
        secondOld[0] ^= 71;
        tests.Check("A repaired multi-file undo restores both shared objects", Old(multiple, multiIdentity) && multiple.Clients.All(client =>
            Hashes.Digest(Paths.Safe(client.Directory, multiple.Game.Client(client.Id).DataDirectory + "/StreamingAssets/second.blk")) == Hashes.Digest(secondOld)));
        var cold = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ColdPlan"));
        using (var source = new Source(true))
        using (var hashes = new Hashes(Path.Combine(cold.Root, "EmptyHashes"), progress: (_, _) => throw new Exception("Planning read file contents")))
        {
            var plans = PatchPlanner.Create(cold, new(cold, cold.Clients.ToDictionary(client => client.Id, client => source.Manifest(client.Id))), hashes,
                new Transaction(Guid.NewGuid().ToString("N"), "building", []), default);
            tests.Check("Cold-cache patch planning performs metadata checks without reading file contents", plans.Count == 1 && plans[0].SourceKey == null);
            foreach (bool oldName in new[] { false, true })
            {
                var catalog = cold.Clients.ToDictionary(c => c.Id, c => source.Manifest(c.Id));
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
        var merged = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "Converging"), second: true);
        using (var source = new Source(true, second: true, converge: true))
        using (var engine = new Engine(merged, _ => { }, source: source)
        {
            Context = { IdleCheck = () => { }, TransactionBoundary = phase => TestRun.Assert(phase != "patch-written") }
        })
        {
            engine.Update().GetAwaiter().GetResult();
            string pooled = Pool(merged, true);
            tests.Check("Two resources converging on one digest rebuild and share without a conflicting in-place update",
                !File.Exists(merged.Layout.TransactionFile) && Hashes.Digest(pooled) == Hashes.Digest(Source.Bytes(true))
                && Native.Stat(pooled).Links == 5 && merged.Clients.All(c => source.Manifest(c.Id).Entries.Take(2)
                    .All(e => Native.Stat(Paths.Safe(c.Directory, e.Name)).Id == Native.Stat(pooled).Id)));
        }
        var torn = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "TornRecord"), second: true);
        var limited = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "LimitedBudget"));
        string limitedIdentity = Native.Stat(Resource(limited, "cn")).Id;
        using (var source = new Source(true))
        using (var hashes = new Hashes(limited.DataDir))
        using (var patches = new SharedPatches(limited))
        {
            var io = new IoScheduler();
            using var occupied = io.TryReserve(io.Policy.PayloadBytes - 32 * 1024);
            var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", []);
            var plans = PatchPlanner.Create(limited, new(limited, limited.Clients.ToDictionary(client => client.Id, client => source.Manifest(client.Id))), hashes, transaction, default);
            patches.Apply(plans, transaction.Id, hashes, io, (_, chunk, write, token) =>
                write(0, Source.Bytes(true).AsMemory((int)chunk.Offset, chunk.Size), token), () => { }, _ => { }, new StageProgress(_ => { }), default).GetAwaiter().GetResult();
            tests.Check("A constrained aggregate budget retains the full-read patch fallback", Hashes.Digest(Resource(limited, "cn")) == Hashes.Digest(Source.Bytes(true)));
            patches.Finish(transaction.Id, false, () => { });
            tests.Check("The full-read fallback still restores the original shared bytes", Old(limited, limitedIdentity));
        }
        var coldBad = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ColdDamagedSource"));
        byte[] badBytes = Source.Bytes(false);
        badBytes[0] ^= 51;
        File.WriteAllBytes(Resource(coldBad, "cn"), badBytes);
        using (var source = new Source(true))
        using (var hashes = new Hashes(Path.Combine(coldBad.Root, "EmptyHashes")))
        using (var patches = new SharedPatches(coldBad))
        {
            var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", []);
            var plans = PatchPlanner.Create(coldBad, new(coldBad, coldBad.Clients.ToDictionary(client => client.Id, client => source.Manifest(client.Id))), hashes, transaction, default);
            var applied = patches.Apply(plans, transaction.Id, hashes, new IoScheduler(), (_, chunk, write, token) =>
                write(0, Source.Bytes(true).AsMemory((int)chunk.Offset, chunk.Size), token), () => { }, _ => { }, new StageProgress(_ => { }), default).GetAwaiter().GetResult();
            patches.Finish(transaction.Id, false, () => { });
            tests.Check("A cold metadata-only plan never writes a corrupt unverified source", plans.Count == 1 && applied.Count == 0
                && Hashes.Digest(Resource(coldBad, "cn")) == Hashes.Digest(badBytes));
        }
        string tornIdentity = Native.Stat(Resource(torn, "cn")).Id;
        bool interrupted = false;
        using (var source = new Source(true, second: true))
        using (var engine = new Engine(torn, _ => { }, source: source)
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = phase =>
                {
                    if (phase != "patch-verified")
                        return;
                    using (var output = new FileStream(Path.Combine(torn.DataDir, "patches", "journal.records"), FileMode.Append))
                        output.Write(new byte[] { 32, 0, 0, 0, 17 });
                    throw new IOException("torn record fixture");
                }
            }
        })
            try
            { engine.Update().GetAwaiter().GetResult(); }
            catch (IOException error) when (error.Message == "torn record fixture") { interrupted = true; }
        tests.Check("An incomplete speculative record permits rollback of all earlier live changes", interrupted && Old(torn, tornIdentity)
            && !File.Exists(Path.Combine(torn.DataDir, "patches", "journal.records")));
        var legacy = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "LegacyJournal"));
        string legacyIdentity = Native.Stat(Resource(legacy, "cn")).Id;
        Interrupt(legacy, "patch-written");
        string legacyHeader = Path.Combine(legacy.DataDir, "patches", "journal.json");
        string legacyRecords = Path.Combine(legacy.DataDir, "patches", "journal.records");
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
        bool legacyRejected = false;
        try { Recover(legacy); } catch (IOException) { legacyRejected = true; }
        tests.Check("Snapshot-only journals are rejected with live bytes and undo intact", legacyRejected &&
            Native.Stat(Resource(legacy, "cn")).Id == legacyIdentity && Hashes.Digest(Resource(legacy, "cn")) == legacyBytes &&
            Hashes.Digest(legacyHeader) == snapshot && Directory.EnumerateFiles(legacy.Layout.Patches, "*.undo").Any());
        foreach (bool limitedSpace in new[] { false, true })
        {
            var repair = Prepare(Path.Combine(temporaryRoot, "SharedPatch", limitedSpace ? "ColdRepairSpace" : "ColdRepair"), second: true);
            string firstIdentity = Native.Stat(Resource(repair, "cn")).Id;
            string Second(string client) => Paths.Safe(repair.ClientDirectory(client), repair.Game.Client(client).DataDirectory + "/StreamingAssets/second.blk");
            byte[] damaged = Source.Bytes(false);
            damaged[0] ^= 71;
            damaged[BlockSize] ^= 39;
            File.WriteAllBytes(Second("cn"), damaged);
            File.Delete(Path.Combine(repair.DataDir, "verification.db"));
            long allowance = long.MaxValue;
            var estimates = new List<long>();
            bool spaceRejected = false;
            using (var source = new Source(true, second: true))
            using (var engine = new Engine(repair, _ => { }, source: source)
            {
                Context = {
                    IdleCheck = () => { },
                    AvailableSpace = () => allowance,
                    SpaceEstimate = bytes => { estimates.Add(bytes); if (limitedSpace && estimates.Count == 1) allowance = checked(Preflight.Reserve + bytes); }
                }
            })
                try
                { engine.Update().GetAwaiter().GetResult(); }
                catch (IOException error) when (limitedSpace && error.Message.Contains("暂存空间不足", StringComparison.Ordinal)) { spaceRejected = true; }
            if (limitedSpace)
            {
                tests.Check("Cold-source repair rechecks space and rolls back earlier successful patches", spaceRejected && estimates.Count == 2 && estimates[1] > estimates[0]
                    && Old(repair, firstIdentity) && Hashes.Digest(Second("cn")) == Hashes.Digest(damaged));
                using var source = new Source(true, second: true);
                using var retry = new Engine(repair, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
                retry.Update().GetAwaiter().GetResult();
            }
            byte[] expectedSecond = Source.Bytes(true);
            expectedSecond[0] ^= 71;
            tests.Check((limitedSpace ? "A rolled-back cold repair retries successfully" : "An older-version cold update repairs a damaged source without a second click"), repair.Clients.All(client =>
                Paths.Version(client.Directory) == "2.0.0" && Native.Stat(Resource(repair, client.Id)).Id == firstIdentity
                && Hashes.Digest(Resource(repair, client.Id)) == Hashes.Digest(Source.Bytes(true))
                && Hashes.Digest(Second(client.Id)) == Hashes.Digest(expectedSecond)));
            using (var source = new Source(true, second: true))
            using (var engine = new Engine(repair, _ => { }, source: source) { Context = { IdleCheck = () => { } } })
            {
                byte[] corruptCurrent = Source.Bytes(true);
                corruptCurrent[BlockSize] ^= 57;
                File.WriteAllBytes(Resource(repair, "cn"), corruptCurrent);
                engine.Update().GetAwaiter().GetResult();
                tests.Check("Matching client versions still detect and repair corrupted contents", repair.Clients.All(client => Hashes.Digest(Resource(repair, client.Id)) == Hashes.Digest(Source.Bytes(true))));
            }
        }
        var saveFailure = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ManifestSaveFailure"));
        var failureLayout = saveFailure.Layout;
        string installedManifest = failureLayout.Manifest("cn"), savedManifest = installedManifest + ".test-backup";
        string committedIdentity = Native.Stat(Resource(saveFailure, "cn")).Id;
        bool saveRejected = false;
        using (var source = new Source(true))
        using (var engine = new Engine(saveFailure, _ => { }, source: source)
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = phase =>
                {
                    if (phase != "committed") return;
                    File.Move(installedManifest, savedManifest);
                    Directory.CreateDirectory(installedManifest);
                }
            }
        })
        {
            try { engine.Update().GetAwaiter().GetResult(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { saveRejected = true; }
        }
        var savedTransaction = Json.Read<Transaction>(failureLayout.TransactionFile);
        tests.Check("A failed installed-manifest save preserves committed clients and directory recovery data",
            saveRejected && savedTransaction is { Phase: "committed" } && savedTransaction.Items.All(item => Directory.Exists(item.Backup))
            && saveFailure.Clients.All(client => Paths.Version(client.Directory) == "2.0.0"
                && Hashes.Digest(Resource(saveFailure, client.Id)) == Hashes.Digest(Source.Bytes(true))
                && Native.Stat(Resource(saveFailure, client.Id)).Id == committedIdentity));
        Directory.Delete(installedManifest);
        File.Move(savedManifest, installedManifest);
        Recover(saveFailure);
        using (var source = new Source(true))
        using (var engine = new Engine(saveFailure, _ => { }, source: source) { Context = { IdleCheck = () => { } } })
        {
            engine.Update().GetAwaiter().GetResult();
            tests.Check("Post-commit recovery finishes metadata without downloading or rebuilding shared resources",
                source.Requests.Count == 0 && Json.Read<Manifest>(installedManifest)?.Version == "2.0.0"
                && !File.Exists(failureLayout.TransactionFile) && savedTransaction!.Items.All(item => !Directory.Exists(item.Backup))
                && saveFailure.Clients.All(client => Native.Stat(Resource(saveFailure, client.Id)).Id == committedIdentity));
        }
        var changedSource = Prepare(Path.Combine(temporaryRoot, "SharedPatch", "ChangedSource"));
        using (var source = new Source(true))
        using (var hashes = new Hashes(changedSource.DataDir))
        using (var patches = new SharedPatches(changedSource))
        {
            var metadata = changedSource.Clients.ToDictionary(client => client.Id, client => source.Manifest(client.Id));
            var transaction = new Transaction(Guid.NewGuid().ToString("N"), "building", []);
            var plans = PatchPlanner.Create(changedSource, new(changedSource, metadata), hashes, transaction, default);
            string path = Resource(changedSource, "cn");
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            byte[] damaged = Source.Bytes(false);
            damaged[0] ^= 93;
            File.WriteAllBytes(path, damaged);
            File.SetLastWriteTimeUtc(path, stamp);
            bool requested = false, rejected = false;
            try
            {
                patches.Apply(plans, transaction.Id, hashes, new IoScheduler(), (_, _, _, _) => { requested = true; return Task.CompletedTask; },
                    () => { }, _ => { }, new StageProgress(_ => { }), default).GetAwaiter().GetResult();
            }
            catch (IOException) { rejected = true; }
            tests.Check("A changed source with a restored timestamp cannot reuse the planned verification", plans.Count == 1 && rejected && !requested
                && Hashes.Digest(path) == Hashes.Digest(damaged));
            patches.Finish(transaction.Id, false, () => { });
            hashes.Save();
            using var retry = new Engine(changedSource, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
            retry.Update().GetAwaiter().GetResult();
            tests.Check("A rejected stale source plan repairs through reconstruction on retry", Hashes.Digest(path) == Hashes.Digest(Source.Bytes(true)));
        }
        return tests.Passed;
    }
    public static int Child(string root, string phase)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = Workspace.Load(root);
        using var source = new Source(true);
        using var engine = new Engine(settings, _ => { }, source: source)
        {
            Context = {
                IdleCheck = () => { },
                TransactionBoundary = value =>
                {
                    if (value != phase)
                        return;
                    Json.Write(Path.Combine(root, "ready.json"), new { phase }, durable: true);
                    Thread.Sleep(Timeout.Infinite);
                }
            }
        };
        engine.Update().GetAwaiter().GetResult();
        return 1;
    }
    static void Interrupt(Workspace settings, string phase)
    {
        File.Delete(Path.Combine(settings.Root, "ready.json"));
        CrashRecoveryTests.Interrupt("--patch-child", settings.Root, phase);
    }
}
