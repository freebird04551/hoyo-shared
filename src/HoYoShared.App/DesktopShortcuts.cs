using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HoYoShared.Core;

namespace HoYoShared.App;

internal static class DesktopShortcuts
{
    public static void Create(Settings config, CancellationToken token = default, Action<string>? report = null)
    {
#pragma warning disable IL3000 // Intentional deployment-mode check, not path discovery.
        if (!string.IsNullOrEmpty(Assembly.GetExecutingAssembly().Location))
            throw new IOException("请使用 Release 中的独立 EXE 创建快捷方式。");
#pragma warning restore IL3000
        string installed = Library.ManagerExecutable, exe = Environment.ProcessPath!;
        report?.Invoke("检查管理器安装位置…");
        if (!Paths.Equal(installed, exe))
            Native.Copy(exe, installed, token, (done, total) => report?.Invoke($"部署管理器：{done / 1048576.0:F1}/{total / 1048576.0:F1} MiB"));
        Save(config, installed, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), token, report);
        Library.Remember(config);
    }

    internal static void Save(Settings config, string installed, string desktop, CancellationToken token = default, Action<string>? report = null)
    {
        Type type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows 快捷方式服务不可用。");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            foreach (var client in config.ClientsInOrder)
            {
                token.ThrowIfCancellationRequested();
                report?.Invoke("创建桌面快捷方式：" + client.Info.Name);
                string region = client.Info.Id;
                string name = config.GameId == "genshin" ? region switch { "cn" => config.ClientsInOrder.Any(x => x.Info.Id == "bili") ? "原神（官服）" : "原神", "bili" => "原神（B服）", _ => "Genshin Impact" }
                    : config.Game.Name + "（" + client.Info.Name + "）";
                dynamic link = shell.CreateShortcut(Path.Combine(desktop, name + ".lnk"));
                try
                {
                    link.TargetPath = installed;
                    link.Arguments = "--root \"" + config.Root + "\" --game " + config.GameId + " launch-" + region;
                    link.WorkingDirectory = Path.GetDirectoryName(installed);
                    link.Description = "HoYo Shared：" + client.Info.Name + "，启动前自动检查更新";
                    string icon = region == "bili" && File.Exists(client.Launcher)
                        ? client.Launcher : Path.Combine(client.Directory, client.Info.Executable);
                    link.IconLocation = icon + ",0";
                    link.Save();
                }
                finally { Marshal.FinalReleaseComObject(link); }
            }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }
}
