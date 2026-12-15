using HoYoShared.Core;

internal sealed class TestDirectory(string label = "") : IDisposable
{
    const string Prefix = "HoYoSharedTests-";
    public string Root { get; } = Directory.CreateTempSubdirectory(Prefix + label).FullName;

    public static void RequireTestRoot(string root)
    {
        string relative = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(root));
        if (!relative.StartsWith(Prefix, StringComparison.Ordinal))
            throw new IOException("Child processes require an isolated test directory.");
    }

    public void Dispose() => Paths.DeleteTree(Root, Path.GetTempPath());
}
