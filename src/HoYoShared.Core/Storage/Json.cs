using System.Security.Cryptography;
using System.Text.Json;

namespace HoYoShared.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : default;
    internal static T? ReadCache<T>(string path, long? expectedLength = null)
    {
        using var input = OpenExisting(path);
        if (input == null || expectedLength.HasValue && input.Length != expectedLength) return default;
        try { return JsonSerializer.Deserialize<T>(input, Options); }
        catch (JsonException) { return default; }
    }
    public static void Write<T>(string path, T value, bool durable = false)
        => WriteAtomic(path, open => JsonSerializer.Serialize(open(), value, Options), durable);
    internal static string? WriteIfChanged<T>(string path, T value, CancellationToken token = default, string? pending = null)
    {
        using var digest = pending == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteAtomic(pending ?? path, open =>
        {
            using var original = (pending == null ? null : OpenExisting(pending)) ?? OpenExisting(path);
            using var comparison = new Comparison((Stream?)original ?? Stream.Null, open, token, digest);
            JsonSerializer.Serialize(comparison, value, Options);
            comparison.Finish();
        }, pending != null, token);
        return digest == null ? null : Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    internal static FileStream? OpenExisting(string path)
    {
        try { return new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // Serialize once. On the first difference, copy the matched prefix from the
    // locked original, then send all remaining bytes straight to the temp file.
    sealed class Comparison(Stream original, Func<FileStream> open, CancellationToken token, IncrementalHash? digest) : JsonSink
    {
        readonly byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        FileStream? output;
        long matched;
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            digest?.AppendData(bytes);
            while (!bytes.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(buffer.Length, bytes.Length);
                if (output == null)
                {
                    var part = buffer.AsSpan(0, size);
                    if (original.ReadAtLeast(part, size, false) == size && bytes[..size].SequenceEqual(part))
                        matched += size;
                    else StartWriting();
                }
                output?.Write(bytes[..size]);
                bytes = bytes[size..];
            }
        }
        void StartWriting()
        {
            output = open();
            original.Position = 0;
            while (matched > 0)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(buffer.Length, matched);
                original.ReadExactly(buffer, 0, size);
                output.Write(buffer, 0, size);
                matched -= size;
            }
        }
        public void Finish()
        {
            if (output == null && original.Length != matched) StartWriting();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            base.Dispose(disposing);
        }
    }
    internal static void WriteAtomic(string path, Action<Func<FileStream>> write, bool durable, CancellationToken token = default,
        Action<string>? publish = null)
    {
        token.ThrowIfCancellationRequested();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
            if (output == null) return;
            if (durable)
            {
                OperationMetrics.Flush(output);
                if (OperationMetrics.Active.Value is { } metrics) Interlocked.Add(ref metrics.DurableJsonBytes, output.Position);
            }
            else output.Flush();
            output.Dispose();
            token.ThrowIfCancellationRequested();
            if (publish == null) File.Move(temp, path, true);
            else publish(temp);
            output = null;
        }
        finally
        {
            output?.Dispose();
            if (output != null) File.Delete(temp);
        }
    }
}

internal abstract class JsonSink : Stream
{
    public abstract override void Write(ReadOnlySpan<byte> buffer);
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
