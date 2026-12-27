using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace HoYoShared.App;

public sealed partial class MainWindow : Window
{
    // Presentation only: page loads retain normal opacity while IsEnabled
    // continues to prevent conflicting input and operations.
    static readonly DependencyPropertyKey PageLoadingKey = DependencyProperty.RegisterReadOnly(
        nameof(IsPageLoading), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsPageLoadingProperty = PageLoadingKey.DependencyProperty;
    public bool IsPageLoading => (bool)GetValue(IsPageLoadingProperty);
    sealed record GameTab(GameDefinition Game, BitmapImage Icon);
    readonly Dictionary<string, PageLog> logs = GameCatalog.All.ToDictionary(item => item.Id, _ => new PageLog());
    DirectoryPage current;
    PageLog History => logs[current.Game.Id];
    bool Busy => cancellation != null;
    bool closeRequested, automaticSoftwareCheckStarted, heightFitQueued;
    double fittedWidth;
    readonly string? explicitRoot;
    CancellationTokenSource? cancellation, softwareCancellation;
    internal Func<Workspace, ManagerAction, Action<string>, CancellationToken, Action<IReadOnlyList<ClientInstall>>, Task<OperationResult>> OperationExecutor { get; init; } = ManagerActions.ExecuteAsync;
    internal Func<Workspace?, string?, CancellationToken, bool, DiscoveryResult> DirectoryFinder { get; init; } = Discovery.FindForPage;
    internal Func<DirectoryPage, string, ClientPath[], CancellationToken, Workspace> SettingsSaver { get; init; } =
        (page, root, paths, token) => Discovery.Use(page.Game.Id, root, paths, token, (page.Root, page.Config));
    internal Func<CancellationToken, Task<Version>> SoftwareUpdateChecker { get; init; } = token => SoftwareUpdates.Check(token);
    internal Action<Window, string> ShowError { get; init; } = (window, message) =>
        MessageBox.Show(window, message, "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
    internal Func<Window, string, bool> Confirm { get; init; } = (window, text) =>
        MessageBox.Show(window, text, "HoYo Shared",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    internal Action<string> OpenPage { get; init; } = url => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    public MainWindow(string? root = null, string? gameId = null)
    {
        explicitRoot = root;
        var configured = Workspace.OpenIfConfigured(root);
        if (gameId != null && configured != null && gameId != configured.GameId)
            throw new IOException("资源目录与所选游戏不匹配。");
        var initialGame = configured?.Game ?? (gameId == null ? null : GameCatalog.Get(gameId));
        current = DirectoryPage.Empty(initialGame ?? GameCatalog.All[0]);
        InitializeComponent();
        WindowAppearance.Initialize(this);
        DpiChanged += (_, _) => QueueHeightFit();
        recovery.IsVisibleChanged += (_, _) => QueueHeightFit();
        ApplyPage(current);
        setup.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => { if (!Busy) RefreshControls(editing: true); }));
        RefreshControls();
        softwareUpdate.ToolTip = "当前版本 " + SoftwareUpdates.CurrentVersion;
        games.ItemsSource = GameCatalog.All.Select(item => new GameTab(item,
            new BitmapImage(new Uri($"pack://application:,,,/HoYoShared;component/GameIcons/{item.Id}.png")))).ToArray();
        games.SelectedValue = current.Game;
        games.SelectionChanged += async (_, e) =>
        {
            if (e.Source != games || games.SelectedValue is not GameDefinition selected || selected.Id == current.Game.Id) return;
            // Finish tab selection and focus before opening a modal discard prompt.
            await Task.Yield();
            if (!closeRequested && Equals(games.SelectedValue, selected))
                await Handle(() => Detect(selected));
        };
        Loaded += async (_, _) =>
        {
            await Handle(() => Detect(initialGame, initial: configured));
            configured = null;
            await CheckSoftwareUpdates(true);
        };
        Closing += (_, e) =>
        {
            closeRequested = true;
            softwareCancellation?.Cancel();
            if (cancellation != null) { cancellation.Cancel(); e.Cancel = true; StatusText.Text = "任务停止后自动关闭…"; }
        };
    }

    async Task Handle(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { Error(error); }
    }
    async void RunAction(object sender, RoutedEventArgs e) => await Handle(() => Operate((ManagerAction)((Button)sender).Tag));
    async void Rediscover(object sender, RoutedEventArgs e) => await Handle(() => Detect(current.Game, suggestNewClients: true));
    async void CheckRelease(object sender, RoutedEventArgs e) => await Handle(() => CheckSoftwareUpdates());
    void OpenGitHub(object sender, RoutedEventArgs e)
    {
        try { OpenPage(sender == releasePage ? SoftwareUpdates.ReleasePage : SoftwareUpdates.ProjectPage); }
        catch (Exception error) { Error(error); }
    }
    void Cancel(object sender, RoutedEventArgs e)
    {
        cancellation?.Cancel();
        StatusText.Text = "正在取消…";
    }
    async void Browse(object sender, RoutedEventArgs e) => await Handle(async () =>
    {
        if (sender is not Button { Tag: TextBox editor } button) throw new InvalidOperationException();
        var dialog = new OpenFolderDialog { Title = System.Windows.Automation.AutomationProperties.GetName(button) };
        if (Directory.Exists(editor.Text)) dialog.InitialDirectory = editor.Text;
        if (dialog.ShowDialog(this) != true) return;
        string directory = dialog.FolderName;
        editor.SetCurrentValue(TextBox.TextProperty, directory);
        if (work.Text.Length == 0 && editor != work)
            await RunTask("正在选择资源目录…", (_, token) => Task.Run(() => WorkspaceLayout.SuggestRoot(current.Game.Id, directory, token), token),
                suggested => work.Text = suggested);
    });

    async Task Detect(GameDefinition? target, bool suggestNewClients = false, Workspace? initial = null)
    {
        try
        {
            if (Busy) return;
            if ((work.Text != current.Root || current.Fields.Any(field => field.Edited)) && !Confirm(this, "目录修改尚未保存，是否放弃这些修改？")) return;
            await RunTask("正在查找游戏…", (_, token) => Task.Run(() => DirectoryPage.Load(
                DirectoryFinder(initial ?? Workspace.OpenIfConfigured(explicitRoot), target?.Id, token, suggestNewClients), suggestNewClients), token), page =>
            {
                cancellation!.Token.ThrowIfCancellationRequested();
                ApplyPage(page);
                locations.IsExpanded = true;
                if (page.Config == null) Append(page.Notes.Append("请选择游戏目录并保存。"));
                else if (page.Notes.Count > 0) Append(page.Notes);
                StatusText.Text = page.DiscoveryStatus;
            }, pageSwitch: target != null && target != current.Game);
        }
        finally
        {
            if (!closeRequested && !Equals(games.SelectedValue, current.Game)) games.SelectedValue = current.Game;
        }
    }

    async void Save(object sender, RoutedEventArgs e) => await Handle(() =>
    {
        var displayed = current;
        string root = work.Text;
        var moves = string.Join("\n", displayed.Fields.Select(x => x.Move).OfType<string>());
        if (moves.Length > 0 && !Confirm(this, $"确认重新关联已迁移的客户端？不会移动或删除文件。\n{moves}"))
            return Task.CompletedTask;
        var paths = displayed.Fields.Select(x => new ClientPath(x.Id, x.Directory)).ToArray();
        return RunTask("正在保存…", (_, token) => Task.Run(() => DirectoryPage.Saved(SettingsSaver(displayed, root, paths, token)), token), page =>
        {
            ApplyPage(page);
            StatusText.Text = "已保存";
            Append("目录已保存。");
        });
    });

    void ShowRecovery(bool? pending, string? failure = null)
    {
        recovery.Visibility = pending == false ? Visibility.Collapsed : Visibility.Visible;
        if (pending == false) return;
        if (pending == null) recovery.Text = "无法确认更新状态，请保持游戏和启动器关闭，检查资源目录后重新识别。";
        else if (failure == null) recovery.Text = "有未完成的更新，请关闭游戏和启动器，点击“检查并更新”继续。";
        else recovery.Text = "更新未完成，请保持游戏和启动器关闭，点击“检查并更新”继续。" + (failure.Length <= 80 ? failure : "详情见运行日志。");
    }
    void ApplyPage(DirectoryPage page)
    {
        bool switching = page.Game.Id != current.Game.Id;
        current = page;
        if (switching)
        {
            games.SelectedValue = page.Game;
            RenderLog();
            scroll.ScrollToTop();
        }
        fields.ItemsSource = page.Fields;
        work.Text = page.Root;
        ShowRecovery(page.Recovery);
        QueueHeightFit();
    }

    void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        double top = actions.TranslatePoint(default, scroll).Y;
        scrollHint.Text = top < -1 ? "↑ 向上滚动" : top + actions.ActualHeight > scroll.ViewportHeight + 1 ? "↓ 向下滚动" : "";
    }

