namespace HoYoShared.Core;

internal sealed record DetachStage(string Tool, string GameId, string Root);

internal static class IndependentFiles
{
    public static object Run(Settings settings, bool apply, Action<string> report, CancellationToken token)
    {
        string stages = Paths.Safe(settings.CacheDir, "detach");
        if (apply && Directory.Exists(stages))
            foreach (string previous in Directory.EnumerateDirectories(stages))
            {
                token.ThrowIfCancellationRequested();
                ValidateStage(previous, settings);
                Paths.DeleteTree(previous, stages, token);
            }
        var files = new List<(string Path, long Size)>();
        long required = 0;
        foreach (var client in settings.ClientsInOrder)
            foreach (string path in Paths.Files(client.Directory, token))
            {
                report("检查共享文件：" + path);
                var info = Native.Stat(path);
                if (info.Links <= 1) continue;
                files.Add((path, info.Length));
                required = checked(required + info.Length);
            }
        if (!apply) return new { files = files.Count, required_extra_bytes = required, reserve_bytes = Preflight.Reserve };
        Preflight.Check(settings, token, report);
        if (new DriveInfo(Native.VolumeRoot(settings.CacheDir)).AvailableFreeSpace < checked(required + Preflight.Reserve))
            throw new IOException($"恢复独立文件所需空间不足，请至少留出 {required / 1073741824.0 + 2:F1} GiB。");
        string stage = Paths.Safe(stages, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        bool marked = false;
        try
        {
            Json.Write(Path.Combine(stage, "owner.json"), new DetachStage("HoYoSharedDetach", settings.GameId, settings.Root));
            marked = true;
            int done = 0;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                report($"恢复独立文件 {++done}/{files.Count}：{file.Path}");
                Native.MakeIndependent(file.Path, Path.Combine(stage, "file"), token,
                    (bytes, total) => report($"恢复独立文件 {done}/{files.Count}：{bytes / 1048576.0:F1}/{total / 1048576.0:F1} MiB"));
                if (Native.Stat(file.Path).Links != 1) throw new IOException("文件再次出现共享引用，请退出相关程序后重试。");
            }
            return new { independent = true, files = files.Count, copied_bytes = required };
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                if (marked) ValidateStage(stage, settings);
                Paths.DeleteTree(stage, stages);
            }
        }
    }
    static void ValidateStage(string stage, Settings settings)
    {
        if (!Guid.TryParseExact(Path.GetFileName(stage), "N", out _) || !Paths.Equal(stage, Paths.Canonical(stage)))
            throw new IOException("独立文件缓存中有无法识别的目录，已保留现有文件。");
        var marker = Json.Read<DetachStage>(Paths.Safe(stage, "owner.json"));
        if (marker is not { Tool: "HoYoSharedDetach" } || marker.GameId != settings.GameId || string.IsNullOrWhiteSpace(marker.Root) || !Paths.Equal(marker.Root, settings.Root))
            throw new IOException("独立文件缓存归属不匹配，已保留现有文件。");
    }
}
