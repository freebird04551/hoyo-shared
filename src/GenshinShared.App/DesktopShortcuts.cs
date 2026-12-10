using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using GenshinShared.Core;

namespace GenshinShared.App;

internal static class DesktopShortcuts
{
    public static void Create(Settings config)
    {
#pragma warning disable IL3000 // Intentional deployment-mode check, not path discovery.
        if (!string.IsNullOrEmpty(Assembly.GetExecutingAssembly().Location))
            throw new IOException("请使用 Release 中的独立 EXE 创建快捷方式。");
#pragma warning restore IL3000
        string installed = Path.Combine(config.Root, "Manager", "GenshinShared.exe"), exe = Environment.ProcessPath!;
        if (!Paths.Equal(installed, exe))
            Native.Copy(exe, installed);
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Type type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows 快捷方式服务不可用。");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            foreach (var client in config.ClientsInOrder)
            {
                string region = client.Info.Id;
                string name = region switch { "cn" => config.BiliDir.Length > 0 ? "原神（官服）" : "原神", "bili" => "原神（B服）", _ => "Genshin Impact" };
                dynamic link = shell.CreateShortcut(Path.Combine(desktop, name + ".lnk"));
                try
                {
                    link.TargetPath = installed;
                    link.Arguments = "--root \"" + config.Root + "\" launch-" + region;
                    link.WorkingDirectory = Path.GetDirectoryName(installed);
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
