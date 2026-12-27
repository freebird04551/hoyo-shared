internal static class VolumeFailureTests
{
    sealed class InterruptedSource(GameDefinition game, byte[] tail, Action interrupt)
        : MultiGameOfficial(game, [], new() { ["1"] = tail })
    {
        public override Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            interrupt();
            return base.Get(url, limit, token);
        }
    }

    // Both tests resume the same checkpoint. Only the guarded VHD path can fill a volume.
    internal static async Task<bool> RecoverBlock(string root, Action interrupt, Action release)
    {
        var settings = TestFixtures.Workspace(root, "genshin", "cn");
        string target = Path.Combine(root, "repair.blk");
        byte[] head = FixtureBytes.Seeded(982, 1 << 20), tail = FixtureBytes.Seeded(983, 4 << 20);
        var file = TestFixtures.ChunkedEntry("repair.blk", [head, tail]);
        using (var first = TestFixtures.CreateIdleEngine(settings, new InterruptedSource(settings.Game, tail, interrupt)))
        {
            using (var session = first.Resources.Rebuilds.Open(file, target))
            {
                await session.Write(0, head, default);
                session.Checkpoint();
            }
            bool full = await TestRun.FailsWithAsync(() => first.RebuildStandalone(file, target, []),
                e => e is IOException io && (uint)io.HResult is 0x80070070 or 0x80070027);
            if (!full || File.Exists(target)) return false;
        }
        release();
        string corrupt = Path.Combine(settings.CacheDir, "chunks", file.Chunks[1].Md5 + ".zchunk");
        FixtureBytes.Write(corrupt, new byte[] { 1, 2, 3 });
        var retry = new MultiGameOfficial(settings.Game, [], new() { ["1"] = tail });
        using var engine = TestFixtures.CreateIdleEngine(settings, retry);
        await engine.RebuildStandalone(file, target, []);
        return retry.Requests.Count == 1 && !File.Exists(corrupt) && Hashes.Digest(target) == file.Md5;
    }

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
            var pending = CrashRecoveryTests.Prepare(Path.Combine(root, "Recovery"), "genshin");
            if (!TestFixtures.CancelAfterPreparation(pending, CrashRecoveryTests.Source(pending)).GetAwaiter().GetResult())
                throw new IOException("Cannot prepare a resumable update.");
            File.WriteAllText(target, "original data"); Native.Link(target, survivor);
            using (var file = File.Create(source)) file.SetLength(256L * 1024 * 1024);
            bool full = TestRun.FailsWith(() => Native.Copy(source, target),
                error => error is System.ComponentModel.Win32Exception { NativeErrorCode: 112 or 39 });
            if (!full || File.ReadAllText(target) != "original data" || File.ReadAllText(survivor) != "original data"
                || Native.Stat(target).Id != Native.Stat(survivor).Id || Directory.EnumerateFiles(root, "*.copy").Any())
                throw new IOException("Low-disk copying did not preserve the old data and clear its partial file.");
            Console.WriteLine("PASS Real NTFS disk-full copying preserves existing files and hardlinks and removes partial data.");
            using (var pressure = File.Create(Path.Combine(root, "pressure.bin"), 4096, FileOptions.DeleteOnClose))
            {
                void Release()
                {
                    pressure.Dispose();
                    Console.WriteLine($"Free after closing the fill file: {volume.AvailableFreeSpace} bytes.");
                    if (volume.AvailableFreeSpace < Preflight.Reserve) throw new IOException("Fill file still allocated.");
                }
                if (!RecoverBlock(Path.Combine(root, "Blocks"),
                    () => pressure.SetLength(volume.AvailableFreeSpace - (1 << 20)), Release).GetAwaiter().GetResult())
                    throw new IOException("Disk-full resource recovery failed.");
            }
            Console.WriteLine("PASS Real NTFS write exhaustion resumes only the missing block after cache corruption.");
            using (var fill = File.Create(Path.Combine(root, "fill.bin")))
                fill.SetLength(Math.Max(0, volume.AvailableFreeSpace - Preflight.Reserve / 2));
            using var sourceClient = new CountingSource(pending.Game);
            using var engine = TestFixtures.CreateIdleEngine(pending, sourceClient);
            bool blocked = TestRun.FailsWith(() => engine.Update().GetAwaiter().GetResult(),
                error => error is IOException && error.Message.Contains("64 MiB", StringComparison.Ordinal));
            if (!blocked || sourceClient.Calls != 0) throw new IOException("Low-space preflight did not stop before networking.");
            Console.WriteLine("PASS Real low-space preflight stops before any metadata or resource request.");
            File.Delete(Path.Combine(root, "fill.bin"));
            if (!CrashRecoveryTests.Resume(pending).GetAwaiter().GetResult()) throw new IOException("Low-space recovery failed.");
            Console.WriteLine("PASS Pending update resumes after freeing space and preserves both profiles.");
            return 0;
        }
        finally
        {
            File.Delete(source);
            Paths.DeleteTree(root, volume.RootDirectory.FullName);
        }
    }
}
