using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;

namespace HoYoShared.Core;

public sealed class Hashes : IDisposable
{
    public static bool IsDigest(string? value) => value is { Length: 32 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    readonly HashIndex index;
    readonly UsnTracker usn = new();
    readonly object gate = new();
    readonly Dictionary<string, VerifiedFile> heldPatches = new(StringComparer.Ordinal);
    readonly CancellationToken token;
    readonly Action<Entry, long>? progress;
    readonly Stopwatch checkpoint = Stopwatch.StartNew();
    internal TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(30);
    internal void PrepareKeys(IEnumerable<string> keys) { lock (gate) index.Prepare(keys); }
    public Hashes(string data, CancellationToken token = default, Action<Entry, long>? progress = null)
    {
        this.token = token;
        this.progress = progress;
        index = new(data);
    }
    internal static string DigestMemory(ReadOnlyMemory<byte> data) => Convert.ToHexStringLower(MD5.HashData(data.Span));
    public static string Digest(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));
    public static string Digest(string path, CancellationToken token = default, Action<long>? progress = null) => ReadDigest(path, token, progress, null, out _);
    static string ReadDigest(string path, CancellationToken token, Action<long>? progress, UsnTracker? tracker, out UsnProbe stamp, long length = -1)
    {
        token.ThrowIfCancellationRequested();
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        return ReadDigest(f, path, token, progress, tracker, out stamp, length < 0 ? f.Length : length);
    }
    static string ReadDigest(FileStream f, string path, CancellationToken token, Action<long>? progress, UsnTracker? tracker, out UsnProbe stamp, long length)
    {
        token.ThrowIfCancellationRequested();
        if (!f.CanWrite && length >= 256L * 1024 * 1024)
        {
            bool direct = DirectReader.Prefer(path, f.SafeFileHandle, length, token);
            f.Position = 0;
            if (direct)
            {
                try
                { string result = DirectReader.Digest(path, length, token, progress, Native.Stamp(f.SafeFileHandle).Id); stamp = tracker?.Probe(f.SafeFileHandle, path) ?? default; return result; }
                catch (Win32Exception error) when (error.NativeErrorCode is 1 or 50 or 87) { f.Position = 0; }
            }
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            long read = 0;
            progress?.Invoke(0);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = f.Read(buffer, 0, buffer.Length);
                if (count == 0)
                    break;
                hash.AppendData(buffer, 0, count);
                if (OperationMetrics.Active.Value is { } metrics) Interlocked.Add(ref metrics.HashBytes, count);
                read += count;
                progress?.Invoke(read);
            }
            token.ThrowIfCancellationRequested();
            stamp = tracker?.Probe(f.SafeFileHandle, path) ?? default;
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    public bool Matches(string p, Entry e, bool force = false, CancellationToken cancellation = default)
    {
        token.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        using var held = BorrowHeld(p, e, cancellation);
        if (held != null)
            return held.Check(force);
        var probe = force ? default : usn.Probe(p);
        if (!force && probe.Key is { } usnKey)
            lock (gate)
                if (index.Get(usnKey) is { } known)
                    return known.Size == e.Size && known.Digest == e.Md5;
        var before = Native.TryStamp(p);
        if (before == null || before.Length != e.Size)
            return false;
        lock (gate)
            if (!force && !probe.Available && index.Get(before.Fingerprint) is { } cached)
                return cached.Digest == e.Md5;
        string digest = ReadDigest(p, token, progress == null && !cancellation.CanBeCanceled ? null : read =>
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Invoke(e, read);
        }, usn, out var stamp, before.Length);
        cancellation.ThrowIfCancellationRequested();
        if (Native.TryStamp(p)?.Fingerprint != before.Fingerprint)
            throw new IOException("校验期间文件发生变化：" + e.Name);
        Remember(before.Fingerprint, digest, e.Size, stamp.Key);
        return digest == e.Md5;
    }
    void Remember(string key, string digest, long size, string? usnKey)
    {
        lock (gate)
        {
            index.Put(key, digest, size);
            if (usnKey != null)
                index.Put(usnKey, digest, size);
            if (checkpoint.Elapsed >= CheckpointInterval)
                Save();
        }
    }
    internal void LinkVerified(string source, string target, Entry entry)
    {
        using var verified = VerifyForPublish(source, entry) ?? throw new IOException("发布来源校验失败：" + entry.Name);
        verified.Publish(target, link: true);
    }
    // The read path is only valid together with the resolved-name check on the opened handle.
    internal (string Path, VerifiedFile? File) OpenForScan(string root, string relative, Entry entry, CancellationToken cancellation)
    {
        string path = Paths.ReadPath(root, relative);
        return (path, OpenForVerification(path, entry, cancellation, confirmPath: true));
    }
    internal VerifiedFile? OpenForVerification(string source, Entry entry, CancellationToken cancellation, bool confirmPath = false)
    {
        token.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        var held = BorrowHeld(source, entry, cancellation, confirmPath);
        if (held != null)
            return held;
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        { handle = Native.OpenReadFile(source); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3) { return null; }
        FileStream? file = null;
        try
        {
            if (confirmPath) Native.ConfirmPath(handle, source);
            file = new(handle, FileAccess.Read, 128 * 1024, false);
            return new(this, file, source, Native.Stamp(handle), entry, usn.Probe(handle, source), cancellation);
        }
        catch { file?.Dispose(); handle.Dispose(); throw; }
    }
    internal VerifiedFile? VerifyForPublish(string source, Entry entry, bool force = false, CancellationToken cancellation = default)
    {
        var verified = OpenForVerification(source, entry, cancellation);
        if (verified == null)
            return null;
        try
        { if (verified.Check(force)) return verified; }
        catch { verified.Dispose(); throw; }
        verified.Dispose();
        return null;
    }
    VerifiedFile? BorrowHeld(string path, Entry entry, CancellationToken cancellation, bool confirmPath = false)
    {
        lock (gate)
        {
            if (heldPatches.Count == 0)
                return null;
            var info = Native.TryStamp(path, confirmPath);
            return info != null && heldPatches.TryGetValue(info.Id, out var held) ? held.Borrow(path, entry, cancellation) : null;
        }
    }
    // The caller has proved the whole target digest and read back every written
    // byte under this exclusive file object. Ownership transfers on success.
    internal VerifiedFile HoldPatched(FileStream original, string source, Entry entry, string digest, CancellationToken cancellation)
    {
        if (digest != entry.Md5)
            throw new InvalidDataException("共享更新摘要不匹配。");
        var info = Native.Stamp(original.SafeFileHandle);
        if (info.Length != entry.Size)
            throw new IOException("共享文件长度发生变化。");
        var pin = new VerifiedFile(this, original, source, info, entry, usn.Probe(original.SafeFileHandle, source), cancellation, held: true);
        lock (gate)
            heldPatches.Add(info.Id, pin);
        return pin;
    }
    internal sealed class VerifiedFile(Hashes owner, FileStream file, string source, Native.FileStamp info, Entry entry, UsnProbe stamp, CancellationToken cancellation,
        VerifiedFile? parent = null, bool held = false) : IDisposable
    {
        readonly bool exclusive = held;
        bool verified = held, published;
        public bool SizeMatches => info.Length == entry.Size;
        public string Identity => info.Id;
        public string? Key => stamp.Available ? stamp.Key : info.Fingerprint;
        internal VerifiedFile Borrow(string path, Entry requested, CancellationToken token) => new(owner, file, path, info, requested, stamp, token, this);
        void Current()
        {
            owner.token.ThrowIfCancellationRequested();
            cancellation.ThrowIfCancellationRequested();
            // This handle excludes writers. Creating and removing our own links changes ChangeTime.
            if (Native.Stamp(file.SafeFileHandle).ContentStamp != info.ContentStamp || Native.TryStamp(source)?.ContentStamp != info.ContentStamp)
                throw new IOException("校验期间文件发生变化：" + entry.Name);
        }
        public bool Check(bool force = false)
        {
            if (parent == null)
                return CheckCore(force);
            lock (owner.gate)
            {
                parent.Current();
                if (force)
                    return CheckCore(true);
                Current();
                return verified = parent.verified && entry.Md5 == parent.entryDigest && SizeMatches;
            }
        }
        string entryDigest => entry.Md5;
        VerifiedHash? Cached()
        {
            lock (owner.gate)
                return Key is { } key ? owner.index.Get(key) : null;
        }
        internal bool? KnownMatch()
        {
            Current();
            var cached = Cached();
            return cached is { } known ? known.Digest == entry.Md5 && known.Size == entry.Size : null;
        }
        bool CheckCore(bool force)
        {
            owner.token.ThrowIfCancellationRequested();
            cancellation.ThrowIfCancellationRequested();
            if (!SizeMatches)
                return false;
            if (exclusive && !force)
            { Current(); return verified; }
            VerifiedHash? cached = force ? null : Cached();
            string digest;
            if (cached != null)
                digest = cached.Value.Digest;
            else
            {
                file.Position = 0;
                digest = ReadDigest(file, source, owner.token, read =>
                { cancellation.ThrowIfCancellationRequested(); owner.progress?.Invoke(entry, read); }, owner.usn, out stamp, info.Length);
            }
            Current();
            if (cached == null)
                owner.Remember(info.Fingerprint, digest, info.Length, stamp.Key);
            verified = digest == entry.Md5 && (cached == null || cached.Value.Size == entry.Size);
            return verified;
        }
        public bool HasLinks(IReadOnlyList<string> paths)
        {
            if (!verified)
                throw new InvalidOperationException("文件尚未校验。");
            foreach (string path in paths)
            {
                owner.token.ThrowIfCancellationRequested();
                cancellation.ThrowIfCancellationRequested();
                if (Native.TryStamp(path, confirmPath: true)?.ContentStamp != info.ContentStamp)
                    return false;
            }
            Current();
            return true;
        }
        public void Publish(string target, bool link, bool replace = true)
        {
            if (!verified || published)
                throw new InvalidOperationException("校验结果不可发布。");
            Current();
            if (link)
                Native.LinkVerified(source, target, info.Id);
            else
                Native.MovePrivateFile(source, target, info.Id, replace);
            var after = Native.TryStamp(target) ?? throw new IOException("发布目标丢失。");
            if (after.Id != info.Id)
                throw new IOException("发布目标在处理期间发生变化：" + entry.Name);
            owner.Remember(after.Fingerprint, entry.Md5, entry.Size, owner.usn.Probe(file.SafeFileHandle, target).Key);
            published = true;
        }
        public void Dispose()
        {
            if (parent != null)
                return;
            if (exclusive)
                lock (owner.gate)
                    if (owner.heldPatches.GetValueOrDefault(info.Id) == this)
                        owner.heldPatches.Remove(info.Id);
            file.Dispose();
        }
    }
    public void Save()
    {
        lock (gate)
        {
            index.Save();
            checkpoint.Restart();
        }
    }
    public void Keep(IEnumerable<string> files, Action<Native.FileInfo>? observed = null)
    {
        var live = new HashSet<string>();
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            if (Native.TryStat(file) is { } info)
            {
                observed?.Invoke(info);
                live.Add(info.Fingerprint);
                if (usn.Probe(file).Key is { } key)
                    live.Add(key);
            }
        }
        lock (gate)
        {
            index.Keep(live);
        }
    }
    public void Dispose() { lock (gate) { try { index.Dispose(); } finally { usn.Dispose(); } } }
}
