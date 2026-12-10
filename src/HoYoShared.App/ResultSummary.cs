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
            case "update":
                yield return $"资源已就绪，共享 {data.GetProperty("shared_bytes").GetInt64() / 1073741824.0:F2} GiB（{data.GetProperty("shared_files").GetInt32()} 项）。";
                yield break;
            case "check" or "verify":
                int failed = 0;
                foreach (var client in data.GetProperty("clients").EnumerateArray())
                {
                    string name = settings.Game.Client(client.GetProperty("region").GetString()!).Name;
                    if (!client.TryGetProperty("verified_files", out var verified))
                    {
                        yield return name + "：暂无检查记录，请先运行“检查并更新”。";
                        continue;
                    }
                    int errors = client.GetProperty("failed_files").GetArrayLength();
                    failed += errors;
                    yield return $"{name}：正常 {verified.GetInt32()} 个文件" + (errors == 0 ? "。" : $"，异常 {errors} 个文件。");
                    foreach (var file in client.GetProperty("failed_files").EnumerateArray().Take(3))
                        yield return "需修复：" + file.GetString();
                    if (errors > 3) yield return $"另有 {errors - 3} 个异常文件。";
                }
                if (failed > 0) yield return "点击“检查并更新”修复异常文件。";
                if (data.TryGetProperty("pending_transaction", out var pending) && pending.GetBoolean())
                    yield return "有未完成的更新，请点击“检查并更新”继续。";
                yield break;
            case "usage":
                yield return $"实际占用：{data.GetProperty("allocated_bytes").GetInt64() / 1073741824.0:F2} GiB（已去重）。";
                yield break;
            case "clear-cache":
                long removed = data.GetProperty("removed_bytes").GetInt64();
                yield return removed == 0 ? "没有可清理的缓存。" : $"已清理 {removed / 1048576.0:F1} MiB 缓存。";
                yield break;
        }
    }
}
