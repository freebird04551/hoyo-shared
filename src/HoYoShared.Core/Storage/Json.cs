using System.Text.Json;

namespace HoYoShared.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static T? Read<T>(string path) => File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) : default;
    internal static T? ReadCache<T>(string path)
    {
        try
        { return Read<T>(path); }
        catch (JsonException) { return default; }
    }
    public static void Write<T>(string path, T value, bool durable = false)
        => WriteAtomic(path, file => JsonSerializer.Serialize(file, value, Options), durable);
    internal static void WriteIfChanged<T>(string path, T value, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (!SameContents(path, content, token))
            WriteAtomic(path, file => file.Write(content), false, token);
    }
    static bool SameContents(string path, ReadOnlySpan<byte> content, CancellationToken token)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            if (file.Length != content.Length)
                return false;
            Span<byte> buffer = stackalloc byte[4096];
            int offset = 0;
            while (offset < content.Length)
            {
                token.ThrowIfCancellationRequested();
                int read = file.Read(buffer[..Math.Min(buffer.Length, content.Length - offset)]);
                if (read == 0 || !buffer[..read].SequenceEqual(content.Slice(offset, read)))
                    return false;
                offset += read;
            }
            token.ThrowIfCancellationRequested();
            return file.ReadByte() == -1;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    static void WriteAtomic(string path, Action<FileStream> write, bool durable, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(file);
                file.Flush(durable);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
