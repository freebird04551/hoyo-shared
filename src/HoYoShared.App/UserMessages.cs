using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace HoYoShared.App;

internal static class UserMessages
{
    public static string Error(Exception error) => error switch
    {
        HttpRequestException => "无法连接下载服务器，请检查网络连接后重试。",
        TimeoutException or OperationCanceledException => "连接超时，请检查网络后重试。",
        UnauthorizedAccessException => "无法访问所选文件夹，请检查访问权限或选择可写入的目录。",
        FileNotFoundException or DirectoryNotFoundException => "找不到所需文件，请确认游戏目录是否正确。",
        Win32Exception { NativeErrorCode: 5 } => "无法访问文件，请检查文件夹权限。",
        Win32Exception { NativeErrorCode: 32 or 33 } => "文件正被占用，请退出游戏和官方启动器后重试。",
        Win32Exception { NativeErrorCode: 112 } => "磁盘空间不足，请腾出空间后重试。",
        Win32Exception => "无法完成文件操作，请检查磁盘和文件夹权限后重试。",
        JsonException => "配置或资源清单无法读取，请确认目录是否正确。若问题仍然存在，请提供错误日志。",
        InvalidDataException => "文件或下载数据校验失败，请重试。若重复出现，请提供错误日志。",
        IOException or ArgumentException when error.Message.Any(c => c is >= '\u4e00' and <= '\u9fff') => error.Message,
        IOException => "文件读写失败，请检查磁盘空间、文件夹权限及文件是否被占用。",
        _ => "操作未能完成，请重试。若问题仍然存在，请提供错误日志。"
    };
}
