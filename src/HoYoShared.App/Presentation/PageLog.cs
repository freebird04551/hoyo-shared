namespace HoYoShared.App;

internal sealed class PageLog
{
    internal const int LineLimit = 80, CharacterLimit = 16000;
    readonly Queue<string> lines = [];
    int characters;

    public void Append(string message)
    {
        foreach (string line in message.Split('\n'))
        {
            string text = DateTime.Now.ToString("HH:mm:ss ") + line.TrimEnd('\r');
            if (text.Length > 1020) text = text[..1020] + "…";
            lines.Enqueue(text);
            characters += text.Length + Environment.NewLine.Length;
            while (lines.Count > LineLimit || characters > CharacterLimit)
                characters -= lines.Dequeue().Length + Environment.NewLine.Length;
        }
    }

    public override string ToString() => lines.Count == 0 ? "" : string.Join(Environment.NewLine, lines) + Environment.NewLine;
}
