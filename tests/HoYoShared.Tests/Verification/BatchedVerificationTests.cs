using System.Runtime.InteropServices;
using HoYoShared.Core;

internal static class BatchedVerificationTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "BatchedVerification"); Directory.CreateDirectory(root);
        byte[] bytes = new byte[65536]; new Random(919).NextBytes(bytes);
        string digest = Hashes.Digest(bytes);
        var entries = Enumerable.Range(0, 8).Select(i => new Entry { Name = "file" + i, Size = bytes.Length, Md5 = digest }).ToArray();
        foreach (var entry in entries) File.WriteAllBytes(Path.Combine(root, entry.Name), bytes);
        foreach (bool seeks in new[] { true, false })
        {
            int active = 0, peak = 0, reads = 0;
            using var hashes = new Hashes(Path.Combine(root, seeks ? "HDD" : "SSD"), progress: (_, read) =>
            {
                if (read == 0)
                {
                    Interlocked.Increment(ref reads);
                    int now = Interlocked.Increment(ref active), prior;
                    do { prior = peak; } while (now > prior && Interlocked.CompareExchange(ref peak, now, prior) != prior);
                    Thread.Sleep(30);
                }
                if (read == bytes.Length) Interlocked.Decrement(ref active);
            });
            var messages = new List<string>();
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", seeks)), new(messages.Add));
            bool[] result = await scanner.Run(root, entries, "核对", false, false, default);
            tests.Check(seeks ? "Seek-heavy verification keeps content reads serial" : "SSD verification overlaps bounded reads and hashes", result.All(x => x) && active == 0 && (seeks ? peak == 1 : peak is >= 2 and <= 8));
            int before = reads;
            result = await scanner.Run(root, entries, "核对", false, false, default);
            tests.Check("A batched verification reuses exact cached identities without reading content", result.All(x => x) && reads == before);
            await scanner.Run(root, entries, "完整校验", true, false, default);
            tests.Check("Forced batched verification still reads every file", reads == before + entries.Length && messages.Last().Contains("100.0%"));
        }
        using (var cancel = new CancellationTokenSource())
        using (var hashes = new Hashes(Path.Combine(root, "Cancel"), progress: (_, read) => { if (read > 0) cancel.Cancel(); }))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", false)), new(_ => { }));
            bool stopped = await TestRun.FailsWithAsync(() => scanner.Run(root, entries, "核对", true, false, cancel.Token),
                error => error is OperationCanceledException);
            bool closed = entries.All(entry => Exclusive(Path.Combine(root, entry.Name)));
            tests.Check("Cancelling a parallel scan drains readers and releases every prefetched guard", stopped && closed);
        }
        string replaced = Path.Combine(root, entries[1].Name), saved = replaced + ".saved";
        bool injected = false;
        using (var hashes = new Hashes(Path.Combine(root, "Swap"), progress: (entry, read) =>
        {
            if (!injected && entry.Name == entries[0].Name && read == 0)
            { injected = true; File.Move(replaced, saved); File.WriteAllBytes(replaced, bytes); }
        }))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", true)), new(_ => { }));
            bool rejected = await TestRun.FailsWithAsync(() => scanner.Run(root, entries, "核对", true, false, default),
                error => error is IOException);
            tests.Check("A source name replaced after batch prefetch cannot reuse its old guarded identity", rejected && injected && entries.All(entry => Exclusive(Path.Combine(root, entry.Name))));
        }
        using (var hashes = new Hashes(Path.Combine(root, "Mixed")))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", false)), new(_ => { }));
            var mixed = entries.Concat([new Entry { Name = "missing", Size = 1, Md5 = Hashes.Digest([1]) }, entries[0] with { Name = "file0", Md5 = new string('0', 32) }]).ToArray();
            var result = await scanner.Run(root, mixed, "核对", false, false, default);
            tests.Check("Batched checks retain manifest order for missing and corrupt files", result.Take(8).All(x => x) && !result[8] && !result[9]);
        }
        int unnecessaryReads = 0;
        using (var hashes = new Hashes(Path.Combine(root, "Incomplete"), progress: (_, _) => unnecessaryReads++))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", false)), new(_ => { }));
            var result = await scanner.Run(root, [entries[0], new Entry { Name = "missing", Size = 1 }], "核对", false, true, default);
            tests.Check("Known incomplete clients enter repair without hashing other prefetched files", result.Any(ok => !ok) && unnecessaryReads == 0 && Exclusive(Path.Combine(root, entries[0].Name)));
        }
        string pool = Path.Combine(root, "pool"), cn = Path.Combine(root, "cn"), global = Path.Combine(root, "global");
        File.WriteAllBytes(pool, bytes); Native.Link(pool, cn); Native.Link(pool, global);
        using (var hashes = new Hashes(Path.Combine(root, "Shared")))
        {
            string fingerprint = Native.Stat(pool).Fingerprint;
            bool AlreadyShared(string path, string[] clients, Entry entry)
            {
                using var verified = hashes.VerifyForPublish(path, entry);
                return verified != null && verified.HasLinks(clients);
            }
            tests.Check("Lightweight identity matches the allocation-aware fingerprint", Native.TryStamp(pool)?.Fingerprint == fingerprint);
            tests.Check("Correct sharing is recognized without replacing any names", AlreadyShared(pool, [cn, global], entries[0]) && Native.Stat(pool).Fingerprint == fingerprint && Native.Stat(cn).Links == 3);
            Native.DeleteName(global); File.WriteAllBytes(global, bytes);
            tests.Check("An equal but independent client file still requires sharing work", !AlreadyShared(pool, [cn, global], entries[0]) && Native.Stat(global).Id != Native.Stat(pool).Id);
            Native.Link(pool, global); File.WriteAllBytes(pool, new byte[bytes.Length]);
            tests.Check("Common identity never substitutes for a valid resource checksum", !AlreadyShared(pool, [cn, global], entries[0]));
            tests.Check("A missing shared object falls back to normal preparation", !AlreadyShared(Path.Combine(root, "absent"), [cn, global], entries[0]));
        }
        string live = Path.Combine(root, "live"), backup = Path.Combine(root, "old");
        string cache = Path.Combine(root, "Retired");
        File.WriteAllBytes(live, bytes);
        using (var hashes = new Hashes(cache))
        {
            bool CurrentEvidence()
            {
                using var tracker = new UsnTracker();
                using var handle = Native.TryOpenReadFile(live)!;
                var probe = tracker.Probe(handle, live, contentRead: true);
                var index = (HashIndex)typeof(Hashes).GetField("index", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.GetValue(hashes)!;
                return index.Cached(probe.Key ?? Native.Stamp(handle).Fingerprint) is { } known && known.ReadUsn == probe.ReadUsn;
            }
            hashes.LinkVerified(live, backup, entries[0]);
            tests.Check("Publishing a hard link keeps the final journal evidence", CurrentEvidence());
            tests.Check("An unchanged staged file is verified before the original is retired", hashes.Matches(live, entries[0]));
            hashes.Save();
            using (var survivor = Native.TryOpenReadFile(live)!)
                hashes.RetireBackup(backup, Native.Stat(backup).Id, live, survivor);
            tests.Check("Backup retirement refreshes the surviving file's journal evidence", CurrentEvidence());
        }
        int extraReads = 0;
        using (var hashes = new Hashes(cache, progress: (_, _) => extraReads++))
        {
            tests.Check("A new operation reuses the surviving link without rehashing", !File.Exists(backup)
                && hashes.Matches(live, entries[0]) && extraReads == 0);
            Native.Link(live, backup);
            if (!hashes.Matches(live, entries[0])) throw new IOException();
            var stamp = File.GetLastWriteTimeUtc(live);
            File.WriteAllBytes(live, new byte[bytes.Length]);
            File.SetLastWriteTimeUtc(live, stamp);
            using (var survivor = Native.TryOpenReadFile(live)!)
                hashes.RetireBackup(backup, Native.Stat(backup).Id, live, survivor);
            tests.Check("Retiring a modified link never transfers a stale cached digest", !hashes.Matches(live, entries[0]));
        }
        Native.Link(live, backup);
        using (var guard = Native.TryOpenReadFile(live)!)
        {
            var before = Native.Stamp(guard);
            long written = File.GetLastWriteTimeUtc(live).ToFileTimeUtc();
            tests.Check("Shared fingerprints retain the persisted ID, length, write and change times",
                before.Fingerprint == $"{before.Id}:{bytes.Length}:{written}:{before.Change}");
            Native.DeleteName(backup, before.Id);
            tests.Check("A refresh on the pinned survivor agrees with a fresh independent fingerprint",
                before.FingerprintAfterUnlink(guard) == Native.TryStamp(live)!.Fingerprint);
            tests.Check("A different length or write time disallows digest transfer on the same handle",
                (before with { Length = before.Length + 1 }).FingerprintAfterUnlink(guard) == null
                && (before with { LastWrite = written - 1 }).FingerprintAfterUnlink(guard) == null);
        }
        Native.Link(live, backup);
        using (var hashes = new Hashes(cache))
        {
            string scanned = Native.Stat(backup).Id;
            Native.DeleteName(backup, scanned);
            File.WriteAllBytes(backup, bytes);
            using var survivor = Native.TryOpenReadFile(live)!;
            tests.Check("A matching survivor cannot authorize deletion of a replaced backup",
                TestRun.FailsWith<IOException>(() => hashes.RetireBackup(backup, scanned, live, survivor))
                && File.ReadAllBytes(backup).SequenceEqual(bytes) && Native.Stat(live).Id == scanned);
            tests.Check("An unrelated survivor cannot authorize deletion of the current backup",
                TestRun.FailsWith<IOException>(() => hashes.RetireBackup(backup, Native.Stat(backup).Id, live, survivor))
                && File.ReadAllBytes(backup).SequenceEqual(bytes));
        }
        string source = Path.Combine(root, "window"); File.WriteAllBytes(source, bytes);
        ReadOnlyMemory<byte> first, second;
        using (var reader = new LocalChunkReader())
        {
            var plan = new LocalReadPlan(source, 0, bytes.Length);
            first = await reader.Read(source, 0, 4096, default, plan);
            second = await reader.Read(source, 4096, 4096, default, plan);
            tests.Check("Adjacent read-only payloads share the same backing window without per-block copies", MemoryMarshal.TryGetArray(first, out var a) && MemoryMarshal.TryGetArray(second, out var b) && ReferenceEquals(a.Array, b.Array) && a.Offset + 4096 == b.Offset);
            reader.Clear();
        }
        GC.Collect(); GC.WaitForPendingFinalizers();
        tests.Check("Retained payloads remain valid after window eviction and reader disposal", first.Span.SequenceEqual(bytes.AsSpan(0, 4096)) && second.Span.SequenceEqual(bytes.AsSpan(4096, 4096)) && Exclusive(source));
        using (var reuse = new BlockReuse(new MemoryPolicy(() => 1L << 30)))
        {
            var chunks = Enumerable.Range(0, 17).Select(i => new Chunk { Size = 1, Md5 = Hashes.Digest([(byte)i]) }).ToArray();
            foreach (var item in chunks.Select((chunk, i) => (chunk, i)))
            {
                byte[] owner = new byte[4 * 1024 * 1024]; owner[0] = (byte)item.i;
                reuse.Remember(item.chunk, owner.AsMemory(0, 1));
            }
            tests.Check("Tiny slices are charged for their full backing arrays within the hot-cache budget",
                reuse.Hot(chunks[0], promote: true) == null && reuse.Hot(chunks[^1], promote: true)!.Value.Span[0] == 16);
        }
        using (var reuse = new BlockReuse(new MemoryPolicy(() => 1L << 30)))
        {
            byte[] owner = new byte[8 * 1024 * 1024];
            Chunk? firstChunk = null;
            for (int i = 0; i < 16; i++)
            {
                owner[i] = (byte)(128 + i);
                var chunk = new Chunk { Size = 1, Md5 = Hashes.Digest([owner[i]]) };
                firstChunk ??= chunk; reuse.Remember(chunk, owner.AsMemory(i, 1));
            }
            for (int i = 0; i < 14; i++)
            {
                byte[] other = new byte[4 * 1024 * 1024]; other[0] = (byte)i;
                reuse.Remember(new Chunk { Size = 1, Md5 = Hashes.Digest([other[0]]) }, other.AsMemory(0, 1));
            }
            tests.Check("Slices of one window count its backing storage once without evicting useful blocks", reuse.Hot(firstChunk!, promote: true)!.Value.Span[0] == 128);
        }
        string indexData = Path.Combine(root, "Targeted");
        string special = "quoted' OR 1=1 --";
        using (var index = new HashIndex(indexData)) { index.Put(special, digest, bytes.Length); index.Put("other", digest, 1); index.Save(); }
        using (var index = new HashIndex(indexData))
        {
            index.Prepare([special, "missing", special]);
            tests.Check("Exact batch lookups bind keys and retain missing and pending results", index.Get(special)?.Digest == digest && index.Get("missing") == null);
            index.Put("missing", digest, 7); index.Prepare(["missing"]);
            tests.Check("A batch cache miss cannot hide a later pending verification result", index.Get("missing")?.Size == 7);
        }
        string beforeIndex = Native.Stat(Path.Combine(indexData, "verification.db")).Fingerprint;
        using (var index = new HashIndex(indexData)) index.Prepare([special]);
        tests.Check("Read-only batches leave existing committed index records intact", TestDatabase.PhysicalHashes(Path.Combine(indexData, "verification.db"))[special] == digest && Native.Stat(Path.Combine(indexData, "verification.db")).Fingerprint == beforeIndex);
        return tests.Passed;
    }
    static bool Exclusive(string path)
    {
        try { using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException) { return false; }
    }
}
