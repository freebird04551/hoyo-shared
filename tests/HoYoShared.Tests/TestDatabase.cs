using System.Globalization;
using Microsoft.Data.Sqlite;

// One connection per operation, so tests can replace, lock or corrupt the file between checks.
internal sealed class TestDatabase(string path)
{
    SqliteConnection Connection(SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
    {
        DataSource = path, Mode = mode, Pooling = false
    }.ToString());

    public void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = Connection(SqliteOpenMode.ReadWriteCreate);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    IEnumerable<T> Query<T>(string sql, Func<SqliteDataReader, T> project)
    {
        using var connection = Connection(SqliteOpenMode.ReadOnly);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var rows = command.ExecuteReader();
        while (rows.Read()) yield return project(rows);
    }

    public string Read(string sql) => string.Join('\n', Query(sql, row =>
        string.Join('|', Enumerable.Range(0, row.FieldCount)
            .Select(i => Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture)))));

    public static Dictionary<string, string> PhysicalHashes(string path)
    {
        if (!File.Exists(path)) return [];
        return new TestDatabase(path)
            .Query("SELECT key,digest FROM hashes WHERE key NOT LIKE 'usn:%'", row => (Key: row.GetString(0), Digest: row.GetString(1)))
            .ToDictionary(row => row.Key, row => row.Digest);
    }
}
