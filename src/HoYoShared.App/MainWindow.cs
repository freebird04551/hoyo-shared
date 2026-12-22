using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using HoYoShared.Core;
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
    bool closeRequested, automaticSoftwareCheckStarted;
    bool heightFitQueued;
    readonly string? explicitRoot;
    CancellationTokenSource? cancellation;
    CancellationTokenSource? softwareCancellation;
    internal Func<Workspace, ManagerAction, Action<string>, CancellationToken, Action<IReadOnlyList<ClientInstall>>, Task<OperationResult>> OperationExecutor { get; init; } = ManagerActions.ExecuteAsync;
    internal Func<string?, string?, CancellationToken, bool, DiscoveryResult> DirectoryFinder { get; init; } = Discovery.Find;
    internal Func<DirectoryPage, string, ClientPath[], CancellationToken, Workspace> SettingsSaver { get; init; } =
        (page, root, paths, token) => Discovery.Use(page.Game.Id, root, paths, token, (page.Root, page.Config));
    internal Func<CancellationToken, Task<Version>> SoftwareUpdateChecker { get; init; } = token => SoftwareUpdates.Check(token);
    internal Action<Window, string> ShowError { get; init; } = (window, message) =>
        MessageBox.Show(window, message, "HoYo Shared", MessageBoxButton.OK, MessageBoxImage.Information);
    internal Func<Window, string, bool> Confirm { get; init; } = (window, text) =>
        MessageBox.Show(window, text, "HoYo Shared",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    internal Action OpenReleasePage { get; init; } = () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SoftwareUpdates.ReleasePage) { UseShellExecute = true });
    public MainWindow(string? root = null, string? gameId = null)
    {
        explicitRoot = root;
        string? configuredGame = Workspace.OpenIfConfigured(root)?.GameId;
        if (gameId != null && configuredGame != null && gameId != configuredGame)
            throw new IOException("资源目录与所选游戏不匹配。");
        current = DirectoryPage.Empty(GameCatalog.Get(gameId ?? configuredGame ?? GameCatalog.All[0].Id));
        InitializeComponent();
        WindowAppearance.Initialize(this);
        ApplyPage(current);
        setup.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => { if (!Busy) RefreshControls(); }));
        RefreshControls();
        softwareUpdate.ToolTip = "当前版本 " + SoftwareUpdates.CurrentVersion;
        games.ItemsSource = GameCatalog.All.Select(item => new GameTab(item,
            new BitmapImage(new Uri($"pack://application:,,,/HoYoShared;component/GameIcons/{item.Id}.png")))).ToArray();
        games.SelectedValue = current.Game;
        locations.Expanded += (_, _) => QueueHeightFit();
        locations.Collapsed += (_, _) => QueueHeightFit();
        void FitLogHeight() => logCard.Height = Math.Max(logCard.MinHeight,
            scroll.ViewportHeight - FixedPageHeight());
        body.SizeChanged += (_, _) => FitLogHeight();
        scroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportHeightChange != 0) FitLogHeight();
            double top = actions.TranslatePoint(default, scroll).Y;
            scrollHint.Text = top < -1 ? "↑ 向上滚动" : top + actions.ActualHeight > scroll.ViewportHeight + 1 ? "↓ 向下滚动" : "";
        };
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
            await Handle(() => Detect(gameId == null && configuredGame == null ? null : current.Game));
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
    void OpenRelease(object sender, RoutedEventArgs e)
    {
        try { OpenReleasePage(); }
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

    async Task Detect(GameDefinition? target, bool suggestNewClients = false)
    {
        var switchingTo = target == current.Game ? null : target;
        var header = locations.Header;
        try
        {
            if (Busy) return;
            if ((work.Text != current.Root || current.Fields.Any(field => field.Edited)) && !Confirm(this, "目录修改尚未保存，是否放弃这些修改？")) return;
            if (switchingTo != null) locations.Header = $"正在切换至{switchingTo.Name}…";
            await RunTask("正在查找游戏…", (_, token) => Task.Run(() => DirectoryPage.Load(
                DirectoryFinder(explicitRoot, target?.Id, token, suggestNewClients), suggestNewClients), token), page =>
            {
                cancellation!.Token.ThrowIfCancellationRequested();
                ApplyPage(page);
                locations.IsExpanded = true;
                if (page.Config == null) Append(page.Notes.Append("请选择游戏目录并保存。"));
                else if (page.Notes.Count > 0) Append(page.Notes);
                StatusText.Text = page.Config == null ? "请设置目录" : page.Recovery != false ? "请检查更新状态"
                    : page.Fields.Any(x => x.Changed) ? "识别到新目录，请核对后保存" : "就绪";
            }, pageSwitch: switchingTo != null);
        }
        finally
        {
            locations.Header = header;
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
        else if (failure == null) recovery.Text = "有未完成的更新，请关闭游戏和启动器，用原版本点击“检查并更新”继续。";
        else recovery.Text = "请保持游戏和启动器关闭，保留备份和恢复记录。" + (failure.Length <= 80 ? failure : "详情见任务记录。");
    }
    void ApplyPage(DirectoryPage page)
    {
        var previous = current;
        current = page;
        if (page.Game.Id != previous.Game.Id)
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

    void QueueHeightFit()
    {
        if (heightFitQueued || closeRequested) return;
        heightFitQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (heightFitQueued) FitHeightToContent();
        }, System.Windows.Threading.DispatcherPriority.DataBind);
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
    double FixedPageHeight() => directoryCard.DesiredSize.Height + actions.DesiredSize.Height + body.Margin.Top + body.Margin.Bottom;

    internal async Task CheckSoftwareUpdates(bool automatic = false)
    {
        if (automatic && automaticSoftwareCheckStarted) return;
        if (automatic) automaticSoftwareCheckStarted = true;
        if (softwareCancellation != null || closeRequested) return;
        using var operation = new CancellationTokenSource();
        softwareCancellation = operation;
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
            using (var progress = new UiProgressSession(StatusText, initial,
                () => ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested))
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
            if (heightFitQueued) FitHeightToContent();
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
        if (string.IsNullOrWhiteSpace(work.Text) || !Paths.Equal(selected.Root, work.Text) || current.Fields.Any(field => field.Changed))
            throw new IOException("目录已更改，请先点击“保存目录”。");
        string task = ResultSummary.Title(action);
        Append(selected.Game.Name + " · " + task + "…");
        await RunTask(task + "…", async (report, token) =>
        {
            string? failure = null;
            try
            {
                var result = await Task.Run(() => OperationExecutor(selected, action, report, token, ConfirmInstall), token);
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
                    var layout = selected.Layout;
                    var (pending, backups) = await Task.Run(() => (layout.HasRecoveryFiles(),
                        action == ManagerAction.Update ? layout.HasBackupEntries() : false));
                    if (pending != true || failure != null || !recovery.IsVisible) ShowRecovery(pending, failure);
                    if (pending == false && backups != false)
                        Append((backups == true ? "备份目录仍有内容" : "无法确认备份目录状态") + "，核对前请勿删除：" + layout.BackupDir);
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
    void RefreshControls()
    {
        bool unsaved = current.Config == null || work.Text != current.Root || current.Fields.Any(x => x.Changed);
        versions.Text = !unsaved ? current.Versions : current.Fields.Any(x => x.Directory.Length > 0)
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
