using System.Collections.Immutable;

namespace HoYoShared.Core;

internal enum FilePreparation { Reuse, Rebuild, Patch }
internal sealed record PlannedFile(Entry Entry, FilePreparation Preparation, long WriteBytes);
internal sealed record PlannedClient(SwitchItem Item, Manifest Manifest, ImmutableArray<PlannedFile> Files, long RuntimeBytes);

// A completed observation of the workspace. No services, source lookups or
// setters: execution and fallback cannot change an earlier plan.
internal sealed class UpdatePlan(ImmutableArray<PlannedClient> clients)
{
    public ImmutableArray<PlannedClient> Clients { get; } = clients;
    public long RequiredBytes { get; } = TotalBytes(clients);
    static long TotalBytes(ImmutableArray<PlannedClient> clients)
    {
        long bytes = 0;
        foreach (var client in clients)
        {
            foreach (var file in client.Files) bytes = checked(bytes + file.WriteBytes);
            bytes = checked(bytes + client.RuntimeBytes);
        }
        return bytes;
    }
    public Entry[] RebuildTargets() => Clients.SelectMany(client => client.Files)
        .Where(file => file.Preparation != FilePreparation.Reuse).Select(file => file.Entry).ToArray();
    public UpdatePlan WithVerifiedPatches(IReadOnlySet<(string Client, string Name)> verified)
        => verified.Count == 0 ? this : new(Clients.Select(client => client with
        {
            Files = client.Files.Select(file => file.Preparation == FilePreparation.Patch && verified.Contains((client.Item.Region, file.Entry.Name))
                ? file with { Preparation = FilePreparation.Reuse } : file).ToImmutableArray()
        }).ToImmutableArray());
}
