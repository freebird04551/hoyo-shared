namespace HoYoShared.Core;

// The temporary wanted table only needs digest and size. Catalog rows also share a root.
internal sealed class BlockBatch(SqliteCommand command, string? root, CancellationToken token)
{
    readonly int capacity = root == null ? 8 : 64;
    int count, preparedCount;
    int ParameterCount => root == null ? 2 * count : 1 + 5 * count;
    public void Add(ChunkKey key, Entry? entry = null, long offset = 0)
    {
        token.ThrowIfCancellationRequested();
        var parameters = command.Parameters;
        if (root != null && parameters.Count == 0) parameters.AddWithValue("$root", root);
        int at = ParameterCount;
        void Bind(string prefix, object value)
        {
            if (at == parameters.Count) parameters.AddWithValue(prefix + count, value);
            else parameters[at].Value = value;
            at++;
        }
        Bind("$d", key.Md5);
        Bind("$s", key.Size);
        if (entry != null)
        {
            Bind("$n", entry.Name);
            Bind("$o", offset);
            Bind("$f", entry.Size);
        }
        if (++count == capacity) Flush();
    }
    public void Flush()
    {
        if (count == 0) return;
        token.ThrowIfCancellationRequested();
        if (preparedCount != count)
        {
            // The last batch may have fewer rows than the previous one.
            SqliteIndex.TrimParameters(command, ParameterCount);
            var values = Enumerable.Range(0, count).Select(i => root == null
                ? $"($d{i},$s{i})" : $"($root,$n{i},$d{i},$s{i},$o{i},$f{i})");
            command.CommandText = (root == null ? "INSERT OR IGNORE INTO wanted VALUES " : "INSERT OR REPLACE INTO blocks VALUES ")
                + string.Join(',', values);
            command.Prepare();
            preparedCount = count;
        }
        command.ExecuteNonQuery();
        count = 0;
    }
}
