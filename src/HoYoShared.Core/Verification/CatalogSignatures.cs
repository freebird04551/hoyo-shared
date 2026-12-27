namespace HoYoShared.Core;

// Keep the per-file JSON digest stable; the catalog hashes only names and file digests.
internal sealed record CatalogSignatures(string Catalog, byte[] Files)
{
    const int Size = SHA256.HashSizeInBytes;
    public int Count => Files.Length / Size;
    static Span<byte> DigestAt(byte[] files, int index) => files.AsSpan(checked(index * Size), Size);
    public string this[int i] => Convert.ToHexStringLower(DigestAt(Files, i));

    public bool Matches(int i, ReadOnlySpan<char> signature) => Hashes.MatchesHex(DigestAt(Files, i), signature);

    // Match exactly the fields written below. Region paths and CDN identifiers are not file content.
    static bool SameFile(Entry a, Entry b, CancellationToken token)
    {
        if (a.Key != b.Key || a.Chunks.Count != b.Chunks.Count) return false;
        if (a.Chunks == b.Chunks) return true;
        for (int i = 0; i < a.Chunks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var left = a.Chunks[i];
            var right = b.Chunks[i];
            if (!ReferenceEquals(left, right) && (left.Offset != right.Offset || left.Key != right.Key)) return false;
        }
        return true;
    }

    public static CatalogSignatures Create(IReadOnlyList<Entry> entries, CancellationToken token,
        KeyValuePair<Manifest, CatalogSignatures> baseline = default)
    {
        token.ThrowIfCancellationRequested();
        var previous = baseline.Key?.Entries;
        var known = baseline.Value;
        int prefix = 0;
        if (previous?.Count == entries.Count)
        {
            while (prefix < entries.Count && previous[prefix].Name == entries[prefix].Name && SameFile(previous[prefix], entries[prefix], token))
            { token.ThrowIfCancellationRequested(); prefix++; }
            if (prefix == entries.Count) return known!;
        }
        using var fileStream = new JsonHashStream();
        using var catalogStream = new JsonHashStream();
        using var file = new Utf8JsonWriter(fileStream);
        using var catalog = new Utf8JsonWriter(catalogStream);
        // Resize copies the common prefix only if the number of entries changed.
        var signatures = known?.Files ?? [];
        Array.Resize(ref signatures, checked(entries.Count * Size));
        Span<byte> hex = stackalloc byte[Size * 2];
        catalog.WriteStartArray();
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (i >= prefix && (previous == null || i >= previous.Count || !SameFile(previous[i], entry, token)))
            {
                // A path change alone can keep sharing the original file digests.
                if (signatures == known?.Files) signatures = (byte[])signatures.Clone();
                file.Reset(fileStream);
                file.WriteStartObject();
                file.WriteNumber("Size"u8, entry.Size);
                file.WriteString("Md5"u8, entry.Md5);
                file.WriteStartArray("Chunks"u8);
                foreach (var chunk in entry.Chunks)
                {
                    token.ThrowIfCancellationRequested();
                    file.WriteStartObject();
                    file.WriteNumber("Offset"u8, chunk.Offset);
                    file.WriteNumber("Size"u8, chunk.Size);
                    file.WriteString("Md5"u8, chunk.Md5);
                    file.WriteEndObject();
                    if (file.BytesPending >= 64 * 1024) file.Flush();
                }
                file.WriteEndArray();
                file.WriteEndObject();
                file.Flush();
                fileStream.Finish(DigestAt(signatures, i));
            }
            Convert.TryToHexStringLower(DigestAt(signatures, i), hex, out _);
            catalog.WriteStartObject();
            catalog.WriteString("Name"u8, entry.Name);
            catalog.WriteString("Signature"u8, hex);
            catalog.WriteEndObject();
            if (catalog.BytesPending >= 64 * 1024) catalog.Flush();
        }
        token.ThrowIfCancellationRequested();
        catalog.WriteEndArray();
        catalog.Flush();
        return new(catalogStream.Finish(), signatures);
    }
    internal static string Digest<T>(T value)
    {
        using var stream = new JsonHashStream();
        JsonSerializer.Serialize(stream, value);
        return stream.Finish();
    }
}
