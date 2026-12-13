using System.Runtime.InteropServices;
using HoYoShared.Core;

internal static class BatchedVerificationTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok) { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(temporaryRoot, "BatchedVerification"); Directory.CreateDirectory(root);
        byte[] bytes = new byte[65536]; new Random(919).NextBytes(bytes);
        var entries = Enumerable.Range(0, 8).Select(i => new Entry { Name = "file" + i, Size = bytes.Length, Md5 = Hashes.Digest(bytes) }).ToArray();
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
            Test(seeks ? "Seek-heavy verification keeps content reads serial" : "SSD verification overlaps bounded reads and hashes", result.All(x => x) && active == 0 && (seeks ? peak == 1 : peak is >= 2 and <= 8));
            int before = reads;
            result = await scanner.Run(root, entries, "核对", false, false, default);
            Test("A batched verification reuses exact cached identities without reading content", result.All(x => x) && reads == before);
            await scanner.Run(root, entries, "完整校验", true, false, default);
            Test("Forced batched verification still reads every file", reads == before + entries.Length && messages.Last().Contains("100.0%"));
        }
        using (var cancel = new CancellationTokenSource())
        using (var hashes = new Hashes(Path.Combine(root, "Cancel"), progress: (_, read) => { if (read > 0) cancel.Cancel(); }))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", false)), new(_ => { }));
            bool stopped = false;
            try { await scanner.Run(root, entries, "核对", true, false, cancel.Token); } catch (OperationCanceledException) { stopped = true; }
            bool closed = entries.All(entry => Exclusive(Path.Combine(root, entry.Name)));
            Test("Cancelling a parallel scan drains readers and releases every prefetched guard", stopped && closed);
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
            bool rejected = false;
            try { await scanner.Run(root, entries, "核对", true, false, default); } catch (IOException) { rejected = true; }
            Test("A source name replaced after batch prefetch cannot reuse its old guarded identity", rejected && injected && entries.All(entry => Exclusive(Path.Combine(root, entry.Name))));
        }
        using (var hashes = new Hashes(Path.Combine(root, "Mixed")))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", false)), new(_ => { }));
            var mixed = entries.Concat([new Entry { Name = "missing", Size = 1, Md5 = Hashes.Digest([1]) }, entries[0] with { Name = "file0", Md5 = new string('0', 32) }]).ToArray();
            var result = await scanner.Run(root, mixed, "核对", false, false, default);
            Test("Batched checks retain manifest order for missing and corrupt files", result.Take(8).All(x => x) && !result[8] && !result[9]);
        }
        int unnecessaryReads = 0;
        using (var hashes = new Hashes(Path.Combine(root, "Incomplete"), progress: (_, _) => unnecessaryReads++))
        {
            var scanner = new VerificationScan(hashes, new(_ => ("fixture", false)), new(_ => { }));
            var result = await scanner.Run(root, [entries[0], new Entry { Name = "missing", Size = 1 }], "核对", false, true, default);
            Test("Known incomplete clients enter repair without hashing other prefetched files", result.Any(ok => !ok) && unnecessaryReads == 0 && Exclusive(Path.Combine(root, entries[0].Name)));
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
            Test("Lightweight identity matches the allocation-aware fingerprint", Native.TryStamp(pool)?.Fingerprint == fingerprint);
            Test("Correct sharing is recognized without replacing any names", AlreadyShared(pool, [cn, global], entries[0]) && Native.Stat(pool).Fingerprint == fingerprint && Native.Stat(cn).Links == 3);
            Native.DeleteName(global); File.WriteAllBytes(global, bytes);
            Test("An equal but independent client file still requires sharing work", !AlreadyShared(pool, [cn, global], entries[0]) && Native.Stat(global).Id != Native.Stat(pool).Id);
            Native.Link(pool, global); File.WriteAllBytes(pool, new byte[bytes.Length]);
            Test("Common identity never substitutes for a valid resource checksum", !AlreadyShared(pool, [cn, global], entries[0]));
            Test("A missing shared object falls back to normal preparation", !AlreadyShared(Path.Combine(root, "absent"), [cn, global], entries[0]));
        }
        string source = Path.Combine(root, "window"); File.WriteAllBytes(source, bytes);
        ReadOnlyMemory<byte> first, second;
        using (var reader = new LocalChunkReader())
        {
            var plan = new LocalReadPlan(source, 0, bytes.Length);
            first = await reader.Read(source, 0, 4096, default, plan);
            second = await reader.Read(source, 4096, 4096, default, plan);
            Test("Adjacent read-only payloads share the same backing window without per-block copies", MemoryMarshal.TryGetArray(first, out var a) && MemoryMarshal.TryGetArray(second, out var b) && ReferenceEquals(a.Array, b.Array) && a.Offset + 4096 == b.Offset);
            reader.Clear();
        }
        GC.Collect(); GC.WaitForPendingFinalizers();
        Test("Retained payloads remain valid after window eviction and reader disposal", first.Span.SequenceEqual(bytes.AsSpan(0, 4096)) && second.Span.SequenceEqual(bytes.AsSpan(4096, 4096)) && Exclusive(source));
        using (var reuse = new BlockReuse(new MemoryPolicy(() => 1L << 30)))
        {
            var chunks = Enumerable.Range(0, 17).Select(i => new Chunk { Size = 1, Md5 = Hashes.Digest([(byte)i]) }).ToArray();
            foreach (var item in chunks.Select((chunk, i) => (chunk, i)))
            {
                byte[] owner = new byte[4 * 1024 * 1024]; owner[0] = (byte)item.i;
                reuse.Remember(item.chunk, owner.AsMemory(0, 1));
            }
            Test("Tiny slices are charged for their full backing arrays within the hot-cache budget", await reuse.Read(chunks[0], default) == null && (await reuse.Read(chunks[^1], default))!.Value.Span[0] == 16);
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
            Test("Slices of one window count its backing storage once without evicting useful blocks", (await reuse.Read(firstChunk!, default))!.Value.Span[0] == 128);
        }
        string indexData = Path.Combine(root, "Targeted");
        string special = "quoted' OR 1=1 --", digest = Hashes.Digest(bytes);
        using (var index = new HashIndex(indexData)) { index.Put(special, digest, bytes.Length); index.Put("other", digest, 1); index.Save(); }
        using (var index = new HashIndex(indexData))
        {
            index.Prepare([special, "missing", special]);
            Test("Exact batch lookups bind keys and retain missing and pending results", index.Get(special)?.Digest == digest && index.Get("missing") == null);
            index.Put("missing", digest, 7); index.Prepare(["missing"]);
            Test("A batch cache miss cannot hide a later pending verification result", index.Get("missing")?.Size == 7);
        }
        string beforeIndex = Native.Stat(Path.Combine(indexData, "verification.db")).Fingerprint;
        using (var index = new HashIndex(indexData)) index.Prepare([special]);
        Test("Read-only batches leave existing committed index records intact", PhysicalHashes.Read(Path.Combine(indexData, "verification.db"))[special] == digest && Native.Stat(Path.Combine(indexData, "verification.db")).Fingerprint == beforeIndex);
        return passed;
    }
    static bool Exclusive(string path)
    {
        try { using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
        catch (IOException) { return false; }
    }
}
