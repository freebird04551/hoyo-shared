using System.Text.Json;
using HoYoShared.Core;

namespace HoYoShared.App;

internal static class ResultSummary
{
    public static IEnumerable<string> Format(Settings settings, string action, object result)
    {
        var data = JsonSerializer.SerializeToElement(result, Json.Options);
        switch (action)
        {
            case "check" or "verify":
                int failed = 0;
                foreach (var client in data.GetProperty("clients").EnumerateArray())
                {
                    string name = settings.Game.Client(client.GetProperty("region").GetString()!).Name;
                    if (!client.TryGetProperty("verified_files", out var verified))
                    {
                        yield return name + "：请先运行“检查并更新”以建立文件检查记录。";
                        continue;
                    }
                    int errors = client.GetProperty("failed_files").GetArrayLength();
                    failed += errors;
                    yield return $"{name}：正常 {verified.GetInt32()} 个文件" + (errors == 0 ? "。" : $"，异常 {errors} 个文件。");
                    foreach (var file in client.GetProperty("failed_files").EnumerateArray().Take(3))
                        yield return "需修复：" + file.GetString();
                    if (errors > 3) yield return $"另有 {errors - 3} 个异常文件。";
                }
                if (failed > 0) yield return "发现异常文件，可点击“检查并更新”进行修复。";
                if (data.TryGetProperty("pending_transaction", out var pending) && pending.GetBoolean())
                    yield return "有未完成的更新，请运行“检查并更新”继续处理。";
                yield break;
            case "usage":
                yield return $"当前磁盘占用：{data.GetProperty("allocated_bytes").GetInt64() / 1073741824.0:F2} GiB（共享文件已去重）。";
                yield return "统计包含游戏客户端、共享资源、缓存和更新备份。";
                yield break;
            case "clear-cache":
                long removed = data.GetProperty("removed_bytes").GetInt64();
                yield return removed == 0 ? "没有可清理的下载缓存。" : $"已清理下载缓存：{removed / 1048576.0:F1} MiB。";
                yield break;
        }
    }
}
