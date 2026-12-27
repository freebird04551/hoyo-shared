namespace HoYoShared.Core;

// Only directory identities are persisted. The official manifest and verified bytes
// on disk determine the remaining work, even after an interrupted write.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Transaction(string GameId, Dictionary<string, string> Directories)
{
    [JsonIgnore] internal string? FileId { get; init; }

    internal static Transaction? Read(WorkspaceLayout layout)
    {
        string path = layout.TransactionFile;
        using var input = Json.OpenExisting(path);
        if (input == null) return null;
        string id = Native.ConfirmPrivateFile(input.SafeFileHandle, path);
        try
        {
            if (JsonSerializer.Deserialize<Transaction>(input, Json.Options) is { GameId.Length: > 0, Directories.Count: > 0 } pending
                && pending.Directories.All(x => !string.IsNullOrWhiteSpace(x.Value)))
                return pending with { FileId = id };
        }
        catch (JsonException e) { throw new IOException("无法读取更新记录，请保留现场并检查资源目录。", e); }
        throw new IOException("更新记录不完整，已停止操作。");
    }
}

public sealed record PoolMarker(string Tool, int Schema, string GameId)
{
    internal bool Ensure(string directory, string name, bool create, string mismatch, string unknownFiles, bool durable = true)
    {
        string path = Paths.Safe(directory, name);
        if (File.Exists(path))
        {
            if (Json.Read<PoolMarker>(path) != this) throw new IOException(mismatch);
            return true;
        }
        if (Paths.HasEntries(directory)) throw new IOException(unknownFiles);
        if (!create) return false;
        Json.Write(path, this, durable);
        return true;
    }
}
public sealed record LocalChunk(string Path, long Offset)
{
    internal List<string>? Aliases { get; set; }
}
