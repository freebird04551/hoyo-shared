internal static class FixtureBytes
{
    public static byte[] Seeded(int seed, int size)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public static bool Matches(this MemoryStream output, ReadOnlySpan<byte> expected) =>
        output.TryGetBuffer(out var written) && written.AsSpan().SequenceEqual(expected);

    public static void Write(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

    public static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    public static byte[] Varint(ulong value)
    {
        List<byte> bytes = [];
        while (value >= 128)
        {
            bytes.Add((byte)((value & 127) | 128));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    public static byte[] Concat(params byte[][] arrays) => arrays.SelectMany(x => x).ToArray();
}
