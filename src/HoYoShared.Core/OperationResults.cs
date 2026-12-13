using System.Text.Json;
using System.Text.Json.Serialization;

namespace HoYoShared.Core;

[JsonDerivedType(typeof(UpdateResult))]
[JsonDerivedType(typeof(CheckResult))]
[JsonDerivedType(typeof(UsageResult))]
[JsonDerivedType(typeof(ClearCacheResult))]
public abstract record OperationResult;

public sealed record UpdateResult(string Version, int SharedFiles, long SharedBytes, long SavedBytes) : OperationResult;

public sealed record CheckResult(IReadOnlyList<ClientCheck> Clients, bool PendingTransaction, JsonElement? State) : OperationResult;

// A client without an installed manifest reports status only. Preserve the CLI's omitted fields.
public sealed record ClientCheck(string Region, string Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Status = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManifestVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? VerifiedFiles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? FailedFiles = null);

public sealed record UsageResult(int Files, int UniqueFiles, long LogicalBytes, long UniqueBytes, long AllocatedBytes) : OperationResult
{
    public double AllocatedGib => AllocatedBytes / 1073741824.0;
}

public sealed record ClearCacheResult(long RemovedBytes) : OperationResult;
