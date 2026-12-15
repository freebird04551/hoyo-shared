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
        var found = options.Detect || options.Root == null ? Discovery.Find(options.Root, options.Game) : null;
        var settings = found == null ? Workspace.Load(options.Root!) : found.Workspace;
        var protectedPaths = new List<string>();
        if (options.Root != null) protectedPaths.Add(options.Root);
        if (found != null)
        {
            protectedPaths.Add(found.WorkRoot);
            protectedPaths.AddRange(found.ClientDirectories.Values);
        }
        if (settings != null)
        {
            protectedPaths.Add(settings.Root);
            protectedPaths.AddRange(settings.Clients.Select(c => c.Directory));
        }
        string? output = options.Output == null ? null : CheckOutput(options.Output, protectedPaths);
        object result;
        try
        {
            if (options.Detect) result = found!;
            else
            {
                if (settings == null) throw new IOException("请先在界面中保存配置，或传入 --root 资源目录。");
                if (options.Game != null && settings.GameId != options.Game)
                    throw new IOException("资源目录与所选游戏不匹配。");
                result = ManagerActions.ExecuteAsync(settings, options.Action!.Value, Console.Error.WriteLine)
                    .GetAwaiter().GetResult();
            }
        }
        catch (Exception error)
        {
            Write(new { error = error.Message }, output, protectedPaths, true);
            return 1;
        }
        Write(result, output, protectedPaths);
        return 0;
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

    static void Write(object value, string? output, List<string> protectedPaths, bool error = false)
    {
        if (output != null) Json.Write(CheckOutput(output, protectedPaths), value);
        (error ? Console.Error : Console.Out).WriteLine(JsonSerializer.Serialize(value, Json.Options));
    }
}
