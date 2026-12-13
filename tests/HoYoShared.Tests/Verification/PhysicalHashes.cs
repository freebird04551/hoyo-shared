using Microsoft.Data.Sqlite;

internal static class PhysicalHashes
{
    public static Dictionary<string, string> Read(string path)
    {
        var result = new Dictionary<string, string>();
        if (!File.Exists(path)) return result;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key,digest FROM hashes WHERE key NOT LIKE 'usn:%'";
        using var rows = command.ExecuteReader();
        while (rows.Read()) result.Add(rows.GetString(0), rows.GetString(1));
        return result;
    }
}
