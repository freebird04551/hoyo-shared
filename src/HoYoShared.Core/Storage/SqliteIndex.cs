namespace HoYoShared.Core;

internal sealed class SqliteIndex(string directory, string name, string label, int applicationId, int currentVersion)
{
    static readonly string[] Suffixes = ["", "-journal", "-wal", "-shm"];
    static SqliteIndex() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    public string FilePath => Paths.Safe(directory, name);
    public static bool IsCorrupt(SqliteException error) => error.SqliteErrorCode is SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB;

    public void ValidateFiles()
    {
        foreach (string suffix in Suffixes)
        {
            Paths.Safe(directory, name + suffix, out _, out var file);
            if (file is { Links: not 1 }) throw new IOException(label + "不能使用硬链接。");
        }
    }

    public void DeleteFiles()
    {
        var files = new List<(string Path, string Id, SafeFileHandle Handle)>(Suffixes.Length);
        try
        {
            foreach (string suffix in Suffixes)
            {
                string path = Paths.Safe(directory, name + suffix, out bool exists);
                if (!exists && suffix.Length != 0) continue;
                var handle = Native.OpenForDeletion(path);
                try { files.Add((path, Native.ConfirmPrivateFile(handle, path), handle)); }
                catch { handle.Dispose(); throw; }
            }
            // Read the owner and version from the same handle used for removal.
            Span<byte> header = stackalloc byte[72];
            int version = RandomAccess.Read(files[0].Handle, header, 0) == header.Length
                ? BinaryPrimitives.ReadInt32BigEndian(header[60..]) : 0;
            if (version <= 0 || version > currentVersion || !header[..16].SequenceEqual("SQLite format 3\0"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(header[68..]) != applicationId)
                throw new IOException(label + "无法确认归属或版本，已保留原文件。");
            foreach (var file in files)
                Native.DeleteName(file.Path, file.Id, file.Handle);
        }
        finally { foreach (var file in files) file.Handle.Dispose(); }
    }

    public SqliteConnection Open(out bool empty, int cacheKiB)
    {
        for (int attempt = 0; ; attempt++)
        {
            Directory.CreateDirectory(directory);
            ValidateFiles();
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = FilePath, Pooling = false, DefaultTimeout = 5
            }.ToString());
            try
            {
                connection.Open();
                using var command = connection.CreateCommand();
                long owner = Scalar(command, "PRAGMA application_id");
                bool owned = owner == applicationId;
                if (owner != 0 && !owned) throw new IOException(label + "归属不匹配。");
                empty = Scalar(command, "SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'") == 0;
                if (!owned && !empty) throw new IOException(label + "包含无法识别的数据。");
                long version = Scalar(command, "PRAGMA user_version");
                if (version < 0 || version > currentVersion || (owned ? version == 0 : version != 0))
                    throw new IOException(label + "版本不支持，已保留原文件。");
                if (!owned || version == currentVersion)
                {
                    command.CommandText = $"PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-{cacheKiB};";
                    command.ExecuteNonQuery();
                    return connection;
                }
                if (attempt != 0) throw new IOException(label + "已被其他进程替换。");
            }
            catch { connection.Dispose(); throw; }
            // Close the old database before rechecking ownership and removing it.
            connection.Dispose();
            DeleteFiles();
        }
    }

    public void CreateSchema(SqliteCommand command, string tables)
    {
        command.CommandText = $"{tables} PRAGMA application_id={applicationId}; PRAGMA user_version={currentVersion};";
        command.ExecuteNonQuery();
    }

    public static SqliteCommand Command(SqliteTransaction transaction, string sql = "") => new(sql, transaction.Connection, transaction);

    public static long Scalar(SqliteCommand command, string sql)
    {
        command.CommandText = sql;
        OperationMetrics.Current?.Query();
        return (long)command.ExecuteScalar()!;
    }

    public static SqliteDataReader ReadRows(SqliteCommand command)
    {
        OperationMetrics.Current?.Query();
        return command.ExecuteReader();
    }

    // Use caller storage for short ASCII keys and signatures. Let SQLite decode other encodings.
    public static ReadOnlySpan<char> Text(SqliteDataReader row, int column, Span<char> buffer)
    {
        var bytes = SQLitePCL.raw.sqlite3_column_blob(row.Handle!, column);
        return bytes.Length <= buffer.Length && !bytes.ContainsAnyExceptInRange((byte)1, (byte)127)
            ? buffer[..Encoding.ASCII.GetChars(bytes, buffer)] : row.GetString(column);
    }

    public static void TrimParameters(SqliteCommand command, int keep)
    {
        if (keep == 0) command.Parameters.Clear();
        else while (command.Parameters.Count > keep) command.Parameters.RemoveAt(command.Parameters.Count - 1);
    }

    public static void PrepareKeys(SqliteCommand command, IReadOnlyCollection<string> keys, Func<string, string> sql, int offset = 0)
    {
        if (command.Parameters.Count != offset + keys.Count)
        {
            TrimParameters(command, offset);
            command.CommandText = sql(BindKeys(command, "$k", keys));
            command.Prepare();
        }
        else foreach (string key in keys) command.Parameters[offset++].Value = key;
    }

    public static string BindKeys(SqliteCommand command, string prefix, IEnumerable<string> keys)
    {
        var names = keys.Select((key, index) => command.Parameters.AddWithValue(prefix + index, key).ParameterName);
        return "(" + string.Join(',', names) + ")";
    }
}
