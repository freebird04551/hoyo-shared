using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HoYoShared.App;
using HoYoShared.Core;

namespace HoYoShared.UiTests;

internal static class SoftwareUpdateTests
{
    static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T value) yield return value;
            foreach (var nested in Find<T>(child)) yield return nested;
        }
    }
    static Button Button(Window window, string text) => Find<Button>(window).Single(x => Equals(x.Content, text));
    static string Status(Window window) => Find<TextBlock>(window).Single(x => x.Name == "StatusText").Text;
    static async Task Until(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(15, limit.Token);
    }
    static HttpResponseMessage Response(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text) };
    static string Release(string tag, bool draft = false, bool prerelease = false) => JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, html_url = "https://example.invalid/untrusted" });
    public static async Task<int> Run()
    {
        int passed = 0;
        void Assert(string name, bool condition) { if (!condition) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        static async Task<bool> Rejected(Func<Task> action)
        {
            try { await action(); return false; }
            catch (Exception error) when (error is IOException or HttpRequestException) { return true; }
        }
        var handler = new Handler((_, _) => Task.FromResult(Response(Release("v0.10.0"))));
        var latest = await SoftwareUpdates.Check(default, handler);
        Assert("Software versions compare numerically rather than lexically", latest == new Version(0, 10, 0) && latest > new Version(0, 9, 9));
        Assert("Software checks make one public request without account credentials", handler.Calls == 1 && handler.Uri == "https://api.github.com/repos/freebird04551/hoyo-shared/releases/latest"
            && handler.UserAgent.StartsWith("HoYoShared/") && handler.Accept == "application/vnd.github+json" && !handler.Authenticated);
        Assert("The updater accepts only the fixed project release page and releases its HTTP handler", SoftwareUpdates.ReleasePage == "https://github.com/freebird04551/hoyo-shared/releases/latest" && handler.Disposed);
        Assert("The current software version has the same three-component format as releases", SoftwareUpdates.CurrentVersion.Build >= 0 && SoftwareUpdates.CurrentVersion.Revision == -1);
        foreach (string invalid in new[] { "{bad JSON", "null", "[]", "{}", Release("v1.0.0", draft: true), Release("v1.0.0", prerelease: true), Release("v1.0.0-rc.1"), Release("v1.0"), Release("v1.0.0.1"), Release(""), Release("v01.0.0") })
            Assert("Malformed or non-release metadata is never reported as an up-to-date result: " + invalid,
                await Rejected(async () => await SoftwareUpdates.Check(default, new Handler((_, _) => Task.FromResult(Response(invalid))))));
        foreach (var code in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests, HttpStatusCode.NotFound, HttpStatusCode.InternalServerError, HttpStatusCode.Redirect })
            Assert("GitHub errors are not interpreted as no available update: " + code,
                await Rejected(async () => await SoftwareUpdates.Check(default, new Handler((_, _) => Task.FromResult(Response("{}", code))))));
        Assert("Oversized release metadata has a bounded response buffer", await Rejected(async () => await SoftwareUpdates.Check(default,
            new Handler((_, _) => Task.FromResult(Response(new string('x', 1024 * 1024 + 1)))))));
        using (var cancellation = new CancellationTokenSource())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = SoftwareUpdates.Check(cancellation.Token, new Handler(async (_, token) =>
            {
                entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); return Response("{}");
            }));
            await entered.Task; cancellation.Cancel();
            bool cancelled = false;
            try { await pending; } catch (OperationCanceledException) { cancelled = true; }
            Assert("An in-flight software HTTP request honors cancellation", cancelled);
        }
        string root = Path.Combine(Path.GetTempPath(), "HoYoSharedUpdateTests-" + Guid.NewGuid().ToString("N"));
        var settings = Settings.Create(root, "genshin", [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings);
        string originalConfig = File.ReadAllText(Path.Combine(settings.DataDir, "settings.json"));
        MainWindow? window = null;
        try
        {
            var initial = new TaskCompletionSource<Version>(TaskCreationOptions.RunContinuationsAsynchronously);
            var maintenance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0, opened = 0;
            Func<CancellationToken, Task<Version>> check = token => initial.Task.WaitAsync(token);
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual,
                SoftwareUpdateChecker = token => { calls++; return check(token); }, OpenReleasePage = () => opened++,
                SettingsSaver = (_, _, _, _) => throw new Exception("Software checks must not save game settings"),
                OperationExecutor = async (_, _, report, token) => { report("维护进行中…"); await maintenance.Task.WaitAsync(token); return new UsageResult(0, 0, 0, 0, 0); }
            };
            window.Show();
            await Until(() => calls == 1);
            Assert("Opening the window starts one software update check without blocking maintenance", Button(window, "检查并更新两服").IsEnabled && !Button(window, "检查软件更新").IsEnabled);
            await window.CheckSoftwareUpdates();
            Assert("Concurrent software update checks share the pending request", calls == 1);
            var running = window.Operate(ManagerAction.Usage);
            initial.SetResult(new Version(SoftwareUpdates.CurrentVersion.Major + 1, 0, 0));
            await Until(() => Button(window, "前往 GitHub").Visibility == Visibility.Visible);
            Assert("Automatic results never overwrite active game-maintenance progress or open a browser", !Status(window).Contains("发现新版") && Button(window, "取消任务").IsEnabled && opened == 0);
            maintenance.SetResult(); await running;
            string taskHistory = Find<TextBox>(window).Single(x => x.IsReadOnly).Text;
            Button(window, "前往 GitHub").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert("The release page opens only after the user clicks its button", opened == 1);
            check = _ => Task.FromResult(SoftwareUpdates.CurrentVersion);
            await window.CheckSoftwareUpdates();
            Assert("Manual checks report the installed version and hide the download link when current", Status(window).Contains(SoftwareUpdates.CurrentVersion.ToString()) && Status(window).Contains("暂无软件更新") && Button(window, "前往 GitHub").Visibility == Visibility.Collapsed);
            check = _ => Task.FromResult(new Version(0, 0, 0)); await window.CheckSoftwareUpdates();
            Assert("A locally newer build is never offered a downgrade", Button(window, "前往 GitHub").Visibility == Visibility.Collapsed);
            check = _ => Task.FromResult(new Version(SoftwareUpdates.CurrentVersion.Major + 1, 0, 0));
            await window.CheckSoftwareUpdates();
            Assert("Available updates remain visible in the footer and release link", Status(window).Contains("发现新版") && Button(window, "前往 GitHub").Visibility == Visibility.Visible);
            check = _ => Task.FromException<Version>(new HttpRequestException("fixture network failure"));
            await window.CheckSoftwareUpdates();
            Assert("A manual check failure is explicit and releases the check button", Status(window) == "软件更新检查失败" && Button(window, "检查软件更新").IsEnabled);
            check = _ => Task.FromException<Version>(new TaskCanceledException("fixture HTTP timeout")); await window.CheckSoftwareUpdates();
            Assert("Software network timeouts are not reported as user cancellation or success", Status(window) == "软件更新检查失败");
            Assert("Software update successes and failures preserve game task history", Find<TextBox>(window).Single(x => x.IsReadOnly).Text == taskHistory);
            Assert("Software checks do not write game configuration", File.ReadAllText(Path.Combine(settings.DataDir, "settings.json")) == originalConfig);
            window.Close();
            calls = 0;
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual,
                SoftwareUpdateChecker = _ => { calls++; return Task.FromException<Version>(new HttpRequestException("offline")); }
            };
            window.Show(); await Until(() => calls == 1 && Button(window, "检查软件更新").IsEnabled);
            Assert("Startup update failures are quiet and leave the manager ready", Status(window) == "就绪" && Button(window, "前往 GitHub").Visibility == Visibility.Collapsed);
            await window.CheckSoftwareUpdates(true); await Task.Delay(250);
            Assert("Automatic checks run once per window without periodic retries", calls == 1);
            window.Close();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool closed = false;
            window = new MainWindow(root)
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -20000, WindowStartupLocation = WindowStartupLocation.Manual,
                SoftwareUpdateChecker = async token =>
                {
                    started.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { stopped.TrySetResult(); throw; }
                    return SoftwareUpdates.CurrentVersion;
                }
            };
            window.Closed += (_, _) => closed = true;
            window.Show(); await started.Task;
            window.Close(); await Until(() => stopped.Task.IsCompleted && closed);
            Assert("Closing cancels a pending startup update check and closes immediately", closed && stopped.Task.IsCompletedSuccessfully);
        }
        finally { window?.Close(); Paths.DeleteTree(root, Path.GetTempPath()); }
        return passed;
    }
    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string Uri { get; private set; } = "";
        public string UserAgent { get; private set; } = "";
        public string Accept { get; private set; } = "";
        public bool Authenticated { get; private set; }
        public bool Disposed { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; Uri = request.RequestUri!.AbsoluteUri; UserAgent = request.Headers.UserAgent.ToString(); Accept = request.Headers.Accept.ToString(); Authenticated = request.Headers.Authorization != null;
            return send(request, cancellationToken);
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