    void QueueHeightFit(object? sender = null, RoutedEventArgs? e = null)
    {
        if (heightFitQueued || closeRequested) return;
        heightFitQueued = true;
        if (IsLoaded && !Busy) Dispatcher.InvokeAsync(FitHeightToContent, System.Windows.Threading.DispatcherPriority.DataBind);
    }
    void FitHeightToContent()
    {
        if (!heightFitQueued) return;
        heightFitQueued = false;
        if (!IsLoaded || closeRequested || WindowState != WindowState.Normal) return;
        var area = SystemParameters.WorkArea;
        UpdateLayout();
        double targetWidth = Math.Clamp(Math.Ceiling(ActualWidth - actions.ActualWidth + actions.Children.OfType<Button>().Sum(x => x.DesiredSize.Width)) + 1,
            MinWidth, Math.Max(MinWidth, area.Width - 32));
        if (fittedWidth == 0 || Math.Abs(ActualWidth - fittedWidth) <= 1 || ActualWidth < targetWidth)
        {
            fittedWidth = targetWidth;
            if (Width != targetWidth) { Width = targetWidth; UpdateLayout(); }
        }
        // Use the fixed page content plus the minimum log height. Measuring the
        // stretched grid would retain its old viewport height after a switch.
        double fixedHeight = directoryCard.DesiredSize.Height + actions.DesiredSize.Height + body.Margin.Top + body.Margin.Bottom;
        double targetHeight = Math.Clamp(Math.Ceiling(ActualHeight - scroll.ActualHeight + fixedHeight + logCard.MinHeight) + 2,
            MinHeight, Math.Max(MinHeight, area.Height - 32));
        if (Math.Abs(targetHeight - ActualHeight) >= 1) Height = targetHeight;
        if (area.Contains(new Point(Left + ActualWidth / 2, Top)))
            Top = Math.Max(area.Top + 16, Math.Min(Top, area.Bottom - Height - 16));
    }

