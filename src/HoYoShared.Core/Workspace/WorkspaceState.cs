using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SwitchItem(string Region, string Root, string Stage, string Backup, bool Existed);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Transaction(string Id, string Phase, List<SwitchItem> Items)
{
    [JsonRequired] public int Schema { get; init; } = 2;

    internal static Transaction? Read(WorkspaceLayout layout)
    {
        string file = layout.TransactionFile;
        if (!File.Exists(file)) return null;
        try
        {
            if (Native.Stat(file).Links != 1 || Json.Read<Transaction>(file) is not
                { Schema: 2, Phase: "building" or "switching" or "committed" } transaction)
                throw new IOException("无法识别更新事务版本或阶段，请保留备份并使用原版本恢复。");
            return transaction;
        }
        catch (JsonException e) { throw new IOException("更新事务格式无效，请保留备份并使用原版本恢复。", e); }
    }
}

public sealed record PoolMarker(string Tool, int Schema, string GameId);
public sealed record StageMarker(string Tool, string Transaction, string Region, string GameId);
public sealed record LocalChunk(string Path, long Offset);
