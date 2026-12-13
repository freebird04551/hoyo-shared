using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HoYoShared.Core;
using Microsoft.Win32;

namespace HoYoShared.App;

public sealed class MainWindow : Window
{
    // Presentation only: page loads retain normal opacity while IsEnabled
    // continues to prevent conflicting input and operations.
    static readonly DependencyPropertyKey PageLoadingKey = DependencyProperty.RegisterReadOnly(
        nameof(IsPageLoading), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsPageLoadingProperty = PageLoadingKey.DependencyProperty;
    public bool IsPageLoading => (bool)GetValue(IsPageLoadingProperty);
    internal const int LogLineLimit = 80, LogCharacterLimit = 16000;
    readonly TextBox work = new(), log = new(); readonly TextBlock status = new() { Name = "StatusText" }, versions = new();
    readonly Queue<string> logLines = [];
    readonly Dictionary<string, string[]> pageLogs = [];
    int logCharacters;
    readonly Dictionary<string, TextBox> clientPaths = [];
    readonly StackPanel fields = new();
    readonly ScrollViewer scroll = new() { Margin = new Thickness(14, 0, 14, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly Border logCard;
    readonly WrapPanel actions = new() { Margin = new Thickness(0, 12, 0, 6) };
    readonly TabControl games = new() { Margin = new Thickness(14, 12, 14, 0), BorderThickness = new Thickness(0), Padding = new Thickness(0) };
    readonly Button update;
    readonly Button releasePage, softwareUpdate;
    GameDefinition game;
    readonly List<Button> controls = []; readonly Button cancel = new() { Content = "取消任务", IsEnabled = false };
    readonly Expander locations = new() { Header = "游戏与资源目录", IsExpanded = true };
    bool busy, closeRequested, automaticSoftwareCheckStarted;
    bool heightFitQueued;
    readonly string? explicitRoot;
    Settings? config;
    CancellationTokenSource? cancellation;
    CancellationTokenSource? softwareCancellation;
    internal Func<Settings, string, Action<string>, CancellationToken, Task<object?>> OperationExecutor { get; init; } = ExecuteOperation;
    internal Func<string?, string, CancellationToken, DiscoveryResult> DirectoryFinder { get; init; } = (root, game, token) => Discovery.Find(root, game, token);
    internal Func<string, string, ClientPath[], CancellationToken, Settings> SettingsSaver { get; init; } = (gameId, root, clients, token) => Discovery.Use(gameId, root, clients, token);
    internal Func<CancellationToken, Task<Version>> SoftwareUpdateChecker { get; init; } = token => SoftwareUpdates.Check(token);
    internal Action OpenReleasePage { get; init; } = () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SoftwareUpdates.ReleasePage) { UseShellExecute = true });
    public MainWindow(string? root = null, string? gameId = null)
    {
        explicitRoot = root;
        string? configuredGame = root != null ? Json.Read<Settings>(Path.Combine(root, "Data", "settings.json"))?.GameId : null;
        if (gameId != null && configuredGame != null && gameId != configuredGame)
            throw new IOException("资源目录与所选游戏不匹配。");
        game = GameCatalog.Get(gameId ?? configuredGame ?? GameCatalog.All[0].Id);
        Title = "HoYo Shared · 米游资源管理器";
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(610, Math.Max(1, workArea.Width - 32));
        Height = Math.Min(480, Math.Max(1, workArea.Height - 32));
        MinWidth = Math.Min(560, Width);
        MinHeight = Math.Min(360, Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        Resources = new ResourceDictionary { Source = new Uri("pack://application:,,,/HoYoShared;component/Theme.xaml") };
        Background = ThemeBrush("WindowBackground");
        Foreground = ThemeBrush("TextPrimary");
        UseLayoutRounding = true;
        SourceInitialized += (_, _) => WindowAppearance.Apply(this);
        var all = new DockPanel { Background = Background };
        Content = all;
        var footer = new Border { Padding = new Thickness(16, 9, 16, 9), Background = Background, BorderBrush = ThemeBrush("Outline"), BorderThickness = new Thickness(0, 1, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        all.Children.Add(footer);
        var footerContent = new DockPanel();
        footer.Child = footerContent;
        releasePage = FooterButton("前往 GitHub", () => { OpenReleasePage(); return Task.CompletedTask; });
        releasePage.Visibility = Visibility.Collapsed;
        footerContent.Children.Add(releasePage);
        softwareUpdate = FooterButton("检查软件更新", () => CheckSoftwareUpdates());
        softwareUpdate.ToolTip = "当前版本 " + SoftwareUpdates.CurrentVersion;
        footerContent.Children.Add(softwareUpdate);
        var indicator = new TextBlock { Text = "●", FontSize = 8, Foreground = ThemeBrush("Accent"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
        DockPanel.SetDock(indicator, Dock.Left);
        footerContent.Children.Add(indicator);
        footerContent.Children.Add(status);
        status.Foreground = ThemeBrush("TextSecondary");
        status.FontSize = 11;
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        status.Text = "正在查找游戏…";
        games.Background = Background;
        foreach (var item in GameCatalog.All)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new ImageBrush(new BitmapImage(new Uri($"pack://application:,,,/HoYoShared;component/GameIcons/{item.Id}.png")))
            {
                // The launcher artwork includes a company-name strip; show only the portrait region.
                Viewbox = new Rect(0, 0, 1, 5.0 / 6), ViewboxUnits = BrushMappingMode.RelativeToBoundingBox, Stretch = Stretch.UniformToFill
            };
            header.Children.Add(new Border { Width = 18, Height = 18, Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(4), Background = icon, VerticalAlignment = VerticalAlignment.Center });
            header.Children.Add(new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center });
            var page = new TabItem { Header = header, Tag = item };
            System.Windows.Automation.AutomationProperties.SetName(page, item.Name);
            games.Items.Add(page);
        }
        var initialPage = games.Items.OfType<TabItem>().Single(x => ((GameDefinition)x.Tag).Id == game.Id);
        var body = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        scroll.Content = body;
        games.SelectedItem = initialPage;
        DockPanel.SetDock(games, Dock.Top);
        all.Children.Add(games);
        all.Children.Add(scroll);
        var box = Card();
        body.Children.Add(box);
        box.Child = locations;
        locations.Expanded += (_, _) => QueueHeightFit();
        locations.Collapsed += (_, _) => QueueHeightFit();
        var setupFields = new StackPanel();
        locations.Content = setupFields;
        setupFields.Children.Add(fields);
        AddField(setupFields, "资源目录", work);
        var help = new TextBlock { Text = "存放共享资源、缓存和校验记录，须与游戏位于同一 NTFS 分区。", FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("TextSecondary"), Margin = new Thickness(0, 0, 0, 10) };
        setupFields.Children.Add(help);
        var setup = new WrapPanel();
        setupFields.Children.Add(setup);
        setup.Children.Add(Button("重新识别", () => Detect(true)));
        setup.Children.Add(Button("保存目录", Use));
        versions.TextWrapping = TextWrapping.Wrap;
        versions.Foreground = ThemeBrush("TextSecondary");
        versions.FontSize = 11;
        versions.Margin = new Thickness(0, 4, 0, 0);
        setupFields.Children.Add(versions);
        Grid.SetRow(actions, 1);
        body.Children.Add(actions);
        update = Button("检查并更新", () => Operate("update"), true);
        actions.Children.Add(update);
        actions.Children.Add(Button("本地检查", () => Operate("check")));
        actions.Children.Add(Button("完整校验", () => Operate("verify")));
        actions.Children.Add(Button("实际磁盘占用", () => Operate("usage")));
        actions.Children.Add(Button("清理下载缓存", () => Operate("clear-cache")));
        cancel.Margin = new Thickness(0, 0, 0, 6);
        cancel.Click += (_, _) => { cancellation?.Cancel(); status.Text = "正在取消…"; };
        actions.Children.Add(cancel);
        logCard = Card();
        logCard.MinHeight = 142;
        logCard.Height = logCard.MinHeight;
        Grid.SetRow(logCard, 2);
        body.Children.Add(logCard);
        log.IsReadOnly = true;
        log.AcceptsReturn = true;
        log.TextWrapping = TextWrapping.Wrap;
        log.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
        log.FontSize = 11;
        log.Padding = new Thickness(0);
        log.Background = Brushes.Transparent;
        log.Foreground = ThemeBrush("TextSecondary");
        log.BorderThickness = new Thickness(0);
        log.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        var logBody = new DockPanel();
        var logHeader = new TextBlock { Text = "任务记录", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = ThemeBrush("TextSecondary"), Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(logHeader, Dock.Top);
        logBody.Children.Add(logHeader);
        logBody.Children.Add(log);
        logCard.Child = logBody;
        // Keep each card whole. On short windows the page scrolls together;
        // taller windows give their remaining space to task records.
        void FitLogHeight() => logCard.Height = Math.Max(logCard.MinHeight,
            scroll.ViewportHeight - FixedPageHeight());
        body.SizeChanged += (_, _) => FitLogHeight();
        scroll.ScrollChanged += (_, e) => { if (e.ViewportHeightChange != 0) FitLogHeight(); };
        BuildClientFields();
        games.SelectionChanged += async (_, e) =>
        {
            if (e.Source != games || games.SelectedItem is not TabItem { Tag: GameDefinition selected } || selected.Id == game.Id)
                return;
            try { await Detect(selectedGame: selected); }
            catch (Exception error) { Error(error); }
        };
        Loaded += async (_, _) =>
        {
            try
            {
                await Detect();
            }
            catch (Exception error) { Error(error); }
            await CheckSoftwareUpdates(true);
        };
        Closing += (_, e) =>
        {
            closeRequested = true;
            softwareCancellation?.Cancel();
            if (cancellation != null) { cancellation.Cancel(); e.Cancel = true; status.Text = "任务停止后自动关闭…"; }
        };
    }
    Brush ThemeBrush(string key) => (Brush)FindResource(key);
    Border Card() => new() { Background = ThemeBrush("PanelBackground"), CornerRadius = new CornerRadius(12), Padding = new Thickness(16), BorderBrush = ThemeBrush("Outline"), BorderThickness = new Thickness(1) };
    Button FooterButton(string text, Func<Task> action)
    {
        var button = Button(text, action);
        button.Style = (Style)FindResource("LinkButton");
        button.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(button, Dock.Right);
        return button;
    }
    Button Button(string text, Func<Task> action, bool primary = false)
    {
        var b = new Button { Content = text };
        if (primary) b.Style = (Style)FindResource("PrimaryButton");
        b.Click += async (_, _) => { try { await action(); } catch (Exception e) { Error(e); } };
        controls.Add(b);
        return b;
    }
    void AddField(Panel panel, string title, TextBox text)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(row);
        var label = new TextBlock { Text = title, Width = 88, FontSize = 12, Foreground = ThemeBrush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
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
                await RunTask("正在选择资源目录…", async (_, token) =>
                {
                    suggested = await Task.Run(() => WorkspaceLayout.SuggestRoot(gameId, directory, token), token);
                }, () => work.Text = suggested);
            }
        });
        browse.Margin = new Thickness(8, 0, 0, 0);
        browse.Padding = new Thickness(12, 6, 12, 6);
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        text.VerticalContentAlignment = VerticalAlignment.Center;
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
            var text = new TextBox { ToolTip = "选择该服的游戏文件夹，不使用的区服留空。" };
            clientPaths.Add(client.Id, text);
            AddField(fields, client.Name + "客户端", text);
        }
    }
    async Task Detect(bool suggestNewClients = false, GameDefinition? selectedGame = null)
    {
        var target = selectedGame ?? game;
        DiscoveryResult? found = null;
        Settings? saved = null;
        string versionText = "";
        try
        {
            await RunTask("正在查找游戏…", async (_, token) =>
            {
                await Task.Run(() =>
                {
                    found = DirectoryFinder(explicitRoot, target.Id, token);
                    saved = found.ExistingProfile ? Settings.Load(found.WorkRoot) : null;
                    versionText = DescribeClients(target, saved?.Clients.ToDictionary(x => x.Id, x => x.Directory) ?? found.ClientDirectories);
                }, token);
            }, () =>
            {
                if (target.Id != game.Id)
                {
                    pageLogs[game.Id] = logLines.ToArray();
                    game = target;
                    BuildClientFields();
                    logLines.Clear();
                    logCharacters = 0;
                    AppendLines(pageLogs.GetValueOrDefault(game.Id) ?? []);
                    scroll.ScrollToTop();
                }
                var detected = found!;
                config = saved;
                foreach (var pair in clientPaths)
                    pair.Value.Text = config != null && !suggestNewClients
                        ? config.Clients.FirstOrDefault(x => x.Id == pair.Key)?.Directory ?? ""
                        : detected.ClientDirectories.GetValueOrDefault(pair.Key, "");
                work.Text = detected.WorkRoot;
                locations.IsExpanded = true;
                versions.Text = versionText;
                if (detected.Notes.Count > 0)
                    Append(string.Join(Environment.NewLine, detected.Notes));
                if (config == null) Append("请选择游戏目录并保存。");
                status.Text = config != null ? "就绪" : "请设置目录";
                QueueHeightFit();
            }, pageSwitch: target.Id != game.Id);
        }
        finally
        {
            if (!closeRequested && target.Id != game.Id)
                games.SelectedItem = games.Items.OfType<TabItem>().Single(page => ((GameDefinition)page.Tag).Id == game.Id);
        }
    }
    void QueueHeightFit()
    {
        if (heightFitQueued || closeRequested) return;
        heightFitQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (heightFitQueued) FitHeightToContent();
        }, System.Windows.Threading.DispatcherPriority.DataBind);
    }
    static string DescribeClients(GameDefinition game, IReadOnlyDictionary<string, string> directories)
    {
        var labels = new List<string>();
        foreach (var client in game.Clients)
        {
            string? directory = directories.GetValueOrDefault(client.Id);
            if (string.IsNullOrEmpty(directory)) continue;
            string version = Paths.Version(directory);
            labels.Add(client.Name + " " + (version.Length == 0 ? "未安装完成" : version));
        }
        return labels.Count == 0
            ? "请先通过官方启动器安装至少一个区服，然后点击“重新识别”；已安装的游戏可手动选择目录。"
            : string.Join(" · ", labels);
    }
    void FitHeightToContent()
    {
        heightFitQueued = false;
        if (!IsLoaded || closeRequested || WindowState != WindowState.Normal) return;
        var area = SystemParameters.WorkArea;
        UpdateLayout();
        double targetWidth = Math.Clamp(Math.Ceiling(ActualWidth - actions.ActualWidth + actions.Children.OfType<Button>().Sum(x => x.DesiredSize.Width)) + 1,
            MinWidth, Math.Max(MinWidth, area.Width - 32));
        if (Math.Abs(targetWidth - ActualWidth) > 1) Width = targetWidth;
        UpdateLayout();
        // Use the fixed page content plus the minimum log height. Measuring the
        // stretched grid would retain its old viewport height after a switch.
        double targetHeight = Math.Clamp(Math.Ceiling(ActualHeight - scroll.ActualHeight + FixedPageHeight() + logCard.MinHeight) + 2,
            MinHeight, Math.Max(MinHeight, area.Height - 32));
        if (Math.Abs(targetHeight - ActualHeight) >= 1) Height = targetHeight;
        if (area.Contains(new Point(Left + ActualWidth / 2, Top)))
            Top = Math.Max(area.Top + 16, Math.Min(Top, area.Bottom - Height - 16));
        UpdateLayout();
    }
    double FixedPageHeight()
    {
        var body = (Grid)scroll.Content;
        return ((FrameworkElement)locations.Parent).DesiredSize.Height + actions.DesiredSize.Height + body.Margin.Top + body.Margin.Bottom;
    }
    async Task Use()
    {
        string gameId = game.Id;
        string root = work.Text;
        var clients = clientPaths.Select(x => new ClientPath(x.Key, x.Value.Text)).ToArray();
        Settings? saved = null;
        string versionText = "";
        await RunTask("正在保存…", async (_, token) =>
        {
            await Task.Run(() =>
            {
                saved = SettingsSaver(gameId, root, clients, token);
                versionText = DescribeClients(saved.Game, saved.Clients.ToDictionary(x => x.Id, x => x.Directory));
            }, token);
        }, () =>
        {
            config = saved!;
            foreach (var pair in clientPaths)
                pair.Value.Text = config.Clients.FirstOrDefault(x => x.Id == pair.Key)?.Directory ?? "";
            work.Text = config.Root;
            versions.Text = versionText;
            QueueHeightFit();
            status.Text = "已保存";
            Append("目录已保存。");
        });
    }
    internal async Task CheckSoftwareUpdates(bool automatic = false)
    {
        if (automatic && automaticSoftwareCheckStarted) return;
        if (automatic) automaticSoftwareCheckStarted = true;
        if (softwareCancellation != null || closeRequested) return;
        using var operation = new CancellationTokenSource();
        softwareCancellation = operation;
        softwareUpdate.IsEnabled = false;
        if (!automatic && !busy) status.Text = "正在检查软件更新…";
        try
        {
            var latest = await SoftwareUpdateChecker(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            bool available = latest > SoftwareUpdates.CurrentVersion;
            releasePage.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            string message = available
                ? $"发现新版 {latest}（当前 {SoftwareUpdates.CurrentVersion}），请前往 GitHub 下载替换。"
                : $"当前版本 {SoftwareUpdates.CurrentVersion}，暂无软件更新。";
            softwareUpdate.ToolTip = message;
            if (!busy && (!automatic || available)) status.Text = message;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error)
        {
            softwareUpdate.ToolTip = "软件更新检查失败：" + UserMessages.Error(error);
            if (!automatic && !busy && !closeRequested) status.Text = "软件更新检查失败";
        }
        finally
        {
            softwareCancellation = null;
            if (!closeRequested) softwareUpdate.IsEnabled = !busy;
        }
    }
    async Task RunTask(string initial, Func<Action<string>, CancellationToken, Task> execute, Action complete,
        string cancelledMessage = "已取消。", bool pageSwitch = false)
    {
        if (busy) return;
        var operation = cancellation = new CancellationTokenSource();
        SetValue(PageLoadingKey, pageSwitch);
        SetBusy(true);
        status.Text = initial;
        using var progress = new UiProgressSession(Dispatcher, initial, value => status.Text = value,
            () => ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested);
        try
        {
            await execute(progress.Report, operation.Token);
            progress.Finish();
            complete();
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { progress.Finish(); status.Text = "已取消"; Append(cancelledMessage); }
        catch { progress.Finish(); status.Text = "操作失败"; throw; }
        finally
        {
            progress.Finish();
            cancellation = null;
            operation.Dispose();
            SetBusy(false);
            SetValue(PageLoadingKey, false);
            if (heightFitQueued) FitHeightToContent();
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
            while (logLines.Count > LogLineLimit || logCharacters > LogCharacterLimit)
                logCharacters -= logLines.Dequeue().Length + Environment.NewLine.Length;
        }
        RenderLog();
    }
    void RenderLog()
    {
        log.Text = logLines.Count == 0 ? "" : string.Join(Environment.NewLine, logLines) + Environment.NewLine;
        log.ScrollToEnd();
    }
    void Error(Exception e)
    {
        string message = UserMessages.Error(e);
        status.Text = "操作失败";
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
        MessageBox.Show(this, message + (logPath == null ? "" : Environment.NewLine + "详情已保存到错误日志。"), "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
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
        var selected = config ?? throw new IOException("请先设置游戏与资源目录。");
        bool ClientChanged(KeyValuePair<string, TextBox> field)
        {
            string path = selected.Clients.FirstOrDefault(x => x.Id == field.Key)?.Directory ?? "";
            return path.Length == 0 ? field.Value.Text.Length > 0 : field.Value.Text.Length == 0 || !Paths.Equal(path, field.Value.Text);
        }
        if (string.IsNullOrWhiteSpace(work.Text) || !Paths.Equal(selected.Root, work.Text) || clientPaths.Any(ClientChanged))
            throw new IOException("目录已更改，请先点击“保存目录”。");
        string task = action switch
        {
            "update" => "检查更新", "check" => "本地检查", "verify" => "完整校验",
            "usage" => "统计占用", "clear-cache" => "清理缓存", _ => "处理"
        };
        object? result = null;
        Append(selected.Game.Name + " · " + task + "…");
        await RunTask(task + "…", async (report, token) =>
        {
            result = await Task.Run(() => OperationExecutor(selected, action, report, token));
        }, () =>
        {
            status.Text = task + "完成";
            if (result != null)
                foreach (string line in ResultSummary.Format(selected, action, result)) Append(line);
            else Append(task + "完成。");
        }, "已取消，可稍后重试。");
    }
    void SetBusy(bool busy)
    {
        this.busy = busy;
        foreach (var control in controls)
            control.IsEnabled = !busy;
        softwareUpdate.IsEnabled = !busy && softwareCancellation == null;
        cancel.IsEnabled = cancellation != null;
        update.Content = "检查并更新" + (config?.ScopeName ?? "已选区服");
        work.IsEnabled = !busy;
        foreach (var page in games.Items.OfType<TabItem>())
            page.IsEnabled = !busy || ReferenceEquals(page, games.SelectedItem);
        foreach (var pair in clientPaths)
            pair.Value.IsEnabled = !busy;
    }
    static async Task<object?> ExecuteOperation(Settings selected, string action, Action<string> report, CancellationToken token)
    {
        object? result = await ManagerActions.ExecuteAsync(selected, action, report, token);
        return action == "update" ? Json.Read<System.Text.Json.JsonElement?>(new WorkspaceLayout(selected).StateFile) : result;
    }
}
