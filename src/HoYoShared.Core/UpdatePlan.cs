namespace HoYoShared.Core;

// In-memory preparation decisions for one directory transaction. Resolving a
// source is read-only; only planning explicitly records its result here.
internal sealed class UpdatePlan(IReadOnlyDictionary<string, Manifest> metadata, Transaction transaction,
    PreparationSources sources, IReadOnlyList<SharedPatches.Plan> patches)
{
    enum Preparation { Unresolved, Reuse, Rebuild }
    readonly Dictionary<(string Client, Entry Entry), Preparation> decisions = [];
    public IReadOnlyDictionary<string, Manifest> Metadata { get; } = metadata;
    public Transaction Transaction { get; } = transaction;
    public PreparationSources Sources { get; } = sources;
    public IReadOnlyList<SharedPatches.Plan> Patches { get; } = patches;
    public void Assess(SwitchItem item, Entry entry, string? source)
        => decisions[(item.Region, entry)] = source == null ? Preparation.Rebuild : Preparation.Reuse;
    public Entry[] RebuildTargets() => Transaction.Items.SelectMany(item => Metadata[item.Region].Files
        .Where(entry => decisions.GetValueOrDefault((item.Region, entry)) != Preparation.Reuse)).ToArray();
    public static HashSet<string> PatchPaths(Settings settings, IEnumerable<SharedPatches.Plan> patches)
        => patches.SelectMany(plan => plan.References.Select(reference => Paths.Safe(settings.ClientDirectory(reference.Client), reference.Name)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
