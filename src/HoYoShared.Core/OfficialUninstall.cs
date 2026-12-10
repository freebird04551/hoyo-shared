using System.Diagnostics;

namespace HoYoShared.Core;

public sealed class OfficialUninstall(Settings settings)
{
    internal Action<ProcessStartInfo> ProcessLauncher { get; init; } = info => Process.Start(info);
    internal Action IdleCheck { get; init; } = () => Engine.EnsureGameIdle(settings.Game);

    Settings Current()
    {
        var current = Settings.Load(settings.Root);
        if (current.GameId != settings.GameId)
            throw new IOException("游戏配置已变化，请重新识别。");
        if (File.Exists(new WorkspaceLayout(current).TransactionFile) || File.Exists(Path.Combine(current.DataDir, "auto-transaction.json"))
            || (Json.Read<System.Text.Json.JsonElement?>(Path.Combine(current.DataDir, "state.json")) is { } legacy && legacy.TryGetProperty("reason", out var reason) && reason.GetString() == "committing"))
            throw new IOException("请先完成已有更新，再通过官方启动器卸载。");
        return current;
    }

    static string Launcher(Settings current, ClientInstall client)
    {
        string path = client.Launcher;
        if (!File.Exists(path))
            path = Discovery.Find(current.Root, current.GameId).Candidates.FirstOrDefault(x => x.Region == client.Info.Id && Paths.Equal(x.Path, client.Directory))?.Launcher ?? "";
        if (!File.Exists(path) || !Path.GetFileName(path).Equals("launcher.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("未找到对应的官方启动器，请重新识别安装位置。请使用启动器中的游戏卸载入口。");
        string directory = Path.GetDirectoryName(path)!;
        string channel = Paths.ConfigValue(directory, "channel", "hyp"), cps = Paths.ConfigValue(directory, "cps", "hyp");
        if (channel != client.Info.Channel || (client.Info.Overseas ? !cps.Equals("hoyoverse", StringComparison.OrdinalIgnoreCase) : cps.Equals("hoyoverse", StringComparison.OrdinalIgnoreCase))
            || (client.Info.NeedsChannelSdk && Paths.ConfigValue(directory, "primary_game", "hyp") != client.Info.Biz))
            throw new IOException("启动器渠道与所选客户端不匹配，请重新识别。");
        return Path.GetFullPath(path);
    }

    public Settings Begin(string id)
    {
        using var guard = Engine.Lock(settings);
        var current = Current();
        var client = current.ConfiguredClients.SingleOrDefault(x => x.Info.Id == id) ?? throw new IOException("此客户端未配置。");
        if (current.Management.Find(id) is { Phase: "stopped" })
            throw new IOException("此客户端已停止管理，可先恢复管理。");
        IdleCheck();
        string launcher = Launcher(current, client);
        if (current.Management.Find(id) == null)
        {
            var entry = new UninstallEntry(id, client.Directory, launcher, "pending", Guid.NewGuid().ToString("N"), DateTimeOffset.Now);
            ClientManagement.Save(current, current.Management with { Entries = [.. current.Management.Entries, entry] });
        }
        // Save the pause before invoking Windows. If ShellExecute fails or the
        // process exits, auto-repair stays paused until the user resolves it.
        ProcessLauncher(new ProcessStartInfo(launcher) { WorkingDirectory = Path.GetDirectoryName(launcher), UseShellExecute = true });
        return Settings.Load(current.Root);
    }

    public Settings Complete(string id, string session)
    {
        using var guard = Engine.Lock(settings);
        var current = Current();
        var entry = current.Management.Find(id);
        if (entry is not { Phase: "pending" } || entry.Session != session)
            throw new IOException("卸载状态已变化，请重新识别后确认。");
        ClientManagement.Save(current, current.Management with { Entries = current.Management.Entries.Select(x => x.Id == id ? x with { Phase = "stopped" } : x).ToList() });
        return Settings.Load(current.Root);
    }

    public Settings Resume(string id, string session)
    {
        using var guard = Engine.Lock(settings);
        var current = Current();
        var entry = current.Management.Find(id);
        if (entry == null || entry.Session != session)
            throw new IOException("卸载状态已变化，请重新识别后确认。");
        ClientManagement.Save(current, current.Management with { Entries = current.Management.Entries.Where(x => x.Id != id).ToList() });
        return Settings.Load(current.Root);
    }
}
