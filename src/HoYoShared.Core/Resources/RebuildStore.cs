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
    // Reuse only the block layout and derived name. Probe the live file and allocation again.
    Dictionary<string, (AssetKey Key, Chunk[] Chunks, string Id)> planned = [];
    int plannedChunks;
    public void ClearPlan() { lock (gate) { planned = []; plannedChunks = 0; } }
    (Chunk[] Chunks, string Id)? FindPlan(Entry entry, string target, IReadOnlyList<Chunk> ordered)
    {
        lock (gate)
            return planned.TryGetValue(target, out var plan) && entry.Key == plan.Key
                && (ordered == plan.Chunks || ordered.SequenceEqual(plan.Chunks)) ? (plan.Chunks, plan.Id) : null;
    }
    public Chunk[] ValidatedChunks(Entry entry, string target, CancellationToken token = default)
    {
        var ordered = ManifestParser.Validate(entry, token);
        return FindPlan(entry, Path.GetFullPath(target), ordered)?.Chunks ?? ordered.ToArray();
    }
    string Identity(Entry entry, string target, IReadOnlyList<Chunk> ordered, bool planning = false)
    {
        target = Path.GetFullPath(target);
        if (FindPlan(entry, target, ordered) is { } cached) return cached.Id;
        string id = CatalogSignatures.Digest(new
        {
            target = target.ToUpperInvariant(), entry.Size, entry.Md5,
            chunks = ordered.Select(x => new { x.Offset, x.Size, x.Md5 })
        });
        if (planning) Remember(entry, target, ordered, id);
        return id;
    }
    // Bound total snapshot storage, including files with more than 256 blocks.
    void Remember(Entry entry, string target, IReadOnlyList<Chunk> ordered, string id, bool partial = false)
    {
        const int limit = 256 * 1024;
        if (ordered.Count > limit) return;
        lock (gate)
        {
            if (planned.Remove(target, out var old)) plannedChunks -= old.Chunks.Length;
            // Prune seeds real partials first. Never evict them for later estimates of missing files.
            if (planned.Count >= (partial ? 4096 : 1024) || plannedChunks + ordered.Count > limit) return;
            planned[target] = (entry.Key, ordered.ToArray(), id);
            plannedChunks += ordered.Count;
        }
    }
    // Each access validates ownership. Reuse the delegate only within one estimation pass.
    public delegate (long Bytes, long Journal) Estimate(Entry entry, string target, IReadOnlyList<Chunk>? ordered = null);
    public Estimate AdditionalBytes => ValidateRoot(false) ? Remaining : static (entry, _, _) => (entry.Size, 0);
    (long, long) Remaining(Entry entry, string target, IReadOnlyList<Chunk>? ordered)
    {
        string id = Identity(entry, target, ordered ?? ManifestParser.Ordered(entry), planning: true);
        string path = Paths.Safe(Root, id + ".data", out _, out var info);
        if (info is not { Links: 1 } || info.Length != entry.Size)
            return (entry.Size, 0);
        return (entry.Growth(info),
            ResumeJournal.Allocated(Path.ChangeExtension(path, ".journal"), id, entry.Chunks.Count, info.Id));
    }
    public Session Open(Entry entry, string target, Chunk[]? chunks = null, Native.FileInfo? live = null, string? retryId = null)
    {
        ValidateRoot(true);
        chunks ??= ManifestParser.Ordered(entry).ToArray();
        return new(Root, Identity(entry, target, chunks), entry, reuse, chunks, target, live, retryId);
    }
    static bool IsIdentity(string name) => name.Length == 64 && name.All(char.IsAsciiHexDigitLower);

    // A partial survives a version change if its target and block layout still match.
    public void Prune(ManifestCatalog catalog, WorkspaceContext context, IReadOnlyList<ClientPath>? rebuilding = null)
    {
        if (!ValidateRoot(false)) return;
        var stale = new Dictionary<string, Native.FileStamp>();
        var sizes = new Dictionary<long, int>();
        foreach (string path in Directory.EnumerateFiles(Root, "*.data"))
        {
            context.Token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            if (!IsIdentity(name) || Native.TryStamp(path, confirmPath: true) is not { } stamp) continue;
            stale[name] = stamp;
            sizes[stamp.Length] = sizes.GetValueOrDefault(stamp.Length) + 1;
        }
        if (stale.Count == 0) return;
        foreach (var client in rebuilding ?? settings.Clients)
        foreach (var file in catalog.Files(client.Id))
        {
            context.Token.ThrowIfCancellationRequested();
            if (sizes.GetValueOrDefault(file.Size) == 0) continue;
            var entry = catalog.Download(file);
            string path = Paths.Safe(client.Directory, file.Name);
            var ordered = ManifestParser.Ordered(entry, context.Token);
            string id = Identity(entry, path, ordered);
            if (!stale.Remove(id, out var match)) continue;
            sizes[match.Length]--;
            Remember(entry, path, ordered, id, partial: true);
            if (stale.Count == 0) return;
        }
        foreach (var (name, data) in stale)
        {
            context.BeforeWrite();
            try { ResumeJournal.RetireData(Paths.Safe(Root, name + ".data"), name, data, early: true); }
            catch (Exception error) when (Paths.IsFileError(error)) { /* Keep uncertain or busy files. */ }
        }
    }
    public long Clear(CancellationToken token, Action<string> report, Action? onRemoved = null)
    {
        if (!ValidateRoot(false)) return 0;
        reuse.RangeReader.Clear();
        long removed = 0;
        foreach (string path in Directory.EnumerateFiles(Root))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path), extension = Path.GetExtension(path);
            if (extension == ".next" && name.Length == 97 && name[64] == '.' && Guid.TryParseExact(name.AsSpan(65), "N", out _))
                name = name[..64];
            if (!IsIdentity(name) || extension is not (".data" or ".journal" or ".next")) continue;
            string safe = Paths.Safe(Root, Path.GetFileName(path));
            if (extension == ".journal" && File.Exists(Path.ChangeExtension(safe, ".data"))) continue;
            long? bytes;
            if (extension == ".next")
            {
                try { bytes = ResumeJournal.DeleteSnapshot(safe, name); }
                catch (IOException error) { report(error.Message); continue; }
            }
            else if (Native.TryStamp(safe, confirmPath: true) is not { } stamp) continue;
            else bytes = extension == ".data" ? ResumeJournal.RetireData(safe, name, stamp, early: false)
                : Native.TryDeletePrivate(safe, stamp);
            if (bytes == null) continue;
            removed += bytes.Value;
            onRemoved?.Invoke();
            report("清理重建缓存：" + Path.GetFileName(path));
        }
        return removed;
    }

    internal sealed class Session : IDisposable
    {
        readonly Entry entry;
        readonly Chunk[] chunks;
        readonly BlockReuse reuse;
        readonly FileStream lease, file;
        readonly SafeFileHandle handle;
        readonly bool[] completed;
        readonly HashSet<int> changed = [];
        Dictionary<int, int>? prefixes;
        public bool HasPrefixes => prefixes != null;
        public int Prefix(int index) => prefixes?.GetValueOrDefault(index) ?? 0;
        public Stream Prepend(int index, int length, Stream tail, IoScheduler io) =>
            new StreamedBlock.Range(handle, DataPath, chunks[index].Offset, length, io, tail);
        readonly object stateGate = new();
        readonly SemaphoreSlim bufferGate = new(1);
        int transfers;
        TaskCompletionSource? drained;
        long checkpointBytes = 16L << 20;
        public async Task<T> Transfer<T>(Func<Task<T>> operation)
        {
            lock (stateGate) if (transfers++ == 0) drained = null;
            try { return await operation(); }
            finally { lock (stateGate) if (--transfers == 0) drained?.TrySetResult(); }
        }
        public Task DrainTransfers()
        {
            lock (stateGate) return transfers == 0 ? Task.CompletedTask
                : (drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        readonly ResumeJournal journal;
        readonly Stopwatch checkpoint = Stopwatch.StartNew();
        long sinceCheckpoint;
        bool flushed;
        byte[]? page;
        long pageStart;
        int pageBytes;
        readonly bool discover, linked;
        bool sparse;
        public string DataPath { get; }
        public string DataId { get; }
        // Final allocation can survive a lost journal. Only a full digest can authorize publication.
        public bool CheckWholeFirst => discover && (!completed.Contains(false)
            ? !sparse || Native.Stat(handle).Allocation >= entry.Size
            : journal.DataId != null && !sparse && !completed.Contains(true));
        public Session(string root, string identity, Entry entry, BlockReuse reuse, Chunk[] chunks, string target, Native.FileInfo? live, string? retryId)
        {
            (this.entry, this.reuse, this.chunks) = (entry, reuse, chunks);
            journal = new(root, identity, chunks.Length);
            DataPath = live != null ? target : Paths.Safe(root, identity + ".data");
            lease = new(Paths.Safe(root, identity + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                var info = Native.TryStat(DataPath);
                if (retryId != null && info?.Id != retryId) throw new IOException("重建缓存已被替换：" + DataPath);
                if (live == null && info is { Links: not 1 })
                    throw new IOException("重建缓存不能包含硬链接。");
                linked = live is { Links: > 1 };
                discover = live != null || info?.Length == entry.Size;
                completed = journal.Read(discover);
                file = new(DataPath, info == null && live == null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite,
                    live == null ? FileShare.Read | FileShare.Delete : FileShare.Read, 0, FileOptions.Asynchronous);
                handle = file.SafeFileHandle;
                if (live == null)
                {
                    journal.DataId = DataId = Native.ConfirmPrivateFile(handle, DataPath, info?.Id);
                    sparse = info == null ? Native.MakeSparse(handle) : File.GetAttributes(DataPath).HasFlag(FileAttributes.SparseFile);
                }
                else
                {
                    // Deny other writers and renames for the entire in-place repair.
                    Native.ConfirmPath(handle, DataPath);
                    if (Native.Stat(handle) != live) throw new IOException("修复前资源或硬链接已变化：" + DataPath);
                    DataId = live.Id;
                }
                if (file.Length != entry.Size) file.SetLength(entry.Size);
            }
            catch { file?.Dispose(); lease.Dispose(); throw; }
        }
        public async Task<long> Verify(CancellationToken token, Action<long, long> progress, bool[]? deferred = null)
        {
            token.ThrowIfCancellationRequested();
            if (!discover) return 0;
            IncrementalHash? hash = null;
            byte[]? buffer = null;
            long verified = 0;
            try
            {
                var ranges = sparse || File.GetAttributes(handle).HasFlag(FileAttributes.SparseFile)
                    ? Native.AllocatedRanges(handle, entry.Size, token) : null;
                int rangeIndex = 0, buffered = 0;
                long bufferStart = 0;
                int nextDeferred = deferred == null ? -1 : 0;
                (long Start, long End) Extent(long offset)
                {
                    if (ranges == null) return (0, entry.Size);
                    while (rangeIndex < ranges.Count && ranges[rangeIndex].End <= offset) rangeIndex++;
                    return rangeIndex < ranges.Count ? ranges[rangeIndex] : (entry.Size, entry.Size);
                }
                for (int i = 0; i < chunks.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (i == nextDeferred)
                    {
                        i = Array.IndexOf(deferred!, false, i);
                        if (i < 0) break;
                        nextDeferred = Array.IndexOf(deferred!, true, i + 1);
                    }
                    var chunk = chunks[i];
                    bool previous = completed[i];
                    if (ranges != null)
                    {
                        long chunkEnd = chunk.Offset + chunk.Size;
                        var (start, allocatedEnd) = Extent(chunk.Offset);
                        if (start >= chunkEnd && !previous) continue;
                        // Allocation is a hint only. The joined block must pass the official digest.
                        long prefix = allocatedEnd - chunk.Offset;
                        if (sparse && start <= chunk.Offset && prefix >= BlockPipeline.PageSize
                            && prefix < chunk.Size && chunk.Size >= ChunkResolver.StreamThreshold)
                        {
                            (prefixes ??= [])[i] = (int)(prefix - prefix % BlockPipeline.PageSize);
                            if (!previous && entry.Download.Compression == 0 &&
                                (rangeIndex + 1 == ranges.Count || ranges[rangeIndex + 1].Offset >= chunkEnd)) continue;
                        }
                    }
                    // Share a read across adjacent small blocks, never prefetch into the next sparse hole.
                    hash ??= IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                    buffer ??= ArrayPool<byte>.Shared.Rent(BlockPipeline.PageSize);
                    int read = 0;
                    while (read < chunk.Size)
                    {
                        long offset = chunk.Offset + read;
                        if (offset < bufferStart || offset >= bufferStart + buffered)
                        {
                            bufferStart = offset;
                            var (start, end) = Extent(offset);
                            // Do not prefetch into unchanged blocks reserved for the final whole-file check.
                            if (nextDeferred >= 0) end = Math.Min(end, chunks[nextDeferred].Offset);
                            // Sparse holes contribute zeroes to the official digest without a disk read.
                            if (offset < start)
                            {
                                token.ThrowIfCancellationRequested();
                                buffered = (int)Math.Min(buffer.Length, start - offset);
                                Array.Clear(buffer, 0, buffered);
                            }
                            else buffered = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - offset)), offset, token);
                            if (buffered == 0) break;
                        }
                        int cursor = (int)(offset - bufferStart);
                        int count = Math.Min(buffered - cursor, chunk.Size - read);
                        hash.AppendData(buffer, cursor, count);
                        OperationMetrics.Current?.Hashed(count);
                        read += count;
                        progress(verified + read, entry.Size);
                    }
                    completed[i] = Hashes.FinishBlock(hash, chunk.Md5) && read == chunk.Size;
                    if (completed[i] != previous) changed.Add(i);
                    if (!completed[i]) continue;
                    verified += chunk.Size;
                    reuse.Register(DataPath, [chunk], verifying: true);
                }
                return verified;
            }
            finally
            {
                hash?.Dispose();
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        // Only scan the unscheduled suffix. Earlier slots may already have writers.
        public IEnumerable<int> Missing(int start, CancellationToken token)
        {
            for (int i = Array.IndexOf(completed, false, start); i >= 0; i = Array.IndexOf(completed, false, i + 1))
            {
                token.ThrowIfCancellationRequested();
                yield return i;
            }
        }
        public bool Contains(int index) => Volatile.Read(ref completed[index]);
        void RequireIncomplete(int index)
        {
            if (Contains(index)) throw new IOException("已校验的重建块不能再次改写。");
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
            if (Volatile.Read(ref pageBytes) != 0)
            {
                await bufferGate.WaitAsync(token);
                try
                {
                    RequireIncomplete(index);
                    await FlushPageAsync(token);
                }
                finally { bufferGate.Release(); }
            }
            int matched = 0;
            if (previousBytes > 0)
            {
                using var rented = new RentedArray<byte>(Math.Min(previousBytes, BlockPipeline.PageSize));
                var buffer = rented.Buffer;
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
                if (completed[index]) return;
                Volatile.Write(ref completed[index], true);
                changed.Add(index);
                flushed = false;
                sinceCheckpoint += chunks[index].Size;
                due = sinceCheckpoint >= checkpointBytes || checkpoint.Elapsed >= TimeSpan.FromSeconds(5);
            }
            if (due) Checkpoint();
        }
        // Coalesce adjacent blocks in a rented page. Only publish checkpoints after draining it.
        async ValueTask FlushPageAsync(CancellationToken token)
        {
            if (pageBytes == 0) return;
            await RandomAccess.WriteAsync(handle, page.AsMemory(0, pageBytes), pageStart, token);
            Volatile.Write(ref pageBytes, 0);
        }
        void FlushPage()
        {
            if (pageBytes == 0) return;
            RandomAccess.Write(handle, page.AsSpan(0, pageBytes), pageStart);
            Volatile.Write(ref pageBytes, 0);
        }
        public async Task Write(int index, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            var chunk = chunks[index];
            if (data.Length != chunk.Size)
                throw new InvalidDataException("重建块范围不匹配。");
            await bufferGate.WaitAsync(token);
            try
            {
                RequireIncomplete(index);
                const int size = BlockPipeline.PageSize;
                if (pageBytes != 0 && (pageStart + pageBytes != chunk.Offset || data.Length > size - pageBytes))
                    await FlushPageAsync(token);
                if (data.Length >= size)
                    await RandomAccess.WriteAsync(handle, data, chunk.Offset, token);
                else
                {
                    page ??= ArrayPool<byte>.Shared.Rent(size);
                    if (pageBytes == 0) pageStart = chunk.Offset;
                    data.CopyTo(page.AsMemory(pageBytes));
                    Volatile.Write(ref pageBytes, pageBytes + data.Length);
                }
            }
            finally { bufferGate.Release(); }
            Commit(index, token);
        }
        public void Checkpoint()
        {
            var metrics = OperationMetrics.Current;
            long start = metrics == null ? 0 : Stopwatch.GetTimestamp();
            bufferGate.Wait();
            try
            {
                lock (stateGate)
                {
                    if (metrics != null) Interlocked.Add(ref metrics.CheckpointWaitTicks, Stopwatch.GetTimestamp() - start);
                    if (changed.Count == 0) return;
                    if (!handle.IsClosed) FlushData(closing: false);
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
        void FlushData(bool closing)
        {
            FlushPage();
            if (closing && flushed && !sparse) return;
            // Finish allocation with the last checkpoint, retrying at close if necessary.
            if (sparse && (closing || sinceCheckpoint > 0 && completed[^1] && !completed.Contains(false)))
            {
                sparse = !Native.MakeSparse(handle, false);
                if (closing && sparse) throw new IOException("重建文件无法完成空间分配。");
            }
            OperationMetrics.Flush(file);
            flushed = true;
        }
        public void CloseData()
        {
            FlushData(closing: true);
            file.Dispose();
            reuse.RangeReader.Clear(linked ? null : DataPath);
        }
        public void Published(string target)
        {
            reuse.Register(target, chunks);
            journal.Delete();
        }
        public void Dispose()
        {
            try { FlushPage(); }
            finally
            {
                if (Interlocked.Exchange(ref page, null) is { } buffer) ArrayPool<byte>.Shared.Return(buffer);
                file.Dispose();
                lease.Dispose();
                bufferGate.Dispose();
            }
        }
    }
}
