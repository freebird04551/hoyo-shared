using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace HoYoShared.Core;

internal sealed class LauncherRecords(Func<byte[]> read)
{
    byte[]? snapshot;
    // HYP's local MMKV map: four-byte payload length, placeholder varint,
    // key/value pairs. Last write wins; empty values are tombstones.
    public static JsonElement? Parse(byte[] bytes, string biz)
    {
        if (bytes.Length < 5)
            throw new InvalidDataException("启动器记录过短。");
        int end = checked(4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        if (end > bytes.Length)
            throw new InvalidDataException("启动器记录截断。");
        var data = bytes.AsMemory(0, end);
        int pos = 4;
        BinaryData.Varint(data.Span, ref pos);
        var wanted = Encoding.UTF8.GetBytes(biz);
        ReadOnlyMemory<byte> found = default;
        while (pos < end)
        {
            var key = BinaryData.Blob(data, ref pos, "记录长度无效。");
            var value = BinaryData.Blob(data, ref pos, "记录长度无效。");
            if (key.Span.SequenceEqual(wanted)) found = value;
        }
        if (found.IsEmpty)
            return null;
        pos = 0;
        var json = BinaryData.Blob(found, ref pos, "记录长度无效。");
        if (pos != found.Length)
            throw new InvalidDataException("启动器记录格式变化。");
        var record = JsonElement.Parse(json.Span);
        return record.ValueKind == JsonValueKind.Object ? record
            : throw new InvalidDataException("启动器记录格式无效。");
    }
    internal LauncherRecords(string file) : this(() =>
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
    }) { }

    internal JsonElement? Read(string biz, CancellationToken token = default)
    {
        // The launcher may write or replace its MMKV file while discovery runs.
        // Accept a matching pair of bounded snapshots, without locking writers.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (snapshot != null) return Parse(snapshot, biz);
                var before = read();
                token.ThrowIfCancellationRequested();
                var after = read();
                token.ThrowIfCancellationRequested();
                if (!before.AsSpan().SequenceEqual(after))
                    throw new IOException("启动器安装记录正在更新。");
                var record = Parse(after, biz);
                snapshot = after;
                return record;
            }
            catch (Exception error) when (attempt < 3 && error is IOException or InvalidDataException or JsonException or OverflowException)
            {
                snapshot = null;
                token.WaitHandle.WaitOne(50 * (attempt + 1));
            }
        }
    }
}
