using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using HoYoShared.Core;

namespace HoYoShared.App;

internal static class CommandLine
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);

    public static int Run(AppOptions options)
    {
        AttachConsole(uint.MaxValue);
        var settings = options.Detect || options.Root == null
            ? Workspace.OpenIfConfigured(options.Root) : Workspace.Load(options.Root);
        bool mismatch = settings != null && options.Game != null && settings.GameId != options.Game;
        var found = !mismatch && (options.Detect || options.Root == null) ? Discovery.FindFrom(settings, options.Game) : null;
        settings ??= found?.Workspace;
        string? output = options.Output;
        List<string> protectedPaths = [];
        if (output != null)
        {
            if (options.Root != null) protectedPaths.Add(options.Root);
            if (settings != null)
                protectedPaths.AddRange(settings.Clients.Select(c => c.Directory).Append(settings.Root));
            if (found != null)
                protectedPaths.AddRange(found.ClientDirectories.Values.Append(found.WorkRoot));
            output = CheckOutput(output, protectedPaths);
        }
        object result;
        int exitCode = 0;
        try
        {
            if (mismatch) throw new IOException("资源目录与所选游戏不匹配。");
            if (options.Detect) result = found!;
            else
            {
                if (settings == null) throw new IOException("请先在界面中保存配置，或传入 --root 资源目录。");
                result = ManagerActions.ExecuteAsync(settings, options.Action!.Value, Console.Error.WriteLine)
                    .GetAwaiter().GetResult();
            }
        }
        catch (Exception error)
        {
            result = new { error = error.Message };
            exitCode = 1;
        }
        if (output != null) Json.Write(CheckOutput(output, protectedPaths), result);
        (exitCode == 0 ? Console.Out : Console.Error).WriteLine(JsonSerializer.Serialize(result, Json.Options));
        if (result is not CheckResult check) return exitCode;
        if (check.PendingTransaction || check.Clients.Count == 0 ||
            check.Clients.Any(c => c.VerifiedFiles == null || string.IsNullOrEmpty(c.ManifestVersion))) return 3;
        return check.Clients.Any(c => c.FailedFiles.Count != 0) ? 2 : 0;
    }

    public static int Error(Exception error)
    {
        AttachConsole(uint.MaxValue);
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = error.Message }, Json.Options));
        return 1;
    }

    static string CheckOutput(string output, List<string> protectedPaths)
    {
        string path = Path.GetFullPath(output);
        string root = Path.GetPathRoot(path)!;
        if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new IOException("请选择现有本地目录中的结果文件。");
        path = Paths.Safe(root, path[root.Length..]);
        string actual = Paths.Canonical(path);
        if (Directory.Exists(path) || File.Exists(path) && Native.Stat(path).Links != 1 ||
            protectedPaths.Any(p => p.Length > 0 && Paths.Inside(actual, p)) || Library.Manages(actual))
            throw new IOException("结果文件不能位于游戏或管理目录中，也不能使用硬链接。");
        return path;
    }
}
