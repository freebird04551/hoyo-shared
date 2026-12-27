internal static class CatalogBatchAndStreamTests
{
    public static async Task RunAsync(TestRun tests)
    {
        Entry[] metadata = [new() { Name = "目录/a'<>.blk", Size = 2, Md5 = "<>&\"", Chunks = [new() { Offset = 0, Size = 2, Md5 = "abc" }] }, new() { Name = "empty", Md5 = Hashes.Digest([]) }];
        var signatures = CatalogSignatures.Create(metadata, default);
        var reference = metadata.Select(entry => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { entry.Size, entry.Md5, Chunks = entry.Chunks.Select(chunk => new { chunk.Offset, chunk.Size, chunk.Md5 }) })))).ToArray();
        tests.Check("Streamed per-file signatures exactly retain the existing JSON digest format",
            Enumerable.Range(0, signatures.Count).Select(i => signatures[i]).SequenceEqual(reference));
        tests.Check("Packed signatures retain the exact catalog digest", signatures.Catalog == CatalogSignatures.Digest(
            metadata.Select((entry, i) => new { entry.Name, Signature = reference[i] })));
        tests.Check("Composite catalog signatures are deterministic", signatures.Catalog == CatalogSignatures.Create(metadata, default).Catalog);
        var renamed = CatalogSignatures.Create([metadata[0] with { Name = "other" }, metadata[1]], default);
        tests.Check("Renaming a source changes only its catalog identity", signatures.Catalog != renamed.Catalog && signatures.Files.SequenceEqual(renamed.Files));
        tests.Check("Catalog composition preserves source ordering", signatures.Catalog != CatalogSignatures.Create(metadata.Reverse().ToArray(), default).Catalog);
        foreach (var changed in new[] { metadata[0] with { Size = 3 }, metadata[0] with { Md5 = "different" }, metadata[0] with { Chunks = [metadata[0].Chunks[0] with { Offset = 1 }] } })
            tests.Check("Streamed catalog signatures include " + (changed.Size != 2 ? "file size" : changed.Md5 != metadata[0].Md5 ? "file digest" : "chunk layout"), signatures.Catalog != CatalogSignatures.Create([changed, metadata[1]], default).Catalog);
        tests.Check("Signature creation observes cancellation even for an empty catalog",
            TestRun.FailsWith<OperationCanceledException>(() => CatalogSignatures.Create([], new CancellationToken(true))));
        string root = tests.CreateDirectory("CatalogBatchAndStream");
        string data = Path.Combine(root, "Data"), database = Path.Combine(data, "resources.db");
        Entry BatchEntry(string name, int count) => new()
        {
            Name = name,
            Size = count * 4L,
            Md5 = new string('a', 32),
            Chunks = Enumerable.Range(0, count)
            .Select(i => new Chunk { Offset = i * 4L, Size = 4, Md5 = (i + 1).ToString("x32") }).ToList()
        };
        var manifest = new Manifest { Entries = [BatchEntry("quoted' OR 1=1 --", 63), BatchEntry("b", 64), BatchEntry("c", 65), BatchEntry("d", 129)] };
        foreach (var entry in manifest.Entries)
            File.WriteAllBytes(Path.Combine(root, entry.Name), new byte[entry.Size]);
        var db = new TestDatabase(database);
        using (var index = new ResourceIndex(data))
        {
            index.Add([], manifest, root, [], default);
            tests.Check("Batched inserts retain every row across full and partial batches and quoted names", db.Read("SELECT count(*) FROM blocks") == "321" && db.Read("SELECT count(*) FROM catalog_files") == "4");
            var found = new Dictionary<ChunkKey, List<LocalChunk>>();
            index.Add(found, manifest, root, [(65.ToString("x32"), 4)], default);
            tests.Check("Batched block rows retain their source names and offsets", found[(65.ToString("x32"), 4)].Count == 2 && found[(65.ToString("x32"), 4)].All(chunk => chunk.Offset == 256));
            var chunks = manifest.Entries[^1].Chunks;
            var keys = chunks.Select(c => c.Key).ToArray();
            found.Clear();
            index.Add(found, manifest, root, [.. keys, keys[0]], default);
            tests.Check("Wanted batches preserve the last partial row and ignore duplicates across batches",
                found.Count == keys.Length && found[keys[^1]].Single().Offset == 512 && found[keys[0]].Count == 4);
            using (var reuse = new BlockReuse())
            {
                reuse.Plan(keys.ToDictionary(key => key, key => key == keys[1] ? 2 : 1));
                reuse.Consumed(chunks[64]);
                reuse.Register("partial", [chunks[0], chunks[1]], verifying: true);
                tests.Check("Only verified blocks with another consumer need a resume location",
                    !reuse.HasCandidate(keys[0]) && reuse.HasCandidate(keys[1]));
                reuse.Register("first", chunks);
                reuse.Register("second", chunks);
                tests.Check("Batched registration skips consumed blocks and keeps the newest source first",
                    !reuse.Locations(chunks[64]).Any() && reuse.Locations(chunks[^1]).Select(c => c.Path).SequenceEqual(["second", "first"]));
                var last = chunks[^1];
                foreach (string path in new[] { "third", "fourth", "fifth", "third" }) reuse.Register(path, [last]);
                tests.Check("Repeated block locations promote existing paths and retain four peers",
                    reuse.Locations(last).Select(c => c.Path).SequenceEqual(["third", "fifth", "fourth", "second"]));
            }
            string fingerprint = Native.Stat(database).Fingerprint;
            index.Add([], manifest, root, [], default);
            tests.Check("Streamed signatures keep identical catalog updates free of database writes", Native.Stat(database).Fingerprint == fingerprint);
            string oldSignature = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest.Entries.Select(entry =>
                new { entry.Name, entry.Size, entry.Md5, Chunks = entry.Chunks.Select(chunk => new { chunk.Offset, chunk.Size, chunk.Md5 }) }))));
            db.Execute("UPDATE catalogs SET signature=$signature; CREATE TABLE audit(name TEXT); CREATE TRIGGER audit_insert AFTER INSERT ON blocks BEGIN INSERT INTO audit VALUES(new.name); END; CREATE TRIGGER audit_delete AFTER DELETE ON blocks BEGIN INSERT INTO audit VALUES(old.name); END", ("$signature", oldSignature));
            index.Add([], manifest, root, [], default);
            tests.Check("Changing catalog composition reuses existing per-file signatures without rewriting block rows", db.Read("SELECT count(*) FROM audit") == "0" && db.Read("SELECT signature FROM catalogs") == CatalogSignatures.Create(manifest.Entries, default).Catalog);
            string before = db.Read("SELECT signature FROM catalogs");
            db.Execute("CREATE TRIGGER fail_later_batch BEFORE INSERT ON blocks WHEN new.name='failure' AND new.offset=256 BEGIN SELECT RAISE(ABORT,'fixture'); END");
            bool failed = TestRun.FailsWith<SqliteException>(() =>
                index.Add([], manifest with { Entries = manifest.Entries.Append(BatchEntry("failure", 130)).ToList() }, root, [], default));
            tests.Check("A later SQL batch failure rolls back earlier batches and all catalog signatures", failed && db.Read("SELECT count(*) FROM blocks") == "321" && db.Read("SELECT count(*) FROM catalog_files") == "4" && db.Read("SELECT signature FROM catalogs") == before);
            var renamedBatch = manifest with { Entries = [manifest.Entries[1] with { Name = "B" }, manifest.Entries[3]] };
            index.Add([], renamedBatch, root, [], default);
            tests.Check("Case-only renames and removed files leave only the selected index rows",
                db.Read("SELECT count(*) FROM blocks") == "193" && db.Read("SELECT count(*) FROM blocks WHERE name='B'") == "64");
            tests.Check("An ambiguous case-insensitive catalog leaves the last valid index intact",
                TestRun.FailsWith<InvalidDataException>(() => index.Add([], renamedBatch with { Entries = [.. renamedBatch.Entries, manifest.Entries[1]] }, root, [], default))
                && db.Read("SELECT count(*) FROM blocks") == "193");
        }

        var bytes = FixtureBytes.Seeded(1320, 4 * BlockPipeline.PageSize);
        var chunk = new Chunk { Size = bytes.Length, Md5 = Hashes.Digest(bytes) };
        var io = new IoScheduler();
        using (var source = new OverlapSource(bytes))
        using (var output = new MemoryStream())
        {
            var release = TestRun.Signal();
            var flow = BlockPipeline.Copy(source, chunk, async (offset, page, token) =>
            {
                if (offset == 0)
                { source.Writing.TrySetResult(); await release.Task; }
                await output.WriteAsync(page, token);
            }, io, default);
            bool overlapped = false;
            try
            {
                await source.SecondRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
                overlapped = !flow.IsCompleted && source.Position <= 2L * BlockPipeline.PageSize;
            }
            finally { release.TrySetResult(); await flow; }
            tests.Check("Reads overlap a blocked destination without exceeding the two-page raw buffer bound", overlapped && output.Matches(bytes));
        }
        using (var compressor = new Compressor())
        {
            byte[] zeros = new byte[4 * BlockPipeline.PageSize];
            foreach (byte[] raw in new[] { bytes[..(BlockPipeline.PageSize + 123)], zeros })
            {
                byte[] encoded = compressor.Wrap(raw).ToArray();
                var expected = new Chunk { Size = raw.Length, Md5 = Hashes.Digest(raw) };
                using var source = new MemoryStream(encoded, false);
                using var output = new MemoryStream();
                await BlockPipeline.Decode(source, true, expected, (_, page, token) => output.WriteAsync(page, token).AsTask(), io, default);
                tests.Check("Bounded streaming decode retains " + (raw[0] == 0 ? "high compression" : "fragmented output") + " content and its partial final page", output.Matches(raw));
                foreach (byte[] invalid in new[] { encoded[..^1], encoded.Concat(new byte[] { 1, 2, 3 }).ToArray() })
                {
                    using var broken = new MemoryStream(invalid, false);
                    bool rejected = await TestRun.FailsWithAsync(
                        () => BlockPipeline.Decode(broken, true, expected, (_, _, _) => Task.CompletedTask, io, default),
                        error => error is InvalidDataException or EndOfStreamException);
                    tests.Check("Compressed pipeline rejects " + (invalid.Length < encoded.Length ? "a truncated frame" : "an invalid trailing frame") + " at output size " + raw.Length, rejected);
                }
            }
            byte[] encodedEmpty = compressor.Wrap(Array.Empty<byte>()).ToArray();
            using (var source = new MemoryStream(encodedEmpty, false))
            {
                int writes = 0;
                await BlockPipeline.Decode(source, true, new() { Md5 = Hashes.Digest([]) }, (_, _, _) => { writes++; return Task.CompletedTask; }, io, default);
                tests.Check("An empty compressed frame is validated without destination writes", writes == 0);
            }
            byte[] frames = [.. compressor.Wrap(bytes.AsSpan(0, BlockPipeline.PageSize)),
                .. compressor.Wrap(bytes.AsSpan(BlockPipeline.PageSize, BlockPipeline.PageSize))];
            using (var source = new MemoryStream(frames, false))
            using (var output = new MemoryStream())
            {
                var expected = bytes.AsMemory(0, 2 * BlockPipeline.PageSize);
                await BlockPipeline.Decode(source, true, new() { Size = expected.Length, Md5 = Hashes.DigestMemory(expected) },
                    (_, page, token) => output.WriteAsync(page, token).AsTask(), io, default);
                tests.Check("Streaming decode retains concatenated compressed frames", output.Matches(expected.Span));
            }
            int lanes = Math.Clamp(Environment.ProcessorCount, 1, 8);
            var entered = Enumerable.Range(0, lanes).Select(_ => TestRun.Signal()).ToArray();
            var release = TestRun.Signal();
            byte[] encodedZeros = compressor.Wrap(zeros).ToArray();
            var zeroChunk = TestFixtures.ChunkAt(zeros, 0, zeros.Length);
            var flows = entered.Select(async signal =>
            {
                using var source = new WaitingSource(encodedZeros, signal, release);
                await BlockPipeline.Decode(source, true, zeroChunk, (_, _, _) => Task.CompletedTask, io, default);
            }).ToArray();
            bool independent = false;
            try
            {
                await Task.WhenAll(entered.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
                independent = await io.Decode(() => Task.FromResult(42), default, 1).WaitAsync(TimeSpan.FromSeconds(5)) == 42;
            }
            finally { release.TrySetResult(); await Task.WhenAll(flows); }
            tests.Check("Blocked compressed input never holds CPU decode permits", independent);
        }
        using (var cancel = new CancellationTokenSource())
        using (var source = new LateReadStream())
        {
            int writes = 0;
            var flow = BlockPipeline.Copy(source, chunk, (_, _, _) => { writes++; return Task.CompletedTask; }, io, cancel.Token);
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Task.Delay(30);
            bool waiting = !flow.IsCompleted;
            source.Release.TrySetResult();
            bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(
                () => flow.WaitAsync(TimeSpan.FromSeconds(5)));
            tests.Check("Cancellation retains page ownership until an uncooperative input has stopped", waiting && stopped && writes == 0);
        }
        using (var source = new OverlapSource(bytes[..BlockPipeline.PageSize]))
        {
            var release = TestRun.Signal();
            var failure = new IOException("fixture destination failure");
            var flow = BlockPipeline.Copy(source, new() { Size = BlockPipeline.PageSize, Md5 = new string('0', 32) }, async (_, _, _) =>
            { source.Writing.TrySetResult(); await release.Task; throw failure; }, io, default);
            bool drained;
            try
            { await source.SecondRead.Task.WaitAsync(TimeSpan.FromSeconds(5)); await Task.Delay(30); drained = !flow.IsCompleted; }
            finally { release.TrySetResult(); }
            bool terminal = await TestRun.FailsWithAsync(() => flow.WaitAsync(TimeSpan.FromSeconds(5)),
                error => error is BlockWriteFailure && ReferenceEquals(error.InnerException, failure));
            tests.Check("Destination failures remain terminal and drain the writer even when an upstream digest also fails", drained && terminal);
        }
    }
    sealed class OverlapSource(byte[] bytes) : MemoryStream(bytes, false)
    {
        public readonly TaskCompletionSource Writing = TestRun.Signal(), SecondRead = TestRun.Signal();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { if (Position >= BlockPipeline.PageSize) { await Writing.Task.WaitAsync(token); SecondRead.TrySetResult(); } return await base.ReadAsync(buffer, token); }
    }
    sealed class WaitingSource(byte[] bytes, TaskCompletionSource entered, TaskCompletionSource release) : MemoryStream(bytes, false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { entered.TrySetResult(); await release.Task.WaitAsync(token); return await base.ReadAsync(buffer, token); }
    }
}
