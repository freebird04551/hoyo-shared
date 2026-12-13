namespace HoYoShared.Core;

internal sealed record LocalReadPlan(string Path, long Offset, int Size)
{
    internal const int MaxBytes = 1024 * 1024;
}
