using static SQLitePCL.raw;
namespace HoYoShared.Core;

// Disposable metadata cache. It never proves that a source's bytes are correct.
internal sealed class ResourceIndex(string directory) : IDisposable
{
    internal const int MaxSnapshotBytes = 16 * 1024 * 1024;
    internal const int SourceLimit = 4;
    const string Schema = "CREATE TABLE catalogs(root TEXT PRIMARY KEY, signature TEXT NOT NULL) WITHOUT ROWID; CREATE TABLE catalog_files(root TEXT NOT NULL,name TEXT NOT NULL,signature TEXT NOT NULL,PRIMARY KEY(root,name)) WITHOUT ROWID; CREATE TABLE blocks(root TEXT NOT NULL,name TEXT NOT NULL,digest TEXT NOT NULL,size INTEGER NOT NULL,offset INTEGER NOT NULL,file_size INTEGER NOT NULL,PRIMARY KEY(root,name,offset)) WITHOUT ROWID; CREATE INDEX block_lookup ON blocks(root,digest,size); CREATE TABLE scans(root TEXT PRIMARY KEY,payload TEXT NOT NULL,digest TEXT NOT NULL) WITHOUT ROWID;";
    SqliteConnection? connection;
    internal sealed class QueryBatch(IEnumerable<string>? roots = null) : Dictionary<string, string?>
    {
        public readonly IEnumerable<string>? Roots = roots?.Select(RootKey);
        public readonly Dictionary<string, string>? Signatures = roots == null ? null : [];
        public readonly object Token = new();
        public readonly Dictionary<string, List<(string, string, int, long)>?> Matches = [];
    }
    object? loadedBatch;
    bool empty;
    readonly SqliteIndex files = new(directory, WorkspaceLayout.ResourceIndex, "资源索引", applicationId: 0x48595249, currentVersion: 2);

    SqliteConnection Open()
    {
        if (connection == null) RetryOnCorruption(() => connection = files.Open(out empty, 4096));
        return connection!;
    }
    void RetryOnCorruption(Action operation)
    {
        try { operation(); }
        catch (SqliteException error) when (SqliteIndex.IsCorrupt(error)) { Reset(); operation(); }
    }
    SqliteCommand? ExistingCommand()
    {
        if (connection == null && !File.Exists(files.FilePath)) return null;
        var database = Open();
        return empty ? null : database.CreateCommand();
    }

    void Reset()
    {
        connection?.Dispose();
        connection = null;
        loadedBatch = null;
        files.DeleteFiles();
        empty = false;
    }
    internal static bool SnapshotUnavailable(Exception error) => Paths.IsFileError(error)
        || error is SqliteException { SqliteErrorCode: SQLITE_BUSY or SQLITE_LOCKED or SQLITE_READONLY };
    public T? Snapshot<T>(string root, CancellationToken token = default) where T : class =>
        ReadSnapshot<T>(root, token).Body;
    public (ScanSnapshot? Body, JournalPoint? Cursor) Scan(string root, string cursor, JournalPoint point, CancellationToken token) =>
        ReadSnapshot<ScanSnapshot>(root, token, (cursor, point));

