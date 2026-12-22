using HoYoShared.Core;

namespace HoYoShared.App;

internal static class ResultSummary
{
    public static string Title(ManagerAction action) => action switch
    {
        ManagerAction.Update => "检查更新", ManagerAction.Check => "本地检查", ManagerAction.Verify => "完整校验",
        ManagerAction.Usage => "统计占用", ManagerAction.ClearCache => "清理缓存",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public static bool IsIncomplete(CheckResult check) =>
        check.Clients.Count == 0 || check.Clients.Any(c => c.VerifiedFiles == null ||
            string.IsNullOrEmpty(c.ManifestVersion) || c.Version != c.ManifestVersion);

    public static string Status(string task, OperationResult result)
    {
        if (result is not CheckResult check) return task + "完成";
        List<string> issues = [];
        if (check.PendingTransaction) issues.Add("有未完成的更新");
        if (IsIncomplete(check)) issues.Add("无法完整校验");
        int errors = check.Clients.Sum(c => c.FailedFiles.Count);
        if (errors > 0) issues.Add($"异常 {errors} 项");
        return issues.Count == 0 ? task + "通过" : string.Join(" · ", issues);
    }

    public static IEnumerable<string> Format(Workspace settings, OperationResult result)
    {
        switch (result)
        {
            case UpdateResult update:
                yield return $"资源已就绪，共享 {update.SharedBytes / 1073741824.0:F2} GiB（{update.SharedFiles} 项），预计减少 {update.SavedBytes / 1073741824.0:F2} GiB 重复占用。";
                yield break;
            case CheckResult check:
                bool failed = false;
                foreach (var client in check.Clients)
                {
                    string name = settings.Game.Client(client.Region).Name;
                    if (client.VerifiedFiles is not int verified)
                    {
                        yield return name + "：暂无有效检查记录。";
                        continue;
                    }
                    if (string.IsNullOrEmpty(client.ManifestVersion)) yield return $"{name}的清单版本未知。";
                    else if (string.IsNullOrEmpty(client.Version))
                        yield return $"无法确认{name}版本，仅按清单版本 {client.ManifestVersion} 核对。";
                    else if (client.Version != client.ManifestVersion)
                        yield return $"{name}当前版本 {client.Version}，仅按清单版本 {client.ManifestVersion} 核对。";
                    int errors = client.FailedFiles.Count;
                    if (errors > 0) failed = true;
                    yield return $"{name}：正常 {verified} 个文件" + (errors == 0 ? "。" : $"，异常 {errors} 个文件。");
                    foreach (var file in client.FailedFiles.Take(3))
                        yield return "需修复：" + file;
                    if (errors > 3) yield return $"另有 {errors - 3} 个异常文件。";
                }
                if (check.PendingTransaction)
                    yield return "有未完成的更新，请先按窗口底部提示处理。" + (failed ? "恢复后再核对并修复异常文件。" : "");
                else if (failed) yield return "点击“检查并更新”修复异常文件。";
                else if (IsIncomplete(check)) yield return "请退出游戏和启动器，先运行“检查并更新”刷新清单。";
                else yield return "已按本地清单核对文件内容。需要修复共享关系时，请运行“检查并更新”。";
                yield break;
            case UsageResult usage:
                yield return $"实际占用：{usage.AllocatedGib:F2} GiB（已去重，含游戏、共享资源、缓存和备份）。";
                yield break;
            case ClearCacheResult(var removed):
                yield return removed == 0 ? "没有可清理的缓存。" : $"已清理 {removed / 1048576.0:F1} MiB 缓存。";
                yield break;
        }
    }
}
