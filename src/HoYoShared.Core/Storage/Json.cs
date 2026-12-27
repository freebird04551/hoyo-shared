namespace HoYoShared.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };
    static JsonSerializerOptions Format<T>(T value) => value is Manifest ? Compact : Options;
    public static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : default;
    internal static T? ReadCache<T>(string path)
    {
        using var input = OpenExisting(path);
        if (input == null) return default;
        try { return JsonSerializer.Deserialize<T>(input, Options); }
        catch (JsonException) { return default; }
    }
    public static void Write<T>(string path, T value, bool durable = false)
        => WriteAtomic(path, open => JsonSerializer.Serialize(open(), value, Format(value)), durable);
    internal static (string Digest, bool Replaced) WriteIfChanged<T>(string path, T value, CancellationToken token = default)
    {
        string? digest = null;
        bool replaced = WriteAtomic(path, open => digest = Compare(path, value, token, open).Digest, durable: false, token);
        return (digest!, replaced);
    }

    // Without an output factory this measures only the bytes that would need a temporary file.
    internal static (long Bytes, string? Digest) Compare<T>(string path, T value, CancellationToken token, Func<FileStream>? open = null)
    {
        token.ThrowIfCancellationRequested();
        using var original = OpenExisting(path);
        using RentedArray<byte>? rented = original == null ? null : new(Compact.DefaultBufferSize);
        using var comparison = new Comparison((Stream?)original ?? Stream.Null, open, rented?.Buffer ?? [], token);
        JsonSerializer.Serialize(comparison, value, Format(value));
        return comparison.Result();
    }

    internal static FileStream? OpenExisting(string path)
    {
        try { return new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // Serialize once. On the first difference, copy the matched prefix from the
    // locked original, then send all remaining bytes straight to the temp file.
    sealed class Comparison(Stream original, Func<FileStream>? open, byte[] buffer, CancellationToken token) : JsonHashStream
    {
        // A new manifest can stream straight to the staging file without a comparison buffer.
        Stream? output = original == Stream.Null ? open?.Invoke() ?? Stream.Null : null;
        long length;
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            var rest = bytes;
            while (!rest.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(Compact.DefaultBufferSize, rest.Length);
                if (output == null)
                {
                    var part = buffer.AsSpan(0, size);
                    if (original.ReadAtLeast(part, size, false) != size || !rest[..size].SequenceEqual(part))
                        StartWriting();
                }
                if (output == Stream.Null) { length += rest.Length; return; }
                output?.Write(rest[..size]);
                length += size;
                rest = rest[size..];
            }
            base.Write(bytes);
        }
        void StartWriting()
        {
            if (open == null) { output = Stream.Null; return; }
            output = open();
            original.Position = 0;
            for (long left = length; left > 0; left -= buffer.Length)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(buffer.Length, left);
                original.ReadExactly(buffer, 0, size);
                output.Write(buffer, 0, size);
            }
        }
        public (long Bytes, string? Digest) Result()
        {
            if (output == null && original.Length != length) StartWriting();
            return (output == null ? 0 : length, output == Stream.Null ? null : Finish());
        }
    }
    internal static bool WriteAtomic(string path, Action<Func<FileStream>> write, bool durable, CancellationToken token = default,
        bool overwrite = true)
    {
        token.ThrowIfCancellationRequested();
        string temp = Native.TemporaryName(path, ".tmp");
        FileStream? output = null;
        FileStream Open()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return output = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        try
        {
            write(Open);
            token.ThrowIfCancellationRequested();
            if (output == null) return false;
            if (durable)
            {
                OperationMetrics.Flush(output);
                if (OperationMetrics.Current is { } metrics) Interlocked.Add(ref metrics.DurableJsonBytes, output.Position);
            }
            output.Dispose();
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite);
            output = null;
            return true;
        }
        finally
        {
            output?.Dispose();
            if (output != null) File.Delete(temp);
        }
    }
}

internal sealed class JsonInput(Func<Span<byte>, int> read, CancellationToken cancellation) : ReadOnlyStream
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        cancellation.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        return new(read(buffer.Span));
    }
}

internal abstract class JsonSink : NonSeekableStream
{
    public abstract override void Write(ReadOnlySpan<byte> buffer);
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal class JsonHashStream : JsonSink
{
    readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
    public void Finish(Span<byte> digest) => hash.GetHashAndReset(digest);
    public string Finish() => Hashes.Finish(hash);
    protected override void Dispose(bool disposing) { if (disposing) hash.Dispose(); base.Dispose(disposing); }
}
