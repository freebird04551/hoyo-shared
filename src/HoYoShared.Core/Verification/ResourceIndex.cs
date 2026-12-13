using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace HoYoShared.Core;

// Disposable metadata cache. It never proves that a source's bytes are correct.
internal sealed class ResourceIndex(string directory) : IDisposable
{
    const int SchemaVersion = 2;
    const int ApplicationId = 0x48595249;
    SqliteConnection? connection;
    bool empty;
    readonly SqliteIndex files = new(directory, WorkspaceLayout.ResourceIndex, "资源索引", ApplicationId, SchemaVersion);

    SqliteConnection Open()
    {
        if (connection != null) return connection;
        try { return connection = files.Open(out empty, 4096); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
        {
            Reset();
            return connection = files.Open(out empty, 4096);
        }
    }
    void Schema(SqliteCommand command)
    {
        if (!empty)
            return;
        command.CommandText = $"CREATE TABLE catalogs(root TEXT PRIMARY KEY, signature TEXT NOT NULL) WITHOUT ROWID; CREATE TABLE catalog_files(root TEXT NOT NULL,name TEXT NOT NULL,signature TEXT NOT NULL,PRIMARY KEY(root,name)) WITHOUT ROWID; CREATE TABLE blocks(root TEXT NOT NULL,name TEXT NOT NULL,digest TEXT NOT NULL,size INTEGER NOT NULL,offset INTEGER NOT NULL,file_size INTEGER NOT NULL,PRIMARY KEY(root,name,offset)) WITHOUT ROWID; CREATE INDEX block_lookup ON blocks(root,digest,size); CREATE TABLE scans(root TEXT PRIMARY KEY,payload TEXT NOT NULL,digest TEXT NOT NULL) WITHOUT ROWID; PRAGMA application_id={ApplicationId}; PRAGMA user_version={SchemaVersion};";
        command.ExecuteNonQuery();
    }
    void Reset()
    {
        connection?.Dispose();
        connection = null;
        files.DeleteFiles();
        empty = false;
    }
    public T? Snapshot<T>(string root) where T : class => Snapshot<T>(root, out _);
    public T? Snapshot<T>(string root, out bool present) where T : class
    {
        try
        { return ReadSnapshot<T>(root, out present); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { Reset(); present = true; return null; }
    }
    T? ReadSnapshot<T>(string root, out bool present) where T : class
    {
        present = false;
        if (!File.Exists(files.FilePath))
            return null;
        using var command = Open().CreateCommand();
        if (empty)
            return null;
        // The index stores UTF-8 JSON. Hash and parse the same bytes, without a UTF-16 copy.
        command.CommandText = "SELECT CAST(payload AS BLOB),digest FROM scans WHERE root=$root";
        command.Parameters.AddWithValue("$root", root.ToUpperInvariant());
        OperationMetrics.Active.Value?.Query();
        using var rows = command.ExecuteReader();
        if (!rows.Read())
            return null;
        present = true;
        byte[] json = rows.GetFieldValue<byte[]>(0);
        if (json.Length > 16 * 1024 * 1024 || rows.GetString(1) != Convert.ToHexStringLower(SHA256.HashData(json)))
            return null;
        try
        { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }
    public void Snapshot<T>(string root, T snapshot) => Snapshots([(root, (object)snapshot!)]);
    public void Snapshots(IReadOnlyCollection<(string Key, object Value)> snapshots)
    {
        try
        { WriteSnapshots(snapshots); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26) { Reset(); WriteSnapshots(snapshots); }
    }
    void WriteSnapshots(IReadOnlyCollection<(string Key, object Value)> snapshots)
    {
        var payloads = snapshots.Select(item => (Key: item.Key.ToUpperInvariant(), Json: JsonSerializer.Serialize(item.Value))).ToArray();
        if (payloads.Any(item => item.Json.Length > 16 * 1024 * 1024))
            return;
        var database = Open();
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        Schema(command);
        command.CommandText = "INSERT INTO scans VALUES($root,$payload,$digest) ON CONFLICT(root) DO UPDATE SET payload=excluded.payload,digest=excluded.digest WHERE payload<>excluded.payload OR digest<>excluded.digest";
        var root = command.Parameters.Add("$root", SqliteType.Text);
        var payload = command.Parameters.Add("$payload", SqliteType.Text);
        var digest = command.Parameters.Add("$digest", SqliteType.Text);
        command.Prepare();
        foreach (var item in payloads)
        { root.Value = item.Key; payload.Value = item.Json; digest.Value = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(item.Json))); command.ExecuteNonQuery(); }
        transaction.Commit();
        empty = false;
    }
    public void Add(Dictionary<(string, int), List<LocalChunk>> result, Manifest manifest, string root, IReadOnlyCollection<(string, int)> wanted, CancellationToken token, Action<string>? report = null, string label = "查找本地资源", CatalogSignatures? signatures = null)
    {
        try
        { AddCore(result, manifest, root, wanted, token, report, label, signatures); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
        { Reset(); AddCore(result, manifest, root, wanted, token, report, label, signatures); }
    }
    void AddCore(Dictionary<(string, int), List<LocalChunk>> result, Manifest manifest, string root, IReadOnlyCollection<(string, int)> wanted, CancellationToken token, Action<string>? report, string label, CatalogSignatures? signatures)
    {
        var scan = new StageProgress(report ?? (_ => { }));
        scan.StartCount(label, manifest.Entries.Count, "项");
        int processed = 0, registered = 0;
        string key = Path.GetFullPath(root).ToUpperInvariant();
        signatures ??= CatalogSignatures.Create(manifest.Entries, token);
        string signature = signatures.Catalog;
        var database = Open();
        string? previous = null;
        if (!empty)
        {
            using var check = database.CreateCommand();
            check.CommandText = "SELECT signature FROM catalogs WHERE root=$root";
            check.Parameters.AddWithValue("$root", key);
            OperationMetrics.Active.Value?.Query();
            previous = check.ExecuteScalar() as string;
        }
        if (previous != signature)
        {
            using var transaction = database.BeginTransaction();
            using var command = database.CreateCommand();
            command.Transaction = transaction;
            Schema(command);
            command.CommandText = "SELECT name,signature FROM catalog_files WHERE root=$root";
            command.Parameters.AddWithValue("$root", key);
            var previousFiles = new Dictionary<string, string>(StringComparer.Ordinal);
            OperationMetrics.Active.Value?.Query();
            using (var savedFiles = command.ExecuteReader())
                while (savedFiles.Read())
                    previousFiles.Add(savedFiles.GetString(0), savedFiles.GetString(1));
            using var delete = database.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM blocks WHERE root=$root AND name=$name; DELETE FROM catalog_files WHERE root=$root AND name=$name";
            delete.Parameters.AddWithValue("$root", key);
            var deletedName = delete.Parameters.Add("$name", SqliteType.Text);
            delete.Prepare();
            using var save = database.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = "INSERT OR REPLACE INTO catalog_files VALUES($root,$name,$signature)";
            save.Parameters.AddWithValue("$root", key);
            var savedName = save.Parameters.Add("$name", SqliteType.Text);
            var savedSignature = save.Parameters.Add("$signature", SqliteType.Text);
            save.Prepare();
            using var blocks = new BlockBatch(database, transaction, key);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                Paths.RelativeParts(entry.Name);
                if (!seen.Add(entry.Name))
                    throw new InvalidDataException("资源索引清单包含重复文件。");
                string fileSignature = signatures.Files[processed];
                if (!previousFiles.Remove(entry.Name, out var known) || known != fileSignature)
                {
                    deletedName.Value = entry.Name;
                    delete.ExecuteNonQuery();
                    foreach (var chunk in entry.Chunks)
                    {
                        if (chunk.Offset < 0 || chunk.Size < 0 || chunk.Offset > entry.Size - chunk.Size || !Hashes.IsDigest(chunk.Md5))
                            continue;
                        blocks.Add(entry, chunk, token);
                    }
                    savedName.Value = entry.Name;
                    savedSignature.Value = fileSignature;
                    save.ExecuteNonQuery();
                }
                scan.Count(++processed);
            }
            blocks.Flush(token);
            foreach (string removed in previousFiles.Keys)
            {
                token.ThrowIfCancellationRequested();
                deletedName.Value = removed;
                delete.ExecuteNonQuery();
            }
            command.Parameters.Clear();
            command.CommandText = "INSERT OR REPLACE INTO catalogs VALUES($root,$signature)";
            command.Parameters.AddWithValue("$root", key);
            command.Parameters.AddWithValue("$signature", signature);
            command.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            empty = false;
        }
        if (wanted.Count == 0)
        { scan.Count(manifest.Entries.Count, "候选块 0 个", true); scan.EndStage(); token.ThrowIfCancellationRequested(); return; }
        using var query = database.CreateCommand();
        query.CommandText = "CREATE TEMP TABLE IF NOT EXISTS wanted(digest TEXT,size INTEGER,PRIMARY KEY(digest,size)) WITHOUT ROWID; DELETE FROM wanted";
        query.ExecuteNonQuery();
        query.CommandText = "INSERT OR IGNORE INTO wanted VALUES($digest,$size)";
        var wd = query.Parameters.Add("$digest", SqliteType.Text);
        var ws = query.Parameters.Add("$size", SqliteType.Integer);
        query.Prepare();
        using (var batch = database.BeginTransaction(deferred: true))
        {
            query.Transaction = batch;
            foreach (var value in wanted)
            { token.ThrowIfCancellationRequested(); wd.Value = value.Item1; ws.Value = value.Item2; query.ExecuteNonQuery(); }
            batch.Commit();
            query.Transaction = null;
        }
        query.Parameters.Clear();
        query.CommandText = "SELECT name,digest,size,offset FROM blocks JOIN wanted USING(digest,size) WHERE root=$root AND offset>=0 AND size>=0 AND offset<=file_size-size ORDER BY name,offset";
        query.Parameters.AddWithValue("$root", key);
        var additions = new Dictionary<(string, int), List<LocalChunk>>();
        OperationMetrics.Active.Value?.Query();
        using var rows = query.ExecuteReader();
        string? last = null, path = null;
        bool available = false;
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            string name = rows.GetString(0), digest = rows.GetString(1);
            int size = rows.GetInt32(2);
            if (!Hashes.IsDigest(digest))
                continue;
            var keyForBlock = (digest, size);
            var existing = result.GetValueOrDefault(keyForBlock);
            additions.TryGetValue(keyForBlock, out var locations);
            if ((existing?.Count ?? 0) + (locations?.Count ?? 0) >= 4)
                continue;
            if (name != last)
            { path = Paths.Safe(root, name); last = name; available = File.Exists(path); }
            if (!available)
                continue;
            if (locations == null)
                additions[keyForBlock] = locations = [];
            var location = new LocalChunk(path!, rows.GetInt64(3));
            if (!locations.Contains(location) && !(existing?.Contains(location) ?? false))
            { locations.Add(location); registered++; }
            scan.Report($"候选块 {registered} 个");
        }
        scan.Count(manifest.Entries.Count, $"候选块 {registered} 个", true);
        scan.EndStage();
        token.ThrowIfCancellationRequested();
        foreach (var addition in additions)
        { if (!result.TryGetValue(addition.Key, out var locations)) result[addition.Key] = locations = []; locations.AddRange(addition.Value); }
    }
    public void ForgetSnapshots(IReadOnlyCollection<string> keys)
    {
        if (!File.Exists(files.FilePath))
            return;
        var database = Open();
        if (empty)
            return;
        using var command = database.CreateCommand();
        var names = keys.Select((key, i) => { string name = "$k" + i; command.Parameters.AddWithValue(name, key.ToUpperInvariant()); return name; }).ToArray();
        string filter = "root IN (" + string.Join(',', names) + ")";
        command.CommandText = "SELECT count(*) FROM scans WHERE " + filter;
        OperationMetrics.Active.Value?.Query();
        if ((long)command.ExecuteScalar()! == 0)
            return;
        using var transaction = database.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM scans WHERE " + filter;
        command.ExecuteNonQuery();
        transaction.Commit();
    }
    public void Prune(IReadOnlyCollection<string> roots)
    {
        if (!File.Exists(files.FilePath))
            return;
        var database = Open();
        if (empty)
            return;
        using var command = database.CreateCommand();
        var names = roots.Select((root, i) => { string name = "$r" + i; command.Parameters.AddWithValue(name, Path.GetFullPath(root).ToUpperInvariant()); return name; }).ToArray();
        string catalogFilter = "root NOT IN (" + string.Join(',', names) + ")";
        command.CommandText = "SELECT count(*) FROM catalogs WHERE " + catalogFilter;
        OperationMetrics.Active.Value?.Query();
        long catalogs = (long)command.ExecuteScalar()!;
        var scanNames = roots.SelectMany(root => new[] { Path.GetFullPath(root).ToUpperInvariant() + "|FILES", Path.GetFullPath(root).ToUpperInvariant() + "|CURSOR" })
            .Concat(roots.Count > 0 ? [MaintenanceScan.Key] : [])
            .Select((key, i) => { string name = "$s" + i; command.Parameters.AddWithValue(name, key); return name; }).ToArray();
        string scanFilter = "root NOT IN (" + string.Join(',', scanNames) + ")";
        command.CommandText = "SELECT count(*) FROM scans WHERE " + scanFilter;
        OperationMetrics.Active.Value?.Query();
        long scans = (long)command.ExecuteScalar()!;
        if (catalogs == 0 && scans == 0)
            return;
        using var transaction = database.BeginTransaction();
        command.Transaction = transaction;
        if (catalogs > 0)
        { command.CommandText = "DELETE FROM catalogs WHERE " + catalogFilter + "; DELETE FROM blocks WHERE root NOT IN (SELECT root FROM catalogs); DELETE FROM catalog_files WHERE root NOT IN (SELECT root FROM catalogs)"; command.ExecuteNonQuery(); }
        if (scans > 0)
        { command.CommandText = "DELETE FROM scans WHERE " + scanFilter; command.ExecuteNonQuery(); }
        transaction.Commit();
    }
    public void Dispose() => connection?.Dispose();
}

