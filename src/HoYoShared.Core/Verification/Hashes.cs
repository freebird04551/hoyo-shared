namespace HoYoShared.Core;

public sealed class Hashes(string data, CancellationToken token = default, Action<Entry, long>? progress = null) : IDisposable
{
    static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdef");
    public static bool IsDigest(string? value) => value is { Length: 32 } && !value.AsSpan().ContainsAnyExcept(Hex);
    readonly HashIndex index = new(data);
    readonly UsnTracker usn = new();
    readonly object gate = new();
    readonly CancellationToken operationToken = token;
    readonly Stopwatch checkpoint = Stopwatch.StartNew();
    internal TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(30);
    internal void PrepareKeys<T>(T[] batch, int count, Func<T, string?> key, Func<T, string?>? digest = null)
    {
        lock (gate) index.Prepare(batch.AsSpan(0, count), key, digest);
    }
    internal static string DigestMemory(ReadOnlyMemory<byte> data) => Convert.ToHexStringLower(MD5.HashData(data.Span));
    public static string Digest(byte[] data) => DigestMemory(data);
    internal static bool FinishBlock(IncrementalHash hash, string expected)
    {
        Span<byte> digest = stackalloc byte[MD5.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        return MatchesHex(digest, expected);
    }
    internal static bool MatchesHex(ReadOnlySpan<byte> digest, ReadOnlySpan<char> expected)
    {
        Span<char> hex = stackalloc char[digest.Length * 2];
        return Convert.TryToHexStringLower(digest, hex, out _) && hex.SequenceEqual(expected);
    }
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
        string? digest = null;
        bool large = length >= 256L * 1024 * 1024;
        if (large && DirectReader.Prefer(path, f.SafeFileHandle, token))
        {
            try { digest = DirectReader.Digest(path, length, token, progress, Native.Stamp(f.SafeFileHandle).Id); }
            catch (Win32Exception error) when (error.NativeErrorCode is 1 or 50 or 87) { /* Fall back to buffered reads. */ }
        }
        if (digest == null && f.Position != 0) f.Position = 0;
        digest ??= ComputeDigest(f.Read, large ? 1 << 20 : 256 << 10, token, progress);
        stamp = tracker?.Probe(f.SafeFileHandle, path, contentRead: true) ?? default;
        return digest;
    }
    internal static string ComputeDigest(Func<Span<byte>, int> read, int size, CancellationToken token, Action<long>? progress, long limit = long.MaxValue)
    {
        using var rented = new RentedArray<byte>(size);
        return ComputeDigest(read, rented.Buffer.AsSpan(0, size), token, progress, limit);
    }
    internal static string ComputeDigest(Func<Span<byte>, int> read, Span<byte> buffer, CancellationToken token, Action<long>? progress, long limit = long.MaxValue)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long done = 0;
        progress?.Invoke(0);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = read(buffer);
            if (count == 0)
                break;
            if (count > limit - done) throw new InvalidDataException("资源块大小超出限制。");
            hash.AppendData(buffer[..count]);
            OperationMetrics.Current?.Hashed(count);
            done += count;
            progress?.Invoke(done);
        }
        token.ThrowIfCancellationRequested();
        return Finish(hash);
    }
    internal static string Finish(IncrementalHash hash)
    {
        Span<byte> digest = stackalloc byte[hash.HashLengthInBytes];
        hash.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }
    // An equal-length edit can restore LastWriteTime within the same ChangeTime tick.
    VerifiedHash? Lookup(string key) { lock (gate) return index.Get(key); }
    VerifiedHash? ValidateRead(string key, string path, SafeFileHandle? handle = null)
    {
        var value = Lookup(key);
        if (value?.ReadUsn is not { } sequence) return value;
        using var opened = handle == null ? Native.TryOpenReadFile(path) : null;
        return (handle ?? opened) is { } file && Native.FileUsn(file)?.Usn == sequence ? value : null;
    }
    void Report(Entry entry, long read, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        progress?.Invoke(entry, read);
    }
    Action<long>? ReadProgress(Entry entry, CancellationToken cancellation) =>
        progress == null && !cancellation.CanBeCanceled ? null : read => Report(entry, read, cancellation);
    void CheckCancellation(CancellationToken cancellation)
    {
        operationToken.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
    }
    public bool Matches(string p, Entry e, bool force = false, CancellationToken cancellation = default) =>
        Matches(p, e, force, cancellation, null);
    internal bool Matches(string p, Entry e, bool force, CancellationToken cancellation, Native.IHashStamp? existing, Action<long>? report = null)
    {
        CheckCancellation(cancellation);
        var probe = force ? default : usn.Probe(p);
        if (probe.Key is { } usnKey && Lookup(usnKey) is { } known)
            return (known.Digest, known.Size) == e.Key;
        existing ??= Native.TryStamp(p);
        if (existing?.Length != e.Size) return false;
        string fingerprint = existing.Fingerprint;
        if (!force && !probe.Available && ValidateRead(fingerprint, p) is { } cached)
            return cached.Digest == e.Md5;
        string digest = ReadDigest(p, operationToken, report ?? ReadProgress(e, cancellation), usn, out var stamp, e.Size);
        cancellation.ThrowIfCancellationRequested();
        if (Native.TryStamp(p)?.Fingerprint != fingerprint)
            throw new IOException("校验期间文件发生变化：" + e.Name);
        Remember(fingerprint, digest, e.Size, stamp);
        return digest == e.Md5;
    }
    void Remember(string key, string digest, long size, UsnProbe probe, bool published = false)
    {
        lock (gate)
        {
            index.Put(key, digest, size, published, probe.ReadUsn);
            if (probe.Key is { } usnKey)
                index.Put(usnKey, digest, size, published);
            if (checkpoint.Elapsed >= CheckpointInterval) SaveCheckpoint();
        }
    }
    internal void LinkVerified(string source, string target, Entry entry, Native.FileStamp? expected = null, CancellationToken cancellation = default)
    {
        using var file = VerifyForPublish(source, entry, cancellation: cancellation)
            ?? throw new IOException("发布来源校验失败：" + entry.Name);
        file.Publish(target, true, expected != null, expected);
    }
    // The read path is only valid together with the resolved-name check on the opened handle.
    internal VerifiedFile? OpenForVerification(string source, Entry entry, CancellationToken cancellation, bool confirmPath = true)
    {
        CheckCancellation(cancellation);
        var handle = Native.TryOpenReadFile(source);
        if (handle == null) return null;
        try
        {
            if (confirmPath) Native.ConfirmPath(handle, source);
            return new(this, handle, source, Native.ScanStamp(handle), entry, usn.Probe(handle, source), cancellation);
        }
        catch { handle.Dispose(); throw; }
    }
    internal VerifiedFile? VerifyForPublish(string source, Entry entry, bool force = false, CancellationToken cancellation = default)
    {
        var verified = OpenForVerification(source, entry, cancellation, confirmPath: false);
        if (verified == null) return null;
        bool keep = false;
        try { keep = verified.Check(force); return keep ? verified : null; }
        finally { if (!keep) verified.Dispose(); }
    }
    internal bool LinksMatch(IEnumerable<string> links, Native.Content expected, CancellationToken cancellation)
    {
        foreach (string path in links)
        {
            CheckCancellation(cancellation);
            if (Native.ContentStamp(path, confirmPath: true) != expected) return false;
        }
        return true;
    }
    internal sealed class VerifiedFile(Hashes owner, SafeFileHandle handle, string source,
        (Native.FileStamp Stamp, uint Links) file, Entry entry, UsnProbe stamp, CancellationToken cancellation) : IDisposable
    {
        FileStream? reader;
        bool verified, published;
        public string Path => source;
        internal Native.FileStamp Stamp => file.Stamp;
        internal (Native.FileStamp Stamp, uint Links) LinkedStamp => file;
        public bool SizeMatches => Stamp.Length == entry.Size;
        public string Identity => field ??= Stamp.Id;
        string Fingerprint => field ??= Stamp.Fingerprint;
        internal string? SecondaryKey => stamp.Available && SizeMatches ? Fingerprint : null;
        public string? Key => !SizeMatches ? null : stamp.Available ? stamp.Key : Fingerprint;
        bool CheckPaths(IEnumerable<string>? links = null)
        {
            bool linked = links == null || owner.LinksMatch(links, Stamp.ContentStamp, cancellation);
            owner.CheckCancellation(cancellation);
            // The handle excludes writers. Recheck the name without ChangeTime, which our own links can change.
            if (!Native.StillNamed(source, Stamp.ContentStamp))
                throw new IOException("校验期间文件发生变化：" + entry.Name);
            return linked;
        }
        internal bool? KnownMatch(bool confirmPath = true, bool freshOnly = false)
        {
            if (!SizeMatches) { if (confirmPath && !freshOnly) CheckPaths(); return false; }
            if (Key is not { } key || owner.ValidateRead(key, source, handle) is not { } known) return null;
            // A timestamp alone cannot prove that two names still refer to the bytes just read.
            if (freshOnly && (!known.ReadThisRun || stamp.Key == null && known.ReadUsn is not > 0)) return null;
            if (confirmPath) CheckPaths();
            if (freshOnly && OperationMetrics.Current is { } metrics) Interlocked.Add(ref metrics.AliasBytes, Stamp.Length);
            return (known.Digest, known.Size) == entry.Key;
        }
        public bool Check(bool force = false, IEnumerable<string>? links = null)
        {
            owner.CheckCancellation(cancellation);
            if (!SizeMatches)
                return false;
            bool? cached = force ? null : KnownMatch(confirmPath: false);
            string? digest = cached.HasValue ? null : Read();
            verified = cached ?? digest == entry.Md5;
            bool linked = CheckPaths(verified ? links : null);
            if (digest != null) owner.Remember(Fingerprint, digest, Stamp.Length, stamp);
            return verified && linked;
        }
        string Read()
        {
            if (Stamp.Length <= 4096)
            {
                // The read guard excludes writers. Small files need neither a stream nor a pooled buffer.
                Span<byte> bytes = stackalloc byte[(int)Stamp.Length];
                Span<byte> digest = stackalloc byte[MD5.HashSizeInBytes];
                owner.Report(entry, 0, cancellation);
                owner.CheckCancellation(cancellation);
                if (RandomAccess.Read(handle, bytes, 0) == bytes.Length)
                {
                    MD5.HashData(bytes, digest);
                    OperationMetrics.Current?.Hashed(bytes.Length);
                    if (!bytes.IsEmpty) owner.Report(entry, bytes.Length, cancellation);
                    stamp = owner.usn.Probe(handle, source, contentRead: true);
                    return MatchesHex(digest, entry.Md5) ? entry.Md5 : Convert.ToHexStringLower(digest);
                }
            }
            return ReadDigest(reader ??= new(handle, FileAccess.Read, 128 * 1024, false), source,
                owner.operationToken, owner.ReadProgress(entry, cancellation), owner.usn, out stamp, Stamp.Length);
        }
        public bool HasLinks(IEnumerable<string> paths) =>
            verified ? CheckPaths(paths) : throw new InvalidOperationException("文件尚未校验。");
        // A shared group can reuse one verified pool handle, but every link rechecks both names.
        public void Publish(string target, bool link, bool replace = true, Native.FileStamp? expectedTarget = null, bool reuseForLinks = false)
        {
            if (!verified || published) throw new InvalidOperationException("校验结果不可发布。");
            CheckPaths();
            if (link)
                Native.LinkVerified(source, target, Identity, replace, expectedTarget);
            else
                Native.MovePrivateFile(source, target, Identity, replace);
            var after = Native.TryStamp(target) ?? throw new IOException("发布目标丢失。");
            if (after.ContentStamp != Stamp.ContentStamp)
                throw new IOException("发布目标在处理期间发生变化：" + entry.Name);
            owner.Remember(after.Fingerprint, entry.Md5, entry.Size, owner.usn.Published(handle, target), published: true);
            published = !link || !reuseForLinks;
        }
        public void Dispose() { if (reader == null) handle.Dispose(); else reader.Dispose(); }
    }
    void SaveCheckpoint()
    {
        index.Save();
        checkpoint.Restart();
    }
    public void Save() { lock (gate) SaveCheckpoint(); }
    internal void SaveFinal() { lock (gate) index.Save(final: true); }
    public void Keep(IEnumerable<string> files, Action<string>? observed = null) => Keep(files, observed, null);
    internal void Keep(IEnumerable<string> files, Action<string>? observed, SharedPool? pool, Action<string>? visited = null)
    {
        var live = new HashSet<string>();
        void Retain(string file, Native.FileStamp stamp)
        {
            observed?.Invoke(stamp.Id);
            if (live.Add(stamp.Fingerprint) && usn.Probe(file).Key is { } key) live.Add(key);
        }
        pool?.Collect(retain: Retain, visited: visited);
        var batch = new (string Path, Native.FileStamp? Stamp)[VerificationScan.BatchSize];
        void Inspect(int i) => batch[i].Stamp = Native.TryStamp(batch[i].Path, confirmPath: true);
        using var paths = files.GetEnumerator();
        while (paths.MoveNext())
        {
            int count = 0;
            do { batch[count++].Path = paths.Current; } while (count < batch.Length && paths.MoveNext());
            pool?.Scheduler.Inspect(batch[0].Path, count, operationToken, Inspect);
            for (int i = 0; i < count; i++)
            {
                operationToken.ThrowIfCancellationRequested();
                if (pool == null) Inspect(i);
                if (batch[i].Stamp is { } info) Retain(batch[i].Path, info);
            }
            if (count < batch.Length) break;
        }
        lock (gate) index.Keep(live);
    }
    public void Dispose() { lock (gate) { try { index.Dispose(); } finally { usn.Dispose(); } } }
}
