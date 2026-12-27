namespace HoYoShared.Core;

// Share active reads; retained payloads belong to the bounded caller caches.
internal sealed class ChunkRequests<TKey, T>(Action<T>? release = null) where TKey : notnull
{
    readonly object gate = new();
    readonly Dictionary<TKey, Request> pending = [];

    public Task<T> Get(TKey key, Func<CancellationToken, Task<T>> fetch, CancellationToken token) => Use(key, fetch, null, token);
    public Task Share(TKey key, Func<CancellationToken, Task<T>> fetch, Func<T, ValueTask> copy, CancellationToken token) => Use(key, fetch, copy, token);
    async Task<T> Use(TKey key, Func<CancellationToken, Task<T>> fetch, Func<T, ValueTask>? copy, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request request;
        bool start;
        lock (gate)
        {
            if (!pending.TryGetValue(key, out request!)) pending[key] = request = new();
            start = ++request.Users == 1;
        }
        if (start) _ = IoScheduler.Complete(request.Result, fetch, request.Cancellation.Token);
        var task = request.Result.Task;
        try
        {
            T result = await task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (!start && copy != null) await copy(result);
            return result;
        }
        finally
        {
            bool last;
            lock (gate) last = --request.Users == 0 && pending.Remove(key);
            if (last)
            {
                request.Cancellation.Cancel();
                await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (task.IsCompletedSuccessfully) release?.Invoke(task.Result);
                request.Cancellation.Dispose();
            }
        }
    }

    sealed class Request
    {
        public readonly CancellationTokenSource Cancellation = new();
        public readonly TaskCompletionSource<T> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Users;
    }
}
