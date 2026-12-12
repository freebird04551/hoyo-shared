using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HoYoShared.Core;

internal sealed record RebuildState(string Tool, int Schema, string GameId, string Identity, bool[] Completed);

internal sealed class RebuildStore(Settings settings, BlockReuse reuse)
{
    const string Marker = ".hoyo-rebuild-store.json";
    readonly object gate = new();
    string Root => Paths.Safe(settings.CacheDir, "rebuild");
    bool ValidateRoot(bool create)
    {
        lock (gate)
        {
            string root = Root, marker = Paths.Safe(root, Marker);
            if (File.Exists(marker))
            {
                if (Json.Read<PoolMarker>(marker) is not { Tool: "HoYoSharedRebuilds", Schema: 1 } owned || owned.GameId != settings.GameId)
                    throw new IOException("重建缓存归属不匹配，请检查资源目录。");
                return true;
            }
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new IOException("重建缓存包含无法识别的文件，已停止处理。");
            if (!create) return false;
            Json.Write(marker, new PoolMarker("HoYoSharedRebuilds", 1, settings.GameId), durable: true);
            return true;
        }
    }
    static string Identity(Entry entry, string target) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        target = Path.GetFullPath(target).ToUpperInvariant(), entry.Size, entry.Md5,
        chunks = entry.Chunks.OrderBy(x => x.Offset).Select(x => new { x.Offset, x.Size, x.Md5 })
    })));
    public long AdditionalBytes(Entry entry, string target)
    {
        if (!ValidateRoot(false)) return entry.Size;
        string path = Paths.Safe(Root, Identity(entry, target) + ".data");
        var info = Native.TryStat(path);
        return info is { Links: 1 } && info.Length == entry.Size ? Math.Max(0, entry.Size - info.Allocation) : entry.Size;
    }
    public Session Open(Entry entry, string target)
    {
        ValidateRoot(true);
        return new(settings.GameId, Root, Identity(entry, target), entry, reuse);
    }
    public long Clear(CancellationToken token, Action<string> report)
    {
        if (!ValidateRoot(false)) return 0;
        reuse.ClearHandles();
        long removed = 0;
        foreach (string path in Directory.EnumerateFiles(Root))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 64 || name.Any(c => !char.IsAsciiHexDigitLower(c)) || Path.GetExtension(path) is not (".json" or ".data")) continue;
            string safe = Paths.Safe(Root, Path.GetFileName(path));
            var info = Native.Stat(safe);
            removed += Path.GetExtension(path) == ".data" ? (info.Links == 1 ? info.Allocation : 0) : info.Length;
            Native.DeleteName(safe);
            report("清理重建缓存：" + Path.GetFileName(path));
        }
        return removed;
    }

    internal sealed class Session : IDisposable
    {
        readonly string gameId, identity, statePath;
        readonly Entry entry;
        readonly Chunk[] chunks;
        readonly BlockReuse reuse;
        readonly FileStream lease;
        readonly FileStream file;
        readonly bool[] completed, indexed;
        readonly Stopwatch checkpoint = Stopwatch.StartNew();
        long sinceCheckpoint;
        bool dirty, closed, flushed;
        readonly bool discover;
        readonly bool sparse;
        public string DataPath { get; }
        public IReadOnlyList<Chunk> Chunks => chunks;
        public Session(string gameId, string root, string identity, Entry entry, BlockReuse reuse)
        {
            this.gameId = gameId; this.identity = identity; this.entry = entry; this.reuse = reuse;
            chunks = entry.Chunks.OrderBy(x => x.Offset).ToArray();
            statePath = Paths.Safe(root, identity + ".json");
            DataPath = Paths.Safe(root, identity + ".data");
            lease = new(Paths.Safe(root, identity + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                var info = Native.TryStat(DataPath);
                if (info is { Links: not 1 }) throw new IOException("重建缓存不能包含硬链接。");
                var saved = Json.ReadCache<RebuildState>(statePath);
                discover = info?.Length == entry.Size;
                completed = info?.Length == entry.Size && saved is { Tool: "HoYoSharedRebuild", Schema: 1 } && saved.GameId == gameId
                    && saved.Identity == identity && saved.Completed?.Length == chunks.Length ? saved.Completed : new bool[chunks.Length];
                indexed = new bool[chunks.Length];
                file = new(DataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous);
                sparse = info == null ? Native.MakeSparse(file.SafeFileHandle) : File.GetAttributes(DataPath).HasFlag(FileAttributes.SparseFile);
                if (file.Length != entry.Size) file.SetLength(entry.Size);
            }
            catch { file?.Dispose(); lease.Dispose(); throw; }
        }
        public async Task<long> Verify(CancellationToken token, Action<long, long> progress)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            long verified = 0;
            try
            {
                var ranges = discover ? Native.AllocatedRanges(file.SafeFileHandle, entry.Size, token) : null;
                int rangeIndex = 0;
                for (int i = 0; i < chunks.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var chunk = chunks[i];
                    if (ranges != null)
                        while (rangeIndex < ranges.Count && ranges[rangeIndex].Offset + ranges[rangeIndex].Length <= chunk.Offset) rangeIndex++;
                    if (discover && (ranges == null || rangeIndex < ranges.Count && ranges[rangeIndex].Offset < chunk.Offset + chunk.Size)) completed[i] = true;
                    if (!completed[i]) continue;
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                    int read = 0;
                    while (read < chunk.Size)
                    {
                        int count = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer.AsMemory(0, Math.Min(buffer.Length, chunk.Size - read)), chunk.Offset + read, token);
                        if (count == 0) break;
                        hash.AppendData(buffer, 0, count);
                        read += count;
                        progress(verified + read, entry.Size);
                    }
                    if (read != chunk.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != chunk.Md5)
                    { completed[i] = false; dirty = true; continue; }
                    verified += chunk.Size;
                    reuse.Register(DataPath, [chunk]);
                    indexed[i] = true;
                }
                return verified;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        public bool Contains(int index) => completed[index];
        public async Task Write(int index, byte[] data, CancellationToken token)
        {
            var chunk = chunks[index];
            if (data.Length != chunk.Size) throw new InvalidDataException("重建块范围不匹配。");
            if (file.Position != chunk.Offset) file.Position = chunk.Offset;
            await file.WriteAsync(data, token);
            completed[index] = true;
            dirty = true; flushed = false;
            sinceCheckpoint += data.Length;
            if (sinceCheckpoint >= 16 * 1024 * 1024 || checkpoint.Elapsed >= TimeSpan.FromSeconds(5)) Checkpoint();
        }
        public void Checkpoint()
        {
            if (!dirty) return;
            if (!closed) { file.Flush(true); flushed = true; }
            else if (!flushed) throw new IOException("重建数据尚未可靠落盘。");
            Json.Write(statePath, new RebuildState("HoYoSharedRebuild", 1, gameId, identity, completed), durable: true);
            dirty = false;
            sinceCheckpoint = 0;
            checkpoint.Restart();
            for (int i = 0; i < chunks.Length; i++)
                if (completed[i] && !indexed[i]) { reuse.Register(DataPath, [chunks[i]]); indexed[i] = true; }
        }
        public void CloseData()
        {
            if (sparse)
            {
                file.Flush();
                if (!Native.MakeSparse(file.SafeFileHandle, false)) throw new IOException("重建文件无法完成空间分配。");
                file.Flush(true);
            }
            else if (!flushed) file.Flush(true);
            flushed = true; file.Dispose(); closed = true; reuse.ClearHandles();
        }
        public void Published(string target)
        {
            reuse.Register(target, chunks);
            File.Delete(statePath);
        }
        public void Dispose() { file.Dispose(); lease.Dispose(); }
    }
}
