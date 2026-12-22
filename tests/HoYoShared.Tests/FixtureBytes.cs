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
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write7BitEncodedInt64(unchecked((long)value));
        return stream.ToArray();
    }

    public static byte[] LengthPrefixed(byte[] bytes) => [.. Varint((ulong)bytes.Length), .. bytes];

    public static byte[] Concat(params IEnumerable<byte[]> arrays) => arrays.SelectMany(x => x).ToArray();
}
