using System.Diagnostics;
using System.Windows.Threading;

namespace HoYoShared.App;

internal sealed class UiProgressSession : IDisposable
{
    readonly ProgressBuffer buffer = new();
    readonly DispatcherTimer timer;
    readonly Action<string> status;
    readonly Func<bool> active;
    readonly Stopwatch waiting = Stopwatch.StartNew();
    string latest;
    bool finished;
    public UiProgressSession(Dispatcher dispatcher, string initial, Action<string> status, Func<bool> active)
    {
        this.status = status;
        this.active = active;
        latest = initial;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Flush(), dispatcher);
        timer.Start();
    }
    public void Report(string message) => buffer.Report(message);
    void Flush(bool finish = false)
    {
        var batch = buffer.Drain(finish);
        if (batch != null)
        {
            latest = batch;
            waiting.Restart();
        }
        if (active())
            status(latest + (waiting.Elapsed.TotalSeconds >= 3 ? $"（已等待 {waiting.Elapsed:hh\\:mm\\:ss}）" : ""));
    }
    public void Finish()
    {
        if (finished) return;
        timer.Stop();
        Flush(true);
        finished = true;
    }
    public void Dispose() => Finish();
}
