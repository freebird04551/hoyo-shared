namespace HoYoShared.App;

// Keep only live progress; task results are appended to the log separately.
internal sealed class ProgressBuffer
{
    internal const int MaxLineLength = 140;
    readonly object gate = new();
    string? latest;
    bool accepting = true;

    public void Report(string message)
    {
        lock (gate)
        {
            if (!accepting)
                return;
            string summary = message.Split('\n', 2)[0].TrimEnd('\r');
            latest = summary.Length > MaxLineLength ? summary[..MaxLineLength] + "…" : summary;
        }
    }
    public string? Drain(bool finish = false)
    {
        lock (gate)
        {
            if (finish)
                accepting = false;
            string? batch = latest;
            latest = null;
            return batch;
        }
    }
}
