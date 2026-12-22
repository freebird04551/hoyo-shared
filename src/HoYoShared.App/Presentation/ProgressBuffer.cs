namespace HoYoShared.App;

// Keep only live progress; task results are appended to the log separately.
internal sealed class ProgressBuffer
{
    const int MaxLineLength = 140, MaxDetailLength = 4096;
    readonly object gate = new();
    string? latest;
    bool accepting = true;

    public void Report(string message)
    {
        lock (gate)
        {
            if (accepting) latest = message.Length <= MaxDetailLength ? message : message[..MaxDetailLength] + "…";
        }
    }
    public (string Summary, string Detail)? Drain(bool finish = false)
    {
        lock (gate)
        {
            if (finish)
                accepting = false;
            if (latest is not { } message) return null;
            latest = null;
            int end = message.IndexOfAny('\r', '\n');
            if (end >= 0) message = message[..end];
            if (message.Length <= MaxLineLength) return (message, message);
            int split = message.AsSpan(0, MaxLineLength).LastIndexOf(" · ");
            return (message[..(split > 0 ? split : MaxLineLength)] + "…", message);
        }
    }
}
