namespace HoYoShared.Core;

/// <summary>Stable entry points; operation services own their work and state.</summary>
public sealed class Engine : IDisposable
{
    readonly WorkspaceContext context;
    readonly ResourcePreparation resources;
    readonly SharedPatches patches;
    readonly UpdateTransaction transactions;
    readonly UpdateOperation updates;
    readonly WorkspaceMaintenance maintenance;
    public Engine(Settings settings, Action<string> report, CancellationToken token = default, Official? source = null)
    {
        context = new(settings, report, token, source);
        resources = new(context);
        var pool = new SharedPool(context);
        patches = new(settings);
        transactions = new(context, patches);
        var clients = new ClientPreparation(context, resources, pool, transactions);
        maintenance = new(context, resources, pool, transactions);
        updates = new(context, resources, clients, pool, patches, transactions, maintenance);
    }
    internal Action IdleCheck { get => context.IdleCheck; init => context.IdleCheck = value; }
    internal Action<string> TransactionBoundary { get => context.TransactionBoundary; init => context.TransactionBoundary = value; }
    internal IChangeJournal Journal { get => context.Journal; init => context.Journal = value; }
    internal Func<long> AvailableSpace { get => context.AvailableSpace; init => context.AvailableSpace = value; }
    internal Action<long> SpaceEstimate { get => context.SpaceEstimate; init => context.SpaceEstimate = value; }
    public static IDisposable Lock(Settings c) => WorkspaceLease.Acquire(c);
    public static Dictionary<(string, int), (Entry, Chunk)> Providers(Manifest cn, IReadOnlySet<(string, int)>? wanted = null)
        => ResourcePreparation.Providers(cn, wanted);
    public static void AddIndex(Dictionary<(string, int), List<LocalChunk>> index, Manifest? meta, string root,
        CancellationToken token = default, Action<string>? report = null, string label = "查找本地资源")
        => ResourcePreparation.AddIndex(index, meta, root, token, report, label);
    public Task Reconstruct(Entry entry, string target, Dictionary<(string, int), List<LocalChunk>> index,
        Dictionary<(string, int), (Entry, Chunk)> providers, Hashes? hashes = null)
        => resources.Reconstruct(entry, target, index, providers, hashes);
    public Task Update() => updates.Run();
    public void Recover() => transactions.Recover();
    public object Check(bool full = false) => maintenance.Check(full);
    public object Usage() => maintenance.Usage();
    public long ClearCache() => maintenance.ClearCache();
    public void Dispose() { patches.Dispose(); resources.Dispose(); context.Official.Dispose(); }
}
