using System.Runtime.InteropServices;

internal static class BatchedVerificationTests
{
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.CreateDirectory("BatchedVerification");
        var bytes = FixtureBytes.Seeded(919, 65536);
        string digest = Hashes.Digest(bytes);
        var entries = Enumerable.Range(0, 8).Select(i => new Entry { Name = "file" + i, Size = bytes.Length, Md5 = digest }).ToArray();
        foreach (var entry in entries) File.WriteAllBytes(Path.Combine(root, entry.Name), bytes);
        bool AllClosed() => entries.All(entry => TestFixtures.CanOpenExclusively(Path.Combine(root, entry.Name)));
        static VerificationScan Scanner(Hashes hashes, bool seeks = false) => new(hashes, new(_ => ("fixture", seeks)), new(_ => { }));
        foreach (bool seeks in new[] { true, false })
        {
            var gate = new Lock();
            int active = 0, peak = 0, reads = 0;
            using var hashes = new Hashes(Path.Combine(root, seeks ? "HDD" : "SSD"), progress: (_, read) =>
            {
                if (read == 0)
                {
                    lock (gate) { reads++; peak = Math.Max(peak, ++active); }
                    Thread.Sleep(30);
                }
                if (read == bytes.Length) lock (gate) active--;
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
        using (var hashes = new Hashes(Path.Combine(root, "SSD")))
        {
            using (var metrics = OperationMetrics.Start())
            {
                var result = await Scanner(hashes).Run(root, entries, "完整校验", true, false, default);
                tests.Check("Full verification batches existing rows but hashes every byte",
                    result.All(ok => ok) && metrics.HashBytes == entries.Length * bytes.Length && metrics.SqlReads < entries.Length);
            }
        }
        using (var cancel = new CancellationTokenSource())
        using (var hashes = new Hashes(Path.Combine(root, "Cancel"), progress: (_, read) => { if (read > 0) cancel.Cancel(); }))
        {
            var scanner = Scanner(hashes);
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => scanner.Run(root, entries, "核对", true, false, cancel.Token));
            tests.Check("Cancelling a parallel scan drains readers and releases every prefetched guard", stopped && AllClosed());
        }
        using (var cancel = new CancellationTokenSource())
        using (var hashes = new Hashes(Path.Combine(root, "SSD")))
        {
            var scanner = new VerificationScan(hashes, new(), new(text => { if (text.Contains("100.0%")) cancel.Cancel(); }));
            tests.Check("Cancellation on the last cache hit stops verification and releases all guards",
                await TestRun.FailsWithAsync<OperationCanceledException>(() => scanner.Run(root, entries, "核对", false, false, cancel.Token)) && AllClosed());
        }
        using (var hashes = new Hashes(Path.Combine(root, "BadBatch")))
        {
            var scanner = Scanner(hashes);
            var batch = Enumerable.Range(0, VerificationScan.BatchSize).Select(i => entries[i % entries.Length] with { }).ToArray();
            batch[^1] = entries[0] with { Name = "../escape" };
            bool failed = await TestRun.FailsWithAsync<IOException>(() => scanner.Run(root, batch, "核对", false, false, default));
            tests.Check("Parallel metadata failures preserve the original error and release every reader", failed && AllClosed());
            batch[1] = new Entry { Name = "missing", Size = 1 };
            var incomplete = await scanner.Run(root, batch, "核对", false, true, default);
            (batch[1], batch[^1]) = (batch[^1], batch[1]);
            tests.Check("Update preflight honors the first missing file or error in manifest order",
                incomplete.All(ok => !ok) && await TestRun.FailsWithAsync<IOException>(() => scanner.Run(root, batch, "核对", false, true, default))
                && AllClosed());
        }
        using (var hashes = new Hashes(Path.Combine(root, "Absent")))
        {
            var absent = Enumerable.Range(0, VerificationScan.BatchSize).Select(i => entries[0] with { Name = "absent" + i }).ToArray();
            using (var metrics = OperationMetrics.Start())
            {
                var result = await Scanner(hashes).Run(root, absent, "核对", false, true, default);
                tests.Check("SSD preflight stops issuing opens after a missing file", result.All(ok => !ok)
                    && metrics.NativeOpens is > 0 and < VerificationScan.BatchSize && metrics.HashBytes == 0);
            }
        }
        string replaced = Path.Combine(root, entries[1].Name), saved = replaced + ".saved";
        bool injected = false;
        using (var hashes = new Hashes(Path.Combine(root, "Swap"), progress: (entry, read) =>
        {
            if (!injected && entry.Name == entries[0].Name && read == 0)
            { injected = true; File.Move(replaced, saved); File.WriteAllBytes(replaced, bytes); }
        }))
        {
            var scanner = Scanner(hashes, seeks: true);
            bool rejected = await TestRun.FailsWithAsync<IOException>(() => scanner.Run(root, entries, "核对", true, false, default));
            tests.Check("A source name replaced after batch prefetch cannot reuse its old guarded identity", rejected && injected
                && AllClosed());
        }
        using (var hashes = new Hashes(Path.Combine(root, "Mixed")))
        {
            var mixed = entries.Concat([new Entry { Name = "missing", Size = 1, Md5 = Hashes.Digest([1]) }, entries[0] with { Name = "file0", Md5 = new string('0', 32) }]).ToArray();
            var result = await Scanner(hashes).Run(root, mixed, "核对", false, false, default);
            tests.Check("Batched checks retain manifest order for missing and corrupt files", result.Take(8).All(x => x) && !result[8] && !result[9]);
        }
        int unnecessaryReads = 0;
        using (var hashes = new Hashes(Path.Combine(root, "Incomplete"), progress: (_, _) => unnecessaryReads++))
        {
            var result = await Scanner(hashes).Run(root, [entries[0], new Entry { Name = "missing", Size = 1 }], "核对", false, true, default);
            tests.Check("Known incomplete clients enter repair without hashing other prefetched files", result.Any(ok => !ok) && unnecessaryReads == 0
                && TestFixtures.CanOpenExclusively(Path.Combine(root, entries[0].Name)));
        }
        string pool = Path.Combine(root, "pool"), cn = Path.Combine(root, "cn"), global = Path.Combine(root, "global");
        File.WriteAllBytes(pool, bytes); Native.Link(pool, cn); Native.Link(pool, global);
        int linkReads = 0;
        using (var hashes = new Hashes(Path.Combine(root, "Aliases"), progress: (_, read) => { if (read == 0) linkReads++; }))
        {
            var names = new[] { entries[0] with { Name = "cn" }, entries[0] with { Name = "global" } };
            var result = await Scanner(hashes, seeks: true).Run(root, names, "核对", false, false, default);
            tests.Check("A queued alias can reuse the first read after two batch cache misses", result.All(ok => ok) && linkReads == 1);
        }
        using (var hashes = new Hashes(Path.Combine(root, "Aliases")))
        using (var metrics = OperationMetrics.Start())
        {
            var scan = Scanner(hashes);
            async Task<bool> Full(string name, string expected) =>
                (await scan.Run(root, [entries[0] with { Name = name, Md5 = expected }], "完整校验", true, false, default, reuseFullReads: true))[0];
            tests.Check("A new full scan ignores the previous run's persisted digest", await Full("cn", digest) && metrics.HashBytes == bytes.Length);
            tests.Check("A hardlink still checks each client's own manifest",
                !await Full("global", new string('0', 32)) && metrics.HashBytes + metrics.AliasBytes == 2 * bytes.Length);
            using (var handle = Native.TryOpenReadFile(pool)!)
                tests.Check("A stable file USN allows one content read across both clients",
                    Native.FileUsn(handle)?.Usn is not > 0 || metrics.AliasBytes == bytes.Length);
            var modified = new byte[bytes.Length];
            File.WriteAllBytes(pool, modified);
            tests.Check("An equal-size edit between clients invalidates the full read", await Full("global", Hashes.Digest(modified)));
            File.WriteAllBytes(pool, bytes);
        }
        using (var hashes = new Hashes(Path.Combine(root, "Shared")))
        {
            string fingerprint = Native.Stat(pool).Fingerprint;
            tests.Check("One query preserves hardlink allocation and identity", Native.TryStat(cn, true) == Native.Stat(pool));
            bool AlreadyShared(string path, string[] clients, Entry entry)
            {
                using var verified = hashes.VerifyForPublish(path, entry);
                return verified != null && verified.HasLinks(clients);
            }
            tests.Check("Lightweight identity matches the allocation-aware fingerprint", Native.TryStamp(pool)?.Fingerprint == fingerprint);
            using (var held = Native.TryOpenReadFile(pool)!)
            {
                var stamp = Native.Stamp(held);
                tests.Check("Batched handle metadata matches the full stamp and hardlink identity",
                    Native.ScanStamp(held) == (stamp, 3u) && Native.SharedStamp(pool) == stamp.ContentStamp
                    && Native.ContentStamp(cn, confirmPath: true) == stamp.ContentStamp);
                var content = stamp.ContentStamp;
                tests.Check("Guarded names match the full volume, file ID, length and timestamp",
                    Native.StillNamed(cn, content) && !Native.StillNamed(cn, content with { Length = content.Length + 1 })
                    && !Native.StillNamed(cn, content with { LastWrite = content.LastWrite + 1 })
                    && !Native.StillNamed(cn, content with { Identity = stamp.Identity with { High = stamp.Identity.High ^ 1 } })
                    && !Native.StillNamed(cn, content with { Identity = stamp.Identity with { Volume = stamp.Identity.Volume ^ 1 } }));
                tests.Check("Final verification preserves hard link counts and cache fingerprints",
                    Native.LinkedStamp(cn) is { Links: 3 } file && file.Stamp.Fingerprint == fingerprint);
            }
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
                return index.Get(probe.Key ?? Native.Stamp(handle).Fingerprint, cacheOnly: true) is { } known && known.ReadUsn == probe.ReadUsn;
            }
            hashes.LinkVerified(live, backup, entries[0]);
            tests.Check("Publishing a hard link keeps the final journal evidence", CurrentEvidence());
            tests.Check("An unchanged staged file is verified before the original is retired", hashes.Matches(live, entries[0]));
            hashes.Save();
            Native.DeleteName(backup, Native.Stat(backup).Id);
            tests.Check("Removing a link leaves the content valid", hashes.Matches(live, entries[0]));
            var stamp = File.GetLastWriteTimeUtc(live);
            File.WriteAllBytes(live, new byte[bytes.Length]);
            File.SetLastWriteTimeUtc(live, stamp);
            tests.Check("Same-length edits invalidate the digest after unlink", !hashes.Matches(live, entries[0]));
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
        tests.Check("Retained payloads remain valid after window eviction and reader disposal", first.Span.SequenceEqual(bytes.AsSpan(0, 4096))
            && second.Span.SequenceEqual(bytes.AsSpan(4096, 4096)) && TestFixtures.CanOpenExclusively(source));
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
        string special = "中文' OR 1=1 --";
        using (var index = new HashIndex(indexData)) { index.Put(special, digest, bytes.Length); index.Put("other", digest, 1); index.Save(); }
        using (var index = new HashIndex(indexData))
        {
            index.Prepare([special, "missing", .. Enumerable.Repeat(special, VerificationScan.BatchSize), "other"]);
            tests.Check("Exact batch lookups bind keys and retain missing and pending results",
                index.Get(special, cacheOnly: true)?.Digest == digest && index.Get(special)?.Digest == digest
                && index.Get("missing") == null && index.Get("other")?.Size == 1);
            index.Put("missing", digest, 7); index.Prepare(["missing"]);
            tests.Check("A batch cache miss cannot hide a later pending verification result", index.Get("missing")?.Size == 7);
        }
        string database = Path.Combine(indexData, WorkspaceLayout.VerificationIndex);
        string beforeIndex = Native.Stat(database).Fingerprint;
        using (var index = new HashIndex(indexData))
        {
            index.Prepare(["absent", special]);
            index.Prepare(["other", "absent2"]);
            index.Prepare(["absent3"]);
            tests.Check("Reused batch parameters and a shorter tail preserve exact results",
                index.Get(special, cacheOnly: true)?.Size == bytes.Length && index.Get("other", cacheOnly: true)?.Size == 1 && index.Get("absent3") == null);
        }
        tests.Check("Read-only batches leave existing committed index records intact",
            TestDatabase.PhysicalHashes(database)[special] == digest && Native.Stat(database).Fingerprint == beforeIndex);
    }
}
