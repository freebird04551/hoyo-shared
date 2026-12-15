using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SwitchItem(string Region, string Root, string Stage, string Backup, [property: JsonRequired] bool Existed)
{
    [JsonRequired] public string? OriginalId { get; init; }
    [JsonRequired] public string StageId { get; init; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Transaction(string Id, string Phase, List<SwitchItem> Items)
{
    internal const int CurrentSchema = 3;
    [JsonRequired] public int Schema { get; init; } = CurrentSchema;

    internal bool OwnsStage(string directory, string region, string gameId) =>
        Json.Read<StageMarker>(Paths.Safe(directory, WorkspaceLayout.StageMarker)) is { Tool: WorkspaceLayout.MarkerTool } marker
        && marker.Transaction == Id && marker.Region == region && marker.GameId == gameId;

    internal static Transaction? Read(WorkspaceLayout layout)
    {
        string file = layout.TransactionFile;
        using var input = Json.OpenExisting(file);
        if (input == null) return null;
        Native.ConfirmPath(input.SafeFileHandle, file);
        try
        {
            if (Native.Stat(input.SafeFileHandle).Links != 1 || JsonSerializer.Deserialize<Transaction>(input, Json.Options) is not
                { Schema: CurrentSchema, Phase: "building" or "switching" or "committed", Items: { Count: > 0 } } transaction
                || transaction.Items.Any(x => x == null || string.IsNullOrWhiteSpace(x.StageId)
                    || x.Existed != (x.OriginalId != null) || x.Existed && string.IsNullOrWhiteSpace(x.OriginalId)
                    || x.OriginalId == x.StageId))
                throw new IOException("无法识别更新事务版本或阶段，请保留备份并使用原版本恢复。");
            return transaction;
        }
        catch (JsonException e) { throw new IOException("更新事务格式无效，请保留备份并使用原版本恢复。", e); }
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
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException(unknownFiles);
        if (!create) return false;
        Json.Write(path, this, durable);
        return true;
    }
}
public sealed record StageMarker(string Tool, string Transaction, string Region, string GameId);
public sealed record LocalChunk(string Path, long Offset);
