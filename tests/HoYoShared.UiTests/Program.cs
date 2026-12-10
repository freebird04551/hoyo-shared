using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

    static IEnumerable<T> Descendants<T>(DependencyObject element) where T : DependencyObject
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
    static Button Button(Window w, string text) => Descendants<Button>(w).Single(b => Equals(b.Content, text));
    static Expander Locations(Window w) => Descendants<Expander>(w).Single(x => Equals(x.Header, "安装位置与工作目录"));
    static TextBlock Footer(Window w) => ((Border)((DockPanel)w.Content).Children[1]).Child as TextBlock ?? throw new Exception("Missing footer");
    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!ready())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("UI did not reach expected state");
            await Task.Delay(15);
        }
    }
    static void Assert(string name, bool ok)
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
        catch (ArgumentException) { Assert(name, true); return; }
        throw new Exception(name);
    }
    static async Task Run()
    {
        Assert("No arguments opens the manager", !AppOptions.Parse([]).IsConsole);
        var values = AppOptions.Parse(["--root", "check", "--output", "update", "usage"]);
        Assert("Option values are never mistaken for commands", values.Root == "check" && values.Output == "update" && values.Action == "usage" && values.IsConsole);
        Assert("Launch commands retain their progress window", !AppOptions.Parse(["launch-cn"]).IsConsole);
        Assert("Bili launch uses the same progress entry", !AppOptions.Parse(["launch-bili"]).IsConsole);
        Assert("Game selection is explicit in CLI detection", AppOptions.Parse(["--game", "starrail", "--detect"]).Game == "starrail");
        Assert("Detection is a console operation", AppOptions.Parse(["--detect"]).IsConsole);
        RejectArguments("Unknown operation is rejected", "not-a-command");
        RejectArguments("Unknown game identifiers are rejected", "--game", "unknown-game", "--detect");
        RejectArguments("Removed demo entry is rejected", "--demo");
        RejectArguments("Missing option value is rejected", "--root");
        RejectArguments("Repeated options are rejected", "--root", "one", "--root", "two");
        RejectArguments("Conflicting operations are rejected", "check", "update");
        RejectArguments("Detection cannot silently replace an operation", "--detect", "update");
        RejectArguments("GUI cannot silently ignore output option", "--output", "ignored.json");
        string root = Path.Combine(Path.GetTempPath(), "HoYoSharedUiTests-" + Guid.NewGuid().ToString("N"));
        var settings = Settings.Create(root, Path.Combine(root, "Global"), Path.Combine(root, "CN"));
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings);
        MainWindow? window = null;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<string>? lateProgress = null;
        string mode = "launch";
        var floodProduced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var originalError = Console.Error;
            using (var errorOutput = new StringWriter())
            {
                try
                {
                    Console.SetError(errorOutput);
                    int code = CommandLine.Error(new IOException("original failure"), root);
                    Assert("Unwritable result file preserves the original error", code == 1 && errorOutput.ToString().Contains("original failure") && errorOutput.ToString().Contains("无法写入结果文件"));
                }
                finally { Console.SetError(originalError); }
            }
            window = new MainWindow(root)
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                OperationExecutor = async (_, action, report, token) =>
                {
                    lateProgress = report;
                    report("两服已就绪：测试版本，共用资源检查完成。");
                    if (mode == "launch")
                    {
                        report("资源已就绪，正在启动官服；如有 Windows 权限提示，请确认。");
                        await gate.Task.WaitAsync(token);
                        report("官服启动请求已提交。");
                    }
                    else if (mode == "cancel")
                        await Task.Delay(Timeout.Infinite, token);
                    else if (mode == "flood")
                    {
                        for (int i = 1; i <= 30000; i++)
                            report($"准备国际服 {i}/30000：StarRail_Data/StreamingAssets/large-resource-{i}.block");
                        floodProduced.SetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
                }
            };
            window.Show();
            await Until(() => Footer(window).Text.Contains("已连接工作目录"));
            var locations = Locations(window);
            locations.IsExpanded = true;
            window.UpdateLayout();
            Assert("Existing profile loads", Descendants<TextBox>(window).Any(t => t.Text == settings.CnDir));
            var biliField = Descendants<DockPanel>(window).Single(p => p.Children.OfType<TextBlock>().Any(t => t.Text == "B服客户端")).Children.OfType<TextBox>().Single();
            biliField.Text = Path.Combine(root, "Bili");
            bool unsavedRejected = false;
            try { await window.Operate("update"); }
            catch (IOException e) when (e.Message.Contains("使用这些目录")) { unsavedRejected = true; }
            Assert("Unsaved Bili addition cannot update the old client profile", unsavedRejected && lateProgress == null && !Button(window, "取消任务").IsEnabled);
            biliField.Text = "";
            locations.IsExpanded = false;
            Click(Button(window, "启动官服"));
            await Until(() => lateProgress != null);
            await Until(() => Footer(window).Text.Contains("正在启动官服"));
            Assert("Pending OS launch is labelled explicitly", Footer(window).Text.Contains("正在启动官服"));
            Assert("Launch remains busy until request returns", Button(window, "取消任务").IsEnabled && !Button(window, "检查并更新两服").IsEnabled);
            gate.SetResult();
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Launch completion clears busy state", Footer(window).Text.Contains("官服启动请求已提交") && Button(window, "启动官服").IsEnabled);
            string completed = Footer(window).Text;
            lateProgress!("过期的进度消息");
            await Task.Delay(80);
            Assert("Late progress cannot overwrite completion", Footer(window).Text == completed);

            mode = "update";
            Click(Button(window, "检查并更新两服"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Update-only completion clears processing label", Footer(window).Text.Contains("检查完成") && Footer(window).Text.Contains("两服资源已就绪"));

            mode = "flood";
            var floodedAt = System.Diagnostics.Stopwatch.StartNew();
            Click(Button(window, "检查并更新两服"));
            await floodProduced.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool inputRan = false;
            await window.Dispatcher.InvokeAsync(() => inputRan = true, System.Windows.Threading.DispatcherPriority.Input).Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => Footer(window).Text.Contains("30000/30000"));
            Assert("Thirty thousand file reports cannot starve UI input or leave an obsolete footer", inputRan && floodedAt.Elapsed < TimeSpan.FromSeconds(10));
            string visibleLog = Descendants<TextBox>(window).Single(x => x.IsReadOnly).Text;
            Assert("Progress floods retain bounded log lines and characters", visibleLog.Split('\n').Length <= ProgressBuffer.Capacity + 1 && visibleLog.Length <= ProgressBuffer.CharacterLimit);
            Click(Button(window, "取消任务"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Cancellation remains usable after a large progress burst", Footer(window).Text == "任务已取消");

            var buffered = new ProgressBuffer();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() => { for (int i = 0; i < 5000; i++) buffered.Report($"worker {worker}: {i}"); })));
            var drained = buffered.Drain(true);
            buffered.Report("late report after completion");
            Assert("Concurrent reporting stays bounded and finished buffers reject late callbacks", drained.Lines.Length == ProgressBuffer.Capacity && drained.Lines[^1].EndsWith(drained.Latest!) && buffered.Drain().Lines.Length == 0);
            var oversized = new ProgressBuffer();
            for (int i = 0; i < 1000; i++) oversized.Report(i + new string('x', 5000));
            var bounded = oversized.Drain(true);
            Assert("Oversized messages cannot turn the bounded log into a huge layout", string.Join(Environment.NewLine, bounded.Lines).Length <= ProgressBuffer.CharacterLimit && bounded.Latest!.Length < 1100);

            mode = "cancel";
            var previousProgress = lateProgress;
            Click(Button(window, "检查并更新两服"));
            await Until(() => Button(window, "取消任务").IsEnabled);
            previousProgress!("前一次任务迟到的消息");
            await Task.Delay(80);
            Assert("Previous operation cannot overwrite current progress", !Footer(window).Text.Contains("前一次任务"));
            Click(Button(window, "取消任务"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Cancellation clears busy state", Footer(window).Text == "任务已取消" && Button(window, "检查并更新两服").IsEnabled);
            lateProgress!("取消后到达的过期消息");
            await Task.Delay(80);
            Assert("Late progress cannot overwrite cancellation", Footer(window).Text == "任务已取消");

            window.Close();
            var launchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool closed = false;
            window = new MainWindow(root, "launch-global")
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                OperationExecutor = async (_, action, report, token) =>
                {
                    report("资源已就绪，正在启动国际服；如有 Windows 权限提示，请确认。");
                    await launchGate.Task.WaitAsync(token);
                    report("国际服启动请求已提交。");
                }
            };
            window.Closed += (_, _) => closed = true;
            window.Show();
            await Until(() => Footer(window).Text.Contains("正在启动国际服"));
            Assert("Desktop entry shows launch stage after resource check", !closed && Button(window, "取消任务").IsEnabled);
            launchGate.SetResult();
            await Until(() => closed);
            Assert("Desktop entry closes after submitting launch", Footer(window).Text == "国际服启动请求已提交");
            var three = settings with { BiliDir = Path.Combine(root, "Bili") };
            string launcher = Path.Combine(root, "Launcher", "launcher.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
            File.WriteAllText(launcher, "UI test fixture; never execute");
            File.WriteAllText(Path.Combine(root, "Launcher", "config.ini"), "[hyp]\nchannel=1\ncps=gw_PC\n");
            three = three with { CnLauncher = launcher };
            Directory.CreateDirectory(three.BiliDir);
            File.WriteAllText(Path.Combine(three.BiliDir, "config.ini"), "[General]\nchannel=14\ngame_version=\n");
            Json.Write(Path.Combine(three.DataDir, "settings.json"), three);
            string? requested = null;
            bool officialOpened = false;
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000,
                OperationExecutor = (_, action, report, token) => { requested = action; report("三服已就绪"); return Task.CompletedTask; },
                UninstallFactory = current => new(current) { IdleCheck = () => { }, ProcessLauncher = info => officialOpened = info.FileName == launcher && info.Arguments == "" },
                ConfirmResume = _ => true
            };
            window.Show();
            await Until(() => Footer(window).Text.Contains("已连接工作目录"));
            Assert("Configured Bili client exposes a third launch action", Button(window, "启动B服").IsEnabled && Button(window, "检查并更新三服").IsEnabled);
            Locations(window).IsExpanded = true;
            window.UpdateLayout();
            biliField = Descendants<TextBox>(window).Single(t => t.Text == three.BiliDir);
            biliField.Text = "";
            unsavedRejected = false;
            try { await window.Operate("launch-bili"); }
            catch (IOException e) when (e.Message.Contains("使用这些目录")) { unsavedRejected = true; }
            Assert("Unsaved Bili removal cannot launch the old client", unsavedRejected && requested == null && !Button(window, "取消任务").IsEnabled);
            biliField.Text = three.BiliDir;
            Locations(window).IsExpanded = false;
            Click(Button(window, "启动B服"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Bili launch reports its own completion", requested == "launch-bili" && Footer(window).Text == "B服启动请求已提交");
            Click(Button(window, "检查并更新三服"));
            await Until(() => !Button(window, "取消任务").IsEnabled);
            Assert("Three-client update completion names all clients", Footer(window).Text == "检查完成 · 三服资源已就绪");
            string desktop = Path.Combine(root, "Desktop");
            Directory.CreateDirectory(desktop);
            string manager = Path.Combine(root, "HoYoShared.exe"), biliIcon = Path.Combine(root, "bili-launcher.exe");
            File.WriteAllText(manager, "shortcut target fixture");
            File.WriteAllText(biliIcon, "shortcut icon fixture");
            DesktopShortcuts.Save(three with { BiliLauncher = biliIcon }, manager, desktop);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            try
            {
                foreach (var spec in new[] { ("原神（官服）", "cn", Path.Combine(three.CnDir, "YuanShen.exe")), ("原神（B服）", "bili", biliIcon), ("Genshin Impact", "global", Path.Combine(three.GlobalDir, "GenshinImpact.exe")) })
                {
                    dynamic shortcut = shell.CreateShortcut(Path.Combine(desktop, spec.Item1 + ".lnk"));
                    try { Assert(spec.Item2 + " shortcut retains correct game, channel and icon", (string)shortcut.TargetPath == manager && (string)shortcut.Arguments == "--root \"" + root + "\" --game genshin launch-" + spec.Item2 && (string)shortcut.IconLocation == spec.Item3 + ",0"); }
                    finally { Marshal.FinalReleaseComObject(shortcut); }
                }
            }
            finally { Marshal.FinalReleaseComObject(shell); }
            var maintenance = Descendants<Expander>(window).Single(x => Equals(x.Header, "官方卸载"));
            maintenance.IsExpanded = true;
            window.UpdateLayout();
            var clientPicker = Descendants<ComboBox>(window).Single(x => x.DisplayMemberPath == "Label");
            clientPicker.SelectedIndex = 1; // legacy profile order: global, cn, bili
            await window.ManageUninstall("begin");
            Assert("Official uninstall pauses only the selected client and opens its launcher", officialOpened && !Button(window, "启动官服").IsEnabled && Button(window, "启动国际服").IsEnabled && Footer(window).Text.Contains("自动修复已暂停"));
            Assert("Pending uninstall exposes restart and completion controls", Button(window, "重新打开官方启动器").IsEnabled && Button(window, "卸载已完成").IsEnabled && !Button(window, "取消任务").IsEnabled);
            await window.ManageUninstall("complete");
            Assert("Official completion keeps the target stopped while other clients remain available", Footer(window).Text.Contains("已停止管理") && !Button(window, "启动官服").IsEnabled && !Button(window, "卸载已完成").IsEnabled);
            window.Close();
            requested = null;
            window = new MainWindow(root, "launch-cn")
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000,
                OperationExecutor = (_, action, _, _) => { requested = action; return Task.CompletedTask; },
                ConfirmResume = _ => true
            };
            window.Show();
            await Until(() => Footer(window).Text.Contains("此客户端已暂停或停止管理"));
            Assert("A stopped desktop game entry opens recovery instead of downloading", requested == null && window.IsVisible && !Button(window, "启动官服").IsEnabled && Descendants<Expander>(window).Single(x => Equals(x.Header, "官方卸载")).IsExpanded);
            await window.ManageUninstall("resume");
            Assert("Explicit resume re-enables the correct client without starting an update", requested == null && Button(window, "启动官服").IsEnabled && Footer(window).Text.Contains("已恢复管理"));
            var picker = Descendants<ComboBox>(window).Single(x => x.DisplayMemberPath == "Name");
            Assert("Library lists every configured game under the new brand", picker.Items.Count == GameCatalog.All.Count && window.Title == "HoYo Shared · 米游资源管理器");
            picker.SelectedItem = GameCatalog.Get("honkai3");
            await Until(() => picker.IsEnabled);
            Assert("Switching games rebuilds regional clients without stale Bili controls", Descendants<Button>(window).Any(x => Equals(x.Content, "启动日服")) && !Descendants<Button>(window).Any(x => Equals(x.Content, "启动B服")));
            picker.SelectedItem = GameCatalog.Get("genshin");
            await Until(() => picker.IsEnabled && Footer(window).Text.Contains("已连接工作目录"));
            Assert("Returning to Genshin reloads the existing three-client workspace", Button(window, "启动B服").IsEnabled && Button(window, "检查并更新三服").IsEnabled);
            if (Environment.GetEnvironmentVariable("GENSHIN_SHARED_PREVIEW") is { Length: > 0 } preview)
            {
                Descendants<Expander>(window).Single(x => Equals(x.Header, "官方卸载")).IsExpanded = false;
                Descendants<TextBox>(window).Single(t => t.IsReadOnly).Text = "已识别官服、国际服与 B服配置。共用静态资源，登录组件独立。";
                window.UpdateLayout();
                var visual = (FrameworkElement)window.Content;
                var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var image = File.Create(Path.GetFullPath(preview));
                encoder.Save(image);
            }
            window.Close();
            string singleRoot = Path.Combine(root, "SingleWorkspace");
            var single = Settings.Create(singleRoot, "starrail", [new("cn", Path.Combine(singleRoot, "CN"), launcher)]);
            Json.Write(Path.Combine(single.DataDir, "settings.json"), single);
            var singleService = new OfficialUninstall(single) { IdleCheck = () => { }, ProcessLauncher = _ => { } };
            var pending = singleService.Begin("cn");
            singleService.Complete("cn", pending.Management.Entries[0].Session);
            window = new MainWindow(singleRoot) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, ConfirmResume = _ => true };
            window.Show();
            await Until(() => Footer(window).Text.Contains("已连接工作目录"));
            window.UpdateLayout();
            Assert("Stopping every client leaves the workspace and recovery controls usable", !Button(window, "暂无管理客户端").IsEnabled && !Button(window, "启动官服").IsEnabled && Button(window, "取消卸载／恢复管理").IsEnabled);
            await window.ManageUninstall("resume");
            Assert("Last-client restore returns normal update controls", Button(window, "检查并更新客户端").IsEnabled && Button(window, "启动官服").IsEnabled);
            window.Close();
            var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var saveGate = new ManualResetEventSlim();
            int uiThread = Environment.CurrentManagedThreadId, saverThread = uiThread;
            bool maintenanceClosed = false;
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000,
                SettingsSaver = (_, _, _, _) => { saverThread = Environment.CurrentManagedThreadId; saveEntered.SetResult(); saveGate.Wait(); return Settings.Load(root); }
            };
            window.Closed += (_, _) => maintenanceClosed = true;
            window.Show();
            await Until(() => Footer(window).Text.Contains("已连接工作目录"));
            Locations(window).IsExpanded = true; window.UpdateLayout();
            Click(Button(window, "使用这些目录"));
            await saveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool saveInput = false;
            await window.Dispatcher.InvokeAsync(() => saveInput = true, System.Windows.Threading.DispatcherPriority.Input);
            Assert("Saving and validating paths never blocks UI input", saverThread != uiThread && saveInput && Button(window, "取消任务").IsEnabled);
            await Until(() => Footer(window).Text.Contains("等待当前步骤响应"));
            Assert("A long step with no new message shows an honest elapsed wait", Footer(window).Text.Contains("保存目录配置") && !Footer(window).Text.Contains("100%"));
            window.Close();
            Assert("Closing during an atomic configuration save waits for safe completion", !maintenanceClosed);
            saveGate.Set();
            await Until(() => maintenanceClosed);
            Assert("The window closes automatically after the pending save finishes", maintenanceClosed);

            var shortcutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool shortcutSta = false;
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000,
                ShortcutCreator = (_, report, token) => StaTask.Run(() =>
                {
                    shortcutSta = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA && Environment.CurrentManagedThreadId != uiThread;
                    report("正在写入桌面快捷方式…"); shortcutEntered.SetResult();
                    token.WaitHandle.WaitOne(); token.ThrowIfCancellationRequested();
                }, token)
            };
            window.Show();
            await Until(() => Footer(window).Text.Contains("已连接工作目录"));
            var shortcutTask = window.Shortcuts();
            await shortcutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool shortcutInput = false;
            await window.Dispatcher.InvokeAsync(() => shortcutInput = true, System.Windows.Threading.DispatcherPriority.Input);
            Assert("Shortcut work runs on a background STA while the window remains responsive", shortcutSta && shortcutInput);
            Click(Button(window, "取消任务"));
            await shortcutTask;
            Assert("Shortcut cancellation clears the busy state", Footer(window).Text == "任务已取消" && !Button(window, "取消任务").IsEnabled);
            await StaTask.Run(() => DesktopShortcuts.Save(three, manager, desktop), default);
            Assert("Actual Windows shortcuts can be saved from the background STA", File.Exists(Path.Combine(desktop, "原神（官服）.lnk")) && File.Exists(Path.Combine(desktop, "原神（B服）.lnk")));
            window.Close();
            var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool operationClosed = false;
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000,
                OperationExecutor = async (_, _, _, token) => { closeEntered.SetResult(); await Task.Delay(Timeout.Infinite, token); }
            };
            window.Closed += (_, _) => operationClosed = true;
            window.Show(); await Until(() => Footer(window).Text.Contains("已连接工作目录"));
            var running = window.Operate("usage");
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Close(); await running; await Until(() => operationClosed);
            Assert("Closing a running operation cancels and exits without a second close click", operationClosed);
            Console.WriteLine($"{passed} UI regression tests passed.");
        }
        finally
        {
            window?.Close();
            if (Path.GetFileName(root).StartsWith("HoYoSharedUiTests-"))
                Paths.DeleteTree(root, Path.GetTempPath());
        }
    }
}
