using System.Runtime.InteropServices;

namespace HoYoShared.App;

internal static class CommandLine
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);

    public static int Run(AppOptions options)
    {
        AttachConsole(uint.MaxValue);
        bool discover = options.Detect || options.Root == null;
        var settings = discover ? Workspace.OpenIfConfigured(options.Root) : Workspace.Load(options.Root!);
        bool mismatch = settings != null && options.Game != null && settings.GameId != options.Game;
        var found = discover && !mismatch ? Discovery.FindFrom(settings, options.Game) : null;
        settings ??= found?.Workspace;
        string CheckPath(string path) => CheckOutput(path, options.Root, settings, found);
        string? output = options.Output == null ? null : CheckPath(options.Output);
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
            result = new { error = UserMessages.WithFile(error, error.Message) };
            exitCode = 1;
        }
        if (output != null) Json.Write(CheckPath(output), result);
        (exitCode == 0 ? Console.Out : Console.Error).WriteLine(JsonSerializer.Serialize(result, Json.Options));
        if (result is not CheckResult check) return exitCode;
        if (check.PendingTransaction || ResultSummary.IsIncomplete(check)) return 3;
        return check.Clients.Any(c => c.FailedFiles.Count != 0) ? 2 : 0;
    }

    public static int Error(Exception error)
    {
        AttachConsole(uint.MaxValue);
        Console.Error.WriteLine(JsonSerializer.Serialize(new { error = error.Message }, Json.Options));
        return 1;
    }

    static string CheckOutput(string output, string? requested, Workspace? settings, DiscoveryResult? found)
    {
        string path = Path.GetFullPath(output);
        string root = Path.GetPathRoot(path)!;
        if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new IOException("请选择现有本地目录中的结果文件。");
        path = Paths.Safe(root, path[root.Length..]);
        string actual = Paths.Canonical(path);
        bool Protected(string? directory) => !string.IsNullOrEmpty(directory) && Paths.Inside(actual, directory);
        if (Directory.Exists(path) || File.Exists(path) && Native.Stat(path).Links != 1 || Protected(requested) ||
            settings != null && (settings.Clients.Any(c => Protected(c.Directory)) || Protected(settings.Root)) ||
            found != null && (found.ClientDirectories.Values.Any(Protected) || Protected(found.WorkRoot)) || Library.Manages(actual))
            throw new IOException("结果文件不能位于游戏或管理目录中，也不能使用硬链接。");
        return path;
    }
}
