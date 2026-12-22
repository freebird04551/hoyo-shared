using Microsoft.Win32.SafeHandles;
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
            bool direct = DirectReader.Prefer(path, f.SafeFileHandle, token);
            f.Position = 0;
            if (direct)
            {
                try
                {
                    string result = DirectReader.Digest(path, length, token, progress, Native.Stamp(f.SafeFileHandle).Id);
                    stamp = tracker?.Probe(f.SafeFileHandle, path, contentRead: true) ?? default;
                    return result;
                }
                catch (Win32Exception error) when (error.NativeErrorCode is 1 or 50 or 87) { f.Position = 0; }
            }
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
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
            stamp = tracker?.Probe(f.SafeFileHandle, path, contentRead: true) ?? default;
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    // An equal-length edit can restore LastWriteTime within the same ChangeTime tick.
    static VerifiedHash? ValidateRead(VerifiedHash? value, string path, SafeFileHandle? handle = null)
    {
        if (value?.ReadUsn is not { } sequence) return value;
        using var opened = handle == null ? Native.TryOpenReadFile(path) : null;
        return (handle ?? opened) is { } file && Native.FileUsn(file)?.Usn == sequence ? value : null;
    }
    // Rollback may run after cancellation. Only an exclusive patch handle or an
    // exact, still valid verification record can substitute for reading the file.
    internal string RecoveryDigest(string path, Native.FileStamp stamp, CancellationToken cancellation = default)
    {
        lock (gate)
        {
            if (heldPatches.TryGetValue(stamp.Id, out var pin)) return pin.PinnedDigest(stamp);
            if (ValidateRead(index.Get(stamp.Fingerprint), path) is { } cached && cached.Size == stamp.Length)
                return cached.Digest;
        }
        return Digest(path, cancellation);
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
            if (!force && !probe.Available && ValidateRead(index.Get(before.Fingerprint), p) is { } cached)
                return cached.Digest == e.Md5;
        string digest = ReadDigest(p, token, progress == null && !cancellation.CanBeCanceled ? null : read =>
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Invoke(e, read);
        }, usn, out var stamp, before.Length);
        cancellation.ThrowIfCancellationRequested();
        if (Native.TryStamp(p)?.Fingerprint != before.Fingerprint)
            throw new IOException("校验期间文件发生变化：" + e.Name);
        Remember(before.Fingerprint, digest, e.Size, stamp);
        return digest == e.Md5;
    }
    void Remember(string key, string digest, long size, UsnProbe probe, bool published = false)
    {
        lock (gate)
        {
            index.Put(key, digest, size, published, probe.ReadUsn);
            if (probe.Key is { } usnKey)
                index.Put(usnKey, digest, size, published);
            if (checkpoint.Elapsed >= CheckpointInterval)
                Save();
        }
    }
    // Hold the surviving name against writers until the removed name closes. Only carry
    // over a digest already verified under the exact pre-unlink fingerprint or USN.
    internal void RetireBackup(string path, string id, string survivor, SafeFileHandle guard)
    {
        var before = Native.Stamp(guard);
        if (before.Id != id) throw new IOException("保留的硬链接身份不符：" + survivor);
        var probe = usn.Probe(guard, survivor);
        var key = probe.Available ? probe.Key : before.Fingerprint;
        VerifiedHash? known;
        lock (gate) known = key == null ? null : index.Cached(key);
        known = ValidateRead(known, survivor, guard);
        Native.DeleteName(path, id);
        if (known is not { } value || value.Size != before.Length) return;
        if (before.FingerprintAfterUnlink(guard) is { } fingerprint)
            Remember(fingerprint, value.Digest, value.Size, usn.Published(guard, survivor), published: true);
    }
    internal void LinkVerified(string source, string target, Entry entry)
    {
        using var file = OpenForVerification(source, entry, default);
        if (file?.TryPublishLink(target) != true) throw new IOException("发布来源校验失败：" + entry.Name);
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
        SafeFileHandle? handle;
        try { handle = Native.TryOpenReadFile(source); }
        catch (Win32Exception error) when (error.NativeErrorCode == 32)
        {
            // Only a live exclusive patch can lend its handle on a sharing violation.
            if (BorrowHeld(source, entry, cancellation, confirmPath) is { } held) return held;
            throw;
        }
        if (handle == null) return null;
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
        internal string PinnedDigest(Native.FileStamp stamp) =>
            exclusive && verified && stamp.ContentStamp == info.ContentStamp && Native.Stamp(file.SafeFileHandle).ContentStamp == info.ContentStamp
                ? entry.Md5 : throw new IOException("受保护的补丁文件发生变化：" + entry.Name);
        string entryDigest => entry.Md5;
        bool? CachedMatch()
        {
            VerifiedHash? cached;
            lock (owner.gate)
                cached = Key is { } key ? ValidateRead(owner.index.Get(key), source, file.SafeFileHandle) : null;
            return cached is { } known ? known.Digest == entry.Md5 && known.Size == entry.Size : null;
        }
        internal bool? KnownMatch()
        {
            Current();
            return CachedMatch();
        }
        bool CheckCore(bool force)
        {
            owner.token.ThrowIfCancellationRequested();
            cancellation.ThrowIfCancellationRequested();
            if (!SizeMatches)
                return false;
            if (exclusive && !force)
            { Current(); return verified; }
            if (!force && CachedMatch() is bool match)
            {
                Current();
                return verified = match;
            }
            file.Position = 0;
            string digest = ReadDigest(file, source, owner.token, read =>
            { cancellation.ThrowIfCancellationRequested(); owner.progress?.Invoke(entry, read); }, owner.usn, out stamp, info.Length);
            Current();
            owner.Remember(info.Fingerprint, digest, info.Length, stamp);
            return verified = digest == entry.Md5;
        }
        // Publish and HasLinks both recheck identity under this same writer-excluding handle.
        bool CheckForLink()
        {
            if (parent != null || !SizeMatches || CachedMatch() is not bool match) return Check();
            verified = match;
            if (!verified) Current();
            return verified;
        }
        public bool CheckShared(IEnumerable<string> paths) => CheckForLink() && HasLinks(paths);
        public bool TryPublishLink(string target)
        {
            if (!CheckForLink()) return false;
            Publish(target, link: true);
            return true;
        }
        public bool HasLinks(IEnumerable<string> paths)
        {
            if (!verified)
                throw new InvalidOperationException("文件尚未校验。");
            foreach (string path in paths)
            {
                owner.token.ThrowIfCancellationRequested();
                cancellation.ThrowIfCancellationRequested();
                if (Native.TryStamp(path, confirmPath: true)?.ContentStamp != info.ContentStamp)
                { Current(); return false; }
            }
            Current();
            return true;
        }
        public void Publish(string target, bool link, bool replace = true, Native.FileStamp? expectedTarget = null)
        {
            if (!verified || published)
                throw new InvalidOperationException("校验结果不可发布。");
            Current();
            if (link)
                Native.LinkVerified(source, target, info.Id, expectedTarget: expectedTarget);
            else
                Native.MovePrivateFile(source, target, info.Id, replace);
            RememberPublication(target);
            published = true;
        }
        void RememberPublication(string target)
        {
            var after = Native.TryStamp(target) ?? throw new IOException("发布目标丢失。");
            if (after.ContentStamp != info.ContentStamp)
                throw new IOException("发布目标在处理期间发生变化：" + entry.Name);
            owner.Remember(after.Fingerprint, entry.Md5, entry.Size, owner.usn.Published(file.SafeFileHandle, target), published: true);
        }
        bool AcceptHandoff(Native.FileStamp previous, UsnProbe journal)
        {
            if (info.Id != previous.Id) return false;
            if (info == previous && (!journal.Available || journal.Key != null && journal == stamp))
                return verified = true;
            return Check(force: true);
        }
        public VerifiedFile RetirePatch(string next)
        {
            Current();
            var last = Native.Stamp(file.SafeFileHandle);
            var journal = owner.usn.Probe(file.SafeFileHandle, source);
            // The writer pins the old name. Hand off to the surviving name before
            // unlinking, or NTFS can defer the final ChangeTime until writer close.
            Dispose();
            var survivor = owner.OpenForVerification(next, entry, cancellation, confirmPath: true)
                ?? throw new IOException("共享更新目标丢失。");
            try
            {
                if (!survivor.AcceptHandoff(last, journal))
                    throw new IOException("共享文件在提交期间发生变化。");
                Native.DeleteName(source, info.Id);
                survivor.Current();
                survivor.RememberPublication(next);
                return survivor;
            }
            catch { survivor.Dispose(); throw; }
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
            if (Native.TryStat(file, confirmPath: true) is { } info)
            {
                observed?.Invoke(info);
                live.Add(info.Fingerprint);
                if (usn.Probe(file).Key is { } key)
                    live.Add(key);
            }
        }
        lock (gate) index.Keep(live);
    }
    public void Dispose() { lock (gate) { try { index.Dispose(); } finally { usn.Dispose(); } } }
}
