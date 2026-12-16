namespace HoYoShared.Core;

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
        for (int index = 0; index < 10; index++)
        {
            if (position >= bytes.Length)
                throw new InvalidDataException("数据截断。");
            byte current = bytes[position++];
            if (index == 9 && current > 1)
                throw new InvalidDataException("整数溢出。");
            value |= (ulong)(current & 127) << (index * 7);
            if (current < 128)
                return value;
        }
        throw new InvalidDataException("整数长度无效。");
    }
}
