using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace HoYoShared.Core;

// Each complete record is chained to the durable transaction header and previous
// record. An incomplete final append cannot have driven a live write.
internal sealed class PatchJournal(string path, string seed)
{
    internal const int MaximumBytes = 32 * 1024 * 1024;
    byte[] chain = Convert.FromHexString(seed);
    long committed, observedLength;
    string? identity;
    static void Independent(Native.FileInfo info)
    {
        if (info.Links != 1)
            throw new IOException("局部更新恢复记录不能使用硬链接。");
    }
    static byte[] Digest(byte[] previous, ReadOnlySpan<byte> length, ReadOnlySpan<byte> payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(previous);
        hash.AppendData(length);
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
    public IReadOnlyList<T> Read<T>() where T : class
    {
        committed = 0;
        observedLength = 0;
        chain = Convert.FromHexString(seed);
        var records = new List<T>();
        if (!File.Exists(path))
            return records;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var info = Native.Stat(file.SafeFileHandle);
        Independent(info);
        identity = info.Id;
        observedLength = file.Length;
        if (file.Length > MaximumBytes)
            throw new IOException("局部更新记录过大。");
        Span<byte> length = stackalloc byte[4], digest = stackalloc byte[32];
        while (file.Length - file.Position >= length.Length)
        {
            file.ReadExactly(length);
            int count = BinaryPrimitives.ReadInt32LittleEndian(length);
            if (count <= 0 || count > MaximumBytes - 36)
                throw new IOException("局部更新记录长度无效。");
            if (file.Length - file.Position < (long)count + digest.Length)
                break;
            byte[] payload = new byte[count];
            file.ReadExactly(payload);
            file.ReadExactly(digest);
            byte[] next = Digest(chain, length, payload);
            if (!CryptographicOperations.FixedTimeEquals(next, digest))
                throw new IOException("局部更新记录校验失败。");
            records.Add(JsonSerializer.Deserialize<T>(payload, Json.Options) ?? throw new IOException("局部更新记录为空。"));
            chain = next;
            committed = file.Position;
        }
        return records;
    }
    public void Append<T>(T record)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(record, Json.Options);
        if (payload.Length > MaximumBytes - 36 - committed)
            throw new IOException("局部更新记录过大，已停止修改并保留恢复数据。");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
        byte[] next = Digest(chain, length, payload);
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var info = Native.Stat(file.SafeFileHandle);
        Independent(info);
        if (identity != null && identity != info.Id || file.Length != observedLength)
            throw new IOException("局部更新记录在追加前发生变化。");
        file.SetLength(committed);
        file.Position = committed;
        file.Write(length);
        file.Write(payload);
        file.Write(next);
        OperationMetrics.Flush(file);
        identity = info.Id;
        chain = next;
        committed = file.Position;
        observedLength = committed;
    }
}
