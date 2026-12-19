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
internal sealed record ClientProof(string Version, long ProgramSize, string ProgramMd5, string DataId,
    string ConfigDigest, Dictionary<string, string> Originals, Dictionary<string, string> Patches,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestDigest = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Retired { get; set; }

    internal static string ConfigHash(string root, string? expectedId = null)
    {
        using var file = File.OpenRead(Paths.ReadPath(root, "config.ini"));
        if (expectedId != null && Native.Stamp(file.SafeFileHandle).Id != expectedId)
            throw new IOException("备份配置文件已被替换：" + file.Name);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file));
    }

    internal static string CopyStamp(string root, string name)
    {
        string path = Paths.ReadPath(root, name);
        using var copy = Native.TryOpenReadFile(path, allowRename: false) ?? throw new IOException("运行文件副本丢失：" + path);
        return Stamp(copy, path);
    }

    internal static string Stamp(Microsoft.Win32.SafeHandles.SafeFileHandle file, string path, Native.FileStamp? verified = null)
    {
        Native.ConfirmPath(file, path);
        return (verified ?? Native.Stamp(file)).Fingerprint + ":" + Native.FileUsn(file)?.Usn;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Transaction(string Id, string Phase, List<SwitchItem> Items)
{
    internal const int CurrentSchema = 6;
    [JsonIgnore] internal string? FileId { get; init; }
    [JsonRequired] public int Schema { get; init; } = CurrentSchema;
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal Dictionary<string, ClientProof>? Proofs { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? ProofDigest { get; init; }

    internal bool OwnsStage(string directory, string region, string gameId) => StageOwner(directory, region, gameId) == Id;

    internal static string? StageOwner(string directory, string region, string gameId)
    {
        string path = Paths.Safe(directory, WorkspaceLayout.StageMarker);
        using var input = Json.OpenExisting(path);
        if (input == null) return null;
        Native.ConfirmPrivateFile(input.SafeFileHandle, path, null);
        try
        {
            if (JsonSerializer.Deserialize<StageMarker>(input, Json.Options) is { Tool: WorkspaceLayout.MarkerTool } marker
                && marker.Region == region && marker.GameId == gameId && Guid.TryParseExact(marker.Transaction, "N", out _))
                return marker.Transaction;
        }
        catch (JsonException error) { throw new IOException("无法识别目录标记，请先另存：" + path, error); }
        throw new IOException("目录标记归属不符，请先另存：" + path);
    }

    internal static Transaction? Read(WorkspaceLayout layout)
    {
        string file = layout.TransactionFile;
        using var input = Json.OpenExisting(file);
        if (input == null) return null;
        string id = Native.ConfirmPrivateFile(input.SafeFileHandle, file, null);
        try
        {
            if (JsonSerializer.Deserialize<Transaction>(input, Json.Options) is not
                { Schema: >= 3 and <= CurrentSchema, Phase: "building" or "switching" or "committed", Items: { Count: > 0 } } transaction
                || transaction.Items.Any(x => x == null || string.IsNullOrWhiteSpace(x.StageId)
                    || x.Existed != (x.OriginalId != null) || x.Existed && string.IsNullOrWhiteSpace(x.OriginalId)
                    || x.OriginalId == x.StageId))
                throw new IOException("无法识别更新事务版本或阶段，请保留备份并使用原版本恢复。");
            if (transaction is { Schema: >= 5, Phase: "switching" or "committed" } or { Schema: 4, Phase: "committed" })
            {
                var proofs = transaction.Proofs;
                if (proofs == null || proofs.Count != transaction.Items.Count
                    || transaction.Items.Any(x => x.Region == null || proofs.GetValueOrDefault(x.Region) is not
                        { Version.Length: > 0, ProgramSize: > 0, Originals: not null, Patches: not null })
                    || transaction.Schema >= 5 && proofs.Values.Any(p =>
                        p.ManifestDigest?.Length != 64 || p.Originals.Values.Any(string.IsNullOrEmpty))
                    || transaction.ProofDigest != CatalogSignatures.Digest(proofs))
                    throw new IOException("更新提交记录不完整，已保留备份。");
            }
            else if (transaction.Proofs != null || transaction.ProofDigest != null)
                throw new IOException("更新阶段与提交记录不符，已保留备份。");
            return transaction with { FileId = id };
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
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StageMarker(string Tool, string Transaction, string Region, string GameId);
public sealed record LocalChunk(string Path, long Offset);
