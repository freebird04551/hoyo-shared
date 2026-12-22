using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HoYoShared.App;

internal sealed class UiProgressSession : IDisposable
{
    readonly ProgressBuffer buffer = new();
    readonly DispatcherTimer timer;
    readonly TextBlock status;
    readonly TextBlock detail = new() { MaxWidth = 440, TextWrapping = TextWrapping.Wrap };
    public Action<string> Report => buffer.Report;

    public UiProgressSession(TextBlock status, string initial, Func<bool> active)
    {
        this.status = status;
        var waiting = Stopwatch.StartNew();
        string latest = status.Text = initial;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) =>
        {
            if (!active()) return;
            if (buffer.Drain() is { } message)
            {
                latest = message.Summary;
                detail.Text = message.Detail;
                status.ToolTip = detail;
                waiting.Restart();
            }
            status.Text = waiting.Elapsed.TotalSeconds >= 3 ? $"已等待 {waiting.Elapsed:hh\\:mm\\:ss} · {latest}" : latest;
        }, status.Dispatcher);
    }
    public void Dispose()
    {
        if (!timer.IsEnabled) return;
        timer.Stop();
        buffer.Drain(true);
        status.ToolTip = null;
    }
}
