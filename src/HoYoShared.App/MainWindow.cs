using System.IO;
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
    readonly StackPanel fields = new();
    readonly ComboBox games = new() { DisplayMemberPath = "Name", MinWidth = 210 };
    readonly Button update;
    GameDefinition game;
    readonly List<Button> controls = []; readonly Button cancel = new() { Content = "取消任务", IsEnabled = false };
    readonly Expander locations = new() { Header = "游戏与工作目录", IsExpanded = true };
    bool busy, closeRequested;
    readonly string? explicitRoot;
    Settings? config;
    CancellationTokenSource? cancellation;
    internal Func<Settings, string, Action<string>, CancellationToken, Task> OperationExecutor { get; init; } = ExecuteOperation;
    internal Func<string, string, ClientPath[], CancellationToken, Settings> SettingsSaver { get; init; } = (gameId, root, clients, token) => Discovery.Use(gameId, root, clients, token);
    public MainWindow(string? root = null, string? gameId = null)
    {
        explicitRoot = root;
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
        setup.Children.Add(Button("保存目录", Use));
        var help = new TextBlock { Text = "工作目录用于保存本工具的共享资源、下载缓存和校验记录，请选择与游戏位于同一 NTFS 分区的独立文件夹。公共资源优先从官服下载。", TextWrapping = TextWrapping.Wrap, Foreground = Brush("#526176"), Margin = new Thickness(0, 10, 0, 0) };
        setupFields.Children.Add(help);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 6) };
        body.Children.Add(actions);
        update = Button("检查并更新两服", () => Operate("update"), true);
        actions.Children.Add(update);
        actions.Children.Add(Button("本地检查", () => Operate("check")));
        actions.Children.Add(Button("完整校验", () => Operate("verify")));
        actions.Children.Add(Button("实际磁盘占用", () => Operate("usage")));
        actions.Children.Add(Button("清理下载缓存", () => Operate("clear-cache")));
        cancel.Margin = new Thickness(0, 0, 6, 6);
        cancel.Padding = new Thickness(11, 7, 11, 7);
        cancel.Click += (_, _) => { cancellation?.Cancel(); status.Text = "正在取消，请稍候…"; };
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
            }
            catch (Exception error) { Error(error); }
        };
        Closing += (_, e) =>
        {
            if (cancellation != null) { closeRequested = true; cancellation.Cancel(); e.Cancel = true; status.Text = "正在停止任务，完成后自动关闭。"; }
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
        var browse = Button("选择", async () =>
        {
            var dialog = new OpenFolderDialog { Title = "选择" + title };
            if (Directory.Exists(text.Text)) dialog.InitialDirectory = text.Text;
            if (dialog.ShowDialog(this) != true) return;
            text.Text = dialog.FolderName;
            if (work.Text.Length == 0 && !ReferenceEquals(text, work))
            {
                string gameId = game.Id, directory = dialog.FolderName, suggested = "";
                await RunTask("正在选择工作目录…", async (_, token) =>
                {
                    suggested = await Task.Run(() => WorkspaceLayout.SuggestRoot(gameId, directory, token), token);
                }, () => work.Text = suggested);
            }
        });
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
        clientPaths.Clear();
        fields.Children.Clear();
        foreach (var client in game.Clients)
        {
            var text = new TextBox { ToolTip = "不需要维护的区服可留空。请为各区服选择独立的游戏文件夹。" };
            clientPaths.Add(client.Id, text);
            AddField(fields, client.Name + "客户端", text);
        }
    }
    async Task Detect(bool suggestNewClients = false)
    {
        DiscoveryResult? found = null;
        Settings? saved = null;
        string versions = "";
        await RunTask("正在读取官方安装记录…", async (_, token) =>
        {
            await Task.Run(() =>
            {
                found = Discovery.Find(explicitRoot, game.Id, token);
                saved = found.ExistingProfile ? Settings.Load(found.WorkRoot) : null;
                versions = saved != null
                    ? string.Join(" · ", saved.ClientsInOrder.Select(x => $"{x.Info.Name} {Paths.Version(x.Directory)}"))
                    : string.Join(" · ", found.Candidates.Where(x => found.ClientDirectories.TryGetValue(x.Region, out var path) && Paths.Equal(path, x.Path)).Select(x => $"{game.Client(x.Region).Name} {(x.Version.Length == 0 ? "未安装完成" : x.Version)}"));
            }, token);
        }, () =>
        {
            var detected = found!;
            config = saved;
            foreach (var pair in clientPaths)
                pair.Value.Text = config != null && !suggestNewClients
                    ? config.ClientsInOrder.FirstOrDefault(x => x.Info.Id == pair.Key)?.Directory ?? ""
                    : detected.ClientDirectories.GetValueOrDefault(pair.Key, "");
            work.Text = detected.WorkRoot;
            locations.IsExpanded = config == null || suggestNewClients;
            summary.Text = game.Name + (config != null ? " · 已配置" : " · 请确认游戏目录");
            sources.Text = versions;
            if (game.Experimental)
                sources.Text += (sources.Text.Length > 0 ? Environment.NewLine : "") + "兼容性提示：该游戏的部分渠道仍在验证中。";
            if (detected.Notes.Count > 0)
                Append(string.Join(Environment.NewLine, detected.Notes));
            if (config != null)
                Append("游戏目录已载入。");
            else
                Append("请选择游戏目录，保存后即可检查更新和共享资源。");
            status.Text = config != null ? "就绪 · 官服优先下载" : "请设置游戏与工作目录";
        });
    }
    async Task Use()
    {
        string gameId = game.Id;
        string root = work.Text;
        var clients = clientPaths.Select(x => new ClientPath(x.Key, x.Value.Text)).ToArray();
        Settings? saved = null;
        await RunTask("正在保存目录设置…", async (_, token) =>
        {
            saved = await Task.Run(() => SettingsSaver(gameId, root, clients, token), token);
        }, () =>
        {
            config = saved!;
            foreach (var pair in clientPaths)
                pair.Value.Text = config.ClientsInOrder.FirstOrDefault(x => x.Info.Id == pair.Key)?.Directory ?? "";
            work.Text = config.Root;
            locations.IsExpanded = false;
            summary.Text = game.Name + " · 已配置";
            status.Text = "就绪 · 官服优先下载";
            Append("目录设置已保存。");
        });
    }
    async Task RunTask(string initial, Func<Action<string>, CancellationToken, Task> execute, Action complete, string cancelledMessage = "任务已取消。")
    {
        if (busy) return;
        var operation = cancellation = new CancellationTokenSource();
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
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { progress.Finish(); status.Text = "任务已取消"; Append(cancelledMessage); }
        catch { progress.Finish(); status.Text = "操作未完成 · 详情见日志"; throw; }
        finally
        {
            progress.Finish();
            cancellation = null;
            operation.Dispose();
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
        string message = UserMessages.Error(e);
        status.Text = "操作未完成：" + message;
        Append(message);
        string? logPath = null;
        if (config != null)
            try
            {
                string p = Path.Combine(config.DataDir, "logs", "hoyo-last-error.log");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, e.ToString());
                logPath = p;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        MessageBox.Show(this, message + (logPath == null ? "" : Environment.NewLine + Environment.NewLine + "错误日志：" + logPath), "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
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
        var selected = config ?? throw new IOException("请先设置游戏与工作目录。");
        bool ClientChanged(KeyValuePair<string, TextBox> field)
        {
            string path = selected.ClientsInOrder.FirstOrDefault(x => x.Info.Id == field.Key)?.Directory ?? "";
            return path.Length == 0 ? field.Value.Text.Length > 0 : field.Value.Text.Length == 0 || !Paths.Equal(path, field.Value.Text);
        }
        if (string.IsNullOrWhiteSpace(work.Text) || !Paths.Equal(selected.Root, work.Text) || clientPaths.Any(ClientChanged))
            throw new IOException("目录已更改，请先点击“保存目录”。");
        string scope = selected.ScopeName;
        await RunTask(action == "update" ? $"正在检查{scope}资源…" : "正在处理…",
            (report, token) => Task.Run(() => OperationExecutor(selected, action, report, token)),
            () => status.Text = action switch
            {
                "update" => $"检查完成 · {scope}资源已就绪",
                "check" => "本地检查完成 · 详情见日志",
                "verify" => "完整校验完成 · 详情见日志",
                "usage" => "磁盘占用统计完成",
                "clear-cache" => "下载缓存清理完成",
                _ => "操作完成"
            },
            "任务已取消，下次检查更新时可继续。");
    }
    void SetBusy(bool busy)
    {
        this.busy = busy;
        foreach (var control in controls)
            control.IsEnabled = !busy;
        cancel.IsEnabled = cancellation != null;
        update.Content = config?.ClientsInOrder.Count == 0 ? "请先设置游戏目录" : "检查并更新" + (config?.ScopeName ?? "已选区服");
        update.IsEnabled = !busy && (config == null || config.ClientsInOrder.Count > 0);
        work.IsEnabled = games.IsEnabled = !busy;
        foreach (var pair in clientPaths)
            pair.Value.IsEnabled = !busy;
    }
    static async Task ExecuteOperation(Settings selected, string action, Action<string> report, CancellationToken token)
    {
        object? result = await ManagerActions.ExecuteAsync(selected, action, report, token);
        if (result != null)
            foreach (string line in ResultSummary.Format(selected, action, result)) report(line);
    }
}
