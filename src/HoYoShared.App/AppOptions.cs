using HoYoShared.Core;

namespace HoYoShared.App;

internal sealed record AppOptions(string? Root, string? Output, string? Action, bool Detect, string? Game = null)
{
    public bool IsConsole => Detect || Action is not null && !Action.StartsWith("launch-", StringComparison.Ordinal);

    public static AppOptions Parse(string[] args)
    {
        string? root = null, output = null, action = null, game = null;
        bool detect = false;
        var options = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            if (argument.StartsWith("--", StringComparison.Ordinal) && !options.Add(argument))
                throw new ArgumentException("参数重复：" + argument);
            string Value()
            {
                if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("参数缺少值：" + argument);
                return args[++i];
            }
            switch (argument)
            {
                case "--root":
                    root = Value();
                    break;
                case "--game":
                    game = Value();
                    _ = GameCatalog.Get(game);
                    break;
                case "--output":
                    output = Value();
                    break;
                case "--detect":
                    detect = true;
                    break;
                default:
                    if (!ManagerActions.Supports(argument))
                        throw new ArgumentException("未知参数或操作：" + argument);
                    if (action is not null)
                        throw new ArgumentException("每次只能执行一个操作。");
                    action = argument;
                    break;
            }
        }
        if (detect && action is not null)
            throw new ArgumentException("自动识别不能与其他操作同时执行。");
        var result = new AppOptions(root, output, action, detect, game);
        if (output is not null && !result.IsConsole)
            throw new ArgumentException("--output 仅用于命令行检查、更新或自动识别。");
        return result;
    }
}
