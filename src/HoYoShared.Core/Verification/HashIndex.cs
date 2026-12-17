using Microsoft.Data.Sqlite;

namespace HoYoShared.Core;

internal readonly record struct VerifiedHash(string Digest, long Size, long? ReadUsn = null);

// Only changed rows are committed; unchanged checks never rewrite the index.
internal sealed class HashIndex(string directory) : IDisposable
{
    const int SchemaVersion = 1;
    const int ApplicationId = 0x48595348;
    const int LookupLimit = 100_000;
    readonly Dictionary<string, VerifiedHash> pending = new(StringComparer.Ordinal);
    readonly Dictionary<string, VerifiedHash?> lookups = new(StringComparer.Ordinal);
    readonly Queue<string> lookupOrder = new();
    HashSet<string>? retained;
    SqliteConnection? connection;
    SqliteCommand? lookup;
    bool? exists;
    bool needsSchema;
    readonly SqliteIndex files = new(directory, WorkspaceLayout.VerificationIndex, "校验索引", ApplicationId, SchemaVersion);

    SqliteConnection Open()
    {
        if (connection != null) return connection;
        connection = files.Open(out needsSchema, 8192);
        exists = true;
        return connection;
    }
    void DiscardCorruptCache()
    {
        lookup?.Dispose(); lookup = null;
        connection?.Dispose(); connection = null;
        files.DeleteFiles();
        exists = false; needsSchema = false; lookups.Clear(); lookupOrder.Clear();
    }
    static VerifiedHash? ReadHash(SqliteDataReader row)
    {
        if (row.IsDBNull(0) || row.IsDBNull(1)) return null;
        string digest = row.GetString(0);
        long size = row.GetInt64(1);
        return Hashes.IsDigest(digest) && size >= 0 ? new(digest, size) : null;
    }
    public void Prepare(IEnumerable<string> keys)
    {
        if (!(exists ??= File.Exists(files.FilePath))) return;
        var wanted = keys.Distinct(StringComparer.Ordinal).Where(key => !pending.ContainsKey(key) && !lookups.ContainsKey(key)).Take(LookupLimit).ToArray();
        if (wanted.Length == 0) return;
        try
        {
            var database = Open();
            if (needsSchema) return;
            foreach (var batch in wanted.Chunk(128))
            {
                using var command = database.CreateCommand();
                command.CommandText = "SELECT digest,size,key FROM hashes WHERE key IN " + SqliteIndex.BindKeys(command, "$k", batch);
                OperationMetrics.Active.Value?.Query();
                using var rows = command.ExecuteReader();
                foreach (string key in batch) CacheLookup(key, null);
                while (rows.Read()) CacheLookup(rows.GetString(2), ReadHash(rows));
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { DiscardCorruptCache(); }
    }
    public VerifiedHash? Get(string key)
    {
        if (pending.TryGetValue(key, out var value)) return value;
        if (lookups.TryGetValue(key, out var cached)) return cached;
        if (!(exists ??= File.Exists(files.FilePath))) return null;
        try
        {
            if (lookup == null)
            {
                var database = Open();
                if (needsSchema) return null;
                lookup = database.CreateCommand();
                lookup.CommandText = "SELECT digest,size FROM hashes WHERE key=$key";
                lookup.Parameters.Add("$key", SqliteType.Text);
                lookup.Prepare();
            }
            lookup.Parameters[0].Value = key;
            OperationMetrics.Active.Value?.Query();
            using var result = lookup.ExecuteReader();
            var found = result.Read() ? ReadHash(result) : null;
            CacheLookup(key, found);
            return found;
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { DiscardCorruptCache(); return null; }
    }
    public VerifiedHash? Cached(string key) =>
        pending.TryGetValue(key, out var value) ? value : lookups.GetValueOrDefault(key);

    public void Put(string key, string digest, long size, bool published = false, long? readUsn = null)
    {
        var value = new VerifiedHash(digest, size, readUsn);
        // Only digest and size persist. Keep the extra read evidence in memory.
        var old = published ? Cached(key) : Get(key);
        if (old is not { } prior || prior.Digest != digest || prior.Size != size || pending.ContainsKey(key))
            pending[key] = value;
        else if (prior.ReadUsn != readUsn) CacheLookup(key, value);
    }
    void CacheLookup(string key, VerifiedHash? value)
    {
        if (!lookups.ContainsKey(key))
        {
            if (lookups.Count == LookupLimit) lookups.Remove(lookupOrder.Dequeue());
            lookupOrder.Enqueue(key);
        }
        lookups[key] = value;
    }
    public void Keep(HashSet<string> keys)
    {
        retained = keys;
        foreach (string key in pending.Keys)
            if (!keys.Contains(key)) pending.Remove(key);
        lookups.Clear(); lookupOrder.Clear();
    }
    public void Save()
    {
        if (pending.Count == 0 && (retained == null || !File.Exists(files.FilePath))) { retained = null; return; }
        files.ValidateFiles();
        var database = Open();
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (needsSchema)
        {
            command.CommandText = $"CREATE TABLE hashes (key TEXT PRIMARY KEY, digest TEXT NOT NULL, size INTEGER NOT NULL) WITHOUT ROWID; PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion};";
            command.ExecuteNonQuery();
        }
        command.CommandText = "INSERT OR REPLACE INTO hashes(key,digest,size) VALUES($key,$digest,$size)";
        var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
        var digestParameter = command.Parameters.Add("$digest", SqliteType.Text);
        var sizeParameter = command.Parameters.Add("$size", SqliteType.Integer);
        command.Prepare();
        foreach (var item in pending)
        {
            keyParameter.Value = item.Key; digestParameter.Value = item.Value.Digest; sizeParameter.Value = item.Value.Size;
            command.ExecuteNonQuery();
        }
        if (retained != null)
        {
            command.Parameters.Clear();
            command.CommandText = "CREATE TEMP TABLE IF NOT EXISTS live_keys(key TEXT PRIMARY KEY) WITHOUT ROWID; DELETE FROM live_keys;";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT OR IGNORE INTO live_keys VALUES($key)";
            keyParameter = command.Parameters.Add("$key", SqliteType.Text);
            command.Prepare();
            foreach (string key in retained) { keyParameter.Value = key; command.ExecuteNonQuery(); }
            command.Parameters.Clear();
            command.CommandText = "DELETE FROM hashes WHERE key NOT IN (SELECT key FROM live_keys) OR length(digest) != 32 OR digest GLOB '*[^0-9a-f]*' OR size < 0; DROP TABLE live_keys;";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        OperationMetrics.Active.Value?.Committed();
        needsSchema = false;
        foreach (var item in pending) CacheLookup(item.Key, item.Value);
        pending.Clear(); retained = null;
    }
    public void Dispose() { try { Save(); } finally { lookup?.Dispose(); connection?.Dispose(); } }
}
