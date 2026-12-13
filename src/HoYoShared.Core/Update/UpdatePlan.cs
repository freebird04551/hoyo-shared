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
    public UpdatePlan WithVerifiedPatches(IReadOnlySet<(string Client, string Name)> verified)
        => verified.Count == 0 ? this : new(Clients.Select(client => client with
        {
            Files = client.Files.Select(file => file.Preparation == FilePreparation.Patch && verified.Contains((client.Item.Region, file.Entry.Name))
                ? file with { Preparation = FilePreparation.Reuse } : file).ToImmutableArray()
        }).ToImmutableArray());
}

// Consume this separately from the immutable space estimate. Walking backwards
// records the last client needing a block, even if a file becomes reusable later.
internal sealed class ChunkDemand
{
    readonly Dictionary<string, List<(string, int)>> lastUse = [];
    readonly HashSet<(string, int)> wanted = [];
    public IReadOnlySet<(string, int)> Wanted => wanted;
    public Dictionary<(string, int), int> Frequency { get; } = [];

    public ChunkDemand(ImmutableArray<PlannedClient> clients, CancellationToken token)
    {
        for (int i = clients.Length - 1; i >= 0; i--)
        {
            var client = clients[i];
            List<(string, int)> expired = [];
            lastUse.Add(client.Item.Region, expired);
            foreach (var file in client.Files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Preparation == FilePreparation.Reuse) continue;
                foreach (var chunk in file.Entry.Chunks)
                {
                    var key = (chunk.Md5, chunk.Size);
                    if (wanted.Add(key)) expired.Add(key);
                    Frequency[key] = checked(Frequency.GetValueOrDefault(key) + 1);
                }
            }
        }
    }

    public void Finish(string region) => wanted.ExceptWith(lastUse[region]);
}
