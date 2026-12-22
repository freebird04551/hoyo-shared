namespace HoYoShared.Core;

public enum ManagerAction { Check, Verify, Update, Usage, ClearCache }

public static class ManagerActions
{
    public static async Task<OperationResult> ExecuteAsync(Workspace settings, ManagerAction action, Action<string> report,
        CancellationToken token = default, Action<IReadOnlyList<ClientInstall>>? confirmInstall = null)
    {
        token.ThrowIfCancellationRequested();
        using var engine = new Engine(settings, report, token);
        engine.Context.ConfirmInstall = confirmInstall;
        return action switch
        {
            ManagerAction.Update => await engine.Update(),
            ManagerAction.Check => await engine.CheckAsync(),
            ManagerAction.Verify => await engine.CheckAsync(true),
            ManagerAction.Usage => engine.Usage(),
            ManagerAction.ClearCache => engine.ClearCache(),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "未知操作")
        };
    }
}
