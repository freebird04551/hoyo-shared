using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GenshinShared.Core;
using Microsoft.Win32;

namespace GenshinShared.App;

public static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);
    [STAThread]
    public static int Main(string[] args)
    {
        string? Value(string key)
        {
            int i = Array.IndexOf(args, key);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        string? root = Value("--root"), output = Value("--output");
        string? action = args.FirstOrDefault(x => new[] { "check", "verify", "probe", "update", "usage", "clear-cache" }.Contains(x));
        if (args.Contains("--detect") || action != null)
        {
            AttachConsole(uint.MaxValue);
            try
            {
                object result;
                if (args.Contains("--detect"))
                    result = Discovery.Find(root);
                else
                {
                    root ??= Discovery.Find().ExistingProfile ? Discovery.Find().WorkRoot : null;
                    if (root == null)
                        throw new IOException("请先在界面中保存配置，或传入 --root 工作目录。");
                    using var engine = new Engine(Settings.Load(root), s => Console.Error.WriteLine(s));
                    result = action switch
                    {
                        "check" => engine.Check(),
                        "verify" => engine.Check(true),
                        "probe" => engine.Probe().GetAwaiter().GetResult(),
                        "usage" => engine.Usage(),
                        "clear-cache" => new { removed_bytes = engine.ClearCache() },
                        _ => RunUpdate(engine)
                    };
                }
                string json = JsonSerializer.Serialize(result, Json.Options);
                if (output != null)
                    File.WriteAllText(output, json);
                Console.WriteLine(json);
                return 0;
            }
            catch (Exception e) { string json = JsonSerializer.Serialize(new { error = e.Message }, Json.Options); if (output != null) File.WriteAllText(output, json); Console.Error.WriteLine(json); return 1; }
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) => { MessageBox.Show(e.Exception.Message, "Genshin Shared"); e.Handled = true; };
        var window = new MainWindow(root, args.FirstOrDefault(x => x is "launch-cn" or "launch-global"), Value("--render-preview"), args.Contains("--smoke-test"), args.Contains("--demo"));
        app.Run(window);
        return 0;
    }
    static object RunUpdate(Engine engine)
    {
        engine.Update().GetAwaiter().GetResult();
        return new
        {
            success = true
        };
    }
}

