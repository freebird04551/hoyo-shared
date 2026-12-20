using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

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
            if (Native.TryStat(Paths.Safe(directory, name + suffix)) is { Links: not 1 })
                throw new IOException(label + "不能使用硬链接。");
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
                try { files.Add((path, Native.ConfirmPrivateFile(handle, path, null), handle)); }
                catch { handle.Dispose(); throw; }
            }
            // Read the owner and version from the same handle used for removal.
            Span<byte> header = stackalloc byte[72];
            if (RandomAccess.Read(files[0].Handle, header, 0) != header.Length ||
                !header[..16].SequenceEqual("SQLite format 3\0"u8) ||
                BinaryPrimitives.ReadInt32BigEndian(header[68..]) != applicationId ||
                BinaryPrimitives.ReadInt32BigEndian(header[60..]) is not > 0 ||
                BinaryPrimitives.ReadInt32BigEndian(header[60..]) > currentVersion)
                throw new IOException(label + "无法确认归属或版本，已保留原文件。");
            foreach (var file in files)
                Native.DeleteName(file.Path, file.Id, file.Handle);
        }
        finally { foreach (var file in files) file.Handle.Dispose(); }
    }

    public SqliteConnection Open(out bool empty, int cacheKiB)
    {
        var database = Inspect(out empty, out bool outdated);
        if (outdated)
        {
            database.Dispose();
            DeleteFiles();
            database = Inspect(out empty, out outdated);
        }
        try
        {
            if (outdated) throw new IOException(label + "已被其他进程替换。");
            Configure(database, cacheKiB);
            return database;
        }
        catch { database.Dispose(); throw; }
    }

    SqliteConnection Inspect(out bool empty, out bool outdated)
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
            long Read(string sql)
            {
                command.CommandText = sql;
                OperationMetrics.Active.Value?.Query();
                return (long)command.ExecuteScalar()!;
            }
            long owner = Read("PRAGMA application_id");
            bool owned = owner == applicationId;
            if (owner != 0 && !owned) throw new IOException(label + "归属不匹配。");
            empty = Read("SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'") == 0;
            if (!owned && !empty) throw new IOException(label + "包含无法识别的数据。");
            long version = Read("PRAGMA user_version");
            if (version < 0 || version > currentVersion || (owned ? version == 0 : version != 0))
                throw new IOException(label + "版本不支持，已保留原文件。");
            outdated = owned && version < currentVersion;
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public static string BindKeys(SqliteCommand command, string prefix, IEnumerable<string> keys)
    {
        var names = keys.Select((key, index) => command.Parameters.AddWithValue(prefix + index, key).ParameterName);
        return "(" + string.Join(',', names) + ")";
    }

    static void Configure(SqliteConnection connection, int cacheKiB)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-{cacheKiB};";
        command.ExecuteNonQuery();
    }
}
