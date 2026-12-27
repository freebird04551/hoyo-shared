namespace HoYoShared.Core;

internal readonly struct RentedArray<T>(int size, ArrayPool<T>? pool = null) : IDisposable
{
    public T[] Buffer { get; } = (pool ?? ArrayPool<T>.Shared).Rent(size);
    public void Dispose() => (pool ?? ArrayPool<T>.Shared).Return(Buffer);
}

internal static class BinaryData
{
    public static ReadOnlyMemory<byte> Blob(ReadOnlyMemory<byte> bytes, ref int position, string invalidLength)
    {
        int length = checked((int)Varint(bytes.Span, ref position));
        if (length > bytes.Length - position)
            throw new InvalidDataException(invalidLength);
        var value = bytes.Slice(position, length);
        position += length;
        return value;
    }
    public static ulong Varint(ReadOnlySpan<byte> bytes, ref int position)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (position >= bytes.Length)
                throw new InvalidDataException("数据截断。");
            byte current = bytes[position++];
            if (shift == 63 && current > 1)
                break;
            value |= (ulong)(current & 127) << shift;
            if (current < 128)
                return value;
        }
        throw new InvalidDataException("整数溢出。");
    }
}
