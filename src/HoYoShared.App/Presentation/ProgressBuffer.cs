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
            int end = message.IndexOf('\n');
            var summary = message.AsSpan(0, end < 0 ? message.Length : end).TrimEnd('\r');
            latest = summary.Length > MaxLineLength ? message[..MaxLineLength] + "…" : message[..summary.Length];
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
