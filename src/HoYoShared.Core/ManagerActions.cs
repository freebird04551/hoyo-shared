namespace HoYoShared.Core;

/// <summary>Operations shared by desktop and command-line entry points.</summary>
public static class ManagerActions
{
    public static bool Supports(string action) => action is "check" or "verify" or "probe" or "update" or "usage" or "clear-cache"
        || action.StartsWith("launch-", StringComparison.Ordinal) && GameCatalog.All.Any(game => game.Clients.Any(client => action == "launch-" + client.Id));

    public static async Task<object?> ExecuteAsync(Settings settings, string action, Action<string> report, CancellationToken token = default)
    {
        if (!Supports(action))
            throw new ArgumentException("未知操作：" + action, nameof(action));
        token.ThrowIfCancellationRequested();
        ClientManagement.EnsureCurrent(settings);
        if (action.StartsWith("launch-", StringComparison.Ordinal) && settings.Management.IsDisabled(action["launch-".Length..]))
            throw new IOException("此客户端已暂停或停止管理，请在“官方卸载”中恢复管理。");
        if (action.StartsWith("launch-", StringComparison.Ordinal) && !settings.ClientsInOrder.Any(x => action == "launch-" + x.Info.Id))
            throw new ArgumentException("该客户端尚未配置。", nameof(action));
        using var engine = new Engine(settings, report, token);
        switch (action)
        {
            case string launch when launch.StartsWith("launch-", StringComparison.Ordinal):
                await engine.Update(action["launch-".Length..]);
                return null;
            case "update":
                await engine.Update();
                return null;
            case "check":
                return engine.Check();
            case "verify":
                return engine.Check(true);
            case "probe":
                return await engine.Probe();
            case "usage":
                return engine.Usage();
            case "clear-cache":
                return new { removed_bytes = engine.ClearCache() };
            default:
                throw new ArgumentException("未知操作：" + action, nameof(action));
        }
    }
}
