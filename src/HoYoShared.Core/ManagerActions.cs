namespace HoYoShared.Core;

/// <summary>Operations shared by desktop and command-line entry points.</summary>
public static class ManagerActions
{
    public static bool Supports(string action) => action is "check" or "verify" or "probe" or "update" or "usage" or "clear-cache" or "preflight" or "detach-plan" or "detach";

    public static async Task<object?> ExecuteAsync(Settings settings, string action, Action<string> report, CancellationToken token = default)
    {
        if (!Supports(action))
            throw new ArgumentException("未知操作：" + action, nameof(action));
        token.ThrowIfCancellationRequested();
        using var engine = new Engine(settings, report, token);
        switch (action)
        {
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
            case "detach-plan":
                return engine.Detach(false);
            case "detach":
                return engine.Detach(true);
            case "preflight":
                return engine.CheckEnvironment();
            default:
                throw new ArgumentException("未知操作：" + action, nameof(action));
        }
    }
}
