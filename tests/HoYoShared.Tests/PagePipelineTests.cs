using HoYoShared.Core;

internal static class PagePipelineTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok)
        { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        byte[] bytes = new byte[2 * BlockPipeline.PageSize + 123];
        new Random(958).NextBytes(bytes);
        var chunk = new Chunk { Size = bytes.Length, Md5 = Hashes.Digest(bytes) };
        var io = new IoScheduler();
        foreach (int fragment in new[] { 4093, 65536 })
        {
            using var input = new Fragmented(bytes, fragment);
            using var output = new MemoryStream();
            var writes = new List<(long Offset, int Size)>();
            await BlockPipeline.Copy(input, chunk, async (offset, data, token) => { writes.Add((offset, data.Length)); await output.WriteAsync(data, token); }, io, default);
            Test("Short reads coalesce into complete destination pages at fragment size " + fragment,
                writes.SequenceEqual([(0L, BlockPipeline.PageSize), ((long)BlockPipeline.PageSize, BlockPipeline.PageSize), (2L * BlockPipeline.PageSize, 123)]) && output.ToArray().SequenceEqual(bytes));
        }
        using (var input = new Fragmented(bytes[..(BlockPipeline.PageSize + 123)], 4093))
        {
            var sizes = new List<int>();
            bool rejected = false;
            try
            { await BlockPipeline.Copy(input, chunk, (_, data, _) => { sizes.Add(data.Length); return Task.CompletedTask; }, io, default); }
            catch (InvalidDataException) { rejected = true; }
            Test("A truncated page is rejected without writing an incomplete destination page", rejected && sizes.Count <= 1 && sizes.All(size => size == BlockPipeline.PageSize));
        }
        foreach (int cancelRead in new[] { 3, 16 })
            using (var cancel = new CancellationTokenSource())
            using (var input = new Fragmented(bytes, 65536) { ReadCompleted = count => { if (count == cancelRead) cancel.Cancel(); } })
            {
                int writes = 0;
                bool stopped = false;
                try
                { await BlockPipeline.Copy(input, chunk, (_, _, _) => { writes++; return Task.CompletedTask; }, io, cancel.Token); }
                catch (OperationCanceledException) { stopped = true; }
                Test("Cancellation at fragment " + cancelRead + " stops before a destination write", stopped && writes == 0);
            }
        using (var input = new Fragmented(bytes.Concat(new byte[] { 9 }).ToArray(), 65536))
        {
            bool rejected = false;
            try
            { await BlockPipeline.Copy(input, chunk, (_, _, _) => Task.CompletedTask, io, default); }
            catch (InvalidDataException) { rejected = true; }
            Test("Coalesced reads retain the extra-output guard", rejected);
        }
        using (var input = new Fragmented(bytes, 65536))
        {
            var failure = new IOException("fixture destination failed");
            bool failed = false;
            try
            { await BlockPipeline.Copy(input, chunk, (_, _, _) => throw failure, io, default); }
            catch (BlockWriteFailure error) { failed = ReferenceEquals(error.InnerException, failure); }
            Test("Coalesced destination failures remain terminal", failed);
        }
        using (var input = new Fragmented(bytes, 65536))
        {
            bool rejected = false;
            try
            { await BlockPipeline.Copy(input, chunk with { Md5 = new string('0', 32) }, (_, _, _) => Task.CompletedTask, io, default); }
            catch (InvalidDataException) { rejected = true; }
            Test("Coalescing retains the complete raw-block digest check", rejected);
        }
        string root = Path.Combine(temporaryRoot, "PagePipeline");
        var settings = Settings.Create(root, "genshin", [new("cn", Path.Combine(root, "CN"))]);
        byte[] saved = new byte[4 * 4096];
        new Random(963).NextBytes(saved);
        var chunks = Enumerable.Range(0, 4).Select(i => new Chunk { Offset = i * 4096L, Size = 4096, Md5 = Hashes.Digest(saved.AsSpan(i * 4096, 4096).ToArray()) }).ToList();
        chunks.Add(new() { Offset = saved.Length, Size = 0, Md5 = Hashes.Digest([]) });
        var entry = new Entry { Name = "resumed", Size = saved.Length, Md5 = Hashes.Digest(saved), Chunks = chunks };
        using var reuse = new BlockReuse();
        var store = new RebuildStore(settings, reuse);
        string target = Path.Combine(root, "target"), path;
        using (var fresh = store.Open(entry, target))
        {
            int progress = 0;
            Test("Newly allocated partial files skip content verification", await fresh.Verify(default, (_, _) => progress++) == 0 && progress == 0 && !fresh.Contains(0));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            bool stopped = false;
            try
            { await fresh.Verify(cancel.Token, (_, _) => { }); }
            catch (OperationCanceledException) { stopped = true; }
            Test("Fresh-file verification still observes cancellation", stopped);
            for (int i = 0; i < chunks.Count; i++)
                await fresh.Write(i, saved.AsMemory((int)chunks[i].Offset, chunks[i].Size), default);
            fresh.Checkpoint();
            fresh.CloseData();
            path = fresh.DataPath;
        }
        saved[4096] ^= 1;
        File.WriteAllBytes(path, saved);
        using (var resumed = store.Open(entry, target))
        {
            long valid = await resumed.Verify(default, (_, _) => { });
            Test("One hash context resets across valid, damaged and empty resume blocks", valid == 3 * 4096 && resumed.Contains(0) && !resumed.Contains(1) && resumed.Contains(2) && resumed.Contains(3) && resumed.Contains(4));
        }
        return passed;
    }
    sealed class Fragmented(byte[] bytes, int maximum) : MemoryStream(bytes, false)
    {
        int reads;
        public Action<int>? ReadCompleted { get; init; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { int count = await base.ReadAsync(buffer[..Math.Min(maximum, buffer.Length)], token); ReadCompleted?.Invoke(++reads); return count; }
    }
}
