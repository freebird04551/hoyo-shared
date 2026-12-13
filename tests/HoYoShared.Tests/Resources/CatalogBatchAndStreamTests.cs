using System.Security.Cryptography;
using System.Text.Json;
using HoYoShared.Core;
using Microsoft.Data.Sqlite;
using ZstdSharp;

internal static class CatalogBatchAndStreamTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok)
        { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        Entry[] metadata = [new() { Name = "目录/a'<>.blk", Size = 2, Md5 = "<>&\"", Chunks = [new() { Offset = 0, Size = 2, Md5 = "abc" }] }, new() { Name = "empty", Md5 = Hashes.Digest([]) }];
        var signatures = CatalogSignatures.Create(metadata, default);
        var reference = metadata.Select(entry => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { entry.Size, entry.Md5, Chunks = entry.Chunks.Select(chunk => new { chunk.Offset, chunk.Size, chunk.Md5 }) })))).ToArray();
        Test("Streamed per-file signatures exactly retain the existing JSON digest format", signatures.Files.SequenceEqual(reference));
        Test("Composite catalog signatures are deterministic", signatures.Catalog == CatalogSignatures.Create(metadata, default).Catalog);
        Test("Renaming a source changes only its catalog identity", signatures.Catalog != CatalogSignatures.Create([metadata[0] with { Name = "other" }, metadata[1]], default).Catalog
            && signatures.Files.SequenceEqual(CatalogSignatures.Create([metadata[0] with { Name = "other" }, metadata[1]], default).Files));
        Test("Catalog composition preserves source ordering", signatures.Catalog != CatalogSignatures.Create(metadata.Reverse().ToArray(), default).Catalog);
        foreach (var changed in new[] { metadata[0] with { Size = 3 }, metadata[0] with { Md5 = "different" }, metadata[0] with { Chunks = [metadata[0].Chunks[0] with { Offset = 1 }] } })
            Test("Streamed catalog signatures include " + (changed.Size != 2 ? "file size" : changed.Md5 != metadata[0].Md5 ? "file digest" : "chunk layout"), signatures.Catalog != CatalogSignatures.Create([changed, metadata[1]], default).Catalog);
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            bool stopped = false;
            try
            { CatalogSignatures.Create([], cancel.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Test("Signature creation observes cancellation even for an empty catalog", stopped);
        }
        string root = Path.Combine(temporaryRoot, "CatalogBatchAndStream");
        Directory.CreateDirectory(root);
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
        string Read(string sql)
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
        }
        using (var index = new ResourceIndex(data))
        {
            index.Add([], manifest, root, [], default);
            Test("Batched inserts retain every row across full and partial batches and quoted names", Read("SELECT count(*) FROM blocks") == "321" && Read("SELECT count(*) FROM catalog_files") == "4");
            var found = new Dictionary<(string, int), List<LocalChunk>>();
            index.Add(found, manifest, root, [(65.ToString("x32"), 4)], default);
            Test("Batched block rows retain their source names and offsets", found[(65.ToString("x32"), 4)].Count == 2 && found[(65.ToString("x32"), 4)].All(chunk => chunk.Offset == 256));
            string fingerprint = Native.Stat(database).Fingerprint;
            index.Add([], manifest, root, [], default);
            Test("Streamed signatures keep identical catalog updates free of database writes", Native.Stat(database).Fingerprint == fingerprint);
            string oldSignature = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest.Entries.Select(entry =>
                new { entry.Name, entry.Size, entry.Md5, Chunks = entry.Chunks.Select(chunk => new { chunk.Offset, chunk.Size, chunk.Md5 }) }))));
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE catalogs SET signature=$signature; CREATE TABLE audit(name TEXT); CREATE TRIGGER audit_insert AFTER INSERT ON blocks BEGIN INSERT INTO audit VALUES(new.name); END; CREATE TRIGGER audit_delete AFTER DELETE ON blocks BEGIN INSERT INTO audit VALUES(old.name); END";
                command.Parameters.AddWithValue("$signature", oldSignature);
                command.ExecuteNonQuery();
            }
            index.Add([], manifest, root, [], default);
            Test("Changing catalog composition reuses existing per-file signatures without rewriting block rows", Read("SELECT count(*) FROM audit") == "0" && Read("SELECT signature FROM catalogs") == CatalogSignatures.Create(manifest.Entries, default).Catalog);
            string before = Read("SELECT signature FROM catalogs");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TRIGGER fail_later_batch BEFORE INSERT ON blocks WHEN new.name='failure' AND new.offset=256 BEGIN SELECT RAISE(ABORT,'fixture'); END";
                command.ExecuteNonQuery();
            }
            bool failed = false;
            try
            { index.Add([], manifest with { Entries = manifest.Entries.Append(BatchEntry("failure", 130)).ToList() }, root, [], default); }
            catch (SqliteException) { failed = true; }
            Test("A later SQL batch failure rolls back earlier batches and all catalog signatures", failed && Read("SELECT count(*) FROM blocks") == "321" && Read("SELECT count(*) FROM catalog_files") == "4" && Read("SELECT signature FROM catalogs") == before);
        }

        byte[] bytes = new byte[4 * BlockPipeline.PageSize];
        new Random(1320).NextBytes(bytes);
        var chunk = new Chunk { Size = bytes.Length, Md5 = Hashes.Digest(bytes) };
        var io = new IoScheduler();
        using (var source = new OverlapSource(bytes))
        using (var output = new MemoryStream())
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            Test("Reads overlap a blocked destination without exceeding the two-page raw buffer bound", overlapped && output.ToArray().SequenceEqual(bytes));
        }
        using (var compressor = new Compressor())
        {
            foreach (byte[] raw in new[] { bytes[..(BlockPipeline.PageSize + 123)], new byte[4 * BlockPipeline.PageSize] })
            {
                byte[] encoded = compressor.Wrap(raw).ToArray();
                var expected = new Chunk { Size = raw.Length, Md5 = Hashes.Digest(raw) };
                using var source = new MemoryStream(encoded, false);
                using var output = new MemoryStream();
                await BlockPipeline.Decode(source, true, expected, (_, page, token) => output.WriteAsync(page, token).AsTask(), io, default);
                Test("Bounded streaming decode retains " + (raw[0] == 0 ? "high compression" : "fragmented output") + " content and its partial final page", output.ToArray().SequenceEqual(raw));
                foreach (byte[] invalid in new[] { encoded[..^1], encoded.Concat(new byte[] { 1, 2, 3 }).ToArray() })
                {
                    bool rejected = false;
                    using var broken = new MemoryStream(invalid, false);
                    try
                    { await BlockPipeline.Decode(broken, true, expected, (_, _, _) => Task.CompletedTask, io, default); }
                    catch (Exception error) when (error is InvalidDataException or EndOfStreamException) { rejected = true; }
                    Test("Compressed pipeline rejects " + (invalid.Length < encoded.Length ? "a truncated frame" : "an invalid trailing frame") + " at output size " + raw.Length, rejected);
                }
            }
            byte[] encodedEmpty = compressor.Wrap(Array.Empty<byte>()).ToArray();
            using (var source = new MemoryStream(encodedEmpty, false))
            {
                int writes = 0;
                await BlockPipeline.Decode(source, true, new() { Md5 = Hashes.Digest([]) }, (_, _, _) => { writes++; return Task.CompletedTask; }, io, default);
                Test("An empty compressed frame is validated without destination writes", writes == 0);
            }
            byte[] frames = compressor.Wrap(bytes.AsSpan(0, BlockPipeline.PageSize)).ToArray()
                .Concat(compressor.Wrap(bytes.AsSpan(BlockPipeline.PageSize, BlockPipeline.PageSize)).ToArray()).ToArray();
            using (var source = new MemoryStream(frames, false))
            using (var output = new MemoryStream())
            {
                await BlockPipeline.Decode(source, true, new() { Size = 2 * BlockPipeline.PageSize, Md5 = Hashes.Digest(bytes[..(2 * BlockPipeline.PageSize)]) }, (_, page, token) => output.WriteAsync(page, token).AsTask(), io, default);
                Test("Streaming decode retains concatenated compressed frames", output.ToArray().SequenceEqual(bytes[..(2 * BlockPipeline.PageSize)]));
            }
            int lanes = Math.Clamp(Environment.ProcessorCount, 1, 8);
            var entered = Enumerable.Range(0, lanes).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[] encodedZeros = compressor.Wrap(new byte[4 * BlockPipeline.PageSize]).ToArray();
            var flows = entered.Select(async signal =>
            {
                using var source = new WaitingSource(encodedZeros, signal, release);
                await BlockPipeline.Decode(source, true, new() { Size = 4 * BlockPipeline.PageSize, Md5 = Hashes.Digest(new byte[4 * BlockPipeline.PageSize]) }, (_, _, _) => Task.CompletedTask, io, default);
            }).ToArray();
            bool independent = false;
            try
            {
                await Task.WhenAll(entered.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
                independent = await io.Decode(() => Task.FromResult(42), default, 1).WaitAsync(TimeSpan.FromSeconds(5)) == 42;
            }
            finally { release.TrySetResult(); await Task.WhenAll(flows); }
            Test("Blocked compressed input never holds CPU decode permits", independent);
        }
        using (var cancel = new CancellationTokenSource())
        using (var source = new LateSource())
        {
            int writes = 0;
            var flow = BlockPipeline.Copy(source, chunk, (_, _, _) => { writes++; return Task.CompletedTask; }, io, cancel.Token);
            await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Task.Delay(30);
            bool waiting = !flow.IsCompleted;
            source.Release.TrySetResult();
            bool stopped = false;
            try
            { await flow.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { stopped = true; }
            Test("Cancellation retains page ownership until an uncooperative input has stopped", waiting && stopped && writes == 0);
        }
        using (var source = new EndGateSource(bytes[..BlockPipeline.PageSize]))
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failure = new IOException("fixture destination failure");
            var flow = BlockPipeline.Copy(source, new() { Size = BlockPipeline.PageSize, Md5 = new string('0', 32) }, async (_, _, _) =>
            { source.Writing.TrySetResult(); await release.Task; throw failure; }, io, default);
            bool drained;
            try
            { await source.Ended.Task.WaitAsync(TimeSpan.FromSeconds(5)); await Task.Delay(30); drained = !flow.IsCompleted; }
            finally { release.TrySetResult(); }
            bool terminal = false;
            try
            { await flow.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (BlockWriteFailure error) { terminal = ReferenceEquals(error.InnerException, failure); }
            Test("Destination failures remain terminal and drain the writer even when an upstream digest also fails", drained && terminal);
        }
        return passed;
    }
    sealed class OverlapSource(byte[] bytes) : MemoryStream(bytes, false)
    {
        public readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously), SecondRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { if (Position >= BlockPipeline.PageSize) { await Writing.Task.WaitAsync(token); SecondRead.TrySetResult(); } return await base.ReadAsync(buffer, token); }
    }
    sealed class WaitingSource(byte[] bytes, TaskCompletionSource entered, TaskCompletionSource release) : MemoryStream(bytes, false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { entered.TrySetResult(); await release.Task.WaitAsync(token); return await base.ReadAsync(buffer, token); }
    }
    sealed class LateSource : MemoryStream
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { Entered.TrySetResult(); await Release.Task; buffer.Span.Fill(7); return buffer.Length; }
    }
    sealed class EndGateSource(byte[] bytes) : MemoryStream(bytes, false)
    {
        public readonly TaskCompletionSource Writing = new(TaskCreationOptions.RunContinuationsAsynchronously), Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { if (Position == Length) { await Writing.Task.WaitAsync(token); Ended.TrySetResult(); } return await base.ReadAsync(buffer, token); }
    }
}
