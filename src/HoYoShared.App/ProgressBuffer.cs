namespace HoYoShared.App;

// The worker never posts one Dispatcher callback per file. A bounded queue is
// drained by the UI timer, so even very fast updates cannot starve UI input.
internal sealed class ProgressBuffer
{
    internal const int Capacity = 160;
    internal const int CharacterLimit = 48000;
    const int MaxLineLength = 1000;
    readonly object gate = new();
    readonly Queue<string> lines = [];
    string? latest;
    int characters;
    bool accepting = true;

    public void Report(string message)
    {
        lock (gate)
        {
            if (!accepting)
                return;
            string summary = message.Split('\n', 2)[0].TrimEnd('\r');
            latest = summary.Length > MaxLineLength ? summary[..MaxLineLength] + "…" : summary;
            foreach (string line in message.Split('\n'))
            {
                string text = line.TrimEnd('\r');
                if (text.Length > MaxLineLength)
                    text = text[..MaxLineLength] + "…";
                text = DateTime.Now.ToString("HH:mm:ss ") + text;
                lines.Enqueue(text);
                characters += text.Length + Environment.NewLine.Length;
                while (lines.Count > Capacity || characters > CharacterLimit)
                    characters -= lines.Dequeue().Length + Environment.NewLine.Length;
            }
        }
    }
    public (string[] Lines, string? Latest) Drain(bool finish = false)
    {
        lock (gate)
        {
            if (finish)
                accepting = false;
            var batch = (lines.ToArray(), latest);
            lines.Clear();
            characters = 0;
            latest = null;
            return batch;
        }
    }
}
