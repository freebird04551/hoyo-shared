namespace GenshinShared.Core;

/// <summary>Operations shared by desktop and command-line entry points.</summary>
public static class ManagerActions
{
    public static bool Supports(string action) => action is
        "check" or "verify" or "probe" or "update" or "usage" or "clear-cache" or "launch-cn" or "launch-global" or "launch-bili";

    public static async Task<object?> ExecuteAsync(Settings settings, string action, Action<string> report, CancellationToken token = default)
    {
        if (!Supports(action))
            throw new ArgumentException("未知操作：" + action, nameof(action));
        token.ThrowIfCancellationRequested();
        using var engine = new Engine(settings, report, token);
        switch (action)
        {
            case "launch-cn":
                await engine.Update("cn");
                return null;
            case "launch-global":
                await engine.Update("global");
                return null;
            case "launch-bili":
                await engine.Update("bili");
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
