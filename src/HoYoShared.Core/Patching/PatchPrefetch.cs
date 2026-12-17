namespace HoYoShared.Core;

// Only the next file is speculative. A failed/cancelled update drains its
// providers before releasing retained payloads or starting recovery.
internal sealed class PatchPrefetch(IReadOnlyList<PatchPlan> plans, IoScheduler io,
    Func<Entry, Chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task>, CancellationToken, Task> transfer,
    CancellationToken token) : IAsyncDisposable
{
    readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
    Task<PatchPayloads>? pending;
    int index;
    public async Task<PatchPayloads?> Next()
    {
        cancellation.Token.ThrowIfCancellationRequested();
        var task = pending ?? PatchPayloads.TryRead(plans[index], io, transfer, cancellation.Token);
        pending = null;
        index++;
        if (task == null) return null;
        var payloads = await task.ConfigureAwait(false);
        try
        {
            if (index < plans.Count)
                pending = PatchPayloads.TryRead(plans[index], io, transfer, cancellation.Token);
            return payloads;
        }
        catch { payloads.Dispose(); throw; }
    }
    public async ValueTask DisposeAsync()
    {
        using (cancellation)
        {
            try { cancellation.Cancel(); }
            catch (Exception) { /* Preserve the update failure while providers drain. */ }
            if (pending == null) return;
            try { (await pending.ConfigureAwait(false)).Dispose(); }
            catch (Exception) { /* A speculative failure matters only if consumed. */ }
        }
    }
}
