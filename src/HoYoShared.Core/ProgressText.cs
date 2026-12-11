using System.Runtime.CompilerServices;

namespace HoYoShared.Core;

[InterpolatedStringHandler]
internal ref struct ProgressText
{
    DefaultInterpolatedStringHandler text;
    public bool Enabled { get; }
    public ProgressText(int literalLength, int formattedCount, StageProgress progress, out bool enabled)
    {
        Enabled = enabled = progress.CanFormat;
        text = enabled ? new(literalLength, formattedCount) : default;
    }
    public void AppendLiteral(string value) => text.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => text.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => text.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => text.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => text.AppendFormatted(value, alignment, format);
    public string GetText() => Enabled ? text.ToStringAndClear() : "";
}