    (T? Body, JournalPoint? Cursor) ReadSnapshot<T>(string root, CancellationToken token, (string Key, JournalPoint Point)? cursor = null) where T : class
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var command = ExistingCommand();
            if (command == null) return default;
            // Step the small cursor first. Never fetch the body for a missing or expired cursor.
            const string select = "SELECT CAST(payload AS BLOB),digest FROM ";
            const string filter = "length(CAST(payload AS BLOB)) <= $limit AND root=";
            const string body = select + "scans WHERE " + filter + "$root";
            command.CommandText = cursor == null ? body : select + "(SELECT 1) LEFT JOIN scans ON " + filter + "$cursor UNION ALL " + body;
            command.Parameters.AddWithValue("$limit", MaxSnapshotBytes);
            command.Parameters.AddWithValue("$root", root.ToUpperInvariant());
            if (cursor.HasValue) command.Parameters.AddWithValue("$cursor", cursor.Value.Key.ToUpperInvariant());
            using var rows = SqliteIndex.ReadRows(command);
            var saved = cursor == null ? null : ReadNext<JournalPoint>(rows, token);
            if (cursor.HasValue && (saved == null || !cursor.Value.Point.Covers(saved))) return default;
            return (ReadNext<T>(rows, token), saved);
        }
        catch (JsonException) { return default; }
        catch (SqliteException error) when (SqliteIndex.IsCorrupt(error)) { Reset(); return default; }
    }
    static T? ReadNext<T>(SqliteDataReader rows, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        if (!rows.Read() || rows.IsDBNull(1)) return null;
        string digest = rows.GetString(1);
        var json = sqlite3_column_blob(rows.Handle!, 0);
        if (digest != SnapshotDigest(json)) return null;
        token.ThrowIfCancellationRequested();
        if (!token.CanBeCanceled || json.Length < 512 * 1024) return JsonSerializer.Deserialize<T>(json);

        int offset = 0;
        using var input = new JsonInput(buffer =>
        {
            var rest = sqlite3_column_blob(rows.Handle!, 0)[offset..];
            int count = Math.Min(buffer.Length, rest.Length);
            rest[..count].CopyTo(buffer);
            offset += count;
            return count;
        }, token);
        return JsonSerializer.Deserialize<T>(input);
    }
    static string SnapshotDigest(ReadOnlySpan<byte> json) => Convert.ToHexStringLower(SHA256.HashData(json));
    sealed class SnapshotTooLarge : Exception { }
    sealed class SnapshotBuffer(CancellationToken token) : JsonSink
    {
        RentedArray<byte> storage = new(4096);
        int used;
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            token.ThrowIfCancellationRequested();
            if (bytes.Length > MaxSnapshotBytes - used) throw new SnapshotTooLarge();
            if (used + bytes.Length > storage.Buffer.Length)
            {
                var next = new RentedArray<byte>(used + bytes.Length);
                Json.CopyTo(next.Buffer);
                storage.Dispose();
                storage = next;
            }
            bytes.CopyTo(storage.Buffer.AsSpan(used));
            used += bytes.Length;
        }
        public ReadOnlySpan<byte> Json => storage.Buffer.AsSpan(0, used);
        protected override void Dispose(bool disposing) { if (disposing) storage.Dispose(); base.Dispose(disposing); }
    }
    public bool SaveSnapshots(CancellationToken token, params ReadOnlySpan<(string Key, object Value)> snapshots)
    {
        token.ThrowIfCancellationRequested();
        var payloads = new (string Key, SnapshotBuffer Json)[snapshots.Length];
        try
        {
            for (int i = 0; i < snapshots.Length; i++)
            {
                var (key, value) = snapshots[i];
                payloads[i] = (key.ToUpperInvariant(), new SnapshotBuffer(token));
                JsonSerializer.Serialize(payloads[i].Json, value);
            }
            RetryOnCorruption(() => WriteSnapshots(payloads, token));
            return true;
        }
        catch (SnapshotTooLarge) { return false; }
        finally { foreach (var item in payloads) item.Json?.Dispose(); }
    }
    void WriteSnapshots((string Key, SnapshotBuffer Json)[] payloads, CancellationToken token)
    {
        using var transaction = Open().BeginTransaction();
        using var command = SqliteIndex.Command(transaction);
        if (empty) files.CreateSchema(command, Schema);
        // Bind the written UTF-8 span directly. SqliteParameter.Size copies a truncated byte array.
        const string sql = "INSERT INTO scans VALUES(?1,?2,?3) ON CONFLICT(root) DO UPDATE SET payload=excluded.payload,digest=excluded.digest WHERE payload<>excluded.payload OR digest<>excluded.digest";
        var db = command.Connection!.Handle!;
        void Check(int rc) => SqliteException.ThrowExceptionForRC(rc, db);
        Check(sqlite3_prepare_v2(db, sql, out var statement));
        using (statement)
        {
            foreach (var (key, buffer) in payloads)
            {
                token.ThrowIfCancellationRequested();
                Check(sqlite3_bind_text(statement, 1, key));
                Check(sqlite3_bind_text(statement, 2, buffer.Json));
                Check(sqlite3_bind_text(statement, 3, SnapshotDigest(buffer.Json)));
                Check(sqlite3_step(statement));
                Check(sqlite3_reset(statement));
            }
        }
        token.ThrowIfCancellationRequested();
        OperationMetrics.Commit(transaction);
        empty = false;
    }
    internal readonly record struct Catalog(string Root, Manifest Manifest, CatalogSignatures Signatures, string Label)
    {
        public string Root { get; } = RootKey(Root);
    }
    public void Refresh(IEnumerable<Catalog> catalogs, Action<string> report, CancellationToken token) =>
        RetryOnCorruption(() => UpdateCatalogs(catalogs, new(report), token, finish: true));

    // Commit all changed regions together. Unchanged catalogs still work on a read-only index.
    SqliteConnection UpdateCatalogs(IEnumerable<Catalog> catalogs, StageProgress scan, CancellationToken token, bool finish, QueryBatch? batch = null)
    {
        var database = Open();
        var pending = catalogs as Catalog[] ?? catalogs.ToArray();
        var signatures = batch?.Signatures ?? [];
        bool reuse = batch?.Roots != null && loadedBatch == batch.Token;
        if (!reuse) signatures.Clear();
        if (!reuse && !empty && pending.Length > 0)
        {
            using var check = database.CreateCommand();
            string roots = SqliteIndex.BindKeys(check, "$k", batch?.Roots ?? pending.Select(p => p.Root));
            check.CommandText = $"SELECT root,signature FROM catalogs WHERE root IN {roots}";
            using var rows = SqliteIndex.ReadRows(check);
            while (rows.Read()) signatures[rows.GetString(0)] = rows.GetString(1);
        }
        bool Changed(Catalog item) => signatures.GetValueOrDefault(item.Root) != item.Signatures.Catalog;
        using var transaction = pending.Any(Changed) ? database.BeginTransaction() : null;
        using var command = transaction == null ? null : SqliteIndex.Command(transaction);
        if (empty && command != null) files.CreateSchema(command, Schema);
        Dictionary<string, int>? positions = null;
        foreach (var catalog in pending)
        {
            scan.StartCount(catalog.Label, catalog.Manifest.Entries.Count, "项");
            if (Changed(catalog)) WriteCatalog(command!, catalog, scan, token, positions ??= new(StringComparer.OrdinalIgnoreCase));
            if (finish) scan.FinishCount("候选块 0 个");
            token.ThrowIfCancellationRequested();
        }
        if (transaction != null) { OperationMetrics.Commit(transaction); empty = false; }
        if (finish) loadedBatch = null;
        return database;
    }
    static void WriteCatalog(SqliteCommand command, Catalog catalog, StageProgress scan, CancellationToken token, Dictionary<string, int> positions)
    {
        var (key, manifest, signatures, _) = catalog;
        command.Parameters.Clear();
        command.CommandText = "SELECT name,signature FROM catalog_files WHERE root=$root";
        command.Parameters.AddWithValue("$root", key);
        // Keep positions in the live manifest, not another copy of every stored name and digest.
        positions.Clear();
        positions.EnsureCapacity(manifest.Entries.Count);
        foreach (var (i, entry) in manifest.Entries.Index())
        {
            token.ThrowIfCancellationRequested();
            Paths.ValidateRelative(entry.Name);
            if (!positions.TryAdd(entry.Name, i))
                throw new InvalidDataException("资源索引清单包含重复文件。");
        }
        var unchanged = new System.Collections.BitArray(manifest.Entries.Count);
        List<string> removed = [];
        var namesBySpan = positions.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> nameBuffer = stackalloc char[256], signature = stackalloc char[SHA256.HashSizeInBytes * 2];
        using (var savedFiles = SqliteIndex.ReadRows(command))
            while (savedFiles.Read())
            {
                token.ThrowIfCancellationRequested();
                var name = SqliteIndex.Text(savedFiles, 0, nameBuffer);
                if (namesBySpan.TryGetValue(name, out string? actual, out int at) && name.SequenceEqual(actual)
                    && signatures.Matches(at, SqliteIndex.Text(savedFiles, 1, signature))) unchanged[at] = true;
                else removed.Add(name.ToString());
            }
        foreach (var names in removed.Chunk(32))
        {
            token.ThrowIfCancellationRequested();
            SqliteIndex.PrepareKeys(command, names, static keys =>
                $"DELETE FROM blocks WHERE root=$root AND name IN {keys}; DELETE FROM catalog_files WHERE root=$root AND name IN {keys}", offset: 1);
            command.ExecuteNonQuery();
        }
        SqliteIndex.TrimParameters(command, 1);
        command.CommandText = "INSERT OR REPLACE INTO catalog_files VALUES($root,$name,$signature)";
        var savedName = command.Parameters.Add("$name", SqliteType.Text);
        var savedSignature = command.Parameters.Add("$signature", SqliteType.Text);
        command.Prepare();
        using var insert = SqliteIndex.Command(command.Transaction!);
        var blocks = new BlockBatch(insert, key, token);
        foreach (var (i, entry) in manifest.Entries.Index())
        {
            token.ThrowIfCancellationRequested();
            if (!unchanged[i])
            {
                foreach (var chunk in entry.Chunks)
                    if (chunk.CanIndex(entry.Size)) blocks.Add(chunk.Key, entry, chunk.Offset);
                savedName.Value = entry.Name;
                savedSignature.Value = signatures[i];
                command.ExecuteNonQuery();
            }
            scan.Advance("");
        }
        blocks.Flush();
        command.CommandText = "INSERT OR REPLACE INTO catalogs VALUES($root,$signature)";
        command.Parameters.Remove(savedName);
        savedSignature.Value = signatures.Catalog;
        command.ExecuteNonQuery();
    }
    public void Add(Dictionary<ChunkKey, List<LocalChunk>> result, Manifest manifest, string root,
        IReadOnlyCollection<ChunkKey> wanted, CancellationToken token, Action<string>? report = null,
        string label = "查找本地资源", CatalogSignatures? signatures = null, QueryBatch? queryBatch = null) => RetryOnCorruption(() =>
    {
        var scan = new StageProgress(report ?? (_ => { }));
        signatures ??= CatalogSignatures.Create(manifest.Entries, token);
        var catalog = new Catalog(root, manifest, signatures, label);
        var database = UpdateCatalogs([catalog], scan, token, finish: wanted.Count == 0, queryBatch);
        if (wanted.Count == 0) return;
        queryBatch?.Signatures?[catalog.Root] = signatures.Catalog;
        int registered = 0;
        // Only one planning pass can share the temporary table across regions.
        if (queryBatch == null || loadedBatch != queryBatch.Token)
        {
            loadedBatch = null;
            queryBatch?.Matches.Clear();
            using var batch = database.BeginTransaction(deferred: true);
            using var insert = SqliteIndex.Command(batch, "CREATE TEMP TABLE IF NOT EXISTS wanted(digest TEXT,size INTEGER,PRIMARY KEY(digest,size)) WITHOUT ROWID; DELETE FROM wanted");
            insert.ExecuteNonQuery();
            var keys = new BlockBatch(insert, null, token);
            if (OperationMetrics.Current is { } metrics) Interlocked.Add(ref metrics.IndexedKeys, wanted.Count);
            foreach (var value in wanted) keys.Add(value);
            keys.Flush();
            batch.Commit();
            loadedBatch = queryBatch?.Token;
        }
        // Reuse only relative block locations. Resolve and check every region's own files below.
        IEnumerable<(string, string, int, long)> Matches()
        {
            // Bound the entire pass, including interleaved A/B/A catalogs.
            // A null entry streams oversized catalogs without rebuilding a discarded prefix per region.
            int room = queryBatch == null || queryBatch.Matches.ContainsKey(signatures.Catalog) ? 0
                : 4096 - queryBatch.Matches.Values.Sum(rows => rows?.Count ?? 0);
            List<(string, string, int, long)>? cache = room > 0 ? [] : null;
            using var query = database.CreateCommand();
            query.CommandText = "SELECT name,digest,size,offset FROM blocks JOIN wanted USING(digest,size) WHERE root=$root AND offset>=0 AND size>=0 AND offset<=file_size-size ORDER BY name,offset";
            query.Parameters.AddWithValue("$root", catalog.Root);
            using var rows = SqliteIndex.ReadRows(query);
            while (rows.Read())
            {
                var row = (rows.GetString(0), rows.GetString(1), rows.GetInt32(2), rows.GetInt64(3));
                if (cache?.Count == room) cache = null;
                cache?.Add(row);
                yield return row;
            }
            if (room > 0) queryBatch!.Matches[signatures.Catalog] = cache;
        }
        var additions = new Dictionary<ChunkKey, List<LocalChunk>>();
        var identities = queryBatch ?? new Dictionary<string, string?>();
        string? Identity(string file) => identities.TryGetValue(file, out var id) ? id : identities[file] = Native.CandidateId(file);
        LocalChunk? Find(List<LocalChunk>? ranges, string path, long offset)
        {
            if (ranges != null)
                foreach (var other in ranges)
                    if (other.Offset == offset && (other.Path == path || Identity(path) is { } id && Identity(other.Path) == id))
                        return other;
            return null;
        }
        string? last = null, path = null;
        var matches = queryBatch?.Matches.GetValueOrDefault(signatures.Catalog) ?? Matches();
        foreach (var (name, digest, size, offset) in matches)
        {
            token.ThrowIfCancellationRequested();
            if (!Hashes.IsDigest(digest))
                continue;
            var keyForBlock = (digest, size);
            var existing = result.GetValueOrDefault(keyForBlock);
            additions.TryGetValue(keyForBlock, out var locations);
            if ((existing?.Count ?? 0) + (locations?.Count ?? 0) >= SourceLimit)
                continue;
            if (name != last)
            {
                last = name;
                // For duplicate blocks, confirm the path and capture its identity on the same handle.
                path = existing == null ? Paths.Safe(root, name) : Paths.ReadPath(root, name);
                bool exists = existing == null ? File.Exists(path)
                    : (identities[path] = Native.ContentStamp(path, confirmPath: true)?.Id) != null;
                if (!exists) path = null;
            }
            if (path == null) continue;
            var same = Find(existing, path, offset) ?? Find(locations, path, offset);
            if (same == null)
            {
                locations ??= additions[keyForBlock] = [];
                locations.Add(new(path, offset));
                registered++;
            }
            else if (same.Path != path && (same.Aliases ??= []).Count < SourceLimit && !same.Aliases.Contains(path))
                same.Aliases.Add(path);
            scan.Report($"候选块 {registered} 个");
        }
        scan.FinishCount($"候选块 {registered} 个");
        token.ThrowIfCancellationRequested();
        foreach (var (keyForBlock, locations) in additions)
        {
            token.ThrowIfCancellationRequested();
            if (!result.TryAdd(keyForBlock, locations)) result[keyForBlock].AddRange(locations);
        }
    });

    static string RootKey(string root) => Path.GetFullPath(root).ToUpperInvariant();

    static string Exists(string table, string filter) => $"EXISTS(SELECT 1 FROM {table} WHERE {filter})";

    static string SnapshotFilter(SqliteCommand command, string[] keys) =>
        "root IN " + SqliteIndex.BindKeys(command, "$k", keys.Select(key => key.ToUpperInvariant()));

    public bool HasSnapshots(params string[] keys)
    {
        try
        {
            using var command = ExistingCommand();
            return command != null && SqliteIndex.Scalar(command, "SELECT " + Exists("scans", SnapshotFilter(command, keys))) != 0;
        }
        catch (SqliteException error) when (SqliteIndex.IsCorrupt(error)) { Reset(); return true; }
    }
    public void ForgetSnapshots(params string[] keys)
    {
        using var command = ExistingCommand();
        if (command != null) DeleteRows(command, SnapshotFilter(command, keys));
    }
    public void Prune(IEnumerable<string> roots)
    {
        using var command = ExistingCommand();
        if (command == null) return;
        var catalogKeys = roots.Select(RootKey).ToArray();
        string catalogFilter = "root NOT IN " + SqliteIndex.BindKeys(command, "$r", catalogKeys);
        var scanKeys = catalogKeys.SelectMany(root => new[] { root + "|FILES", root + "|CURSOR" })
            .Concat(catalogKeys.Length > 0 ? [MaintenanceScan.Key, MaintenanceScan.CursorKey] : []);
        string scanFilter = "root NOT IN " + SqliteIndex.BindKeys(command, "$s", scanKeys);
        DeleteRows(command, scanFilter, catalogFilter);
    }
    void DeleteRows(SqliteCommand command, string scanFilter, string? catalogFilter = null)
    {
        string catalogs = catalogFilter == null ? "0" : Exists("catalogs", catalogFilter);
        long stale = SqliteIndex.Scalar(command, $"SELECT {catalogs} + 2 * {Exists("scans", scanFilter)}");
        if (stale == 0) return;
        using var transaction = command.Connection!.BeginTransaction();
        command.Transaction = transaction;
        if ((stale & 1) != 0)
        { command.CommandText = "DELETE FROM catalogs WHERE " + catalogFilter + "; DELETE FROM blocks WHERE root NOT IN (SELECT root FROM catalogs); DELETE FROM catalog_files WHERE root NOT IN (SELECT root FROM catalogs)"; command.ExecuteNonQuery(); }
        if ((stale & 2) != 0)
        { command.CommandText = "DELETE FROM scans WHERE " + scanFilter; command.ExecuteNonQuery(); }
        OperationMetrics.Commit(transaction);
    }
    public void Dispose() => connection?.Dispose();
}
