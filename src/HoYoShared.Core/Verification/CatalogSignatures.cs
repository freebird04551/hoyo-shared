using System.Security.Cryptography;
using System.Text.Json;

namespace HoYoShared.Core;

// Keep the per-file JSON digest stable; the catalog hashes only names and file digests.
internal sealed record CatalogSignatures(string Catalog, string[] Files)
{
    public static CatalogSignatures Create(IReadOnlyList<Entry> entries, CancellationToken token)
    {
        using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var catalogHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fileStream = new HashStream(fileHash);
        using var catalogStream = new HashStream(catalogHash);
        using var file = new Utf8JsonWriter(fileStream);
        using var catalog = new Utf8JsonWriter(catalogStream);
        var signatures = new string[entries.Count];
        Span<byte> digest = stackalloc byte[32];
        catalog.WriteStartArray();
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[i];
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
            }
            file.WriteEndArray();
            file.WriteEndObject();
            file.Flush();
            fileHash.GetHashAndReset(digest);
            string signature = signatures[i] = Convert.ToHexStringLower(digest);
            catalog.WriteStartObject();
            catalog.WriteString("Name"u8, entry.Name);
            catalog.WriteString("Signature"u8, signature);
            catalog.WriteEndObject();
        }
        token.ThrowIfCancellationRequested();
        catalog.WriteEndArray();
        catalog.Flush();
        catalogHash.GetHashAndReset(digest);
        return new(Convert.ToHexStringLower(digest), signatures);
    }
    internal static string Digest<T>(T value)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new HashStream(hash);
        JsonSerializer.Serialize(stream, value);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
    sealed class HashStream(IncrementalHash hash) : Stream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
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
}
