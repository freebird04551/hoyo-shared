using Microsoft.Data.Sqlite;

namespace HoYoShared.Core;

internal readonly record struct VerifiedHash(string Digest, long Size);

// Only changed rows are committed; unchanged checks never rewrite the index.
internal sealed class HashIndex(string directory) : IDisposable
{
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
    string PathForDatabase => Paths.Safe(directory, "verification.db");
    static HashIndex() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    void ValidateFiles()
    {
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            string path = Paths.Safe(directory, "verification.db" + suffix);
            if (Native.TryStat(path) is { Links: not 1 }) throw new IOException("校验索引不能使用硬链接。");
        }
    }
    SqliteConnection Open()
    {
        if (connection != null) return connection;
        Directory.CreateDirectory(directory);
        ValidateFiles();
        connection = new(new SqliteConnectionStringBuilder { DataSource = PathForDatabase, Pooling = false, DefaultTimeout = 5 }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA application_id";
            long owner = (long)command.ExecuteScalar()!;
            if (owner != 0 && owner != ApplicationId) throw new IOException("校验索引归属不匹配。");
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'";
            long objects = (long)command.ExecuteScalar()!;
            if (owner == 0 && objects != 0) throw new IOException("校验索引包含无法识别的数据。");
            command.CommandText = "PRAGMA user_version";
            long schema = (long)command.ExecuteScalar()!;
            if (schema != 0 && schema != 1) throw new IOException("校验索引版本不支持。");
            command.CommandText = "PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-8192;";
            command.ExecuteNonQuery();
            needsSchema = objects == 0;
            exists = true;
            return connection;
        }
        catch { connection.Dispose(); connection = null; throw; }
    }
    void DiscardCorruptCache()
    {
        lookup?.Dispose(); lookup = null;
        connection?.Dispose(); connection = null;
        ValidateFiles();
        foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" }) File.Delete(PathForDatabase + suffix);
        exists = false; needsSchema = false; lookups.Clear(); lookupOrder.Clear();
    }
    public void Prepare(IEnumerable<string> keys)
    {
        if (!(exists ??= File.Exists(PathForDatabase))) return;
        var wanted = keys.Distinct(StringComparer.Ordinal).Where(key => !pending.ContainsKey(key) && !lookups.ContainsKey(key)).Take(LookupLimit).ToArray();
        if (wanted.Length == 0) return;
        try
        {
            var database = Open();
            if (needsSchema) return;
            foreach (var batch in wanted.Chunk(128))
            {
                using var command = database.CreateCommand();
                var parameters = batch.Select((key, i) => { string name = "$k" + i; command.Parameters.AddWithValue(name, key); return name; }).ToArray();
                command.CommandText = "SELECT key,digest,size FROM hashes WHERE key IN (" + string.Join(',', parameters) + ")";
                using var rows = command.ExecuteReader();
                foreach (string key in batch) CacheLookup(key, null);
                while (rows.Read())
                {
                    string key = rows.GetString(0), digest = rows.GetString(1); long size = rows.GetInt64(2);
                    if (Hashes.IsDigest(digest) && size >= 0) CacheLookup(key, new(digest, size));
                }
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { DiscardCorruptCache(); }
    }
    public VerifiedHash? Get(string key)
    {
        if (pending.TryGetValue(key, out var value)) return value;
        if (lookups.TryGetValue(key, out var cached)) return cached;
        if (!(exists ??= File.Exists(PathForDatabase))) return null;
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
            using var result = lookup.ExecuteReader();
            VerifiedHash? found = null;
            if (result.Read() && !result.IsDBNull(0) && !result.IsDBNull(1))
            {
                string digest = result.GetString(0); long size = result.GetInt64(1);
                if (Hashes.IsDigest(digest) && size >= 0) found = new(digest, size);
            }
            CacheLookup(key, found);
            return found;
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { DiscardCorruptCache(); return null; }
    }
    public void Put(string key, string digest, long size)
    {
        var value = new VerifiedHash(digest, size);
        if (Get(key) != value) pending[key] = value;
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
        foreach (string key in pending.Keys.Where(key => !keys.Contains(key)).ToArray()) pending.Remove(key);
        lookups.Clear(); lookupOrder.Clear();
    }
    public void Save()
    {
        if (pending.Count == 0 && retained == null) return;
        if (pending.Count == 0 && !File.Exists(PathForDatabase)) { retained = null; return; }
        ValidateFiles();
        var database = Open();
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        if (needsSchema)
        {
            command.CommandText = $"CREATE TABLE hashes (key TEXT PRIMARY KEY, digest TEXT NOT NULL, size INTEGER NOT NULL) WITHOUT ROWID; PRAGMA application_id={ApplicationId}; PRAGMA user_version=1;";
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
        needsSchema = false;
        foreach (var item in pending) CacheLookup(item.Key, item.Value);
        pending.Clear(); retained = null;
    }
    public void Dispose() { try { Save(); } finally { lookup?.Dispose(); connection?.Dispose(); } }
}
