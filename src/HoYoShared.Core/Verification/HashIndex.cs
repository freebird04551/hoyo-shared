namespace HoYoShared.Core;

internal readonly record struct VerifiedHash(string Digest, long Size, long? ReadUsn = null, bool ReadThisRun = false);

// Only changed rows are committed; unchanged checks never rewrite the index.
internal sealed class HashIndex(string directory) : IDisposable
{
    const int LookupLimit = 100_000;
    readonly Dictionary<string, VerifiedHash> pending = [];
    readonly Dictionary<string, VerifiedHash?> lookups = [];
    readonly Queue<string> lookupOrder = new();
    HashSet<string>? retained;
    SqliteConnection? connection;
    SqliteCommand? lookup, batch;
    readonly Dictionary<string, string?> wanted = [];
    bool? exists;
    bool needsSchema;
    bool Exists => exists ??= File.Exists(files.FilePath);
    readonly SqliteIndex files = new(directory, WorkspaceLayout.VerificationIndex, "校验索引", applicationId: 0x48595348, currentVersion: 1);

    SqliteConnection Open()
    {
        if (connection != null) return connection;
        connection = files.Open(out needsSchema, 8192);
        connection.CreateFunction<string, bool>("is_live", key => retained!.Contains(key));
        exists = true;
        return connection;
    }
    void Close()
    {
        lookup?.Dispose(); lookup = null;
        batch?.Dispose(); batch = null;
        connection?.Dispose(); connection = null;
    }
    static VerifiedHash? ReadHash(SqliteDataReader row, string? expected)
    {
        if (row.IsDBNull(0) || row.IsDBNull(1)) return null;
        // Identical catalog and SQL digests can share the manifest string.
        Span<char> buffer = stackalloc char[32];
        var stored = SqliteIndex.Text(row, 0, buffer);
        string digest = expected != null && stored.SequenceEqual(expected) ? expected : stored.ToString();
        long size = row.GetInt64(1);
        return Hashes.IsDigest(digest) && size >= 0 ? new(digest, size) : null;
    }
    public void Prepare(ReadOnlySpan<string?> keys) => Prepare(keys, static key => key);
    public void Prepare<T>(ReadOnlySpan<T> items, Func<T, string?> select, Func<T, string?>? digest = null)
    {
        if (!Exists) return;
        // Prefetch one scan batch. Get still handles any key not prefetched.
        wanted.Clear();
        foreach (var item in items)
            if (select(item) is { } key && !pending.ContainsKey(key) && !lookups.ContainsKey(key)
                && wanted.TryAdd(key, digest?.Invoke(item)) && wanted.Count == VerificationScan.MaxBatch) break;
        if (wanted.Count > 0) Fetch(ref batch);
    }
    void Fetch(ref SqliteCommand? command)
    {
        try
        {
            var database = Open();
            if (needsSchema) return;
            command ??= database.CreateCommand();
            SqliteIndex.PrepareKeys(command, wanted.Keys, static keys => "SELECT digest,size,key FROM hashes WHERE key IN " + keys);
            using var rows = SqliteIndex.ReadRows(command);
            foreach (string key in wanted.Keys) CacheLookup(key, null);
            // Reuse the just-cached fingerprint strings for ordinary ASCII keys.
            var cache = wanted.GetAlternateLookup<ReadOnlySpan<char>>();
            Span<char> keyBuffer = stackalloc char[128];
            while (rows.Read())
                if (cache.TryGetValue(SqliteIndex.Text(rows, 2, keyBuffer), out var key, out var expected))
                    lookups[key] = ReadHash(rows, expected);
        }
        catch (SqliteException error) when (SqliteIndex.IsCorrupt(error))
        {
            Close();
            files.DeleteFiles();
            exists = false; needsSchema = false;
            lookups.Clear(); lookupOrder.Clear();
        }
    }
    public VerifiedHash? Get(string key, bool cacheOnly = false)
    {
        if (pending.TryGetValue(key, out var value)) return value;
        if (lookups.TryGetValue(key, out var cached)) return cached;
        if (cacheOnly || !Exists) return null;
        wanted.Clear();
        wanted.Add(key, null);
        Fetch(ref lookup);
        return lookups.GetValueOrDefault(key);
    }

    public void Put(string key, string digest, long size, bool published = false, long? readUsn = null)
    {
        var value = new VerifiedHash(digest, size, readUsn, !published);
        // Only digest and size persist. Keep the extra read evidence in memory.
        if (Get(key, published) is not { } prior || (prior.Digest, prior.Size) != (digest, size) || pending.ContainsKey(key))
            pending[key] = value;
        else if (prior != value) lookups[key] = value;
    }
    void CacheLookup(string key, VerifiedHash? value)
    {
        CollectionsMarshal.GetValueRefOrAddDefault(lookups, key, out bool cached) = value;
        if (cached) return;
        if (lookups.Count > LookupLimit) lookups.Remove(lookupOrder.Dequeue());
        lookupOrder.Enqueue(key);
    }
    public void Keep(HashSet<string> keys)
    {
        retained = keys;
        foreach (string key in pending.Keys)
            if (!keys.Contains(key)) pending.Remove(key);
        lookups.Clear(); lookupOrder.Clear();
    }
    public void Save(bool final = false)
    {
        if (pending.Count == 0 && (retained == null || !File.Exists(files.FilePath))) { retained = null; return; }
        if (connection != null) files.ValidateFiles(); // Open validates new connections.
        using var transaction = Open().BeginTransaction();
        using var command = SqliteIndex.Command(transaction);
        if (needsSchema) files.CreateSchema(command, "CREATE TABLE hashes (key TEXT PRIMARY KEY, digest TEXT NOT NULL, size INTEGER NOT NULL) WITHOUT ROWID;");
        if (pending.Count > 0)
        {
            command.CommandText = "INSERT INTO hashes(key,digest,size) VALUES($key,$digest,$size) ON CONFLICT(key) DO UPDATE SET digest=excluded.digest,size=excluded.size WHERE digest IS NOT excluded.digest OR size IS NOT excluded.size";
            var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
            var digestParameter = command.Parameters.Add("$digest", SqliteType.Text);
            var sizeParameter = command.Parameters.Add("$size", SqliteType.Integer);
            command.Prepare();
            foreach (var (key, value) in pending)
            {
                keyParameter.Value = key; digestParameter.Value = value.Digest; sizeParameter.Value = value.Size;
                command.ExecuteNonQuery();
            }
        }
        if (retained != null)
        {
            command.Parameters.Clear();
            // Use the existing in-memory key set instead of copying every live key into a temp table.
            command.CommandText = "DELETE FROM hashes WHERE NOT is_live(key) OR length(digest) != 32 OR digest GLOB '*[^0-9a-f]*' OR size < 0;";
            command.ExecuteNonQuery();
        }
        OperationMetrics.Commit(transaction);
        needsSchema = false;
        if (!final)
            foreach (var (key, value) in pending) CacheLookup(key, value);
        pending.Clear(); retained = null;
    }
    public void Dispose() { try { Save(final: true); } finally { Close(); } }
}
