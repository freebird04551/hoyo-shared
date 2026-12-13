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
        object result;
        if (options.Detect)
        {
            result = Discovery.Find(options.Root, options.Game);
        }
        else
        {
            string? root = options.Root;
            if (root is null)
            {
                var discovered = Discovery.Find(gameId: options.Game);
                root = discovered.ExistingProfile ? discovered.WorkRoot : null;
            }
            if (root is null)
                throw new IOException("请先在界面中保存配置，或传入 --root 资源目录。");
            var settings = Workspace.Load(root);
            if (options.Game != null && settings.GameId != options.Game)
                throw new IOException("资源目录与所选游戏不匹配。");
            var operation = ManagerActions.ExecuteAsync(settings, options.Action!.Value, Console.Error.WriteLine)
                .GetAwaiter().GetResult();
            result = Output(operation);
        }
        Write(result, options.Output);
        return 0;
    }

    internal static object Output(OperationResult result) => result is UpdateResult ? new { success = true } : result;

    public static int Error(Exception error, string? output)
    {
        AttachConsole(uint.MaxValue);
        try
        { Write(new { error = error.Message }, output, true); }
        catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Write(new { error = error.Message }, null, true);
            Console.Error.WriteLine("无法写入结果文件：" + writeError.Message);
        }
        return 1;
    }

    static void Write(object value, string? output, bool error = false)
    {
        string json = JsonSerializer.Serialize(value, Json.Options);
        if (output is not null)
            File.WriteAllText(output, json);
        (error ? Console.Error : Console.Out).WriteLine(json);
    }
}
