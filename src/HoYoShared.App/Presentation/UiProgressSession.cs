using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HoYoShared.App;

internal sealed class UiProgressSession : IDisposable
{
    readonly ProgressBuffer buffer = new();
    readonly DispatcherTimer timer;
    readonly TextBlock status;
    public Action<string> Report => buffer.Report;

    public UiProgressSession(TextBlock target, string initial, CancellationToken token)
    {
        status = target;
        var detail = new TextBlock { MaxWidth = 440, TextWrapping = TextWrapping.Wrap };
        var waiting = Stopwatch.StartNew();
        string latest = status.Text = initial;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) =>
        {
            if (token.IsCancellationRequested) return;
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
        buffer.Stop();
        status.ToolTip = null;
    }
}