    internal async Task CheckSoftwareUpdates(bool automatic = false)
    {
        if (automatic && automaticSoftwareCheckStarted) return;
        if (automatic) automaticSoftwareCheckStarted = true;
        if (softwareCancellation != null || closeRequested) return;
        using var operation = softwareCancellation = new CancellationTokenSource();
        softwareUpdate.IsEnabled = false;
        string originalStatus = StatusText.Text;
        if (!automatic && !Busy) StatusText.Text = "正在检查软件更新…";
        try
        {
            var latest = await SoftwareUpdateChecker(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            bool available = SoftwareUpdates.IsNewer(latest, SoftwareUpdates.CurrentVersion);
            releasePage.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            string message = available
                ? $"发现新版 {latest}（当前 {SoftwareUpdates.CurrentVersion}），可前往 GitHub 查看。"
                : $"当前版本 {SoftwareUpdates.CurrentVersion}，暂无软件更新。";
            softwareUpdate.ToolTip = message;
            if (!Busy && (!automatic || available && !recovery.IsVisible && StatusText.Text == originalStatus))
                StatusText.Text = message;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error)
        {
            softwareUpdate.ToolTip = "软件更新检查失败：" + UserMessages.Error(error);
            if (!automatic && !Busy && !closeRequested) StatusText.Text = "软件更新检查失败";
        }
        finally
        {
            softwareCancellation = null;
            if (!closeRequested) softwareUpdate.IsEnabled = !Busy;
        }
    }
    async Task RunTask<T>(string initial, Func<Action<string>, CancellationToken, Task<T>> execute, Action<T> complete,
        string cancelledMessage = "已取消。", bool pageSwitch = false)
    {
        if (Busy) return;
        using var operation = cancellation = new CancellationTokenSource();
        SetValue(PageLoadingKey, pageSwitch);
        RefreshControls();
        try
        {
            T result;
            using (var progress = new UiProgressSession(StatusText, initial, operation.Token))
                result = await execute(progress.Report, operation.Token);
            complete(result);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { StatusText.Text = "已取消"; Append(cancelledMessage); }
        catch { StatusText.Text = "操作失败"; throw; }
        finally
        {
            cancellation = null;
            RefreshControls();
            SetValue(PageLoadingKey, false);
            FitHeightToContent();
            if (closeRequested) _ = Dispatcher.BeginInvoke(Close);
        }
    }
    void Append(params IEnumerable<string> messages)
    {
        Dispatcher.VerifyAccess();
        foreach (string message in messages) History.Append(message);
        RenderLog();
    }
    void RenderLog()
    {
        log.Text = History.ToString();
        log.ScrollToEnd();
    }
    void Error(Exception e)
    {
        string message = UserMessages.Error(e);
        StatusText.Text = "操作失败";
        Append(message);
        if (current.Config?.TryWriteErrorLog(e) == true)
            message += Environment.NewLine + "详情已保存到错误日志。";
        ShowError(this, message);
    }
    internal async Task Operate(ManagerAction action)
    {
        if (Busy || closeRequested) return;
        if (current.Config is not { } selected)
        {
            locations.IsExpanded = true;
            StatusText.Text = "请先确认目录并点击“保存目录”。";
            return;
        }
        if (string.IsNullOrWhiteSpace(work.Text) || !Paths.Equal(selected.Root, work.Text) || current.ClientsChanged)
            throw new IOException("目录已更改，请先点击“保存目录”。");
        string task = ResultSummary.Title(action);
        string initial = task + "…";
        Append(selected.Game.Name + " · " + initial);
        await RunTask(initial, async (report, token) =>
        {
            string? failure = null;
            int resumed = 0;
            void Report(string message)
            {
                report(message);
                bool Starts(string prefix) => message.StartsWith(prefix, StringComparison.Ordinal);
                if (Starts("空间预警：") || Starts("空间估算完成：") || Starts("续传汇总：") ||
                    Starts("续传：") && Interlocked.Exchange(ref resumed, 1) == 0)
                    Dispatcher.Invoke(() => { if (cancellation?.Token == token) Append(message); });
            }
            try
            {
                var result = await Task.Run(() => OperationExecutor(selected, action, Report, token, ConfirmInstall), token);
                if (result is UpdateResult && !closeRequested)
                    current = current with { Versions = await Task.Run(() => DirectoryPage.ReadVersions(current.Fields)) };
                return result;
            }
            catch (Exception e) when (action is ManagerAction.Update or ManagerAction.Check or ManagerAction.Verify)
            {
                if (e is not OperationCanceledException || !token.IsCancellationRequested) failure = UserMessages.Error(e);
                throw;
            }
            finally
            {
                if (!closeRequested)
                {
                    var pending = await Task.Run(selected.Layout.HasRecoveryFiles);
                    if (pending != true || failure != null || !recovery.IsVisible) ShowRecovery(pending, failure);
                }
            }
        }, result =>
        {
            StatusText.Text = ResultSummary.Status(task, result);
            Append(ResultSummary.Format(selected, result));
        }, "已取消，可稍后重试。");
    }
    void ConfirmInstall(IReadOnlyList<ClientInstall> targets) => Dispatcher.Invoke(() =>
    {
        var operation = cancellation!;
        string paths = string.Join("\n", targets.Select(x => $"{x.Info.Name}：{x.Directory}"));
        if (!operation.IsCancellationRequested && !Confirm(this, $"以下目录为空或不存在，将安装对应客户端，可能需要大量下载和磁盘空间。是否继续？\n{paths}"))
            operation.Cancel();
        operation.Token.ThrowIfCancellationRequested();
    });
    (bool Unsaved, bool HasPath) editState;
    void RefreshControls(bool editing = false)
    {
        bool unsaved = current.Config == null || work.Text != current.Root || current.ClientsChanged;
        bool hasPath = unsaved && current.Fields.Any(x => x.Directory.Length > 0);
        if (editing && editState == (unsaved, hasPath)) return;
        editState = (unsaved, hasPath);
        versions.Text = !unsaved ? current.Versions : hasPath
            ? "目录未保存，请确认各服位置后点击“保存目录”。" : "目录未保存，请先通过官方启动器安装至少一个区服，再选择游戏目录。";
        update.Content = unsaved ? "请先保存目录" : "检查并更新" + current.Config!.ScopeName;
        saveDirectories.Style = (Style)FindResource(unsaved ? "PrimaryButton" : typeof(Button));
        update.Style = (Style)FindResource(unsaved ? typeof(Button) : "PrimaryButton");
        setup.IsEnabled = releasePage.IsEnabled = !Busy;
        foreach (var button in actions.Children.OfType<Button>())
            button.IsEnabled = button == cancel ? Busy : !Busy && !unsaved;
        softwareUpdate.IsEnabled = !Busy && softwareCancellation == null;
        foreach (var item in games.Items)
            if (games.ItemContainerGenerator.ContainerFromItem(item) is TabItem tab)
                tab.IsEnabled = !Busy || tab.IsSelected;
    }
}
