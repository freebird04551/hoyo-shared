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
    [STAThread]
    public static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Startup += async (_, _) =>
        {
            try
            {
                await Run();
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
    internal static TextBlock Footer(Window w) => Descendants<TextBlock>(((DockPanel)w.Content).Children.OfType<Border>().Single(x => DockPanel.GetDock(x) == Dock.Bottom)).Single(x => x.Name == "StatusText");
    internal static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    static Task Rediscover(Window window)
    {
        var cancel = Button(window, "取消任务");
        Click(Button(window, "重新识别"));
        return Until(() => !cancel.IsEnabled);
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
    static void SavePreview(Window window, string path)
    {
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
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var floodReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateDiscovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? discoveryError = null;
        string root = Directory.CreateTempSubdirectory("HoYoSharedUiTests-").FullName;
        try
        {
            var first = Workspace.Create(Path.Combine(root, "First"), "genshin", [new("cn", Path.Combine(root, "A")), new("global", Path.Combine(root, "B"))]);
            var detected = first.Clients.ToDictionary(c => c.Id, c => c.Directory);
            int saves = 0, runs = 0, finds = 0, prompts = 0;
            bool discard = false;
            window = new MainWindow(first.Root)
            {
                SoftwareUpdateChecker = _ => Task.FromResult(SoftwareUpdates.CurrentVersion),
                ConfirmDiscard = _ => { prompts++; return discard; },
                DirectoryFinder = (_, _, _) => { finds++; return new(first.GameId, first.Root, null, detected, []); },
                SettingsSaver = (_, _, _, _) => { saves++; return first; },
                OperationExecutor = (_, _, _, _) => { runs++; return Task.FromResult<OperationResult>(new UpdateResult("mixed", 0, 0, 0)); }
            };
            ShowOffscreen(window);
            await Until(() => Footer(window).Text == "请设置目录");
            Assert("First setup explains the empty resource directory and volume requirement", Descendants<TextBlock>(Locations(window))
                .Any(t => t.IsVisible && t.Text.Contains("首次") && t.Text.Contains("空目录") && t.Text.Contains("同一 NTFS 分区")));
            foreach (var action in Enum.GetValues<ManagerAction>()) await window.Operate(action);
            Assert("All maintenance actions require an explicit first save", saves == 0 && runs == 0 && Footer(window).Text.Contains("保存目录"));
            Click(Button(window, "保存目录"));
            await Until(() => Footer(window).Text == "已保存");
            foreach (var (id, path) in detected)
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(path).FullName, "config.ini"),
                    "[General]\ngame_version=" + (id == "cn" ? "7.3.0" : "7.2.0"));
            var labels = Descendants<TextBlock>(window).Single(t => t.Name == "versions");
            await window.Operate(ManagerAction.Update);
            Assert("A mixed update refreshes both client versions without rediscovery", labels.Text == "官服 7.3.0 · 国际服 7.2.0" && saves == 1 && finds == 1);
            using (File.Open(Path.Combine(detected["global"], "config.ini"), FileMode.Open, FileAccess.Read, FileShare.None))
                await window.Operate(ManagerAction.Update);
            Assert("An unreadable version cannot turn a successful update into a failure",
                labels.Text == "官服 7.3.0 · 国际服 读取失败" && Footer(window).Text == "检查更新完成");
            var selection = Descendants<TabControl>(window).Single();
            var editor = Descendants<TextBox>(window).First(t => t.DataContext is ClientField);
            string original = editor.Text;
            editor.Text += "-edit";
            selection.SelectedValue = GameCatalog.Get("starrail");
            Assert("Declining a game switch keeps unsaved client input", prompts == 1 && finds == 1
                && Equals(selection.SelectedValue, first.Game) && editor.Text == original + "-edit");
            editor.Text = original;
            var resource = Descendants<TextBox>(window).Single(t => t.Name == "work");
            resource.Text += "-edit";
            await Rediscover(window);
            Assert("Declining rediscovery keeps the edited root", prompts == 2 && finds == 1 && resource.Text == first.Root + "-edit");
            discard = true;
            await Rediscover(window);
            await Rediscover(window);
            Assert("Accepted discard restores detected input without a second prompt", prompts == 3 && finds == 3 && resource.Text == first.Root);
            window.Close();
            var settings = Workspace.Create(root, "genshin", [new("global", Path.Combine(root, "Global")), new("cn", Path.Combine(root, "CN")), new("bili", Path.Combine(root, "Bili"))]);
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            await Task.Run(() => CheckOutputFiles(root));
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => Task.FromResult(SoftwareUpdates.CurrentVersion),
                ShowError = (_, message) => discoveryError = message,
                DirectoryFinder = (path, game, token) =>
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
                    }
                    return Discovery.Find(path, game, token);
                },
                OperationExecutor = async (_, action, report, token) =>
                {
                    requested = action; late = report;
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
            await Until(() => Footer(window).Text.Contains("就绪"));
            var contentScroll = Descendants<ScrollViewer>(window).Single(x => x.Content is Grid);
            Assert("Expanded setup, actions and the complete log fit when the screen permits", contentScroll.ScrollableHeight <= 1 || window.Height >= SystemParameters.WorkArea.Height - 33);
            var taskLog = Descendants<TextBox>(window).Single(x => x.IsReadOnly);
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            AssertActionRow(window);
            var tabs = Descendants<TabItem>(window).ToArray();
            var selectedTab = tabs.Single(tab => tab.IsSelected);
            var selectedTitle = Descendants<TextBlock>(selectedTab).Single();
            var gold = ((SolidColorBrush)window.FindResource("Accent")).Color;
            Assert("Selected game titles are gold without keyboard focus", ((SolidColorBrush)selectedTitle.Foreground).Color == gold);
            selectedTab.Focus();
            Assert("Selected game titles remain gold with keyboard focus", ((SolidColorBrush)selectedTitle.Foreground).Color == gold);
            Button(window, "保存目录").Focus();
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
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            double heightGrowth = window.ActualHeight - normalActualHeight;
            Assert($"Increasing window height expands the task log (window +{heightGrowth:0.#}, log +{taskLog.ActualHeight - normalLogHeight:0.#})", heightGrowth > 1 && taskLog.ActualHeight >= normalLogHeight + heightGrowth - 2);
            var logCard = Descendants<Border>(window).Single(x => x.Child is DockPanel panel && panel.Children.Contains(taskLog));
            var pageBody = (Grid)logCard.Parent;
            Assert("Task records fill the page down to its bottom edge", Math.Abs(logCard.TranslatePoint(new Point(0, logCard.ActualHeight), pageBody).Y - pageBody.ActualHeight) <= 1);
            window.Height = normalHeight;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert("Reducing window height restores the compact task log", Math.Abs(taskLog.ActualHeight - normalLogHeight) <= 2);
            Assert("Directory and task history retain scrolling without visible scrollbars", contentScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden && taskLog.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden);
            Assert("The interface has no game launch, uninstall or shortcut actions", !Descendants<Button>(window).Any(x => x.Content is string s && (s.StartsWith("启动") || s.Contains("卸载") || s.Contains("快捷方式"))));
            Assert("Maintenance, verification, usage and cache controls remain", Button(window, "检查并更新三服").IsEnabled && Button(window, "完整校验").IsEnabled && Button(window, "实际磁盘占用").IsEnabled && Button(window, "清理下载缓存").IsEnabled);
            Locations(window).IsExpanded = true; window.UpdateLayout();
            var header = Descendants<System.Windows.Controls.Primitives.ToggleButton>(Locations(window)).Single();
            var browse = Descendants<Button>(Locations(window)).Where(b => Equals(b.Content, "选择")).ToArray();
            string[] names = ["官服客户端", "国际服客户端", "B服客户端", "资源目录"];
            Assert("Directory editors and browse buttons announce their distinct targets", browse.Length == names.Length &&
                browse.Zip(names).All(pair => pair.First.Tag is TextBox box && UIElementAutomationPeer.CreatePeerForElement(box)?.GetName() == pair.Second
                    && UIElementAutomationPeer.CreatePeerForElement(pair.First)?.GetName() == "选择" + pair.Second));
            Control[] order = [header, .. browse.SelectMany(b => new Control[] { (TextBox)b.Tag, b }), Button(window, "重新识别")];
            var steps = order.Zip(order.Skip(1));
            Assert("Tab visits each directory before its browse button and Shift+Tab reverses the order", header.Focus()
                && steps.All(s => s.First.MoveFocus(new(FocusNavigationDirection.Next)) && s.Second.IsKeyboardFocused)
                && steps.Reverse().All(s => s.Second.MoveFocus(new(FocusNavigationDirection.Previous)) && s.First.IsKeyboardFocused));
            static TextBlock DirectoryTip(TextBox box)
            {
                var tip = (ToolTip)box.ToolTip;
                tip.PlacementTarget = box;
                return (TextBlock)tip.Content;
            }
            Assert("Every directory tooltip shows the current path", browse.Select(b => (TextBox)b.Tag)
                .All(box => box.Text.Length > 0 && DirectoryTip(box).Text == box.Text));
            var bili = Descendants<DockPanel>(window).Single(x => x.Children.OfType<TextBlock>().Any(t => t.Text == "B服客户端")).Children.OfType<TextBox>().Single();
            var pathTip = DirectoryTip(bili);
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
            Assert("Clearing a client restores the optional channel hint", DirectoryTip(bili).Text.Contains("留空"));
            bool rejected = false;
            try { await window.Operate(ManagerAction.Update); } catch (IOException e) when (e.Message.Contains("保存目录")) { rejected = true; }
            Assert("Unsaved directory changes cannot update the previous profile", rejected && requested == null);
            Json.Write(settings.Layout.ConfigFile, settings.Config with { Languages = ["ja-jp"] });
            Click(Button(window, "保存目录"));
            await Until(() => discoveryError != null);
            var newer = Workspace.Load(root);
            Assert("A stale page cannot drop clients or overwrite another window's language changes",
                discoveryError!.Contains("重新识别") && newer.Config.Languages.SequenceEqual(["ja-jp"])
                && newer.Clients.Count == 3 && bili.Text.Length == 0);
            discoveryError = null;
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            bili.Text = settings.ClientDirectory("bili"); Locations(window).IsExpanded = false;
            Click(Button(window, "检查并更新三服"));
            await Until(() => Footer(window).Text.Contains("核对官服"));
            Assert("Maintenance remains busy while work is pending", Button(window, "取消任务").IsEnabled && !Button(window, "检查并更新三服").IsEnabled);
            Assert("Game maintenance retains its disabled control appearance", ChromeOpacity(Button(window, "保存目录")) == 0.38 && ChromeOpacity(bili) == 0.45);
            Assert("Running tasks block other game pages without disabling cancellation", Descendants<TabItem>(window).Where(x => !x.IsSelected).All(x => !x.IsEnabled) && Button(window, "取消任务").IsEnabled);
            string detail = "完整校验国际服：2560/3052 文件 · 89.81/146.97 GiB（61.1%） · 处理 3169.4 MiB/s · 约剩 19 秒 · " + new string('a', 150) + ".blk";
            late!(detail);
            await Until(() => Footer(window).Text.Contains("已等待"));
            Assert("Long progress keeps waiting time and stage visible with the full file in the tooltip",
                Footer(window).Text.StartsWith("已等待") && Footer(window).Text.Contains("完整校验国际服：2560/3052")
                && !Footer(window).Text.Contains("aaaa") && Footer(window).ToolTip is TextBlock tipText && tipText.Text == detail);
            gate.SetResult();
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Completion clears the processing footer and leaves the manager open", Footer(window).Text == "检查更新完成" && window.IsVisible);
            string completion = Footer(window).Text;
            late!("stale progress"); await Task.Delay(100);
            Assert("Old progress cannot overwrite completion", Footer(window).Text == completion && Footer(window).ToolTip == null);
            Assert("Update results stay in the log while file progress does not", taskLog.Text.Contains("共享 1.00 GiB") && !taskLog.Text.Contains("核对官服"));
            mode = "timeout";
            bool networkTimeout = false;
            try { await window.Operate(ManagerAction.Check); } catch (OperationCanceledException) { networkTimeout = true; }
            Assert("Network timeout is not presented as user cancellation", networkTimeout && Footer(window).Text.Contains("操作失败") && !Button(window, "取消任务").IsEnabled);
            mode = "normal";
            await window.Operate(ManagerAction.Usage);
            Assert("Disk usage remains callable independently", requested == ManagerAction.Usage && Footer(window).Text == "统计占用完成");
            await window.Operate(ManagerAction.ClearCache);
            Assert("Cache cleanup remains callable independently", requested == ManagerAction.ClearCache && Footer(window).Text == "清理缓存完成");
            await window.Operate(ManagerAction.Verify);
            Assert("Full verification remains callable independently", requested == ManagerAction.Verify && Footer(window).Text.Contains("完整校验通过"));
            ClientCheck bad = new("cn", "1", "1", 10, ["a.blk", "b.blk"]), missing = new("global", "1", null, null, []);
            check = new([bad], false);
            await window.Operate(ManagerAction.Check);
            Assert("Local check shows the failure count in the footer", Footer(window).Text.Contains("异常 2"));
            check = new([missing], false);
            await window.Operate(ManagerAction.Verify);
            Assert("Missing records never look like successful verification", Footer(window).Text.Contains("无法完整校验"));
            check = new([bad, missing], true);
            await window.Operate(ManagerAction.Check);
            Assert("Mixed results prioritize recovery without hiding incomplete checks or failures",
                Footer(window).Text.StartsWith("有未完成的更新") && Footer(window).Text.Contains("无法完整校验")
                && Footer(window).Text.Contains("异常 2") && taskLog.Text.Contains("需修复：b.blk"));
            mode = "flood";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Click(Button(window, "检查并更新三服"));
            await floodReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool input = false;
            await window.Dispatcher.InvokeAsync(() => input = true, System.Windows.Threading.DispatcherPriority.Input);
            await Until(() => Footer(window).Text.Contains("30000/30000"));
            string log = taskLog.Text;
            Assert("Thirty thousand messages do not starve UI input", input && watch.Elapsed < TimeSpan.FromSeconds(10));
            Assert("Visible logs stay bounded", log.Length <= PageLog.CharacterLimit && log.Split('\n').Length <= PageLog.LineLimit + 1);
            Assert("Progress bursts do not fill the task log or discard completed summaries", !log.Contains("整理共享资源") && log.Contains("实际占用：1.00 GiB"));
            Click(Button(window, "取消任务"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Cancellation remains responsive after a message burst", Footer(window).Text == "已取消");
            completion = Footer(window).Text; late!("late after cancellation"); await Task.Delay(100);
            Assert("Late progress cannot overwrite cancellation", Footer(window).Text == completion);
            var buffer = new ProgressBuffer();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() => { for (int i = 0; i < 5000; i++) buffer.Report($"worker {worker}: {i}"); })));
            var drained = buffer.Drain(true); buffer.Report("late");
            Assert("Concurrent progress keeps the latest report and rejects messages after completion", drained?.Summary.EndsWith(": 4999") == true && buffer.Drain() == null);
            var oversized = new ProgressBuffer();
            for (int i = 0; i < 1000; i++) oversized.Report(i + new string('x', 5000));
            Assert("Oversized progress messages have bounded layout cost",
                oversized.Drain(true) is { Summary.Length: <= 141, Detail.Length: <= 4097 });
            var picker = Descendants<TabControl>(window).Single();
            Assert("The game library remains available", picker.Items.Count == GameCatalog.All.Count);
            Locations(window).IsExpanded = true;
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
            var saveButton = Button(window, "保存目录");
            var updateButton = Button(window, "检查并更新三服");
            var otherTab = Descendants<TabItem>(picker).Single(tab => System.Windows.Automation.AutomationProperties.GetName(tab) == GameCatalog.Get("zzz").Name);
            var appearance = new Control[] { saveButton, updateButton, bili, otherTab }.ToDictionary(control => control, ChromeOpacity);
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
            Assert("The directory card names the game being loaded", Descendants<Expander>(window).Single().Header.ToString() == "正在切换至崩坏3…");
            Assert("Rendered buttons, fields and tabs do not darken while loading", normalPixels.All(pair => RenderPixels(pair.Key).SequenceEqual(pair.Value)));
            if (Environment.GetEnvironmentVariable("HOYO_SHARED_LOADING_PREVIEW") is { Length: > 0 } loadingPreview)
                SavePreview(window, loadingPreview);
            Assert("Tab loading still disables maintenance, directory edits and repeat switching", !saveButton.IsEnabled && !updateButton.IsEnabled && !bili.IsEnabled
                && Descendants<TabItem>(picker).Where(tab => !tab.IsSelected).All(tab => !tab.IsEnabled) && Button(window, "取消任务").IsEnabled);
            Click(saveButton);
            await window.Operate(ManagerAction.Usage);
            Assert("Reentrant save and maintenance requests cannot run during a tab load", requested == previousRequest && File.ReadAllText(settings.Layout.ConfigFile) == savedSettings);
            Assert("Pending game discovery retains the previous fields and task records", window.IsAncestorOf(bili) && bili.Text == settings.ClientDirectory("bili") && taskLog.Text.Contains("实际占用：1.00 GiB"));
            Assert("Changing selection keeps the page mounted and visible", contentScroll.IsVisible && ReferenceEquals(pageParent, VisualTreeHelper.GetParent(contentScroll)) && hiddenTransitions == 0);
            Click(Button(window, "取消任务"));
            await Until(() => Descendants<TabItem>(picker).All(x => x.IsEnabled) && ((GameDefinition)picker.SelectedValue).Id == "genshin");
            Assert("Cancelling game discovery restores selection and preserves the current page", Locations(window).IsVisible && window.IsAncestorOf(bili)
                && taskLog.Text.Contains("实际占用：1.00 GiB") && ReferenceEquals(pageParent, VisualTreeHelper.GetParent(contentScroll)) && hiddenTransitions == 0);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert("Cancelled tab loads restore enabled controls and the idle cancel appearance", NormalOpacity()
                && saveButton.IsEnabled && bili.IsEnabled && ChromeOpacity(Button(window, "取消任务")) == 0.38);
            picker.SelectedValue = GameCatalog.Get("starrail");
            await lateDiscovery.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click(Button(window, "取消任务"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("A late discovery result cannot replace the page after cancellation",
                Equals(picker.SelectedValue, settings.Game) && window.IsAncestorOf(bili) && Footer(window).Text == "已取消");
            discoveryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            picker.SelectedValue = GameCatalog.Get("honkai3");
            await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            discoveryContinue.SetResult();
            await Until(() => Descendants<TabItem>(picker).All(x => x.IsEnabled));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.SizeChanged -= countResize;
            Assert("Completed game switches keep the same visible content host", ReferenceEquals(pageParent, VisualTreeHelper.GetParent(contentScroll)) && hiddenTransitions == 0);
            Assert("Completed tab loads leave new fields and actions at full opacity", ChromeOpacity(saveButton) == 1 && saveButton.IsEnabled
                && Descendants<TextBox>(Locations(window)).All(field => field.IsEnabled && ChromeOpacity(field) == 1) && ChromeOpacity(Button(window, "取消任务")) == 0.38);
            Assert($"Game switches fit the native window without repeated resizing ({resizeTransitions} changes)", resizeTransitions <= 2);
            Assert("Longer client lists grow the window or scroll within the available screen", contentScroll.ScrollableHeight <= 1 || window.Height >= SystemParameters.WorkArea.Height - 33);
            double longerPageHeight = window.Height;
            Locations(window).IsExpanded = true; window.UpdateLayout();
            Assert("Changing games rebuilds the regional directory fields", Descendants<TextBlock>(window).Any(x => x.Text == "日服客户端") && !Descendants<TextBlock>(window).Any(x => x.Text == "B服客户端"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AssertActionRow(window);
            window.Height = window.MinHeight;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            var directoryCard = (Border)Locations(window).Parent;
            Assert("Long directory cards retain their full natural height without an internal scrolling crop", directoryCard.Parent is Grid && directoryCard.ActualHeight >= directoryCard.DesiredSize.Height - 1 && double.IsPositiveInfinity(contentScroll.MaxHeight));
            Assert("Short windows point to offscreen actions", Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text.Contains("向下滚动")));
            contentScroll.ScrollToEnd(); window.UpdateLayout();
            Assert("Scrolling to the actions clears the downward hint", !Descendants<TextBlock>(window).Any(t => t.IsVisible && t.Text.Contains("向下滚动")));
            var logPosition = logCard.TranslatePoint(new Point(0, logCard.ActualHeight), (UIElement)window.Content);
            var footerPosition = Footer(window).TranslatePoint(new Point(0, 0), (UIElement)window.Content);
            Assert("Short windows scroll the whole page to show complete task records", contentScroll.ScrollableHeight > 0 && Math.Abs(contentScroll.VerticalOffset - contentScroll.ScrollableHeight) <= 1 && logPosition.Y < footerPosition.Y);
            window.Height = longerPageHeight;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            if (Environment.GetEnvironmentVariable("HOYO_SHARED_LONG_PAGE_PREVIEW") is { Length: > 0 } longPreview)
            {
                contentScroll.ScrollToTop();
                SavePreview(window, longPreview);
            }
            Assert("Game pages keep their logs separate", !taskLog.Text.Contains("实际占用：1.00 GiB"));
            picker.SelectedValue = GameCatalog.Get("genshin");
            await Until(() => Descendants<TabItem>(picker).All(x => x.IsEnabled) && Footer(window).Text.Contains("就绪"));
            Assert($"Returning to a shorter game page shrinks excess height ({window.Height:0.#} vs {longerPageHeight:0.#}, scroll {contentScroll.ScrollableHeight:0.#})", window.Height < longerPageHeight || contentScroll.ScrollableHeight > 1);
            Assert("Returning to a game restores its completed results", taskLog.Text.Contains("实际占用：1.00 GiB"));
            double expandedHeight = window.Height;
            Locations(window).IsExpanded = false;
            await Until(() => window.Height < expandedHeight || expandedHeight <= window.MinHeight + 1);
            Assert("Collapsing settings reclaims the empty window area", window.Height < expandedHeight || expandedHeight <= window.MinHeight + 1);
            Locations(window).IsExpanded = true;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Assert("Expanding settings restores space for actions and the complete log", contentScroll.ScrollableHeight <= 1 || window.Height >= SystemParameters.WorkArea.Height - 33);
            if (Environment.GetEnvironmentVariable("HOYO_SHARED_PREVIEW") is { Length: > 0 } preview)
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
                Descendants<TextBlock>(window).Single(x => x.FontSize == 11 && x.Text.Contains("官服") && x.Text.Contains("国际服")).Text = "官服 7.2.0 · 国际服 7.2.0 · B服 7.2.0";
                taskLog.Text = "";
                SavePreview(window, preview);
            }
            window.Close();
            Directory.CreateDirectory(settings.Layout.Patches);
            File.WriteAllText(settings.Layout.TransactionFile, "untouched");
            var release = new TaskCompletionSource<Version>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var saveGate = new ManualResetEventSlim();
            int uiThread = Environment.CurrentManagedThreadId, saveThread = uiThread;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => release.Task,
                SettingsSaver = (_, _, _, _) => { saveThread = Environment.CurrentManagedThreadId; entered.SetResult(); saveGate.Wait(); return Workspace.Load(root); },
                OperationExecutor = (_, action, _, _) => Task.FromResult<OperationResult>(action == ManagerAction.Update
                    ? new UpdateResult("1", 0, 0, 0) : clean with { PendingTransaction = true })
            };
            ShowOffscreen(window);
            await Until(() => !Button(window, "取消任务").IsEnabled && !Button(window, "检查软件更新").IsEnabled);
            var warning = Descendants<TextBlock>(window).Single(t => t.Name == "recovery");
            Assert("Recovery markers prevent readiness on startup", warning.IsVisible && Footer(window).Text != "就绪");
            await window.Operate(ManagerAction.Check);
            release.SetResult(new Version(99, 0, 0));
            await Until(() => Button(window, "前往 GitHub").IsVisible);
            Assert("A late software notification preserves recovery guidance even when all files match",
                warning.Text.Contains("检查并更新") && Footer(window).Text.Contains("未完成的更新")
                && Button(window, "检查软件更新").ToolTip is string tip && !tip.Contains("下载替换")
                && File.ReadAllText(settings.Layout.TransactionFile) == "untouched");
            File.Delete(settings.Layout.TransactionFile);
            foreach (string name in new[] { "journal.json", "journal.finished", "journal.records", "1.undo", "1.pending" })
            {
                string path = Path.Combine(settings.Layout.Patches, name);
                File.WriteAllText(path, "untouched");
                await Rediscover(window);
                Assert("Rediscovery warns without altering " + name, warning.IsVisible && warning.Text.Contains("未完成的更新")
                    && Footer(window).Text != "就绪" && File.ReadAllText(path) == "untouched");
                File.Delete(path);
            }
            Directory.CreateDirectory(settings.Layout.TransactionFile);
            await Rediscover(window);
            Assert("Invalid recovery paths cannot imply readiness", warning.IsVisible && warning.Text.Contains("无法确认"));
            Directory.Delete(settings.Layout.TransactionFile);
            await window.Operate(ManagerAction.Update);
            Assert("Successful recovery removes the warning", !warning.IsVisible && Footer(window).Text == "检查更新完成");
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            await Rediscover(window);
            Assert("Rediscovery after recovery restores readiness", Footer(window).Text == "就绪");
            Click(Button(window, "保存目录"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            input = false; await window.Dispatcher.InvokeAsync(() => input = true, System.Windows.Threading.DispatcherPriority.Input);
            Assert("Configuration I/O stays off the UI thread", input && saveThread != uiThread);
            await Until(() => Footer(window).Text.Contains("已等待"));
            Assert("Silent steps show elapsed waiting rather than fake progress", !Footer(window).Text.Contains("100%"));
            window.Close(); Assert("Closing waits for atomic configuration writes", !closed); saveGate.Set();
            await Until(() => closed); Assert("The window closes automatically after safe completion", closed);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            closed = false;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => Task.FromResult(SoftwareUpdates.CurrentVersion),
                OperationExecutor = async (_, _, _, token) => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); throw new InvalidOperationException(); }
            };
            window.Closed += (_, _) => closed = true;
            ShowOffscreen(window); await Until(() => Footer(window).Text.Contains("就绪"));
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
        Assert("CLI reports the exact missing file during verification", CheckAndVerify(2) &&
            Json.Read<CheckResult>(output)!.Clients.Single().FailedFiles.SequenceEqual([asset.Name]));
        Directory.CreateDirectory(Path.Combine(client, cn.DataDirectory));
        File.WriteAllText(Path.Combine(client, asset.Name), "data");
        Assert("CLI reports a clean verification only after reading both files", CheckAndVerify(0) &&
            Json.Read<CheckResult>(output)!.Clients.Single() is { ManifestVersion: "1.0", VerifiedFiles: 2, FailedFiles.Count: 0 });

        string id = Guid.NewGuid().ToString("N"), stage = Directory.CreateDirectory(layout.Stage("cn")).FullName;
        var item = new SwitchItem("cn", client, stage, layout.Backup(id, "cn"), true)
            { OriginalId = Native.Stat(client).Id, StageId = Native.Stat(stage).Id };
        Json.Write(layout.TransactionFile, new Transaction(id, "building", [item]));
        Assert("A pending update prevents a clean exit even with intact files", CheckAndVerify(3) &&
            Json.Read<CheckResult>(output)!.PendingTransaction);
        File.Delete(layout.TransactionFile);
        File.WriteAllText(Path.Combine(client, asset.Name), "edit");
        Assert("Same-size corruption is a verification failure", CheckAndVerify(2));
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
        Assert("Empty cache cleanup has a clear result", ResultSummary.Format(settings, new ClearCacheResult(0)).Single().Contains("没有可清理"));
    }
}
