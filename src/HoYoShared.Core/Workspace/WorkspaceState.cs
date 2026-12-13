namespace HoYoShared.Core;

// Persisted record names, members and phase values are unchanged by the refactor.
public sealed record SwitchItem(string Region, string Root, string Stage, string Backup, bool Existed);
public sealed record Transaction(string Id, string Phase, List<SwitchItem> Items);
public sealed record PoolMarker(string Tool, int Schema, string GameId);
public sealed record StageMarker(string Tool, string Transaction, string Region, string GameId);
public sealed record LocalChunk(string Path, long Offset);
