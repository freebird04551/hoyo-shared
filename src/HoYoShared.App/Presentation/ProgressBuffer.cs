namespace HoYoShared.App;

// Keep only live progress; task results are appended to the log separately.
internal sealed class ProgressBuffer
{
    const int MaxLineLength = 140, MaxDetailLength = 4096;
    readonly Lock gate = new();
    string? latest;
    bool stopped;

    public void Report(string message)
    {
        lock (gate)
            if (!stopped) latest = message.Length <= MaxDetailLength ? message : message[..MaxDetailLength] + "…";
    }
    public void Stop() { lock (gate) { stopped = true; latest = null; } }
    public (string Summary, string Detail)? Drain()
    {
        string? message;
        lock (gate) { message = latest; latest = null; }
        if (message == null) return null;
        int end = message.IndexOfAny('\r', '\n');
        if (end >= 0) message = message[..end];
        if (message.Length <= MaxLineLength) return (message, message);
        int split = message.AsSpan(0, MaxLineLength).LastIndexOf(" · ");
        return (message[..(split > 0 ? split : MaxLineLength)] + "…", message);
    }
}
