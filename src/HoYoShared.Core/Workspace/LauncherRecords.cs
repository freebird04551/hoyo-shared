using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace HoYoShared.Core;

internal static class LauncherRecords
{
    static ReadOnlySpan<byte> Blob(ReadOnlySpan<byte> bytes, ref int pos)
    {
        int n = checked((int)BinaryData.Varint(bytes, ref pos));
        if (n > bytes.Length - pos)
            throw new InvalidDataException("记录长度无效。");
        var b = bytes.Slice(pos, n);
        pos += n;
        return b;
    }
    // HYP's local MMKV map: four-byte payload length, placeholder varint,
    // key/value pairs. Last write wins; empty values are tombstones.
    public static JsonDocument? Parse(byte[] bytes, string biz)
    {
        if (bytes.Length < 5)
            throw new InvalidDataException("启动器记录过短。");
        int end = checked(4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        if (end > bytes.Length)
            throw new InvalidDataException("启动器记录截断。");
        var data = bytes.AsSpan(0, end);
        int pos = 4;
        BinaryData.Varint(data, ref pos);
        byte[]? found = null;
        while (pos < end)
        {
            string key = Encoding.UTF8.GetString(Blob(data, ref pos));
            var value = Blob(data, ref pos);
            if (key == biz)
                found = value.Length == 0 ? null : value.ToArray();
        }
        if (found is null)
            return null;
        pos = 0;
        var json = Blob(found, ref pos);
        if (pos != found.Length)
            throw new InvalidDataException("启动器记录格式变化。");
        var record = JsonDocument.Parse(json.ToArray());
        if (record.RootElement.ValueKind != JsonValueKind.Object)
        {
            record.Dispose();
            throw new InvalidDataException("启动器记录格式无效。");
        }
        return record;
    }
    internal static JsonDocument? ReadFile(string file, string biz, CancellationToken token = default) => ReadSnapshots(() =>
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > 16 * 1024 * 1024 || length > stream.Length - 4)
            throw new InvalidDataException("启动器记录长度无效。");
        byte[] bytes = new byte[4 + (int)length];
        header.CopyTo(bytes);
        stream.ReadExactly(bytes.AsSpan(4));
        return bytes;
    }, biz, token);

    internal static JsonDocument? ReadSnapshots(Func<byte[]> read, string biz, CancellationToken token)
    {
        // The launcher may write or replace its MMKV file while discovery runs.
        // Accept a matching pair of bounded snapshots, without locking writers.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var before = read();
                token.ThrowIfCancellationRequested();
                var after = read();
                token.ThrowIfCancellationRequested();
                if (!before.AsSpan().SequenceEqual(after))
                    throw new IOException("启动器安装记录正在更新。");
                return Parse(after, biz);
            }
            catch (Exception error) when (attempt < 3 && error is IOException or InvalidDataException or JsonException or OverflowException)
            {
                if (token.WaitHandle.WaitOne(50 * (attempt + 1)))
                    token.ThrowIfCancellationRequested();
            }
        }
    }
}
