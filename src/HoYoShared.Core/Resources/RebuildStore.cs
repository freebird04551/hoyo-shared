using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace HoYoShared.Core;

internal sealed class RebuildStore(Workspace settings, BlockReuse reuse)
{
    readonly PoolMarker owner = new("HoYoSharedRebuilds", 1, settings.GameId);
    readonly object gate = new();
    string Root => settings.Layout.Rebuild;
    bool ValidateRoot(bool create)
    {
        lock (gate)
            return owner.Ensure(Root, ".hoyo-rebuild-store.json", create,
                "重建缓存归属不匹配，请检查资源目录。", "重建缓存包含无法识别的文件，已停止处理。");
    }
    static string Identity(Entry entry, string target, IEnumerable<Chunk> ordered) => CatalogSignatures.Digest(new
    {
        target = Path.GetFullPath(target).ToUpperInvariant(),
        entry.Size,
        entry.Md5,
        chunks = ordered.Select(x => new { x.Offset, x.Size, x.Md5 })
    });
    public long AdditionalBytes(Entry entry, string target)
    {
        if (!ValidateRoot(false))
            return entry.Size;
        string path = Paths.Safe(Root, Identity(entry, target, entry.Chunks.OrderBy(x => x.Offset)) + ".data");
        var info = Native.TryStat(path);
        return info is { Links: 1 } && info.Length == entry.Size ? Math.Max(0, entry.Size - info.Allocation) : entry.Size;
    }
    public Session Open(Entry entry, string target, Chunk[]? chunks = null)
    {
        ValidateRoot(true);
        chunks ??= entry.Chunks.OrderBy(x => x.Offset).ToArray();
        return new(Root, Identity(entry, target, chunks), entry, reuse, chunks);
    }
    public long Clear(CancellationToken token, Action<string> report)
    {
        if (!ValidateRoot(false))
            return 0;
        reuse.RangeReader.Clear();
        long removed = 0;
        foreach (string path in Directory.EnumerateFiles(Root))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
            if (extension == ".next" && name.Length == 97 && name[64] == '.' && Guid.TryParseExact(name.AsSpan(65), "N", out _))
                name = name[..64];
            if (name.Length != 64 || name.Any(c => !char.IsAsciiHexDigitLower(c)) || extension is not (".data" or ".journal" or ".next"))
                continue;
            string safe = Paths.Safe(Root, Path.GetFileName(path));
            if (extension == ".next")
            {
                try { removed += ResumeJournal.DeleteSnapshot(safe, name); }
                catch (IOException error) { report(error.Message); continue; }
            }
            else
            {
                var info = Native.Stat(safe);
                removed += extension == ".journal" ? info.Length : info.Links == 1 ? info.Allocation : 0;
                Native.DeleteName(safe, info.Id);
            }
            report("清理重建缓存：" + Path.GetFileName(path));
        }
        return removed;
    }

    internal sealed class Session : IDisposable
    {
        readonly Entry entry;
        readonly Chunk[] chunks;
        readonly BlockReuse reuse;
        readonly FileStream lease;
        readonly FileStream file;
        readonly Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        readonly bool[] completed;
        readonly HashSet<int> changed = [];
        readonly object stateGate = new();
        readonly SemaphoreSlim bufferGate = new(1);
        int transfers;
        TaskCompletionSource? drained;
        long checkpointBytes = 16L << 20;
        public async Task<T> Transfer<T>(Func<Task<T>> operation)
        {
            lock (stateGate)
            { if (transfers++ == 0) drained = new(TaskCreationOptions.RunContinuationsAsynchronously); }
            try
            { return await operation(); }
            finally { lock (stateGate) { if (--transfers == 0) drained!.TrySetResult(); } }
        }
        public Task DrainTransfers() { lock (stateGate) return transfers == 0 ? Task.CompletedTask : drained!.Task; }
        readonly ResumeJournal journal;
        readonly Stopwatch checkpoint = Stopwatch.StartNew();
        long sinceCheckpoint;
        bool closed, flushed;
        int bufferedDirty;
        readonly bool discover;
        readonly bool sparse;
        public string DataPath { get; }
        public string DataId { get; }
        public Session(string root, string identity, Entry entry, BlockReuse reuse, Chunk[] chunks)
        {
            this.entry = entry;
            this.reuse = reuse;
            this.chunks = chunks;
            journal = new(root, identity, chunks.Length);
            DataPath = Paths.Safe(root, identity + ".data");
            lease = new(Paths.Safe(root, identity + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                var info = Native.TryStat(DataPath);
                if (info is { Links: not 1 })
                    throw new IOException("重建缓存不能包含硬链接。");
                discover = info?.Length == entry.Size;
                completed = journal.Read();
                if (!discover)
                    Array.Clear(completed);
                file = new(DataPath, info == null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous);
                handle = file.SafeFileHandle;
                DataId = Native.ConfirmPrivateFile(handle, DataPath, info?.Id);
                sparse = info == null ? Native.MakeSparse(handle) : File.GetAttributes(DataPath).HasFlag(FileAttributes.SparseFile);
                if (file.Length != entry.Size)
                    file.SetLength(entry.Size);
            }
            catch { file?.Dispose(); lease.Dispose(); throw; }
        }
        public async Task<long> Verify(CancellationToken token, Action<long, long> progress)
        {
            token.ThrowIfCancellationRequested();
            if (!discover)
                return 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            byte[] digest = new byte[16];
            byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            long verified = 0;
            try
            {
                var ranges = Native.AllocatedRanges(handle, entry.Size, token);
                int rangeIndex = 0;
                for (int i = 0; i < chunks.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var chunk = chunks[i];
                    bool previous = completed[i];
                    if (ranges != null)
                        while (rangeIndex < ranges.Count && ranges[rangeIndex].Offset + ranges[rangeIndex].Length <= chunk.Offset)
                            rangeIndex++;
                    if (ranges == null || rangeIndex < ranges.Count && ranges[rangeIndex].Offset < chunk.Offset + chunk.Size)
                        completed[i] = true;
                    if (!completed[i])
                        continue;
                    int read = 0;
                    while (read < chunk.Size)
                    {
                        int count = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, Math.Min(buffer.Length, chunk.Size - read)), chunk.Offset + read, token);
                        if (count == 0)
                            break;
                        hash.AppendData(buffer, 0, count);
                        if (OperationMetrics.Active.Value is { } metrics) Interlocked.Add(ref metrics.HashBytes, count);
                        read += count;
                        progress(verified + read, entry.Size);
                    }
                    int digestSize = hash.GetHashAndReset(digest);
                    if (read != chunk.Size || Convert.ToHexStringLower(digest.AsSpan(0, digestSize)) != chunk.Md5)
                    { completed[i] = false; if (previous) changed.Add(i); continue; }
                    if (!previous)
                        changed.Add(i);
                    verified += chunk.Size;
                    reuse.Register(DataPath, [chunk]);
                }
                return verified;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        public bool Contains(int index) { lock (stateGate) return completed[index]; }
        void RequireIncomplete(int index)
        {
            lock (stateGate)
                if (completed[index])
                    throw new IOException("已校验的重建块不能再次改写。");
        }
        public async Task<int> WriteRange(int index, long offset, ReadOnlyMemory<byte> data, CancellationToken token, int previousBytes = 0)
        {
            var chunk = chunks[index];
            if (offset < 0 || offset > chunk.Size - (long)data.Length)
                throw new InvalidDataException("重建块范围不匹配。");
            if (previousBytes < 0 || previousBytes > data.Length)
                throw new ArgumentOutOfRangeException(nameof(previousBytes));
            token.ThrowIfCancellationRequested();
            RequireIncomplete(index);
            if (Volatile.Read(ref bufferedDirty) != 0)
            {
                await bufferGate.WaitAsync(token);
                try
                {
                    RequireIncomplete(index);
                    if (bufferedDirty != 0)
                    { await file.FlushAsync(token); Volatile.Write(ref bufferedDirty, 0); }
                }
                finally { bufferGate.Release(); }
            }
            int matched = 0;
            if (previousBytes > 0)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(previousBytes, BlockPipeline.PageSize));
                try
                {
                    while (matched < previousBytes)
                    {
                        token.ThrowIfCancellationRequested();
                        int wanted = Math.Min(buffer.Length, previousBytes - matched);
                        int count = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, wanted), chunk.Offset + offset + matched, token);
                        if (count != wanted || !buffer.AsSpan(0, count).SequenceEqual(data.Span.Slice(matched, count)))
                        { matched = 0; break; }
                        matched += count;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            if (matched < data.Length)
                await RandomAccess.WriteAsync(handle, data[matched..], chunk.Offset + offset + matched, token);
            return data.Length - matched;
        }
        public void Commit(int index, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            bool due;
            lock (stateGate)
            {
                if (completed[index])
                    return;
                completed[index] = true;
                changed.Add(index);
                flushed = false;
                sinceCheckpoint += chunks[index].Size;
                due = sinceCheckpoint >= checkpointBytes || checkpoint.Elapsed >= TimeSpan.FromSeconds(5);
            }
            if (due)
                Checkpoint();
        }
        public async Task Write(int index, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            if (data.Length != chunks[index].Size)
                throw new InvalidDataException("重建块范围不匹配。");
            await bufferGate.WaitAsync(token);
            try
            {
                RequireIncomplete(index);
                Volatile.Write(ref bufferedDirty, 1);
                if (file.Position != chunks[index].Offset)
                    file.Position = chunks[index].Offset;
                await file.WriteAsync(data, token);
            }
            finally { bufferGate.Release(); }
            Commit(index, token);
        }
        public void Checkpoint()
        {
            var metrics = OperationMetrics.Active.Value;
            long start = metrics == null ? 0 : Stopwatch.GetTimestamp();
            bufferGate.Wait();
            try
            {
                lock (stateGate)
                {
                    if (metrics != null) Interlocked.Add(ref metrics.CheckpointWaitTicks, Stopwatch.GetTimestamp() - start);
                    if (changed.Count == 0)
                        return;
                    if (!closed)
                    { OperationMetrics.Flush(file); Volatile.Write(ref bufferedDirty, 0); flushed = true; }
                    else if (!flushed)
                        throw new IOException("重建数据尚未可靠落盘。");
                    journal.Append(changed, completed);
                    foreach (int index in changed)
                        if (completed[index])
                            reuse.Register(DataPath, [chunks[index]]);
                    double rate = sinceCheckpoint / Math.Max(0.05, checkpoint.Elapsed.TotalSeconds);
                    checkpointBytes = (long)Math.Clamp(rate * 2, 16L << 20, 256L << 20);
                    changed.Clear();
                    sinceCheckpoint = 0;
                    checkpoint.Restart();
                }
            }
            finally { bufferGate.Release(); }
        }
        public void CloseData()
        {
            if (sparse)
            {
                file.Flush();
                if (!Native.MakeSparse(handle, false))
                    throw new IOException("重建文件无法完成空间分配。");
                OperationMetrics.Flush(file);
            }
            else if (!flushed)
                OperationMetrics.Flush(file);
            flushed = true;
            file.Dispose();
            closed = true;
            reuse.RangeReader.Clear();
        }
        public void Published(string target)
        {
            reuse.Register(target, chunks);
            journal.Delete();
        }
        public void Dispose() { file.Dispose(); lease.Dispose(); bufferGate.Dispose(); }
    }
}
