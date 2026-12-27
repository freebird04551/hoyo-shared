namespace HoYoShared.Core;

public abstract record OperationResult;

public sealed record UpdateResult(string Version, int SharedFiles, long SharedBytes, long SavedBytes) : OperationResult;

public sealed record CheckResult(IReadOnlyList<ClientCheck> Clients, bool PendingTransaction) : OperationResult;

public sealed record ClientCheck(string Region, string Version, string? ManifestVersion, int? VerifiedFiles,
    IReadOnlyList<string> FailedFiles);

public sealed record UsageResult(int Files, int UniqueFiles, long LogicalBytes, long UniqueBytes, long AllocatedBytes) : OperationResult
{
    public double AllocatedGib => AllocatedBytes / 1073741824.0;
}

public sealed record ClearCacheResult(long RemovedBytes) : OperationResult
{
    [JsonIgnore] public bool RemovedItems { get; init; }
}
