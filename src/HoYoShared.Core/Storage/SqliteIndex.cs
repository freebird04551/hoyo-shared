using Microsoft.Data.Sqlite;

namespace HoYoShared.Core;

// Only the index owner decides whether a schema can be discarded or upgraded.
internal sealed class SqliteIndex(string directory, string name, string label, int applicationId)
{
    static readonly string[] Suffixes = ["", "-journal", "-wal", "-shm"];
    static SqliteIndex() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
    public string FilePath => Paths.Safe(directory, name);

    public void ValidateFiles()
    {
        foreach (string suffix in Suffixes)
            if (Native.TryStat(Paths.Safe(directory, name + suffix)) is { Links: not 1 })
                throw new IOException(label + "不能使用硬链接。");
    }

    public void DeleteFiles()
    {
        ValidateFiles();
        foreach (string suffix in Suffixes)
            File.Delete(FilePath + suffix);
    }

    public SqliteConnection Open(out bool empty, out long version, out bool owned)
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
                return (long)command.ExecuteScalar()!;
            }
            long owner = Read("PRAGMA application_id");
            owned = owner == applicationId;
            if (owner != 0 && !owned) throw new IOException(label + "归属不匹配。");
            empty = Read("SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'") == 0;
            if (!owned && !empty) throw new IOException(label + "包含无法识别的数据。");
            version = Read("PRAGMA user_version");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    public static void Configure(SqliteConnection connection, int cacheKiB)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-{cacheKiB};";
        command.ExecuteNonQuery();
    }
}
