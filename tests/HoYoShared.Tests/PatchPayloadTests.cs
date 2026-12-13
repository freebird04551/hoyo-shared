using System.Security.Cryptography;
using HoYoShared.Core;

internal static class PatchPayloadTests
{
    public static int Run(string root) => RunAsync(root).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string root)
    {
        int passed = 0;
        void Test(string name, bool ok)
        { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        byte[] original = new byte[3 * BlockPipeline.PageSize + 257];
        new Random(28114).NextBytes(original);
        byte[] target = original.ToArray();
        var old = new List<Chunk>();
        for (int offset = 0; offset < original.Length; offset += 600007)
        {
            int size = Math.Min(600007, original.Length - offset);
            old.Add(new() { Offset = offset, Size = size, Id = "part-" + offset, Md5 = Hashes.Digest(original.AsSpan(offset, size).ToArray()) });
        }
        int[] changed = [1, 3, old.Count - 1];
        foreach (int index in changed)
            target.AsSpan((int)old[index].Offset, old[index].Size).Fill((byte)(index + 41));
        var chunks = old.Select(chunk => chunk with { Md5 = Hashes.Digest(target.AsSpan((int)chunk.Offset, chunk.Size).ToArray()) }).ToList();
        var previous = new Entry { Name = "shared.blk", Md5 = Hashes.Digest(original), Size = original.Length, Chunks = old };
        var latest = previous with { Md5 = Hashes.Digest(target), Chunks = chunks };
        var changes = changed.Select(index => chunks[index]).ToArray();
        var plan = new SharedPatches.Plan(previous, latest, [], "fixture", "fixture", 0, null, 1, changes,
            changes.Select(chunk => new SharedPatches.Range(chunk.Offset, chunk.Size)).ToArray());
        var io = new IoScheduler();
        async Task Transfer(Entry _, Chunk chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task> write, CancellationToken token)
        {
            await write(0, target.AsMemory((int)chunk.Offset, 7), token);
            for (int offset = 0; offset < chunk.Size; offset += 14321)
                await write(offset, target.AsMemory((int)chunk.Offset + offset, Math.Min(14321, chunk.Size - offset)), token);
        }
        using (var payloads = await PatchPayloads.Read(plan, io, Transfer, default))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            byte[] buffer = new byte[237521];
            for (int offset = 0; offset < original.Length; offset += buffer.Length)
            {
                int count = Math.Min(buffer.Length, original.Length - offset);
                original.AsSpan(offset, count).CopyTo(buffer);
                payloads.Append(hash, buffer, count, offset);
            }
            Test("Virtual target hashing covers split pages, nonadjacent changes, retries and a partial tail", Convert.ToHexStringLower(hash.GetHashAndReset()) == latest.Md5);
            string path = Path.Combine(root, "payload-image.bin");
            await File.WriteAllBytesAsync(path, original);
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete, 1, FileOptions.Asynchronous);
            await payloads.Write((chunk, offset, bytes, token) => RandomAccess.WriteAsync(file.SafeFileHandle, bytes, chunk.Offset + offset, token).AsTask(), default);
            await payloads.Verify(file, (_, _) => { }, default);
            file.Position = 0;
            Test("Written ranges and unchanged source bytes form the declared complete target", Convert.ToHexStringLower(MD5.HashData(file)) == latest.Md5);
            await RandomAccess.WriteAsync(file.SafeFileHandle, new byte[] { 0 }, changes[0].Offset + 4);
            bool rejected = false;
            try
            { await payloads.Verify(file, (_, _) => { }, default); }
            catch (InvalidDataException) { rejected = true; }
            Test("Read-back rejects a changed byte after virtual target validation", rejected);
        }
        foreach (bool gap in new[] { false, true })
        {
            bool rejected = false;
            try
            {
                using var payloads = await PatchPayloads.Read(plan, io, async (_, chunk, write, token) =>
                { await write(gap ? 1 : 0, target.AsMemory((int)chunk.Offset, 3), token); }, default);
            }
            catch (InvalidDataException) { rejected = true; }
            Test("Replacement capture rejects " + (gap ? "a gap" : "truncation"), rejected);
        }
        bool oversized = false;
        try
        {
            var large = plan with { Changes = [changes[0] with { Size = PatchPayloads.MaximumBytes + 1 }], Ranges = [new(0, PatchPayloads.MaximumBytes + 1)] };
            using var payloads = await PatchPayloads.Read(large, io, Transfer, default);
        }
        catch (ArgumentOutOfRangeException) { oversized = true; }
        Test("Replacement memory has a hard size limit before allocating payloads", oversized);
        var cancelledIo = new IoScheduler();
        using (var cancel = new CancellationTokenSource())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var task = PatchPayloads.Read(plan, cancelledIo, async (_, chunk, write, token) =>
            { entered.TrySetResult(); await release.Task; await write(0, target.AsMemory((int)chunk.Offset, chunk.Size), token); }, cancel.Token);
            await entered.Task;
            cancel.Cancel();
            Test("Replacement cancellation waits for active providers to drain", !task.IsCompleted);
            release.TrySetResult();
            bool stopped = false;
            try
            { using var payloads = await task; }
            catch (OperationCanceledException) { stopped = true; }
            using var budget = await cancelledIo.Reserve(cancelledIo.Policy.PayloadBytes, default).WaitAsync(TimeSpan.FromSeconds(2));
            Test("Cancelled replacement capture returns its complete memory budget", stopped);
        }
        string pinned = Path.Combine(root, "held-patch.bin"), alias = Path.Combine(root, "held-alias.bin");
        var low = new MemoryPolicy(() => 0);
        var high = new MemoryPolicy(() => 16L << 30);
        Test("Patch retention grows with available memory within its hard maximum", PatchPayloads.Limit(low) >= 32 * 1024 * 1024
            && PatchPayloads.Limit(low) < PatchPayloads.Limit(high) && PatchPayloads.Limit(high) == PatchPayloads.MaximumBytes);
        var bounded = new IoScheduler { Policy = low };
        var largeChunk = changes[0] with { Offset = 0, Size = 40 * 1024 * 1024 };
        var largePlan = plan with { Changes = [largeChunk], Ranges = [new(0, largeChunk.Size)] };
        using (var captured = await PatchPayloads.Read(largePlan, bounded, async (_, chunk, write, token) =>
        {
            byte[] page = new byte[BlockPipeline.PageSize];
            for (int offset = 0; offset < chunk.Size; offset += page.Length)
                await write(offset, page.AsMemory(0, Math.Min(page.Length, chunk.Size - offset)), token);
        }, default))
        {
            Test("More than 32 MiB can be captured under the low-memory aggregate budget", bounded.TryReserve(low.PayloadBytes) == null);
            Test("Speculative capture declines immediately when active providers own the remaining budget", PatchPayloads.TryRead(plan, bounded, Transfer, default) == null);
        }
        using (var restored = bounded.TryReserve(low.PayloadBytes))
            Test("Large capture returns retained bytes and all provider headroom", restored != null);
        var nextPlan = plan with { Latest = latest with { Name = "next.blk" } };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipelineIo = new IoScheduler();
        var pipeline = new PatchPrefetch([plan, nextPlan], pipelineIo, async (entry, chunk, write, token) =>
        {
            if (entry.Name == "next.blk")
            { started.TrySetResult(); await resume.Task; }
            await Transfer(entry, chunk, write, token);
        }, default);
        using (var current = await pipeline.Next())
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Test("Next-file providers start while the current payload remains available", current != null);
            var draining = pipeline.DisposeAsync().AsTask();
            Test("Disposing speculative prefetch waits for uncooperative active providers", !draining.IsCompleted);
            resume.TrySetResult();
            await draining;
        }
        using (var restored = pipelineIo.TryReserve(pipelineIo.Policy.PayloadBytes))
            Test("Cancelling speculative prefetch returns the complete aggregate memory budget", restored != null);
        await using (var failed = new PatchPrefetch([plan, nextPlan], io, (entry, chunk, write, token) =>
            entry.Name == "next.blk" ? Task.FromException(new InvalidDataException("prefetch fixture")) : Transfer(entry, chunk, write, token), default))
        {
            using var current = await failed.Next();
            bool rejected = false;
            try
            { using var next = await failed.Next(); }
            catch (InvalidDataException error) when (error.Message == "prefetch fixture") { rejected = true; }
            Test("A speculative failure is reported when its file is consumed", current != null && rejected);
        }
        var queuedBudget = new IoBudget(10);
        using (var held = queuedBudget.TryAcquire(6))
        using (var queued = new CancellationTokenSource())
        {
            var waiting = queuedBudget.Acquire(8, queued.Token);
            using var bypass = queuedBudget.TryAcquire(1);
            Test("Nonblocking memory acquisition never bypasses queued consumers", held != null && bypass == null);
            queued.Cancel();
            try
            { using var unused = await waiting; }
            catch (OperationCanceledException) { }
        }
        await File.WriteAllBytesAsync(pinned, target);
        using (var hashes = new Hashes(Path.Combine(root, "HeldPatchData")))
        using (var file = new FileStream(pinned, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete, 1, FileOptions.Asynchronous))
        {
            using (var pin = hashes.HoldPatched(file, pinned, latest, latest.Md5, default))
            {
                using (var view = hashes.VerifyForPublish(pinned, latest))
                {
                    Test("An exclusive verified file lends a live publication view", view != null);
                    view!.Publish(alias, true);
                }
                bool blocked = false;
                try
                { using var writer = File.Open(pinned, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
                catch (IOException) { blocked = true; }
                Test("Disposing a borrowed view retains the original file protection", blocked && pin.HasLinks([pinned, alias]));
                Test("Held views reject a different declared digest", !hashes.Matches(pinned, latest with { Md5 = new string('f', 32) }));
                using var forced = hashes.VerifyForPublish(alias, latest, true);
                Test("Forced verification still reads successfully through the protected file object", forced != null);
            }
            using var readable = File.OpenRead(pinned);
            Test("Releasing the owner closes the held stream and unregisters borrowed views", !file.CanRead && readable.Length == target.Length);
        }
        return passed;
    }
}
