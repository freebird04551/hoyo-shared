using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HoYoShared.App;

internal sealed class UiProgressSession : IDisposable
{
    readonly ProgressBuffer buffer = new();
    readonly DispatcherTimer timer;
    readonly TextBlock status;
    readonly Func<bool> active;
    readonly Stopwatch waiting = Stopwatch.StartNew();
    string latest;
    public UiProgressSession(TextBlock status, string initial, Func<bool> active)
    {
        this.status = status;
        this.active = active;
        latest = status.Text = initial;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Flush(), status.Dispatcher);
    }
    public void Report(string message) => buffer.Report(message);
    void Flush(bool finish = false)
    {
        if (buffer.Drain(finish) is { } message)
        {
            latest = message;
            waiting.Restart();
        }
        if (active())
            status.Text = latest + (waiting.Elapsed.TotalSeconds >= 3 ? $"（已等待 {waiting.Elapsed:hh\\:mm\\:ss}）" : "");
    }
    public void Dispose()
    {
        if (!timer.IsEnabled) return;
        timer.Stop();
        Flush(true);
    }
}
