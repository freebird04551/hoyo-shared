namespace HoYoShared.Core;

// A FIFO byte/operation budget. Queued cancellation never consumes a permit.
internal sealed class IoBudget(int capacity)
{
    readonly object gate = new();
    readonly int maximum = capacity;
    readonly LinkedList<Waiter> waiting = new();
    int used, limit = capacity;
    sealed record Waiter(int Weight, TaskCompletionSource<IDisposable> Result);
    public async Task<IDisposable> Acquire(int weight, CancellationToken token)
    {
        if (weight < 0 || weight > maximum) throw new ArgumentOutOfRangeException(nameof(weight));
        token.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (gate)
        {
            if (waiting.Count == 0 && used + weight <= limit) { used += weight; return new Lease(this, weight); }
            node = waiting.AddLast(new Waiter(weight, new(TaskCreationOptions.RunContinuationsAsynchronously)));
        }
        using var cancel = token.Register(() =>
        {
            lock (gate)
            {
                if (node.List == null) return;
                waiting.Remove(node);
                node.Value.Result.TrySetCanceled(token);
                Drain();
            }
        });
        var lease = await node.Value.Result.Task;
        if (!token.IsCancellationRequested) return lease;
        lease.Dispose();
        throw new OperationCanceledException(token);
    }
    public void Resize(int value)
    {
        if (value < 1 || value > maximum) throw new ArgumentOutOfRangeException(nameof(value));
        lock (gate) { limit = value; Drain(); }
    }
    void Drain()
    {
        while (waiting.First is { } first && used + first.Value.Weight <= limit)
        {
            waiting.RemoveFirst();
            used += first.Value.Weight;
            first.Value.Result.SetResult(new Lease(this, first.Value.Weight));
        }
    }
    sealed class Lease(IoBudget owner, int weight) : IDisposable
    {
        IoBudget? remaining = owner;
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref remaining, null);
            if (value == null) return;
            lock (value.gate) { value.used -= weight; value.Drain(); }
        }
    }
}

internal sealed class IoScheduler(Func<string, (string Id, bool? Seeks)>? describe = null)
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Device> devices = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Device> directories = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Id, bool? Seeks)> volumes = new(StringComparer.OrdinalIgnoreCase);
    readonly IoBudget memory = new(128 * 1024 * 1024);
    public Task<IDisposable> Reserve(int bytes, CancellationToken token) => memory.Acquire(bytes, token);
    public async Task<T> Run<T>(string path, Func<Task<T>> operation, CancellationToken token, long bytes = 0)
    {
        var device = directories.GetOrAdd(Path.GetDirectoryName(Path.GetFullPath(path))!, directory =>
        {
            string volume = Native.VolumeRoot(directory);
            var descriptor = volumes.GetOrAdd(volume, describe ?? Native.StorageDevice);
            return devices.GetOrAdd(descriptor.Id, _ => new(descriptor.Seeks));
        });
        using var lease = await device.Slots.Acquire(1, token);
        token.ThrowIfCancellationRequested();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try { return await operation(); }
        finally { device.Observe(timer.Elapsed.TotalMilliseconds / Math.Max(1, bytes / (4.0 * 1024 * 1024))); }
    }
    sealed class Device
    {
        public readonly IoBudget Slots;
        readonly int maximum;
        int current, samples;
        double elapsed;
        readonly object gate = new();
        public Device(bool? seeks)
        {
            maximum = seeks == true ? 1 : seeks == false ? 8 : 2;
            current = Math.Min(2, maximum);
            Slots = new(maximum);
            Slots.Resize(current);
        }
        public void Observe(double ms)
        {
            lock (gate)
            {
                elapsed += ms;
                if (++samples < 16) return;
                double mean = elapsed / samples;
                if (mean < 50) current = Math.Min(maximum, current + 1);
                else if (mean > 250) current = Math.Max(1, current - 1);
                Slots.Resize(current);
                samples = 0; elapsed = 0;
            }
        }
    }
}
