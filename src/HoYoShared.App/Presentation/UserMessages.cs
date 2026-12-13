using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace HoYoShared.App;

internal static class UserMessages
{
    public static string WithLog(string message, Exception error, string? dataDir)
    {
        if (dataDir == null) return message;
        try
        {
            string directory = Path.Combine(dataDir, "logs");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "hoyo-last-error.log"), error.ToString());
            return message + Environment.NewLine + "详情已保存到错误日志。";
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return message; }
    }

    public static string Error(Exception error) => error switch
    {
        HttpRequestException => "连接失败，请检查网络后重试。",
        TimeoutException or OperationCanceledException => "连接超时，请检查网络后重试。",
        UnauthorizedAccessException => "无法访问文件夹，请检查权限。",
        FileNotFoundException or DirectoryNotFoundException => "找不到文件，请检查游戏目录。",
        Win32Exception { NativeErrorCode: 5 } => "无法访问文件，请检查文件夹权限。",
        Win32Exception { NativeErrorCode: 32 or 33 } => "文件正被占用，请退出游戏和官方启动器后重试。",
        Win32Exception { NativeErrorCode: 112 } => "磁盘空间不足，请腾出空间后重试。",
        Win32Exception => "文件操作失败，请检查磁盘和权限。",
        JsonException => "无法读取配置或清单，请检查资源目录。",
        InvalidDataException => "文件校验失败，请重试。",
        IOException or ArgumentException when error.Message.Any(c => c is >= '\u4e00' and <= '\u9fff') => error.Message,
        IOException => "读写失败，请检查磁盘空间、权限和文件占用。",
        _ => "操作失败，请重试或查看错误日志。"
    };
}
