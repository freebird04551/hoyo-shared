using System.Diagnostics;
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

    public static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Cannot create isolated junction fixture: " + process.StandardError.ReadToEnd());
    }

    public void Dispose() => Paths.DeleteTree(Root, Path.GetTempPath());
}
