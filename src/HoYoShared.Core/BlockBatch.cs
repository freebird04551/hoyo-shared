using Microsoft.Data.Sqlite;

namespace HoYoShared.Core;

// Five row parameters and one shared root keep each batch below older SQLite limits.
internal sealed class BlockBatch(SqliteConnection database, SqliteTransaction transaction, string root) : IDisposable
{
    internal const int Capacity = 64;
    readonly record struct Row(string Name, string Digest, int Size, long Offset, long FileSize);
    readonly Row[] rows = new Row[Capacity];
    readonly Dictionary<int, SqliteCommand> commands = [];
    int count;
    public void Add(Entry entry, Chunk chunk, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        rows[count++] = new(entry.Name, chunk.Md5, chunk.Size, chunk.Offset, entry.Size);
        if (count == Capacity)
            Flush(token);
    }
    public void Flush(CancellationToken token)
    {
        if (count == 0)
            return;
        token.ThrowIfCancellationRequested();
        if (!commands.TryGetValue(count, out var command))
        {
            command = database.CreateCommand();
            commands.Add(count, command);
            command.Transaction = transaction;
            command.CommandText = "INSERT OR REPLACE INTO blocks VALUES " + string.Join(',', Enumerable.Range(0, count)
                .Select(i => $"($root,$n{i},$d{i},$s{i},$o{i},$f{i})"));
            command.Parameters.AddWithValue("$root", root);
            for (int i = 0; i < count; i++)
            {
                command.Parameters.Add("$n" + i, SqliteType.Text);
                command.Parameters.Add("$d" + i, SqliteType.Text);
                command.Parameters.Add("$s" + i, SqliteType.Integer);
                command.Parameters.Add("$o" + i, SqliteType.Integer);
                command.Parameters.Add("$f" + i, SqliteType.Integer);
            }
            command.Prepare();
        }
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            int at = 1 + i * 5;
            command.Parameters[at].Value = row.Name;
            command.Parameters[at + 1].Value = row.Digest;
            command.Parameters[at + 2].Value = row.Size;
            command.Parameters[at + 3].Value = row.Offset;
            command.Parameters[at + 4].Value = row.FileSize;
        }
        command.ExecuteNonQuery();
        Array.Clear(rows, 0, count);
        count = 0;
    }
    public void Dispose() { foreach (var command in commands.Values) command.Dispose(); }
}
