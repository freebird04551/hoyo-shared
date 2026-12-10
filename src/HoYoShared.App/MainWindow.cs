using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HoYoShared.Core;
using Microsoft.Win32;

namespace HoYoShared.App;

public sealed class MainWindow : Window
{
    readonly TextBox work = new(), log = new(); readonly TextBlock summary = new(), status = new(), sources = new();
    readonly Queue<string> logLines = [];
    int logCharacters;
    readonly Dictionary<string, TextBox> clientPaths = [];
    readonly Dictionary<string, Button> launchButtons = [];
    readonly StackPanel fields = new();
    readonly WrapPanel launchActions = new();
    readonly ComboBox games = new() { DisplayMemberPath = "Name", MinWidth = 210 };
    readonly Button update;
    GameDefinition game;
    readonly List<Button> controls = []; readonly Button cancel = new() { Content = "取消任务", IsEnabled = false };
    readonly Expander locations = new() { Header = "安装位置与工作目录", IsExpanded = true };
    readonly Expander uninstall = new() { Header = "官方卸载", Margin = new Thickness(0, 0, 0, 10) };
    readonly ComboBox uninstallClients = new() { DisplayMemberPath = "Label", MinWidth = 180, Margin = new Thickness(0, 8, 0, 8) };
    readonly TextBlock uninstallInfo = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button beginUninstall, completeUninstall, resumeManagement;
    bool busy, maintenanceBusy, closeRequested;
    readonly string? explicitRoot, launch;
    DiscoveryResult? detected;
    Settings? config;
    CancellationTokenSource? cancellation;
    internal Func<Settings, string, Action<string>, CancellationToken, Task> OperationExecutor { get; init; } = ExecuteOperation;
    internal Func<DiscoveryResult, string, ClientPath[], CancellationToken, Settings> SettingsSaver { get; init; } = (found, root, clients, token) => Discovery.Use(found, root, clients, token);
    internal Func<Settings, Action<string>, CancellationToken, Task> ShortcutCreator { get; init; } = (settings, report, token) => StaTask.Run(() => DesktopShortcuts.Create(settings, token, report), token);
    internal Func<Settings, OfficialUninstall> UninstallFactory { get; init; } = settings => new(settings);
    internal Func<string, bool>? ConfirmResume { get; init; }
    sealed record UninstallChoice(string Id, string Label);
    public MainWindow(string? root = null, string? autoLaunch = null, string? gameId = null)
    {
        explicitRoot = root;
        launch = autoLaunch;
        string? configuredGame = root != null ? Json.Read<Settings>(Path.Combine(root, "Data", "settings.json"))?.GameId : null;
        if (gameId != null && configuredGame != null && gameId != configuredGame)
            throw new IOException("工作目录与所选游戏不匹配。");
        game = GameCatalog.Get(gameId ?? configuredGame ?? Library.Load().SelectedGame);
        Title = "HoYo Shared · 米游资源管理器";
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
        hp.Children.Add(new TextBlock { Text = "HOYO  SHARED", FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
        hp.Children.Add(new TextBlock { Text = "米游资源管理器", Foreground = Brush("#BDD0E7"), Margin = new Thickness(0, 4, 0, 0) });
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
        var libraryRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        libraryRow.Children.Add(new TextBlock { Text = "游戏", Width = 52, VerticalAlignment = VerticalAlignment.Center });
        games.ItemsSource = GameCatalog.All;
        games.SelectedItem = game;
        libraryRow.Children.Add(games);
        body.Children.Add(libraryRow);
        var box = Card();
        body.Children.Add(box);
        box.Child = locations;
        var setupFields = new StackPanel();
        locations.Content = setupFields;
        setupFields.Margin = new Thickness(0, 10, 0, 0);
        setupFields.Children.Add(fields);
        AddField(setupFields, "工作目录", work);
        sources.TextWrapping = TextWrapping.Wrap;
        sources.Foreground = Brush("#526176");
        sources.FontSize = 12;
        sources.Margin = new Thickness(0, 6, 0, 8);
        setupFields.Children.Add(sources);
        var setup = new WrapPanel();
        setupFields.Children.Add(setup);
        setup.Children.Add(Button("重新识别", () => Detect(true)));
        setup.Children.Add(Button("使用这些目录", Use));
        var help = new TextBlock { Text = "工作目录保存 Shared、Cache、Data、Backups 和 Manager；游戏可留在原位置。共享内容优先从官服下载，仅国际服独有内容使用国际服下载源。", TextWrapping = TextWrapping.Wrap, Foreground = Brush("#526176"), Margin = new Thickness(0, 10, 0, 0) };
        setupFields.Children.Add(help);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 6) };
        body.Children.Add(launchActions);
        body.Children.Add(actions);
        update = Button("检查并更新两服", () => Operate("update"));
        actions.Children.Add(update);
        actions.Children.Add(Button("本地检查", () => Operate("check")));
        actions.Children.Add(Button("完整校验", () => Operate("verify")));
        actions.Children.Add(Button("实际磁盘占用", () => Operate("usage")));
        actions.Children.Add(Button("清理下载缓存", () => Operate("clear-cache")));
        actions.Children.Add(Button("创建桌面快捷方式", Shortcuts));
        cancel.Margin = new Thickness(0, 0, 6, 6);
        cancel.Padding = new Thickness(11, 7, 11, 7);
        cancel.Click += (_, _) => { cancellation?.Cancel(); status.Text = "正在取消，请等待当前文件安全处理完成…"; };
        actions.Children.Add(cancel);
        body.Children.Add(uninstall);
        var maintenance = new StackPanel { Margin = new Thickness(10, 4, 10, 0) };
        uninstall.Content = maintenance;
        maintenance.Children.Add(new TextBlock { Text = "先暂停此客户端的自动修复，再打开对应官方启动器。请在官方界面选择下方游戏与渠道并卸载；结束后回到这里确认。", TextWrapping = TextWrapping.Wrap });
        maintenance.Children.Add(uninstallClients);
        maintenance.Children.Add(uninstallInfo);
        var uninstallActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        maintenance.Children.Add(uninstallActions);
        beginUninstall = Button("打开官方启动器卸载", () => ManageUninstall("begin"));
        completeUninstall = Button("卸载已完成", () => ManageUninstall("complete"));
        resumeManagement = Button("取消卸载／恢复管理", () => ManageUninstall("resume"));
        uninstallActions.Children.Add(beginUninstall);
        uninstallActions.Children.Add(completeUninstall);
        uninstallActions.Children.Add(resumeManagement);
        uninstallClients.SelectionChanged += (_, _) => RefreshUninstall();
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
        BuildClientFields();
        games.SelectionChanged += async (_, _) =>
        {
            if (games.SelectedItem is not GameDefinition selected || selected.Id == game.Id)
                return;
            game = selected;
            config = null;
            BuildClientFields();
            try { await Detect(); } catch (Exception error) { Error(error); }
        };
        Loaded += async (_, _) =>
        {
            try
            {
                await Detect();
                if (closeRequested) return;
                if (launch != null)
                {
                    if (config?.Management.IsDisabled(launch["launch-".Length..]) == true)
                    {
                        uninstall.IsExpanded = true;
                        uninstallClients.SelectedItem = uninstallClients.Items.Cast<UninstallChoice>().FirstOrDefault(x => x.Id == launch["launch-".Length..]);
                        status.Text = "此客户端已暂停或停止管理；需要时可在“官方卸载”中恢复。";
                    }
                    else
                        await Operate(launch);
                }
            }
            catch (Exception error) { Error(error); }
        };
        Closing += (_, e) =>
        {
            if (cancellation != null) { closeRequested = true; cancellation.Cancel(); e.Cancel = true; status.Text = "正在停止任务，完成当前安全步骤后自动关闭。"; }
            else if (maintenanceBusy) { closeRequested = true; e.Cancel = true; status.Text = "正在保存管理状态或打开官方启动器，完成后自动关闭。"; }
        };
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
        var browse = Button("选择", () => { var d = new OpenFolderDialog { Title = "选择" + title }; if (Directory.Exists(text.Text)) d.InitialDirectory = text.Text; if (d.ShowDialog(this) == true) { text.Text = d.FolderName; if (work.Text.Length == 0 && !ReferenceEquals(text, work)) work.Text = Path.Combine(Path.GetPathRoot(d.FolderName)!, "Games", "HoYoShared", "Games", game.DirectoryName); } return Task.CompletedTask; });
        browse.Margin = new Thickness(8, 0, 0, 0);
        browse.Padding = new Thickness(14, 5, 14, 5);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        text.Padding = new Thickness(8, 5, 8, 5);
        text.VerticalContentAlignment = VerticalAlignment.Center;
        text.BorderBrush = Brush("#CAD5E2");
        row.Children.Add(text);
    }
    void BuildClientFields()
    {
        foreach (var row in fields.Children.OfType<DockPanel>())
            foreach (var button in row.Children.OfType<Button>())
                controls.Remove(button);
        foreach (var button in launchButtons.Values)
            controls.Remove(button);
        launchButtons.Clear();
        clientPaths.Clear();
        fields.Children.Clear();
        launchActions.Children.Clear();
        foreach (var client in game.Clients)
        {
            var text = new TextBox { ToolTip = "留空则不管理此渠道；不同客户端使用独立目录。" };
            clientPaths.Add(client.Id, text);
            AddField(fields, client.Name + "客户端", text);
            string id = client.Id;
            var button = Button("启动" + client.Name, () => Operate("launch-" + id), true);
            launchButtons.Add(id, button);
            launchActions.Children.Add(button);
        }
    }
    async Task Detect(bool suggestNewClients = false)
    {
        DiscoveryResult? found = null;
        Settings? saved = null;
        string versions = "";
        await Auxiliary("正在读取官方安装记录…", async (_, token) =>
        {
            await Task.Run(() =>
            {
                found = Discovery.Find(explicitRoot, game.Id, token);
                saved = found.ExistingProfile ? Settings.Load(found.WorkRoot) : null;
                if (saved != null)
                    versions = string.Join("，", saved.ClientsInOrder.Select(x => $"{x.Info.Name} {Paths.Version(x.Directory)}"));
            }, token);
        }, () =>
        {
            detected = found!;
            config = saved;
            foreach (var pair in clientPaths)
                pair.Value.Text = config != null && !suggestNewClients
                    ? config.ConfiguredClients.FirstOrDefault(x => x.Info.Id == pair.Key)?.Directory ?? ""
                    : detected.ClientDirectories.GetValueOrDefault(pair.Key, "");
            work.Text = detected.WorkRoot;
            locations.IsExpanded = config == null || suggestNewClients;
            summary.Text = game.Name + (config != null ? " · 已找到现有共享配置" : " · 请确认安装目录");
            sources.Text = string.Join("；", detected.Candidates.Select(x => $"{game.Client(x.Region).Name} {(x.Version.Length == 0 ? "未下载完成" : x.Version)} · {x.Source}"));
            if (game.Experimental)
                sources.Text += (sources.Text.Length > 0 ? Environment.NewLine : "") + "此游戏适配尚未完成实机验证。";
            if (detected.Notes.Count > 0)
                Append(string.Join(Environment.NewLine, detected.Notes));
            if (config != null)
                Append("已读取现有配置。" + versions + "。识别过程未修改游戏。");
            else
                Append("仅管理填写了目录的渠道；保存配置不会迁移游戏，资源处理在检查更新时执行。");
            status.Text = config != null ? "已连接工作目录 · 官服优先下载" : "等待确认目录";
            LoadUninstall();
        });
    }
    async Task Use()
    {
        var found = detected ?? new("", "", "", false, [], []) { GameId = game.Id };
        string root = work.Text;
        var clients = clientPaths.Select(x => new ClientPath(x.Key, x.Value.Text)).ToArray();
        Settings? saved = null;
        await Auxiliary("正在核对并保存目录配置；写入完成后响应取消…", async (_, token) =>
        {
            saved = await Task.Run(() => SettingsSaver(found, root, clients, token), token);
        }, () =>
        {
            config = saved!;
            foreach (var pair in clientPaths)
                pair.Value.Text = config.ConfiguredClients.FirstOrDefault(x => x.Info.Id == pair.Key)?.Directory ?? "";
            work.Text = config.Root;
            locations.IsExpanded = false;
            summary.Text = game.Name + " · 配置已就绪";
            status.Text = "已连接工作目录 · 官服优先下载";
            Append("配置已保存，未迁移游戏，也未修改官方启动器安装记录。");
            LoadUninstall();
        });
    }
    async Task Auxiliary(string initial, Func<Action<string>, CancellationToken, Task> execute, Action complete)
    {
        if (busy) return;
        var operation = cancellation = new CancellationTokenSource();
        maintenanceBusy = true;
        SetBusy(true);
        status.Text = initial;
        using var progress = new UiProgressSession(Dispatcher, initial, AppendLines, value => status.Text = value,
            () => ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested);
        try
        {
            await execute(progress.Report, operation.Token);
            progress.Finish();
            complete();
        }
        catch (OperationCanceledException) { progress.Finish(); status.Text = "任务已取消"; Append("已取消，已完成的写入和现存客户端保留。"); }
        catch { progress.Finish(); status.Text = "操作未完成 · 详情见日志"; throw; }
        finally
        {
            progress.Finish();
            cancellation = null;
            operation.Dispose();
            maintenanceBusy = false;
            SetBusy(false);
            if (closeRequested) _ = Dispatcher.BeginInvoke(() => Close());
        }
    }
    void Append(string message)
    {
        if (!Dispatcher.CheckAccess())
            throw new InvalidOperationException("界面日志必须从界面线程写入。");
        AppendLines(message.Split('\n').Select(line => DateTime.Now.ToString("HH:mm:ss ") + line.TrimEnd('\r')));
    }
    void AppendLines(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            string text = line.Length > 1020 ? line[..1020] + "…" : line;
            logLines.Enqueue(text);
            logCharacters += text.Length + Environment.NewLine.Length;
            while (logLines.Count > ProgressBuffer.Capacity || logCharacters > ProgressBuffer.CharacterLimit)
                logCharacters -= logLines.Dequeue().Length + Environment.NewLine.Length;
        }
        log.Text = string.Join(Environment.NewLine, logLines) + Environment.NewLine;
        log.ScrollToEnd();
    }
    void Error(Exception e)
    {
        status.Text = "操作未完成：" + e.Message;
        Append(e.ToString());
        if (config != null)
            try
            {
                string p = Path.Combine(config.DataDir, "logs", "hoyo-last-error.log");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, e.ToString());
            }
            catch (IOException) { }
        MessageBox.Show(this, e.Message, "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    internal async Task Operate(string action)
    {
        if (busy)
            return;
        if (config == null)
        {
            await Use();
            if (config == null || closeRequested) return;
        }
        var selected = config ?? throw new IOException("请先配置工作目录。");
        bool ClientChanged(KeyValuePair<string, TextBox> field)
        {
            string path = selected.ConfiguredClients.FirstOrDefault(x => x.Info.Id == field.Key)?.Directory ?? "";
            return path.Length == 0 ? field.Value.Text.Length > 0 : field.Value.Text.Length == 0 || !Paths.Equal(path, field.Value.Text);
        }
        if (string.IsNullOrWhiteSpace(work.Text) || !Paths.Equal(selected.Root, work.Text) || clientPaths.Any(ClientChanged))
            throw new IOException("界面路径已修改，请先点击“使用这些目录”。");
        var operation = cancellation = new();
        SetBusy(true);
        bool closeAfterSuccess = false;
        string scope = selected.ScopeName;
        status.Text = action.StartsWith("launch-", StringComparison.Ordinal) || action == "update" ? $"正在检查{scope}资源…" : "正在处理…";
        using var progress = new UiProgressSession(Dispatcher, status.Text, AppendLines, value => status.Text = value,
            () => ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested);
        try
        {
            var token = cancellation.Token;
            await Task.Run(() => OperationExecutor(selected, action, progress.Report, token));
            progress.Finish();
            status.Text = action.StartsWith("launch-", StringComparison.Ordinal)
                ? game.Client(action["launch-".Length..]).Name + "启动请求已提交"
                : action switch
                {
                    "update" => $"检查完成 · {scope}资源已就绪",
                    "check" => "本地检查完成 · 详情见日志",
                    "verify" => "完整校验完成 · 详情见日志",
                    "usage" => "磁盘占用统计完成",
                    "clear-cache" => "下载缓存清理完成",
                    _ => "操作完成"
                };
            closeAfterSuccess = launch != null && action.StartsWith("launch-", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) { progress.Finish(); Append("已取消。已完成的校验与现存客户端保留；未完成更新在下次检查时恢复或继续。"); status.Text = "任务已取消"; }
        catch { progress.Finish(); status.Text = "操作未完成 · 详情见日志"; throw; }
        finally
        {
            progress.Finish();
            operation.Dispose();
            cancellation = null;
            SetBusy(false);
            if (closeRequested) _ = Dispatcher.BeginInvoke(() => Close());
        }
        if (closeAfterSuccess)
            Close();
    }
    void SetBusy(bool busy)
    {
        this.busy = busy;
        foreach (var control in controls)
            control.IsEnabled = !busy;
        cancel.IsEnabled = cancellation != null;
        foreach (var pair in launchButtons)
            pair.Value.IsEnabled = !busy && (config == null
                ? clientPaths[pair.Key].Text.Length > 0
                : config.ClientsInOrder.Any(x => x.Info.Id == pair.Key));
        update.Content = config?.ClientsInOrder.Count == 0 ? "暂无管理客户端" : "检查并更新" + (config?.ScopeName ?? "已选客户端");
        update.IsEnabled = !busy && (config == null || config.ClientsInOrder.Count > 0);
        work.IsEnabled = games.IsEnabled = !busy;
        foreach (var pair in clientPaths)
            pair.Value.IsEnabled = !busy && config?.Management.IsDisabled(pair.Key) != true;
        RefreshUninstall();
    }
    void LoadUninstall()
    {
        string? selected = (uninstallClients.SelectedItem as UninstallChoice)?.Id;
        uninstallClients.ItemsSource = config?.ConfiguredClients.Select(x => new UninstallChoice(x.Info.Id,
            game.Name + " · " + x.Info.Name + " · " + (config.Management.Find(x.Info.Id)?.Phase switch { "pending" => "等待卸载确认", "stopped" => "已停止管理", _ => "管理中" }))).ToArray();
        uninstallClients.SelectedItem = uninstallClients.Items.Cast<UninstallChoice>().FirstOrDefault(x => x.Id == selected)
            ?? uninstallClients.Items.Cast<UninstallChoice>().FirstOrDefault(x => config!.Management.IsDisabled(x.Id))
            ?? uninstallClients.Items.Cast<UninstallChoice>().FirstOrDefault();
        if (config?.Management.Entries.Any(x => x.Phase == "pending") == true || config?.ClientsInOrder.Count == 0)
            uninstall.IsExpanded = true;
        RefreshUninstall();
    }
    void RefreshUninstall()
    {
        var choice = uninstallClients.SelectedItem as UninstallChoice;
        var entry = choice == null ? null : config?.Management.Find(choice.Id);
        uninstallClients.IsEnabled = !busy && config != null;
        beginUninstall.IsEnabled = !busy && choice != null && entry?.Phase != "stopped";
        beginUninstall.Content = entry?.Phase == "pending" ? "重新打开官方启动器" : "打开官方启动器卸载";
        completeUninstall.IsEnabled = !busy && entry?.Phase == "pending";
        resumeManagement.IsEnabled = !busy && entry != null;
        string detail = entry?.Phase switch
        {
            "pending" => "自动修复已暂停，重开软件仍然有效。请在官方启动器完成卸载后点“卸载已完成”；若未卸载，请取消并恢复管理。",
            "stopped" => "已停止管理，不会自动补回此客户端。共享池、缓存及官方卸载后的残留文件均保留；可显式恢复管理。",
            _ => "卸载由官方启动器执行。管理器只保存暂停／停止管理状态，不删除游戏文件、共享池或目录联接。"
        };
        string? directory = config?.ConfiguredClients.FirstOrDefault(x => x.Info.Id == choice?.Id)?.Directory;
        uninstallInfo.Text = directory == null ? detail : "目标目录：" + directory + Environment.NewLine + detail;
    }
    internal async Task ManageUninstall(string action)
    {
        if (busy)
            return;
        var selected = config ?? throw new IOException("请先保存配置。");
        var choice = uninstallClients.SelectedItem as UninstallChoice ?? throw new IOException("请选择客户端。");
        var entry = selected.Management.Find(choice.Id);
        if (action == "resume")
        {
            string message = "恢复" + game.Name + " · " + game.Client(choice.Id).Name + "的自动检查和修复？如果已经卸载，后续更新或启动可能重新下载此客户端。";
            if (!(ConfirmResume?.Invoke(message) ?? (MessageBox.Show(this, message, "恢复管理", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)))
                return;
        }
        maintenanceBusy = true;
        SetBusy(true);
        status.Text = action == "begin" ? "正在暂停自动修复并打开官方启动器…" : "正在保存客户端管理状态…";
        using var progress = new UiProgressSession(Dispatcher, status.Text, AppendLines, value => status.Text = value, () => maintenanceBusy);
        try
        {
            var service = UninstallFactory(selected);
            await Task.Run(() => action switch
            {
                "begin" => service.Begin(choice.Id),
                "complete" => service.Complete(choice.Id, entry?.Session ?? ""),
                "resume" => service.Resume(choice.Id, entry?.Session ?? ""),
                _ => throw new ArgumentException("未知卸载操作。", nameof(action))
            });
            progress.Finish();
            status.Text = action switch
            {
                "begin" => "自动修复已暂停 · 请在官方启动器卸载后回到这里确认",
                "complete" => "已停止管理此客户端 · 不会自动补回",
                _ => "已恢复管理 · 后续更新可能重新下载已卸载的客户端"
            };
            Append(game.Client(choice.Id).Name + "：" + status.Text);
            if (action == "complete" && Directory.Exists(selected.ConfiguredClients.Single(x => x.Info.Id == choice.Id).Directory))
                Append("客户端目录仍存在，可能包含官方保留的文件；管理器未删除它。共享池与缓存也保留。");
        }
        finally
        {
            try
            {
                config = await Task.Run(() => Settings.Load(selected.Root));
                LoadUninstall();
            }
            finally { progress.Finish(); maintenanceBusy = false; SetBusy(false); if (closeRequested) _ = Dispatcher.BeginInvoke(() => Close()); }
        }
    }
    static async Task ExecuteOperation(Settings selected, string action, Action<string> report, CancellationToken token)
    {
        object? result = await ManagerActions.ExecuteAsync(selected, action, report, token);
        if (result != null)
            report(JsonSerializer.Serialize(result, Json.Options));
    }
    internal async Task Shortcuts()
    {
        var selected = config ?? throw new IOException("请先保存配置。");
        await Auxiliary("正在创建桌面快捷方式…", (report, token) => ShortcutCreator(selected, report, token), () =>
        {
            status.Text = "桌面快捷方式已创建";
            Append($"已创建{selected.ScopeName}桌面快捷方式，启动前自动检查并更新。");
        });
    }
}
