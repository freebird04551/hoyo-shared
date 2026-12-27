using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HoYoShared.App;
using HoYoShared.Core;

namespace HoYoShared.UiTests;

public static class Program
{
    static int passed;
    internal static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args is ["--benchmark-pages"]) await PageBenchmark.Run();
                else await Run();
                result = 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { app.Shutdown(); }
        };
        app.Run();
        return result;
    }

    internal static IEnumerable<T> Descendants<T>(DependencyObject element) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is T item)
                yield return item;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }
    internal static Button Button(Window w, string text) => Descendants<Button>(w).Single(b => Equals(b.Content, text));
    internal static void ShowOffscreen(Window window)
    {
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Show();
    }
    static Expander Locations(Window w) => Descendants<Expander>(w).Single(x => Equals(x.Header, "游戏与资源目录"));
    internal static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    static Task Rediscover(MainWindow window)
    {
        Click(Button(window, "重新识别"));
        return Until(() => !window.cancel.IsEnabled);
    }
    static double ChromeOpacity(Control control)
    {
        control.ApplyTemplate();
        return ((Border)control.Template.FindName("Chrome", control)).Opacity;
    }
    static byte[] RenderPixels(FrameworkElement element)
    {
        int width = (int)Math.Ceiling(element.ActualWidth), height = (int)Math.Ceiling(element.ActualHeight);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        byte[] pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }
    static void AssertActionRow(Window window)
    {
        window.UpdateLayout();
        var cancel = Button(window, "取消任务");
        var row = (WrapPanel)cancel.Parent;
        var buttons = row.Children.OfType<Button>().ToArray();
        double top = buttons[0].TranslatePoint(new Point(0, 0), row).Y;
        Assert("Maintenance buttons remain together on a single row", buttons.All(x => Math.Abs(x.TranslatePoint(new Point(0, 0), row).Y - top) <= 1));
        double right = cancel.TranslatePoint(new Point(cancel.ActualWidth, 0), row).X;
        Assert("The compact window ends at the action row without a large trailing gap", Math.Abs(row.ActualWidth - right) <= 3);
    }
    static void SavePreview(Window window, string variable, Action? prepare = null)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path) return;
        prepare?.Invoke();
        window.UpdateLayout();
        var visual = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var image = File.Create(Path.GetFullPath(path)); encoder.Save(image);
    }
    internal static async Task Until(Func<bool> ready, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("UI did not reach expected state");
            await Task.Delay(15);
        }
    }
    internal static void Assert(string name, bool ok)
    {
        if (!ok)
            throw new Exception(name);
        passed++;
        Console.WriteLine("PASS " + name);
    }
    static void RejectArguments(string name, params string[] args)
    {
        try
        { AppOptions.Parse(args); }
        catch (Exception e) when (e is ArgumentException or IOException) { Assert(name, true); return; }
        throw new Exception(name);
    }
    static async Task CheckRegions(string root)
    {
        Workspace? saved = null;
        var window = new MainWindow(gameId: "honkai3")
        {
            SoftwareUpdateChecker = _ => Task.FromResult(new Version(0, 0, 0)),
            DirectoryFinder = (_, _, _, _) => new("honkai3", root, saved, saved?.Clients.ToDictionary(c => c.Id, c => c.Directory) ?? [], []),
            SettingsSaver = (_, work, paths, _) => saved = Workspace.Create(work, "honkai3", paths.Where(p => p.Directory.Length > 0))
        };
        ShowOffscreen(window);
        await Until(() => window.StatusText.Text == "请设置目录");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        TextBox[] Editors() => Descendants<TextBox>(window.fields).Where(box => box.IsVisible).ToArray();
        var editors = Editors();
        string[] ids = ["cn", "global", "jp", "kr", "sea", "tw"];
        string[] names = ["官服", "欧美服", "日服", "韩服", "东南亚服", "繁中服"];
        Assert("Honkai shows six independent directory rows without a picker",
            !Descendants<ComboBox>(window.fields).Any() && editors.Length == ids.Length &&
            editors.Select(box => ((ClientField)box.DataContext).Id).SequenceEqual(ids));
        Assert("All six labels and folder pickers identify their region", Descendants<Button>(window.fields)
            .Select(b => UIElementAutomationPeer.CreatePeerForElement(b)?.GetName()).SequenceEqual(names.Select(n => "选择" + n + "客户端")));
        Assert("All regional paths align with the resource path", editors.All(box =>
            Math.Abs(box.TranslatePoint(default, window.work).X) < 1 && Math.Abs(box.ActualWidth - window.work.ActualWidth) < 1));
        for (int i = 0; i < ids.Length; i++)
            editors[i].SetCurrentValue(TextBox.TextProperty, Path.Combine(root, ids[i]));
        Click(window.saveDirectories);
        await Until(() => window.StatusText.Text == "已保存");
        await Rediscover(window);
        window.UpdateLayout();
        Assert("All six clients survive save and rediscovery", saved?.Clients.Count == 6 && window.update.IsEnabled
            && ids.All(id => Paths.Equal(saved.ClientDirectory(id), Path.Combine(root, id)))
            && window.versions.Text == string.Join(" · ", names.Select(n => n + " 待安装")));
        Editors()[1].SetCurrentValue(TextBox.TextProperty, "");
        Assert("Clearing one directory requires saving before maintenance", !window.update.IsEnabled);
        Click(window.saveDirectories);
        await Until(() => window.StatusText.Text == "已保存");
        Assert("Clearing the global row keeps all remaining regions", saved?.Clients.Count == 5 && window.update.IsEnabled
            && window.versions.Text == "官服 待安装 · 日服 待安装 · 韩服 待安装 · 东南亚服 待安装 · 繁中服 待安装");
        window.Close();
    }
    static async Task Run()
    {
        await SoftwareUpdateTests.Run();
        UserFacingMessages();
        Assert("No arguments opens the resource manager", !AppOptions.Parse([]).IsConsole);
        string optionRoot = Path.Combine(Path.GetTempPath(), "check");
        var parsed = AppOptions.Parse(["--root", optionRoot, "--output", "update", "usage"]);
        Assert("Option values are not mistaken for commands", Paths.Equal(parsed.Root!, optionRoot) && parsed.Output == "update" && parsed.Action == ManagerAction.Usage);
        Assert("Quoted root paths normalize consistently", Paths.Equal(AppOptions.Parse(["--root", "\"" + optionRoot.Replace('\\', '/') + "\"", "check"]).Root!, optionRoot));
        RejectArguments("Relative workspace roots are rejected", "--root", "relative", "check");
        RejectArguments("Drive-relative workspace roots are rejected", "--root", "E:relative", "check");
        Assert("Game-specific detection remains available", AppOptions.Parse(["--game", "starrail", "--detect"]).IsConsole);
        RejectArguments("Removed official-client launch command is rejected", "launch-cn");
        RejectArguments("Removed overseas launch command is rejected", "launch-global");
        RejectArguments("Removed Bili launch command is rejected", "launch-bili");
        RejectArguments("Unknown commands are rejected", "not-a-command");
        RejectArguments("Unknown games are rejected", "--game", "unknown", "--detect");
        RejectArguments("Missing option values are rejected", "--root");
        RejectArguments("Repeated options are rejected", "--root", optionRoot, "--root", optionRoot);
        RejectArguments("Conflicting commands are rejected", "check", "update");
        RejectArguments("Detection cannot replace a command", "--detect", "update");
        RejectArguments("GUI cannot silently ignore output", "--output", "ignored.json");
        MainWindow? window = null;
        string mode = "wait";
        Action<string>? late = null;
        ManagerAction? requested = null;
        var clean = new CheckResult([new("cn", "1", "1", 12, [])], false);
        var check = clean;
        var gate = Signal();
        var floodReady = Signal();
        var lateDiscovery = Signal();
        var discoveryStarted = Signal();
        var discoveryContinue = Signal();
        string? discoveryError = null;
        string root = Directory.CreateTempSubdirectory("HoYoSharedUiTests-").FullName;
        try
        {
            await CheckRegions(Path.Combine(root, "Regions"));
            var first = Workspace.Create(Path.Combine(root, "First"), "genshin", [new("cn", Path.Combine(root, "A")), new("global", Path.Combine(root, "B"))]);
            var detected = first.Clients.ToDictionary(c => c.Id, c => c.Directory);
            detected["cn"] = Path.Combine(root, "Suggested");
            int saves = 0, runs = 0, finds = 0, prompts = 0;
            bool discard = false;
            string question = "";
            var noUpdate = Task.FromResult(new Version(0, 0, 0));
            window = new MainWindow(first.Root)
            {
                SoftwareUpdateChecker = _ => noUpdate,
                Confirm = (_, text) => { prompts++; question = text; return discard; },
                DirectoryFinder = (_, _, _, suggest) => { finds++; return new(first.GameId, first.Root, saves > 0 && suggest ? first : null, detected, []); },
                SettingsSaver = (_, _, _, _) => { saves++; return first; },
                OperationExecutor = (_, _, _, _, confirm) =>
                {
                    if (!Directory.Exists(detected["global"])) confirm([first.ClientsInOrder[1]]);
                    runs++;
                    return Task.FromResult<OperationResult>(new UpdateResult("mixed", 0, 0, 0));
                }
            };
            ShowOffscreen(window);
            await Until(() => window.StatusText.Text == "请设置目录");
            Assert("First use highlights save before any action", !window.update.IsEnabled && window.resourceHint.Text.Contains("留空")
                && window.resourceHint.Text.Contains("主程序") && window.versions.Text.Contains("未保存"));
            Assert("First setup explains the empty resource directory and volume requirement", Descendants<TextBlock>(Locations(window))
                .Any(t => t.IsVisible && t.Text.Contains("首次") && t.Text.Contains("空目录") && t.Text.Contains("同一 NTFS 分区")));
            foreach (var action in Enum.GetValues<ManagerAction>()) await window.Operate(action);
            Assert("All maintenance actions require an explicit first save", saves == 0 && runs == 0 && window.StatusText.Text.Contains("保存目录"));
            detected["cn"] = first.ClientDirectory("cn");
            Descendants<TextBox>(window).Single(t => t.DataContext is ClientField { Id: "cn" }).Text = detected["cn"];
            Click(Button(window, "保存目录"));
            Assert("Correcting a first-use suggestion is not a relocation", prompts == 0);
            await Until(() => window.StatusText.Text == "已保存");
            Assert("Only selected installation targets appear in the version summary", window.update.IsEnabled
                && window.versions.Text == "官服 待安装 · 国际服 待安装");
            await window.Operate(ManagerAction.Update);
            Assert("Declining installation lists the region, destination and possible download before cancelling",
                prompts == 1 && runs == 0 && window.StatusText.Text == "已取消" && question.Contains("国际服") && question.Contains(detected["global"])
                && question.Contains("下载") && !question.Contains("B服"));
            prompts = 0;
            foreach (var (id, path) in detected)
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(path).FullName, "config.ini"),
                    "[General]\ngame_version=" + (id == "cn" ? "7.3.0" : "7.2.0"));
            await window.Operate(ManagerAction.Update);
            Assert("A mixed update refreshes both client versions without rediscovery", window.versions.Text == "官服 7.3.0 · 国际服 7.2.0" && saves == 1 && finds == 1);
            using (File.Open(Path.Combine(detected["global"], "config.ini"), FileMode.Open, FileAccess.Read, FileShare.None))
                await window.Operate(ManagerAction.Update);
            Assert("An unreadable version cannot turn a successful update into a failure",
                window.versions.Text == "官服 7.3.0 · 国际服 读取失败" && window.StatusText.Text == "检查更新完成");
            string biliPath = Directory.CreateDirectory(Path.Combine(root, "BiliClient")).FullName;
            File.WriteAllText(Path.Combine(biliPath, "config.ini"), "[General]\ngame_version=3.4.0");
            var biliOnly = Workspace.Create(Path.Combine(root, "BiliOnly"), "zzz", [new("bili", biliPath)]);
            Assert("A selected Bilibili client appears alone without leading separators",
                DirectoryPage.Saved(biliOnly).Versions == "B服 3.4.0");
            var editor = Descendants<TextBox>(window).First(t => t.DataContext is ClientField);
            string original = editor.Text;
            editor.Text += "-edit";
            Assert("Editing hides stale versions and disables maintenance", !window.update.IsEnabled && window.versions.Text.Contains("未保存"));
            window.games.SelectedValue = GameCatalog.Get("starrail");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert("Declining a game switch keeps unsaved client input", prompts == 1 && finds == 1
                && Equals(window.games.SelectedValue, first.Game) && editor.Text == original + "-edit");
            editor.Text = original;
            Assert("Reverting an edit restores the refreshed version", window.update.IsEnabled && window.versions.Text.Contains("7.3.0"));
            window.work.Text += "-edit";
            Assert("Editing the resource root also blocks actions", !window.update.IsEnabled && !Button(window, "完整校验").IsEnabled);
            var tab = Descendants<TabItem>(window.games).First(t => !t.IsSelected);
            tab.IsSelected = true;
            tab.Focus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert("Declining one tab selection prompts once and keeps the edited root", prompts == 2 && finds == 1
                && Equals(window.games.SelectedValue, first.Game) && window.work.Text == first.Root + "-edit");
            await Rediscover(window);
            Assert("Declining rediscovery keeps the edited root", prompts == 3 && finds == 1 && window.work.Text == first.Root + "-edit");
            discard = true;
            await Rediscover(window);
            await Rediscover(window);
            Assert("Accepted discard restores detected input without a second prompt", prompts == 4 && finds == 3 && window.work.Text == first.Root);
            detected["cn"] = Path.Combine(root, "Moved");
            await Rediscover(window);
            discard = false;
            Click(Button(window, "保存目录"));
            await Until(() => !window.cancel.IsEnabled);
            Assert("Suggested moves require confirmation with both paths", prompts == 5 && saves == 1 && !window.update.IsEnabled
                && question.Contains(first.ClientDirectory("cn")) && question.Contains(detected["cn"]));
            detected["cn"] = first.ClientDirectory("cn");
            detected["bili"] = Path.Combine(root, "ExtraClient");
            Directory.CreateDirectory(first.DataDir);
            File.WriteAllText(first.Layout.TransactionFile, "keep");
            await Rediscover(window);
            Assert("Rediscovery cannot block recovery with an extra channel", window.update.IsEnabled && window.recovery.IsVisible
                && window.versions.Text == "官服 7.3.0 · 国际服 7.2.0" && File.ReadAllText(first.Layout.TransactionFile) == "keep");
            window.Close();
            var settings = Workspace.Create(root, "genshin", [new("global", Path.Combine(root, "Global")), new("cn", Path.Combine(root, "CN")), new("bili", Path.Combine(root, "Bili"))]);
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            await Task.Run(() => CheckOutputFiles(root));
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => noUpdate,
                ShowError = (_, message) => discoveryError = message,
                DirectoryFinder = (configured, game, token, suggest) =>
                {
                    if (game == "zzz") throw new IOException("模拟识别失败");
                    if (game == "starrail")
                    {
                        lateDiscovery.SetResult();
                        if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                        return new(game, "", null, [], []);
                    }
                    if (game == "honkai3")
                    {
                        discoveryStarted.TrySetResult();
                        discoveryContinue.Task.Wait(token);
                        return new(game, "", null, GameCatalog.Get(game).Clients.ToDictionary(c => c.Id, c => Path.Combine(root, c.Id)), []);
                    }
                    return Discovery.FindForPage(configured, game, token, suggest);
                },
                OperationExecutor = async (_, action, report, token, _) =>
                {
                    requested = action; late = report;
                    if (action == ManagerAction.Update)
                    {
                        report("空间预警：核对可回收空间");
                        report("空间估算完成：可用 100 MiB");
                        report("续传：本文件已校验 50%");
                        report("续传：本文件已校验 60%");
                        report("续传汇总：2 个文件，已校验复用 8.0 MiB");
                    }
                    report("核对官服：1/100 文件");
                    if (mode == "wait") await gate.Task.WaitAsync(token);
                    if (mode == "timeout") throw new TaskCanceledException("HTTP request timeout");
                    if (mode == "flood")
                    {
                        for (int i = 1; i <= 30000; i++) report($"整理共享资源 {i}/30000");
                        floodReady.SetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    report("资源维护完成");
                    return action switch
                    {
                        ManagerAction.Update => new UpdateResult("1", 2, 1073741824L, 0),
                        ManagerAction.Usage => new UsageResult(1, 1, 0, 0, 1073741824L),
                        ManagerAction.ClearCache => new ClearCacheResult(0),
                        _ => check
                    };
                }
            };
            ShowOffscreen(window);
            await Until(() => window.StatusText.Text.Contains("就绪"));
            var contentScroll = window.scroll;
            Assert("Expanded setup, actions and the complete log fit when the screen permits", contentScroll.ScrollableHeight <= 1 || window.Height >= SystemParameters.WorkArea.Height - 33);
            var taskLog = Descendants<TextBox>(window).Single(x => x.IsReadOnly);
            DispatcherOperation Layout() => window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            await Layout();
            AssertActionRow(window);
            var tabs = Descendants<TabItem>(window.games);
            var selectedTab = tabs.Single(tab => tab.IsSelected);
            var selectedTitle = Descendants<TextBlock>(selectedTab).Single();
            var gold = ((SolidColorBrush)window.FindResource("Accent")).Color;
            Assert("Selected game titles are gold without keyboard focus", ((SolidColorBrush)selectedTitle.Foreground).Color == gold);
            selectedTab.Focus();
            Assert("Selected game titles remain gold with keyboard focus", ((SolidColorBrush)selectedTitle.Foreground).Color == gold);
            var saveButton = Button(window, "保存目录");
            saveButton.Focus();
            Assert("Selected game titles stay gold after focus moves into the page", ((SolidColorBrush)selectedTitle.Foreground).Color == gold);
            Assert("Every tab paints its complete rounded background inside its layout bounds", tabs.All(tab =>
            {
                var chrome = (Border)tab.Template.FindName("Chrome", tab);
                var bounds = chrome.TransformToAncestor(tab).TransformBounds(new Rect(chrome.RenderSize));
                var clip = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(tab);
                return bounds.Right <= tab.ActualWidth + 1 && (clip == null || clip.Bounds.Contains(bounds));
            }));
            double normalHeight = window.Height, normalActualHeight = window.ActualHeight, normalLogHeight = taskLog.ActualHeight;
            window.Height = Math.Min(normalHeight + 180, SystemParameters.WorkArea.Height - 32);
            await Layout();
            double heightGrowth = window.ActualHeight - normalActualHeight;
            Assert($"Increasing window height expands the task log (window +{heightGrowth:0.#}, log +{taskLog.ActualHeight - normalLogHeight:0.#})", heightGrowth > 1 && taskLog.ActualHeight >= normalLogHeight + heightGrowth - 2);
            Assert("Task records fill the page down to its bottom edge", window.logCard.IsAncestorOf(taskLog)
                && Math.Abs(window.logCard.TranslatePoint(new Point(0, window.logCard.ActualHeight), window.body).Y - window.body.ActualHeight) <= 1);
            window.Height = normalHeight;
            await Layout();
            Assert("Reducing window height restores the compact task log", Math.Abs(taskLog.ActualHeight - normalLogHeight) <= 2);
            Assert("Directory and task history retain scrolling without visible scrollbars", contentScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden && taskLog.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden);
            Assert("The interface has no game launch, uninstall or shortcut actions", !Descendants<Button>(window).Any(x => x.Content is string s && (s.StartsWith("启动") || s.Contains("卸载") || s.Contains("快捷方式"))));
            Assert("Maintenance, verification, usage and cache controls remain", Button(window, "检查并更新三服").IsEnabled && Button(window, "完整校验").IsEnabled && Button(window, "实际磁盘占用").IsEnabled && Button(window, "清理下载缓存").IsEnabled);
            window.locations.IsExpanded = true; window.UpdateLayout();
            var header = Descendants<System.Windows.Controls.Primitives.ToggleButton>(window.locations).Single();
            var browse = Descendants<Button>(window.locations).Where(b => Equals(b.Content, "选择")).ToArray();
            string[] names = ["官服客户端", "国际服客户端", "B服客户端", "资源目录"];
            Assert("Directory editors and browse buttons announce their distinct targets", browse.Length == names.Length &&
                browse.Zip(names).All(pair => pair.First.Tag is TextBox box && UIElementAutomationPeer.CreatePeerForElement(box)?.GetName() == pair.Second
                    && UIElementAutomationPeer.CreatePeerForElement(pair.First)?.GetName() == "选择" + pair.Second));
            Control[] order = [header, .. browse.SelectMany(b => new Control[] { (TextBox)b.Tag, b }), Button(window, "重新识别")];
            var steps = order.Zip(order.Skip(1));
            Assert("Tab visits each directory before its browse button and Shift+Tab reverses the order", header.Focus()
                && steps.All(s => s.First.MoveFocus(new(FocusNavigationDirection.Next)) && s.Second.IsKeyboardFocused)
                && steps.Reverse().All(s => s.Second.MoveFocus(new(FocusNavigationDirection.Previous)) && s.First.IsKeyboardFocused));
            Assert("Every directory tooltip shows the current path", browse.Select(b => (TextBox)b.Tag).All(box =>
            {
                var tip = (ToolTip)box.ToolTip;
                tip.PlacementTarget = box;
                return box.Text.Length > 0 && ((TextBlock)tip.Content).Text == box.Text;
            }));
            var bili = Descendants<DockPanel>(window).Single(x => x.Children.OfType<TextBlock>().Any(t => t.Text == "B服客户端")).Children.OfType<TextBox>().Single();
            var pathTip = (TextBlock)((ToolTip)bili.ToolTip).Content;
            bili.Text = Path.Combine(root, new string('a', 300), "B服");
            pathTip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert("Long edited paths wrap without losing the final folder", pathTip.Text == bili.Text
                && pathTip.DesiredSize.Width <= window.ActualWidth && pathTip.DesiredSize.Height > pathTip.FontSize * 2);
            var peer = UIElementAutomationPeer.CreatePeerForElement(header)!;
            var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
            toggle.Toggle(); window.UpdateLayout();
            Assert("The styled setup header collapses its editable content", !Locations(window).IsExpanded && !bili.IsVisible);
            toggle.Toggle(); window.UpdateLayout();
            Assert("The styled setup header reopens its editable content", Locations(window).IsExpanded && bili.IsVisible);
            bili.Text = "";
            Assert("Clearing a client restores the optional channel hint", pathTip.Text.Contains("留空"));
            bool rejected = false;
            try { await window.Operate(ManagerAction.Update); } catch (IOException e) when (e.Message.Contains("保存目录")) { rejected = true; }
            Assert("Unsaved directory changes cannot update the previous profile", rejected && requested == null);
            Json.Write(settings.Layout.ConfigFile, settings.Config with { Languages = ["ja-jp"] });
            Click(saveButton);
            await Until(() => discoveryError != null);
            var newer = Workspace.Load(root);
            Assert("A stale page cannot drop clients or overwrite another window's language changes",
                discoveryError!.Contains("重新识别") && newer.Config.Languages.SequenceEqual(["ja-jp"])
                && newer.Clients.Count == 3 && bili.Text.Length == 0);
            discoveryError = null;
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            bili.Text = settings.ClientDirectory("bili"); window.locations.IsExpanded = false;
            Click(window.update);
            await Until(() => window.StatusText.Text.Contains("核对官服"));
            window.Height += 64;
            double resized = window.Height;
            Assert("Maintenance remains busy while work is pending", window.cancel.IsEnabled && !window.update.IsEnabled);
            Assert("Game maintenance retains its disabled control appearance", ChromeOpacity(saveButton) == 0.38 && ChromeOpacity(bili) == 0.45);
            Assert("Running tasks block other game pages without disabling cancellation", tabs.Where(x => !x.IsSelected).All(x => !x.IsEnabled) && window.cancel.IsEnabled);
            string detail = "完整校验国际服：2560/3052 文件 · 89.81/146.97 GiB（61.1%） · 处理 3169.4 MiB/s · 约剩 19 秒 · " + new string('a', 150) + ".blk";
            late!(detail);
            await Until(() => window.StatusText.Text.Contains("已等待"));
            Assert("Long progress keeps waiting time and stage visible with the full file in the tooltip",
                window.StatusText.Text.StartsWith("已等待") && window.StatusText.Text.Contains("完整校验国际服：2560/3052")
                && !window.StatusText.Text.Contains("aaaa") && window.StatusText.ToolTip is TextBlock tipText && tipText.Text == detail);
            gate.SetResult();
            await Until(() => !window.cancel.IsEnabled);
            Assert("Completion clears the processing footer and leaves the manager open", window.StatusText.Text == "检查更新完成" && window.IsVisible);
            Assert("Completing a normal task preserves the user's window height", Math.Abs(window.Height - resized) <= 1);
            string completion = window.StatusText.Text;
            late!("stale progress"); await Task.Delay(100);
            Assert("Old progress cannot overwrite completion", window.StatusText.Text == completion && window.StatusText.ToolTip == null);
            Assert("Update results stay in the log while file progress does not", taskLog.Text.Contains("共享 1.00 GiB") && !taskLog.Text.Contains("核对官服"));
            Assert("Space and the first resume notice survive rapid progress updates",
                taskLog.Text.Contains("空间预警：") && taskLog.Text.Contains("可用 100 MiB") && taskLog.Text.Contains("已校验 50%") && !taskLog.Text.Contains("已校验 60%")
                && taskLog.Text.Contains("续传汇总：2 个文件"));
            mode = "timeout";
            bool networkTimeout = false;
            try { await window.Operate(ManagerAction.Check); } catch (OperationCanceledException) { networkTimeout = true; }
            Assert("Network timeout is not presented as user cancellation", networkTimeout && window.StatusText.Text.Contains("操作失败") && !window.cancel.IsEnabled);
            mode = "normal";
            await window.Operate(ManagerAction.Usage);
            Assert("Disk usage remains callable independently", requested == ManagerAction.Usage && window.StatusText.Text == "统计占用完成");
            await window.Operate(ManagerAction.ClearCache);
            Assert("Cache cleanup remains callable independently", requested == ManagerAction.ClearCache && window.StatusText.Text == "清理缓存完成");
            await window.Operate(ManagerAction.Verify);
            Assert("Full verification remains callable independently", requested == ManagerAction.Verify && window.StatusText.Text.Contains("完整校验通过"));
            check = new([clean.Clients[0] with { Version = "2.0" }], false);
            await window.Operate(ManagerAction.Verify);
            Assert("An older manifest cannot certify the current version", window.StatusText.Text.Contains("无法完整校验")
                && taskLog.Text.Contains("官服当前版本 2.0") && taskLog.Text.Contains("清单版本 1"));
            check = new([clean.Clients[0] with { Version = "" }], false);
            await window.Operate(ManagerAction.Check);
            Assert("Unknown client versions explain the scope of local checks", window.StatusText.Text.Contains("无法完整校验")
                && taskLog.Text.Contains("无法确认官服版本"));
            ClientCheck bad = new("cn", "1", "1", 10, ["a.blk", "b.blk"]), missing = new("global", "1", null, null, []);
            check = new([bad], false);
            await window.Operate(ManagerAction.Check);
            Assert("Local check shows the failure count in the footer", window.StatusText.Text.Contains("异常 2"));
            check = new([missing], false);
            await window.Operate(ManagerAction.Verify);
            Assert("Missing records never look like successful verification", window.StatusText.Text.Contains("无法完整校验"));
            check = new([bad, missing], true);
            await window.Operate(ManagerAction.Check);
            Assert("Mixed results prioritize recovery without hiding incomplete checks or failures",
                window.StatusText.Text.StartsWith("有未完成的更新") && window.StatusText.Text.Contains("无法完整校验")
                && window.StatusText.Text.Contains("异常 2") && taskLog.Text.Contains("需修复：b.blk"));
            mode = "flood";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Click(window.update);
            await floodReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool input = false;
            await window.Dispatcher.InvokeAsync(() => input = true, DispatcherPriority.Input);
            await Until(() => window.StatusText.Text.Contains("30000/30000"));
            string log = taskLog.Text;
            Assert("Thirty thousand messages do not starve UI input", input && watch.Elapsed < TimeSpan.FromSeconds(10));
            Assert("Visible logs stay bounded", log.Length <= PageLog.CharacterLimit && log.Split('\n').Length <= PageLog.LineLimit + 1);
            Assert("Progress bursts do not fill the task log or discard completed summaries", !log.Contains("整理共享资源") && log.Contains("实际占用：1.00 GiB"));
            Click(window.cancel);
            await Until(() => !window.cancel.IsEnabled);
            Assert("Cancellation remains responsive after a message burst", window.StatusText.Text == "已取消");
            completion = window.StatusText.Text; late!("late after cancellation"); await Task.Delay(100);
            Assert("Late progress cannot overwrite cancellation", window.StatusText.Text == completion);
            var buffer = new ProgressBuffer();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() => { for (int i = 0; i < 5000; i++) buffer.Report($"worker {worker}: {i}"); })));
            Assert("Concurrent progress keeps the latest report", buffer.Drain()?.Summary.EndsWith(": 4999") == true);
            buffer.Report("pending");
            buffer.Stop();
            buffer.Report("late");
            Assert("Stopping progress discards pending reports and ignores late ones", buffer.Drain() == null);
            var oversized = new ProgressBuffer();
            for (int i = 0; i < 1000; i++) oversized.Report(i + new string('x', 5000));
            Assert("Oversized progress messages have bounded layout cost",
                oversized.Drain() is { Summary.Length: <= 141, Detail.Length: <= 4097 });
            var picker = window.games;
            Assert("The game library remains available", picker.Items.Count == GameCatalog.All.Count);
            window.locations.IsExpanded = true;
            taskLog.Focus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var pageParent = VisualTreeHelper.GetParent(contentScroll);
            int hiddenTransitions = 0, resizeTransitions = 0;
            contentScroll.IsVisibleChanged += (_, e) => { if (Equals(e.NewValue, false)) hiddenTransitions++; };
            SizeChangedEventHandler countResize = (_, _) => resizeTransitions++;
            picker.SelectedValue = GameCatalog.Get("zzz");
            await Until(() => discoveryError != null);
            Assert("Failed discovery rolls selection back without replacing the active fields",
                discoveryError!.Contains("模拟识别失败") && Equals(picker.SelectedValue, GameCatalog.Get("genshin"))
                && window.IsAncestorOf(bili) && bili.IsEnabled && taskLog.Text.Contains("实际占用：1.00 GiB"));
            window.SizeChanged += countResize;
            var otherTab = tabs.Single(tab => System.Windows.Automation.AutomationProperties.GetName(tab) == GameCatalog.Get("zzz").Name);
            var appearance = new Control[] { saveButton, window.update, bili, otherTab }.ToDictionary(control => control, ChromeOpacity);
            bool NormalOpacity() => appearance.All(pair => ChromeOpacity(pair.Key) == pair.Value);
            var normalPixels = new Control[] { saveButton, bili, otherTab }.ToDictionary(control => control, control => RenderPixels(control));
            string savedSettings = File.ReadAllText(settings.Layout.ConfigFile);
            ManagerAction? previousRequest = requested;
            picker.SelectedValue = GameCatalog.Get("honkai3");
            await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool brightnessStable = NormalOpacity();
            for (int frame = 0; frame < 3; frame++)
            {
                await Task.Delay(20);
                brightnessStable &= NormalOpacity();
            }
            Assert("Tab loading keeps buttons, fields and other tabs at their normal opacity", brightnessStable);
            Assert("The directory card keeps its title while switching games", Locations(window).IsVisible);
            Assert("Rendered buttons, fields and tabs do not darken while loading", normalPixels.All(pair => RenderPixels(pair.Key).SequenceEqual(pair.Value)));
            SavePreview(window, "HOYO_SHARED_LOADING_PREVIEW");
            Assert("Tab loading still disables maintenance, directory edits and repeat switching", !saveButton.IsEnabled && !window.update.IsEnabled && !bili.IsEnabled
                && tabs.Where(tab => !tab.IsSelected).All(tab => !tab.IsEnabled) && window.cancel.IsEnabled);
            Click(saveButton);
            await window.Operate(ManagerAction.Usage);
            Assert("Reentrant save and maintenance requests cannot run during a tab load", requested == previousRequest && File.ReadAllText(settings.Layout.ConfigFile) == savedSettings);
            Assert("Pending game discovery retains the previous fields and task records", window.IsAncestorOf(bili) && bili.Text == settings.ClientDirectory("bili") && taskLog.Text.Contains("实际占用：1.00 GiB"));
            Assert("Changing selection keeps the page mounted and visible", contentScroll.IsVisible && ReferenceEquals(pageParent, VisualTreeHelper.GetParent(contentScroll)) && hiddenTransitions == 0);
            Click(window.cancel);
            await Until(() => tabs.All(x => x.IsEnabled) && ((GameDefinition)picker.SelectedValue).Id == "genshin");
            Assert("Cancelling game discovery restores selection and preserves the current page", Locations(window).IsVisible && window.IsAncestorOf(bili)
                && taskLog.Text.Contains("实际占用：1.00 GiB") && ReferenceEquals(pageParent, VisualTreeHelper.GetParent(contentScroll)) && hiddenTransitions == 0);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert("Cancelled tab loads restore enabled controls and the idle cancel appearance", NormalOpacity()
                && saveButton.IsEnabled && bili.IsEnabled && ChromeOpacity(window.cancel) == 0.38);
            picker.SelectedValue = GameCatalog.Get("starrail");
            await lateDiscovery.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click(window.cancel);
            await Until(() => !window.cancel.IsEnabled);
            Assert("A late discovery result cannot replace the page after cancellation",
                Equals(picker.SelectedValue, settings.Game) && window.IsAncestorOf(bili) && window.StatusText.Text == "已取消");
            discoveryStarted = Signal();
            picker.SelectedValue = GameCatalog.Get("honkai3");
            await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            discoveryContinue.SetResult();
            await Until(() => tabs.All(x => x.IsEnabled));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.SizeChanged -= countResize;
            Assert("Completed game switches keep the same visible content host", ReferenceEquals(pageParent, VisualTreeHelper.GetParent(contentScroll)) && hiddenTransitions == 0);
            Assert("Completed tab loads leave new fields and actions at full opacity", ChromeOpacity(saveButton) == 1 && saveButton.IsEnabled
                && Descendants<TextBox>(Locations(window)).All(field => field.IsEnabled && ChromeOpacity(field) == 1) && ChromeOpacity(window.cancel) == 0.38);
            Assert($"Game switches fit the native window without repeated resizing ({resizeTransitions} changes)", resizeTransitions <= 2);
            Assert("Longer client lists grow the window or scroll within the available screen", contentScroll.ScrollableHeight <= 1 || window.Height >= SystemParameters.WorkArea.Height - 33);
            double longerPageHeight = window.Height;
            window.locations.IsExpanded = true; window.UpdateLayout();
            Assert("Changing games shows all six detected clients without duplicate rows", window.fields.Items.Count == 6
                && Descendants<TextBlock>(window).Any(x => x.Text == "日服客户端") && !Descendants<TextBlock>(window).Any(x => x.Text == "B服客户端"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AssertActionRow(window);
            window.Height = window.MinHeight;
            await Layout();
            var directoryCard = (Border)Locations(window).Parent;
            Assert("Long directory cards retain their full natural height without an internal scrolling crop", directoryCard.Parent is Grid && directoryCard.ActualHeight >= directoryCard.DesiredSize.Height - 1 && double.IsPositiveInfinity(contentScroll.MaxHeight));
            Assert("Short windows point to offscreen actions", Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text.Contains("向下滚动")));
            contentScroll.ScrollToEnd(); window.UpdateLayout();
            Assert("Scrolling to the actions clears the downward hint", !Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text.Contains("向下滚动")));
            var logPosition = window.logCard.TranslatePoint(new Point(0, window.logCard.ActualHeight), (UIElement)window.Content);
            var footerPosition = window.StatusText.TranslatePoint(new Point(0, 0), (UIElement)window.Content);
            var footer = ((DockPanel)window.Content).Children.OfType<Border>().Single(x => DockPanel.GetDock(x) == Dock.Bottom);
            Assert("Short windows scroll the whole page to show complete task records", footer.IsAncestorOf(window.StatusText)
                && contentScroll.ScrollableHeight > 0 && Math.Abs(contentScroll.VerticalOffset - contentScroll.ScrollableHeight) <= 1 && logPosition.Y < footerPosition.Y);
            window.Height = longerPageHeight;
            await Layout();
            SavePreview(window, "HOYO_SHARED_LONG_PAGE_PREVIEW", contentScroll.ScrollToTop);
            Assert("Game pages keep their logs separate", !taskLog.Text.Contains("实际占用：1.00 GiB"));
            picker.SelectedValue = GameCatalog.Get("genshin");
            await Until(() => tabs.All(x => x.IsEnabled) && window.StatusText.Text.Contains("就绪"));
            Assert($"Returning to a shorter game page shrinks excess height ({window.Height:0.#} vs {longerPageHeight:0.#}, scroll {contentScroll.ScrollableHeight:0.#})", window.Height < longerPageHeight || contentScroll.ScrollableHeight > 1);
            Assert("Returning to a game restores its completed results", taskLog.Text.Contains("实际占用：1.00 GiB"));
            double expandedHeight = window.Height;
            window.locations.IsExpanded = false;
            await Until(() => window.Height < expandedHeight || expandedHeight <= window.MinHeight + 1);
            Assert("Collapsing settings reclaims the empty window area", window.Height < expandedHeight || expandedHeight <= window.MinHeight + 1);
            window.locations.IsExpanded = true;
            await Layout();
            Assert("Expanding settings restores space for actions and the complete log", contentScroll.ScrollableHeight <= 1 || window.Height >= SystemParameters.WorkArea.Height - 33);
            window.WindowState = WindowState.Maximized;
            await Layout();
            double expandedLogHeight = window.logCard.ActualHeight;
            window.locations.IsExpanded = false;
            await Layout();
            double logTop = window.logCard.TranslatePoint(default, window.body).Y;
            double actionsBottom = window.actions.TranslatePoint(new Point(0, window.actions.ActualHeight), window.body).Y;
            Assert("Collapsing directories while maximized fills both gaps around the task log",
                Math.Abs(logTop - actionsBottom - window.actions.Margin.Bottom) <= 1
                && Math.Abs(logTop + window.logCard.ActualHeight - window.body.ActualHeight) <= 1);
            SavePreview(window, "HOYO_SHARED_COLLAPSED_PREVIEW");
            window.locations.IsExpanded = true;
            await Layout();
            Assert("Reopening directories while maximized restores the task log height",
                Math.Abs(window.logCard.ActualHeight - expandedLogHeight) <= 1);
            window.WindowState = WindowState.Normal;
            await Layout();
            SavePreview(window, "HOYO_SHARED_PREVIEW", () =>
            {
                var examples = new Dictionary<string, string>
                {
                    ["官服客户端"] = @"E:\Program Files\miHoYo Launcher\games\Genshin Impact Game",
                    ["国际服客户端"] = @"E:\Program Files\HoYoPlay\games\Genshin Impact game",
                    ["B服客户端"] = @"E:\Program Files\Genshin Impact bilibili\games\Genshin Impact Game",
                    ["资源目录"] = @"E:\HoYoShared\Games\Genshin"
                };
                foreach (var row in Descendants<DockPanel>(window))
                    if (row.Children.OfType<TextBlock>().FirstOrDefault()?.Text is { } label && examples.TryGetValue(label, out string? path))
                        row.Children.OfType<TextBox>().Single().Text = path;
                taskLog.Text = "";
            });
            window.Close();
            Directory.CreateDirectory(settings.Layout.DataDir);
            File.WriteAllText(settings.Layout.TransactionFile, "untouched");
            var release = new TaskCompletionSource<Version>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = Signal();
            using var saveGate = new ManualResetEventSlim();
            int uiThread = Environment.CurrentManagedThreadId, saveThread = uiThread;
            string? recoveryError = null;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => release.Task,
                ShowError = (_, message) => recoveryError = message,
                SettingsSaver = (_, _, _, _) => { saveThread = Environment.CurrentManagedThreadId; entered.SetResult(); saveGate.Wait(); return Workspace.Load(root); },
                OperationExecutor = (workspace, action, _, _, _) => Task.FromResult<OperationResult>(
                    action == ManagerAction.Update && Transaction.Read(workspace.Layout) == null
                        ? new UpdateResult("1", 0, 0, 0) : clean with { PendingTransaction = true })
            };
            ShowOffscreen(window);
            await Until(() => !window.cancel.IsEnabled && !window.softwareUpdate.IsEnabled);
            Assert("Recovery markers prevent readiness on startup", window.recovery.IsVisible && window.StatusText.Text != "就绪");
            await window.Operate(ManagerAction.Check);
            release.SetResult(new Version(99, 0, 0));
            await Until(() => window.releasePage.IsVisible);
            Assert("A late software notification preserves recovery guidance even when all files match",
                window.recovery.Text.Contains("检查并更新") && window.StatusText.Text.Contains("未完成的更新")
                && window.softwareUpdate.ToolTip is string tip && !tip.Contains("下载替换")
                && File.ReadAllText(settings.Layout.TransactionFile) == "untouched");
            Click(window.update);
            await Until(() => recoveryError != null);
            string blocked = window.recovery.Text;
            Assert("Malformed update markers remain visible without suggesting rollback",
                recoveryError!.Contains("更新记录") && blocked.Contains("更新记录")
                && File.ReadAllText(settings.Layout.TransactionFile) == "untouched");
            await window.Operate(ManagerAction.Check);
            Assert("A read-only check cannot undo recovery guidance", window.recovery.Text == blocked);
            File.Delete(settings.Layout.TransactionFile);
            Directory.CreateDirectory(settings.Layout.TransactionFile);
            await Rediscover(window);
            Assert("Invalid recovery paths cannot imply readiness", window.recovery.IsVisible && window.recovery.Text.Contains("无法确认"));
            Directory.Delete(settings.Layout.TransactionFile);
            // The simulated successful recovery must leave its clients in place for rediscovery.
            foreach (var client in settings.Clients) Directory.CreateDirectory(client.Directory);
            await window.Operate(ManagerAction.Update);
            Assert("Successful recovery removes the warning", !window.recovery.IsVisible && window.StatusText.Text == "检查更新完成");
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            await Rediscover(window);
            Assert("Rediscovery after recovery restores readiness", window.StatusText.Text == "就绪");
            Click(Button(window, "保存目录"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            input = false; await window.Dispatcher.InvokeAsync(() => input = true, DispatcherPriority.Input);
            Assert("Configuration I/O stays off the UI thread", input && saveThread != uiThread);
            await Until(() => window.StatusText.Text.Contains("已等待"));
            Assert("Silent steps show elapsed waiting rather than fake progress", !window.StatusText.Text.Contains("100%"));
            window.Close(); Assert("Closing waits for atomic configuration writes", !closed); saveGate.Set();
            await Until(() => closed); Assert("The window closes automatically after safe completion", closed);
            var started = Signal();
            closed = false;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => noUpdate,
                OperationExecutor = async (_, _, _, token, _) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException(); }
            };
            window.Closed += (_, _) => closed = true;
            ShowOffscreen(window); await Until(() => window.StatusText.Text.Contains("就绪"));
            var running = window.Operate(ManagerAction.Usage); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Close(); await running; await Until(() => closed);
            Assert("Closing running maintenance cancels and exits without a second click", closed);
            Console.WriteLine($"{passed} UI regression tests passed.");
        }
        finally
        {
            window?.Close();
            if (Path.GetFileName(root).StartsWith("HoYoSharedUiTests-")) Paths.DeleteTree(root, Path.GetTempPath());
        }
    }
    static void CheckOutputFiles(string root)
    {
        string client = Path.Combine(root, "OutputClient");
        var workspace = Workspace.Create(Path.Combine(root, "OutputWorkspace"), "genshin", [new("cn", client)]);
        var layout = workspace.Layout;
        Json.Write(layout.ConfigFile, workspace.Config);
        Directory.CreateDirectory(client);
        string resource = Path.Combine(client, "resource.bin");
        File.WriteAllText(resource, "untouched");
        string alias = Path.Combine(root, "linked.json");
        Native.Link(resource, alias);
        int Run(string path, params string[] args) =>
            CommandLine.Run(AppOptions.Parse(["--root", workspace.Root, "--output", path, .. args]));
        foreach (var path in new[] { layout.ConfigFile, resource, alias })
        {
            string original = File.ReadAllText(path);
            bool rejected = false;
            try { Run(path, "usage", "--game", "starrail"); }
            catch (IOException) { rejected = true; }
            Assert("CLI protects " + Path.GetFileName(path) + " even on error", rejected && File.ReadAllText(path) == original);
        }
        string output = Path.Combine(root, "result.json");
        File.WriteAllText(output, "previous");
        string identity = Native.Stat(output).Id;
        Assert("CLI publishes ordinary output by replacing the file", Run(output, "usage", "--game", "genshin") == 0 &&
            Native.Stat(output).Id != identity && File.ReadAllText(output).Contains("logical_bytes"));
        foreach (string command in new[] { "usage", "--detect" })
            Assert($"CLI {command} reports a conflicting game", Run(output, command, "--game", "starrail") == 1 &&
                Json.Read<Dictionary<string, string>>(output)!.ContainsKey("error"));
        Assert("Detection honors the explicit root and infers its game", Run(output, "--detect") == 0 &&
            Json.Read<DiscoveryResult>(output) is { GameId: "genshin" } found && Paths.Equal(found.WorkRoot, workspace.Root));

        bool CheckAndVerify(int code) => Run(output, "check") == code && Run(output, "verify") == code;
        Assert("CLI reports an unavailable verification separately from a clean result", CheckAndVerify(3) &&
            Json.Read<CheckResult>(output)!.Clients.Single() is { ManifestVersion: null, VerifiedFiles: null, FailedFiles.Count: 0 });
        var cn = workspace.Game.Client("cn");
        var asset = new Entry { Name = cn.DataDirectory + "/asset", Size = 4, Md5 = Hashes.Digest("data"u8.ToArray()) };
        Json.Write(layout.Manifest("cn"), new Manifest { Version = "1.0", Entries = [asset with { Name = cn.Executable }, asset] });
        File.WriteAllText(Path.Combine(client, cn.Executable), "data");
        string config = Path.Combine(client, "config.ini");
        Assert("Missing client versions cannot certify a manifest", CheckAndVerify(3));
        File.WriteAllText(config, "[General]\ngame_version=1.0");
        Assert("CLI reports the exact missing file during verification", CheckAndVerify(2) &&
            Json.Read<CheckResult>(output)!.Clients.Single().FailedFiles.SequenceEqual([asset.Name]));
        Directory.CreateDirectory(Path.Combine(client, cn.DataDirectory));
        File.WriteAllText(Path.Combine(client, asset.Name), "data");
        Assert("CLI reports a clean verification only after reading both files", CheckAndVerify(0) &&
            Json.Read<CheckResult>(output)!.Clients.Single() is { ManifestVersion: "1.0", VerifiedFiles: 2, FailedFiles.Count: 0 });

        Json.Write(layout.TransactionFile, new Transaction("genshin", new() { ["cn"] = Native.Stat(client).Id }));
        Assert("A pending update prevents a clean exit even with intact files", CheckAndVerify(3) &&
            Json.Read<CheckResult>(output)!.PendingTransaction);
        File.Delete(layout.TransactionFile);
        File.WriteAllText(Path.Combine(client, asset.Name), "edit");
        Assert("Same-size corruption is a verification failure", CheckAndVerify(2));
        File.WriteAllText(config, "[General]\ngame_version=2.0");
        Assert("Stale manifests prevent success without hiding damaged files", CheckAndVerify(3)
            && Json.Read<CheckResult>(output)!.Clients.Single() is { Version: "2.0", ManifestVersion: "1.0", FailedFiles.Count: 1 });
        File.WriteAllText(config, "[General]\ngame_version=1.0");
        Json.Write(layout.ConfigFile, workspace.Config with { Clients = [.. workspace.Clients, new("global", Path.Combine(root, "OtherClient"))] });
        Assert("A missing regional manifest takes precedence without hiding known failures", CheckAndVerify(3) &&
            Json.Read<CheckResult>(output)!.Clients is [{ FailedFiles.Count: 1 }, { VerifiedFiles: null }]);
        File.WriteAllText(layout.Manifest("cn"), "{");
        Assert("An unreadable manifest is an execution error", CheckAndVerify(1) &&
            Json.Read<Dictionary<string, string>>(output)!.ContainsKey("error"));
    }
    static void UserFacingMessages()
    {
        string network = UserMessages.Error(new System.Net.Http.HttpRequestException("Response status code 502"));
        Assert("Network errors show a useful action instead of HTTP internals", network.Contains("网络") && !network.Contains("502"));
        Assert("Timeout errors are described as connection failures", UserMessages.Error(new TaskCanceledException("internal timeout")).Contains("连接超时"));
        Assert("Permission errors explain folder access", UserMessages.Error(new UnauthorizedAccessException("Access denied")).Contains("权限"));
        Assert("File-in-use errors explain how to continue", UserMessages.Error(new System.ComponentModel.Win32Exception(32)).Contains("退出游戏"));
        var full = new IOException("Disk full", unchecked((int)0x80070070)) { Data = { ["ResourceFile"] = "test.blk" } };
        Assert("Disk-full errors identify the affected resource and how to resume", UserMessages.Error(full).Contains("续传") && UserMessages.Error(full).Contains("test.blk"));
        Assert("Unexpected errors do not reveal stack traces or implementation details", !UserMessages.Error(new InvalidOperationException("System.Internal.DangerousMethod")).Contains("System.Internal"));
        var settings = Workspace.Create(Path.Combine(Path.GetTempPath(), "MessageFixture"), "genshin", [new("cn", Path.Combine(Path.GetTempPath(), "MessageFixture", "CN"))]);
        var checkedFiles = new CheckResult([new("cn", "1", ManifestVersion: "1", VerifiedFiles: 12,
            FailedFiles: ["a.blk", "b.blk", "c.blk", "d.blk"])], true);
        var noRecord = new CheckResult([new("cn", "", null, null, [])], false);
        static string Output(object result) => System.Text.Json.JsonSerializer.Serialize(result, Json.Options);
        Assert("CLI returns update statistics", Output(new UpdateResult("1", 2, 3, 4)) == Output(new
        {
            version = "1", shared_files = 2, shared_bytes = 3, saved_bytes = 4
        }));
        Assert("Missing manifests have null counts and no historical state", Output(noRecord) == Output(new
        {
            clients = new[] { new { region = "cn", version = "", manifest_version = (string?)null, verified_files = (int?)null, failed_files = Array.Empty<string>() } },
            pending_transaction = false
        }));
        Assert("CLI returns failures and pending transaction only", Output(checkedFiles) == Output(new
        {
            clients = new[] { new { region = "cn", version = "1", manifest_version = "1", verified_files = 12, failed_files = new[] { "a.blk", "b.blk", "c.blk", "d.blk" } } },
            pending_transaction = true
        }));
        Assert("CLI preserves disk accounting", Output(new UsageResult(2, 1, 4, 2, 1073741824)) == Output(new
        {
            files = 2, unique_files = 1, logical_bytes = 4, unique_bytes = 2, allocated_bytes = 1073741824, allocated_gib = 1
        }));
        Assert("CLI preserves cleanup bytes", Output(new ClearCacheResult(42)) == Output(new { removed_bytes = 42 }));
        string summary = string.Join('\n', ResultSummary.Format(settings, checkedFiles));
        Assert("File summaries report failures and repair guidance without raw JSON", summary.Contains("异常 4") && summary.Contains("修复异常文件") && !summary.Contains("verified_files") && !summary.Contains("internal_detail"));
        Assert("Pending updates remain visible in user summaries", summary.Contains("未完成的更新"));
        Assert("Long failure lists stay concise", summary.Contains("另有 1") && !summary.Contains("d.blk"));
        string missing = string.Join('\n', ResultSummary.Format(settings, noRecord));
        Assert("Missing file records explain the required first action", missing.Contains("先运行") && !missing.Contains("正常"));
        string usage = string.Join('\n', ResultSummary.Format(settings, new UsageResult(1, 1, 0, 0, 1073741824L)));
        Assert("Disk usage is shown as a readable deduplicated size", usage.Contains("GiB") && usage.Contains("去重") && !usage.Contains("allocated_bytes"));
        string shared = string.Join('\n', ResultSummary.Format(settings, new UpdateResult("1", 1, 1L << 30, 2L << 30)));
        Assert("Update summaries show only the shared size and file count", shared == "资源已就绪，共享 1.00 GiB（1 项）。");
        Assert("Usage omits backups and checks explain link repair", !usage.Contains("备份") && usage.Contains("缓存")
            && ResultSummary.Format(settings, new CheckResult([new("cn", "1", "1", 2, [])], false)).Any(x => x.Contains("共享关系") && x.Contains("检查并更新")));
        var unlinked = new ClearCacheResult(0) { RemovedItems = true };
        Assert("Zero-byte cleanup distinguishes unlinked names without changing CLI output",
            ResultSummary.Format(settings, unlinked).Single().Contains("未释放") && Output(unlinked) == Output(new ClearCacheResult(0)));
        Assert("Empty cache cleanup has a clear result", ResultSummary.Format(settings, new ClearCacheResult(0)).Single().Contains("没有可清理"));
    }
}
