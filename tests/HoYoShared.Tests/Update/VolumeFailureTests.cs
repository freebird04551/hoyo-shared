using HoYoShared.Core;

internal static class VolumeFailureTests
{
    public static int Run(string root)
    {
        root = Path.GetFullPath(root);
        var volume = new DriveInfo(Path.GetPathRoot(root)!);
        if (!volume.IsReady || volume.DriveFormat != "NTFS" || !volume.VolumeLabel.StartsWith("HS-Test-", StringComparison.Ordinal)
            || volume.TotalSize > 256L * 1024 * 1024 || !Paths.Equal(root, Path.Combine(volume.RootDirectory.FullName, "HoYoSharedReleaseTest")))
            throw new IOException("Low-disk tests require the dedicated small NTFS test VHD.");
        if (new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).AvailableFreeSpace < Preflight.Reserve + 512L * 1024 * 1024)
            throw new IOException("The host temporary volume has insufficient reserve for the isolated disk-full test.");
        Directory.CreateDirectory(root);
        string source = Path.Combine(Path.GetTempPath(), "HoYoSharedLowDisk-" + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(root, "target"), survivor = Path.Combine(root, "survivor");
        try
        {
            File.WriteAllText(target, "original data"); Native.Link(target, survivor);
            using (var file = File.Create(source)) file.SetLength(256L * 1024 * 1024);
            bool full = false;
            try { Native.Copy(source, target); }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 112 or 39) { full = true; }
            if (!full || File.ReadAllText(target) != "original data" || File.ReadAllText(survivor) != "original data"
                || Native.Stat(target).Id != Native.Stat(survivor).Id || Directory.EnumerateFiles(root, "*.copy").Any())
                throw new IOException("Low-disk copying did not preserve the old data and clear its partial file.");
            Console.WriteLine("PASS Real NTFS disk-full copying preserves existing files and hardlinks and removes partial data.");
            var settings = Workspace.Create(Path.Combine(root, "Workspace"), "genshin", [new("cn", Path.Combine(root, "Client"))]);
            using var sourceClient = new Source(settings.Game);
            using var engine = new Engine(settings, _ => { }, source: sourceClient) { Context = { IdleCheck = () => { } } };
            bool blocked = false;
            try { engine.Update().GetAwaiter().GetResult(); }
            catch (IOException error) when (error.Message.Contains("2 GiB", StringComparison.Ordinal)) { blocked = true; }
            if (!blocked || sourceClient.Calls != 0) throw new IOException("Low-space preflight did not stop before networking.");
            Console.WriteLine("PASS Real low-space preflight stops before any metadata or resource request.");
            return 0;
        }
        finally
        {
            File.Delete(source);
            Paths.DeleteTree(root, volume.RootDirectory.FullName);
        }
    }
    sealed class Source(GameDefinition game) : Official(game)
    {
        public int Calls { get; private set; }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        { Calls++; throw new IOException("Network must not be reached."); }
    }
}
