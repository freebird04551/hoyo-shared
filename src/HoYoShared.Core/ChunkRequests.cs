namespace HoYoShared.Core;

// Share only active reads; completed payloads stay in the existing disk cache.
internal sealed class ChunkRequests
{
    readonly object gate = new();
    readonly Dictionary<(string, int), Request> pending = [];

    public async Task<byte[]> Get((string, int) key, Func<CancellationToken, Task<byte[]>> fetch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request request;
        bool start;
        lock (gate)
        {
            start = !pending.TryGetValue(key, out request!);
            if (start) pending[key] = request = new();
            request.Users++;
        }
        if (start) _ = request.Run(fetch);
        try
        {
            byte[] result = await request.Result.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            bool last;
            lock (gate)
            {
                last = --request.Users == 0;
                if (last) pending.Remove(key);
            }
            if (last)
            {
                request.Cancellation.Cancel();
                try { await request.Result.Task; } catch { /* Preserve this consumer's failure or cancellation. */ }
                request.Cancellation.Dispose();
            }
        }
    }

    sealed class Request
    {
        public readonly CancellationTokenSource Cancellation = new();
        public readonly TaskCompletionSource<byte[]> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Users;
        public async Task Run(Func<CancellationToken, Task<byte[]>> fetch)
        {
            try { Result.TrySetResult(await fetch(Cancellation.Token)); }
            catch (OperationCanceledException error) { Result.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { Result.TrySetException(error); }
        }
    }
}