public sealed class MainWindow : Window
{
    readonly TextBox work = new(), cn = new(), global = new(), log = new(); readonly TextBlock summary = new(), status = new(), sources = new();
    readonly List<Button> controls = []; readonly Button cancel = new() { Content = "取消任务", IsEnabled = false };
    readonly Expander locations = new() { Header = "安装位置与工作目录", IsExpanded = true };
    readonly string? explicitRoot, launch, preview; readonly bool smoke; DiscoveryResult? detected; Settings? config; CancellationTokenSource? cancellation;
    internal Func<Settings, string, Action<string>, CancellationToken, Task> OperationExecutor { get; init; } = ExecuteOperation;
    public MainWindow(string? root, string? autoLaunch, string? render, bool smokeTest, bool demo)
    {
        explicitRoot = root;
        launch = autoLaunch;
        preview = render;
        smoke = smokeTest;
        Title = "Genshin Shared · 原神双服资源管理器";
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(840, Math.Max(1, workArea.Width - 32));
        Height = Math.Min(540, Math.Max(1, workArea.Height - 32));
        MinWidth = Math.Min(640, Width);
        MinHeight = Math.Min(420, Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        Background = Brush("#F3F5F9");
        if (render != null || smokeTest)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -20000;
            Top = 0;
            ShowActivated = false;
            ShowInTaskbar = false;
        }
        var all = new DockPanel { Background = Background };
        Content = all;
        var header = new Border { Background = Brush("#152A45"), Padding = new Thickness(20, 14, 20, 14), ToolTip = "按住顶部可拖动窗口，双击可最大化或还原" };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                e.Handled = true;
            }
            else if (e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
                e.Handled = true;
            }
        };
        DockPanel.SetDock(header, Dock.Top);
        all.Children.Add(header);
        var hp = new StackPanel();
        header.Child = hp;
        hp.Children.Add(new TextBlock { Text = "GENSHIN  SHARED", FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
        hp.Children.Add(new TextBlock { Text = "原神双服资源管理器", Foreground = Brush("#BDD0E7"), Margin = new Thickness(0, 4, 0, 0) });
        var footer = new Border { Padding = new Thickness(18, 8, 18, 8), Background = Brushes.White };
        DockPanel.SetDock(footer, Dock.Bottom);
        all.Children.Add(footer);
        footer.Child = status;
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        status.Text = "正在自动识别安装位置…";
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        all.Children.Add(scroll);
        var body = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        scroll.Content = body;
        summary.FontSize = 17;
        summary.FontWeight = FontWeights.SemiBold;
        summary.Margin = new Thickness(0, 0, 0, 10);
        body.Children.Add(summary);
        var box = Card();
        body.Children.Add(box);
        var fields = new StackPanel();
        box.Child = locations;
        locations.Content = fields;
        fields.Margin = new Thickness(0, 10, 0, 0);
        AddField(fields, "国服客户端", cn);
        AddField(fields, "国际服客户端", global);
        AddField(fields, "工作目录", work);
        sources.TextWrapping = TextWrapping.Wrap;
        sources.Foreground = Brush("#526176");
        sources.FontSize = 12;
        sources.Margin = new Thickness(0, 6, 0, 8);
        fields.Children.Add(sources);
        var setup = new WrapPanel();
        fields.Children.Add(setup);
        setup.Children.Add(Button("重新识别", async () => await Detect()));
        setup.Children.Add(Button("使用这些目录", Use));
        var help = new TextBlock { Text = "工作目录保存 Shared、Cache、Data、Backups 和 Manager；游戏可留在原位置。共享内容优先从国服下载，仅国际服独有内容使用国际服下载源。", TextWrapping = TextWrapping.Wrap, Foreground = Brush("#526176"), Margin = new Thickness(0, 10, 0, 0) };
        fields.Children.Add(help);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 6) };
        body.Children.Add(actions);
        actions.Children.Add(Button("启动国服", () => Operate("launch-cn"), true));
        actions.Children.Add(Button("启动国际服", () => Operate("launch-global"), true));
        actions.Children.Add(Button("检查并更新两服", () => Operate("update")));
        actions.Children.Add(Button("本地检查", () => Operate("check")));
        actions.Children.Add(Button("完整校验", () => Operate("verify")));
        actions.Children.Add(Button("实际磁盘占用", () => Operate("usage")));
        actions.Children.Add(Button("清理下载缓存", () => Operate("clear-cache")));
        actions.Children.Add(Button("创建桌面快捷方式", Shortcuts));
        cancel.Margin = new Thickness(0, 0, 6, 6);
        cancel.Padding = new Thickness(11, 7, 11, 7);
        cancel.Click += (_, _) => cancellation?.Cancel();
        actions.Children.Add(cancel);
        var lb = Card();
        body.Children.Add(lb);
        log.IsReadOnly = true;
        log.AcceptsReturn = true;
        log.TextWrapping = TextWrapping.Wrap;
        log.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
        log.FontSize = 12;
        log.Height = 130;
        log.BorderThickness = new Thickness(0);
        log.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        lb.Child = log;
        Loaded += async (_, _) =>
        {
            if (demo && preview != null)
            {
                cn.Text = @"D:\Games\Genshin\CN";
                global.Text = @"D:\Games\Genshin\Global";
                work.Text = @"D:\Games\Genshin";
                summary.Text = "已找到现有共享配置";
                locations.IsExpanded = false;
                sources.Text = "国服 · 官方启动器安装记录；国际服 · 官方启动器安装记录";
                status.Text = "已连接工作目录 · 国服优先下载";
                Append("自动识别完成。使用同一分区的共享资源池，保留两服独立的程序和运行数据。");
            }
            else
                await Detect();
            if (preview != null)
            {
                UpdateLayout();
                var visual = (FrameworkElement)Content;
                var image = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                image.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var f = File.Create(preview);
                encoder.Save(f);
                Close();
            }
            else if (smoke)
                Close();
            else if (launch != null)
                await Operate(launch);
        };
        Closing += (_, e) => { if (cancellation != null) { cancellation.Cancel(); e.Cancel = true; status.Text = "正在停止任务，请等待当前文件处理完成后关闭。"; } };
    }
    static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
    static Border Card() => new() { Background = Brushes.White, CornerRadius = new CornerRadius(10), Padding = new Thickness(14), BorderBrush = Brush("#E1E7EE"), BorderThickness = new Thickness(1) };
    Button Button(string text, Func<Task> action, bool primary = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(11, 7, 11, 7), Margin = new Thickness(0, 0, 6, 6), Background = primary ? Brush("#186D81") : Brushes.White, Foreground = primary ? Brushes.White : Brush("#243A52"), BorderBrush = Brush("#CAD5E2"), Cursor = Cursors.Hand };
        b.Click += async (_, _) => { try { await action(); } catch (Exception e) { Error(e); } };
        controls.Add(b);
        return b;
    }
    void AddField(Panel panel, string title, TextBox text)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
        panel.Children.Add(row);
        var label = new TextBlock { Text = title, Width = 100, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);
        var browse = Button("选择", () => { var d = new OpenFolderDialog { Title = "选择" + title }; if (Directory.Exists(text.Text)) d.InitialDirectory = text.Text; if (d.ShowDialog(this) == true) text.Text = d.FolderName; return Task.CompletedTask; });
        browse.Margin = new Thickness(8, 0, 0, 0);
        browse.Padding = new Thickness(14, 5, 14, 5);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        text.Padding = new Thickness(8, 5, 8, 5);
        text.VerticalContentAlignment = VerticalAlignment.Center;
        text.BorderBrush = Brush("#CAD5E2");
        row.Children.Add(text);
    }
    async Task Detect()
    {
        status.Text = "正在读取官方安装记录…";
        detected = await Task.Run(() => Discovery.Find(explicitRoot));
        cn.Text = detected.CnDir;
        global.Text = detected.GlobalDir;
        work.Text = detected.WorkRoot;
        config = detected.ExistingProfile ? Settings.Load(detected.WorkRoot) : null;
        locations.IsExpanded = config == null;
        summary.Text = config != null ? "已找到现有共享配置" : "已识别安装位置，请确认目录";
        sources.Text = string.Join("；", detected.Candidates.Select(x => $"{(x.Region == "cn" ? "国服" : "国际服")} {x.Version} · {x.Source}"));
        if (detected.Notes.Count > 0)
            Append(string.Join(Environment.NewLine, detected.Notes));
        if (config != null)
            Append($"已读取现有配置。国服 {Paths.Version(config.CnDir)}，国际服 {Paths.Version(config.GlobalDir)}。识别过程未修改游戏。");
        else
            Append("路径可以手动调整；点击“使用这些目录”只创建配置，资源处理在检查更新时执行。");
        status.Text = config != null ? "已连接工作目录 · 国服优先下载" : "等待确认目录";
    }
    Task Use()
    {
        config = Discovery.Use(detected ?? new("", "", "", false, [], []), work.Text, global.Text, cn.Text);
        locations.IsExpanded = false;
        summary.Text = "配置已就绪";
        status.Text = "已连接工作目录 · 国服优先下载";
        Append("配置已保存，未迁移游戏，也未修改官方启动器安装记录。");
        return Task.CompletedTask;
    }
    void Append(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Append(message));
            return;
        }
        if (log.LineCount > 350)
            log.Text = string.Join(Environment.NewLine, log.Text.Split('\n').TakeLast(180));
        log.AppendText(DateTime.Now.ToString("HH:mm:ss ") + message + Environment.NewLine);
        log.ScrollToEnd();
    }
    void Error(Exception e)
    {
        status.Text = "操作未完成：" + e.Message;
        Append(e.ToString());
        if (config != null)
            try
            {
                string p = Path.Combine(config.DataDir, "logs", "csharp-last-error.log");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, e.ToString());
            }
            catch (IOException) { }
        MessageBox.Show(this, e.Message, "Genshin Shared", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    async Task Operate(string action)
    {
        if (cancellation != null)
            return;
        if (config == null)
            await Use();
        if (config == null)
            return;
        if (!Paths.Equal(config.Root, work.Text) || !Paths.Equal(config.CnDir, cn.Text) || !Paths.Equal(config.GlobalDir, global.Text))
            throw new IOException("界面路径已修改，请先点击“使用这些目录”。");
        var operation = cancellation = new();
        foreach (var b in controls)
            b.IsEnabled = false;
        cancel.IsEnabled = true;
        work.IsEnabled = cn.IsEnabled = global.IsEnabled = false;
        status.Text = action is "launch-cn" or "launch-global" or "update" ? "正在检查两服资源…" : "正在处理…";
        void Progress(string message)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Append(message);
                // Queued progress can arrive after completion or cancellation.
                // Only the still-active operation may change the footer.
                if (ReferenceEquals(cancellation, operation))
                    status.Text = message.Contains('\n') ? message[..message.IndexOf('\n')] : message;
            });
        }
        try
        {
            var token = cancellation.Token;
            var selected = config;
            await Task.Run(() => OperationExecutor(selected, action, Progress, token));
            status.Text = action switch
            {
                "launch-cn" => "国服启动请求已提交",
                "launch-global" => "国际服启动请求已提交",
                "update" => "检查完成 · 两服资源已就绪",
                "check" => "本地检查完成 · 详情见日志",
                "verify" => "完整校验完成 · 详情见日志",
                "usage" => "磁盘占用统计完成",
                "clear-cache" => "下载缓存清理完成",
                _ => "操作完成"
            };
            if (launch != null && action.StartsWith("launch-"))
            {
                cancellation.Dispose();
                cancellation = null;
                Close();
            }
        }
        catch (OperationCanceledException) { Append("已取消。暂存与旧客户端保留，下次更新可继续。"); status.Text = "任务已取消"; }
        catch { status.Text = "操作未完成 · 详情见日志"; throw; }
        finally { cancellation?.Dispose(); cancellation = null; foreach (var b in controls) b.IsEnabled = true; cancel.IsEnabled = false; work.IsEnabled = cn.IsEnabled = global.IsEnabled = true; }
    }
    static async Task ExecuteOperation(Settings selected, string action, Action<string> report, CancellationToken token)
    {
        using var engine = new Engine(selected, report, token);
        object? result = null;
        switch (action)
        {
            case "launch-cn":
                await engine.Update("cn");
                break;
            case "launch-global":
                await engine.Update("global");
                break;
            case "update":
                await engine.Update();
                break;
            case "check":
                result = engine.Check();
                break;
            case "verify":
                result = engine.Check(true);
                break;
            case "usage":
                result = engine.Usage();
                break;
            case "clear-cache":
                result = new
                {
                    removed_bytes = engine.ClearCache()
                };
                break;
        }
        if (result != null)
            report(JsonSerializer.Serialize(result, Json.Options));
    }
    Task Shortcuts()
    {
        if (config == null)
            throw new IOException("请先保存配置。");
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
            foreach (var r in new[] { "cn", "global" })
            {
                string name = r == "cn" ? "原神（国服·共享）" : "原神（国际服·共享）";
                dynamic link = shell.CreateShortcut(Path.Combine(desktop, name + ".lnk"));
                try
                {
                    link.TargetPath = installed;
                    link.Arguments = "--root \"" + config.Root + "\" launch-" + r;
                    link.WorkingDirectory = Path.GetDirectoryName(installed);
                    link.IconLocation = Path.Combine(r == "cn" ? config.CnDir : config.GlobalDir, r == "cn" ? "YuanShen.exe" : "GenshinImpact.exe") + ",0";
                    link.Save();
                }
                finally { Marshal.FinalReleaseComObject(link); }
            }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
        Append("已创建两服桌面快捷方式，启动前自动检查并更新。");
        return Task.CompletedTask;
    }
}
