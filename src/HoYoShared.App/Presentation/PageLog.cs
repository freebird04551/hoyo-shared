namespace HoYoShared.App;

internal sealed class PageLog
{
    internal const int LineLimit = 80, CharacterLimit = 16000;
    readonly Queue<string> lines = [];
    int characters;

    public void Append(string message)
    {
        string time = DateTime.Now.ToString("HH:mm:ss ");
        foreach (string line in message.Split('\n'))
        {
            string text = time + line.TrimEnd('\r');
            text = (text.Length > 1020 ? text[..1020] + "…" : text) + Environment.NewLine;
            lines.Enqueue(text);
            characters += text.Length;
            while (lines.Count > LineLimit || characters > CharacterLimit)
                characters -= lines.Dequeue().Length;
        }
    }

    public override string ToString() => string.Concat(lines);
}
