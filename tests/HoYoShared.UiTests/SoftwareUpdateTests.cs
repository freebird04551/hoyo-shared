using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using HoYoShared.App;
using HoYoShared.Core;
using static HoYoShared.UiTests.Program;

namespace HoYoShared.UiTests;

internal static class SoftwareUpdateTests
{
    static Handler Response(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(text) }));
    static string Release(string tag, bool draft = false, bool prerelease = false) => JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, html_url = "https://example.invalid/untrusted" });
    public static async Task Run()
    {
        static async Task<bool> Rejected(string content, HttpStatusCode status = HttpStatusCode.OK)
        {
            try { await SoftwareUpdates.Check(default, Response(content, status)); return false; }
            catch (Exception error) when (error is IOException or HttpRequestException) { return true; }
        }
        var handler = Response(Release("v0.10.0"));
        var latest = await SoftwareUpdates.Check(default, handler);
        Assert("Software versions compare numerically rather than lexically", latest == new Version(0, 10, 0) && latest > new Version(0, 9, 9));
        string installed = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        var current = Version.Parse(installed.Split('-')[0]);
        Assert("Software checks make one public request without account credentials", handler.Calls == 1 && handler.Request is { } request
            && request.RequestUri?.AbsoluteUri == "https://api.github.com/repos/freebird04551/hoyo-shared/releases/latest"
            && request.Headers.UserAgent.ToString() == "HoYoShared/" + installed && request.Headers.Accept.ToString() == "application/vnd.github+json"
            && request.Headers.Authorization == null);
        Assert("The updater accepts only the fixed project release page and releases its HTTP handler", SoftwareUpdates.ReleasePage == "https://github.com/freebird04551/hoyo-shared/releases/latest" && handler.Disposed);
        Assert("The current software version has the same three-component format as releases", current.Build >= 0 && current.Revision == -1);
        Assert("A stable release supersedes only its matching candidate or older versions",
            SoftwareUpdates.IsNewer(latest, "0.10.0-rc.1") && !SoftwareUpdates.IsNewer(latest, "0.10.0") && !SoftwareUpdates.IsNewer(latest, "0.11.0-rc.1"));
        foreach (string invalid in new[] { "{bad JSON", "null", "[]", "{}", Release("v1.0.0", draft: true), Release("v1.0.0", prerelease: true), Release("v1.0.0-rc.1"), Release("v1.0"), Release("v1.0.0.1"), Release(""), Release("v01.0.0") })
            Assert("Malformed or non-release metadata is never reported as an up-to-date result: " + invalid,
                await Rejected(invalid));
        foreach (var code in new[] { HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests, HttpStatusCode.NotFound, HttpStatusCode.InternalServerError, HttpStatusCode.Redirect })
            Assert("GitHub errors are not interpreted as no available update: " + code,
                await Rejected("{}", code));
        Assert("Oversized release metadata has a bounded response buffer", await Rejected(new string('x', 1024 * 1024 + 1)));
        using (var cancellation = new CancellationTokenSource())
        {
            var blocked = new Handler(new TaskCompletionSource<HttpResponseMessage>().Task);
            var pending = SoftwareUpdates.Check(cancellation.Token, blocked);
            await Until(() => blocked.Calls == 1, 10);
            cancellation.Cancel();
            try { await pending; } catch (OperationCanceledException) { }
            Assert("An in-flight software HTTP request honors cancellation", pending.IsCanceled);
        }
        MainWindow? window = null;
        string root = Directory.CreateTempSubdirectory("HoYoSharedUpdateTests-").FullName;
        try
        {
            var settings = Workspace.Create(root, "genshin", [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
            Json.Write(settings.Layout.ConfigFile, settings.Config);
            string originalConfig = File.ReadAllText(settings.Layout.ConfigFile);
            var initial = new TaskCompletionSource<Version>(TaskCreationOptions.RunContinuationsAsynchronously);
            var maintenance = Program.Signal();
            int calls = 0;
            var opened = new List<string>();
            var check = initial.Task;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = token => { calls++; return check.WaitAsync(token); }, OpenPage = opened.Add,
                SettingsSaver = (_, _, _, _) => throw new Exception("Software checks must not save game settings"),
                OperationExecutor = async (_, _, report, token, _) => { report("维护进行中…"); await maintenance.Task.WaitAsync(token); return new UsageResult(0, 0, 0, 0, 0); }
            };
            ShowOffscreen(window);
            await Until(() => calls == 1, 10);
            Assert("The startup tooltip keeps prerelease identifiers without build metadata", Equals(window.softwareUpdate.ToolTip, "当前版本 " + installed));
            Assert("Opening the window starts one software update check without blocking maintenance", Button(window, "检查并更新两服").IsEnabled && !Button(window, "检查软件更新").IsEnabled);
            await window.CheckSoftwareUpdates();
            Assert("Concurrent software update checks share the pending request", calls == 1);
            var running = window.Operate(ManagerAction.Usage);
            initial.SetResult(new Version(current.Major + 1, 0, 0));
            await Until(() => window.releasePage.Visibility == Visibility.Visible, 10);
            Assert("Automatic results never overwrite active game-maintenance progress or open a browser", !window.StatusText.Text.Contains("发现新版") && Button(window, "取消任务").IsEnabled && opened.Count == 0);
            maintenance.SetResult(); await running;
            string taskHistory = Descendants<TextBox>(window).Single(x => x.IsReadOnly).Text;
            var project = Button(window, "项目地址");
            Click(project);
            Assert("The project link precedes the update check and opens the repository",
                project.IsVisible && project.TranslatePoint(new Point(project.ActualWidth, 0), window.softwareUpdate).X < 0
                && opened.SequenceEqual(["https://github.com/freebird04551/hoyo-shared"]));
            Click(Button(window, "前往 GitHub"));
            Assert("The release page opens only after the user clicks its button", opened.Count == 2 && opened[1] == SoftwareUpdates.ReleasePage);
            check = Task.FromResult(current);
            await window.CheckSoftwareUpdates();
            bool candidate = installed.Contains('-');
            Assert("A matching stable release upgrades only a prerelease build",
                window.StatusText.Text.Contains(installed) && window.StatusText.Text.Contains(candidate ? "发现新版" : "暂无软件更新")
                && window.releasePage.Visibility == (candidate ? Visibility.Visible : Visibility.Collapsed));
            check = Task.FromResult(new Version(0, 0, 0)); await window.CheckSoftwareUpdates();
            Assert("A locally newer build is never offered a downgrade", window.releasePage.Visibility == Visibility.Collapsed);
            check = initial.Task;
            await window.CheckSoftwareUpdates();
            Assert("Available updates remain visible in the footer and release link", window.StatusText.Text.Contains("发现新版") && window.releasePage.Visibility == Visibility.Visible);
            check = Task.FromException<Version>(new HttpRequestException("fixture network failure"));
            await window.CheckSoftwareUpdates();
            Assert("A manual check failure is explicit and releases the check button", window.StatusText.Text == "软件更新检查失败" && window.softwareUpdate.IsEnabled);
            check = Task.FromException<Version>(new TaskCanceledException("fixture HTTP timeout")); await window.CheckSoftwareUpdates();
            Assert("Software network timeouts are not reported as user cancellation or success", window.StatusText.Text == "软件更新检查失败");
            Assert("Software update successes and failures preserve game task history", window.log.IsReadOnly && window.log.Text == taskHistory);
            Assert("Software checks do not write game configuration", File.ReadAllText(settings.Layout.ConfigFile) == originalConfig);
            window.Close();
            calls = 0;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = _ => { calls++; return Task.FromException<Version>(new HttpRequestException("offline")); }
            };
            ShowOffscreen(window); await Until(() => calls == 1 && window.softwareUpdate.IsEnabled, 10);
            Assert("Startup update failures are quiet and leave the manager ready", window.StatusText.Text == "就绪" && window.releasePage.Visibility == Visibility.Collapsed);
            await window.CheckSoftwareUpdates(true); await Task.Delay(250);
            Assert("Automatic checks run once per window without periodic retries", calls == 1);
            window.Close();
            Task<Version>? startup = null;
            bool closed = false;
            window = new MainWindow(root)
            {
                SoftwareUpdateChecker = token => startup = new TaskCompletionSource<Version>().Task.WaitAsync(token)
            };
            window.Closed += (_, _) => closed = true;
            ShowOffscreen(window); await Until(() => startup != null, 10);
            window.Close(); await Until(() => startup!.IsCompleted && closed, 10);
            Assert("Closing cancels a pending startup update check and closes immediately", closed && startup!.IsCanceled);
        }
        finally { window?.Close(); Paths.DeleteTree(root, Path.GetTempPath()); }
    }
    sealed class Handler(Task<HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpRequestMessage? Request { get; private set; }
        public bool Disposed { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Request = request;
            return response.WaitAsync(cancellationToken);
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
