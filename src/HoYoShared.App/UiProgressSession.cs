using System.Diagnostics;
using System.Windows.Threading;

namespace HoYoShared.App;

internal sealed class UiProgressSession : IDisposable
{
    readonly ProgressBuffer buffer = new();
    readonly DispatcherTimer timer;
    readonly Action<IEnumerable<string>> append;
    readonly Action<string> status;
    readonly Func<bool> active;
    readonly Stopwatch waiting = Stopwatch.StartNew();
    string latest;
    bool finished;
    public UiProgressSession(Dispatcher dispatcher, string initial, Action<IEnumerable<string>> append, Action<string> status, Func<bool> active)
    {
        this.append = append;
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
        if (batch.Lines.Length > 0)
            append(batch.Lines);
        if (batch.Latest != null)
        {
            latest = batch.Latest;
            waiting.Restart();
        }
        if (active())
            status(latest + (waiting.Elapsed.TotalSeconds >= 3 ? $"（等待当前步骤响应 {waiting.Elapsed:hh\\:mm\\:ss}）" : ""));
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
