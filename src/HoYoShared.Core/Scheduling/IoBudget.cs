namespace HoYoShared.Core;

// A FIFO byte/operation budget. Queued cancellation never consumes a permit.
internal sealed class IoBudget(int capacity, bool payload = false)
{
    readonly object gate = new();
    readonly int maximum = capacity;
    readonly LinkedList<Waiter> waiting = new();
    int used, limit = capacity;
    internal int Used { get { lock (gate) return used; } }
    Lease Grant(int weight)
    {
        used += weight;
        if (payload) OperationMetrics.Active.Value?.Payload(used);
        return new Lease(this, weight);
    }
    sealed record Waiter(int Weight, TaskCompletionSource<IDisposable> Result);
    public IDisposable? TryAcquire(int weight)
    {
        if (weight < 0 || weight > maximum)
            throw new ArgumentOutOfRangeException(nameof(weight));
        lock (gate)
            return waiting.Count == 0 && weight <= limit - used ? Grant(weight) : null;
    }
    public async Task<IDisposable> Acquire(int weight, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (gate)
        {
            if (weight < 0 || weight > limit) throw new ArgumentOutOfRangeException(nameof(weight));
            if (waiting.Count == 0 && weight <= limit - used)
                return Grant(weight);
            node = waiting.AddLast(new Waiter(weight, new(TaskCreationOptions.RunContinuationsAsynchronously)));
            OperationMetrics.Active.Value?.Queue(waiting.Count);
        }
        using var cancel = token.Register(() =>
        {
            lock (gate)
            {
                if (node.List == null)
                    return;
                waiting.Remove(node);
                node.Value.Result.TrySetCanceled(token);
                Drain();
            }
        });
        var lease = await node.Value.Result.Task;
        if (!token.IsCancellationRequested)
            return lease;
        lease.Dispose();
        throw new OperationCanceledException(token);
    }
    public void Resize(int value)
    {
        if (value < 1 || value > maximum)
            throw new ArgumentOutOfRangeException(nameof(value));
        lock (gate)
        { limit = value; Drain(); }
    }
    void Drain()
    {
        while (waiting.First is { } first)
        {
            var request = first.Value;
            if (request.Weight <= limit && request.Weight > limit - used) break;
            waiting.RemoveFirst();
            // A reduction can make the head permanently too large, even with no leases left.
            if (request.Weight > limit) request.Result.SetException(new IOException("可用内存不足，无法继续处理资源块。"));
            else request.Result.SetResult(Grant(request.Weight));
        }
    }
    sealed class Lease(IoBudget owner, int weight) : IDisposable
    {
        IoBudget? remaining = owner;
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref remaining, null);
            if (value == null)
                return;
            lock (value.gate)
            { value.used -= weight; value.Drain(); }
        }
    }
}

internal sealed class IoScheduler(Func<string, (string Id, bool? Seeks)>? describe = null)
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Device> devices = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Device> directories = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Id, bool? Seeks)> volumes = new(StringComparer.OrdinalIgnoreCase);
    internal MemoryPolicy Policy { get; set; } = new();
    readonly IoBudget memory = new(MemoryPolicy.MaximumPayload, payload: true);
    readonly Lane network = new(16, 8, 180), cpu = new(Math.Clamp(Environment.ProcessorCount, 1, 8), Math.Clamp(Environment.ProcessorCount / 2, 1, 4), 80);
    internal int ReservedBytes => memory.Used;
    public void Retry() => network.Backoff();
    public Task<IDisposable> Reserve(int bytes, CancellationToken token) { memory.Resize(Policy.PayloadBytes); return memory.Acquire(bytes, token); }
    internal IDisposable? TryReserve(int bytes) { memory.Resize(Policy.PayloadBytes); return memory.TryAcquire(bytes); }
    public Task<T> Network<T>(Func<Task<T>> operation, CancellationToken token, long bytes) => network.Run(operation, token, bytes, ceiling: Policy.Network);
    public Task<T> Decode<T>(Func<Task<T>> operation, CancellationToken token, long bytes, Func<T, long>? measured = null) => cpu.Run(operation, token, bytes, measured, Policy.Decode);
    // Serialize feedback and resizing together. Never hold the gate while waiting or doing I/O.
    sealed class Lane
    {
        readonly IoBudget slots;
        readonly ConcurrencyFeedback feedback;
        readonly object gate = new();
        public Lane(int maximum, int initial, double target)
        {
            slots = new(maximum);
            slots.Resize(initial);
            feedback = new(maximum, initial, target);
        }
        public void Backoff() { lock (gate) slots.Resize(feedback.Backoff()); }
        public async Task<T> Run<T>(Func<Task<T>> operation, CancellationToken token, long bytes,
            Func<T, long>? measured = null, int? ceiling = null)
        {
            if (ceiling.HasValue) lock (gate) slots.Resize(feedback.Constrain(ceiling.Value));
            using var lease = await slots.Acquire(1, token);
            token.ThrowIfCancellationRequested();
            lock (gate) feedback.Started();
            var metrics = OperationMetrics.Active.Value;
            metrics?.StartTask();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            bool ok = false;
            try
            {
                var result = await operation();
                bytes = measured?.Invoke(result) ?? bytes;
                ok = true;
                return result;
            }
            finally
            {
                double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                metrics?.EndTask();
                lock (gate) slots.Resize(feedback.Completed(bytes, elapsed, ok));
            }
        }
    }
    Device For(string path)
    {
        return directories.GetOrAdd(Path.GetDirectoryName(Path.GetFullPath(path))!, directory =>
        {
            string volume = Native.VolumeRoot(directory);
            var descriptor = volumes.GetOrAdd(volume, describe ?? Native.StorageDevice);
            return devices.GetOrAdd(descriptor.Id, _ => new(descriptor.Seeks));
        });
    }
    public bool HasSeekPenalty(string path) => For(path).Sequential;
    public Task<T> Read<T>(string path, long offset, Func<Task<T>> operation, CancellationToken token, long bytes = 0)
    {
        var device = For(path);
        return device.Sequential ? device.Reads.Enqueue(path, offset, () => device.Lane.Run(operation, token, bytes), token) : device.Lane.Run(operation, token, bytes);
    }
    public Task<T> Run<T>(string path, Func<Task<T>> operation, CancellationToken token, long bytes = 0, Func<T, long>? measured = null) => For(path).Lane.Run(operation, token, bytes, measured);
    sealed class OrderedReads
    {
        readonly object gate = new();
        readonly SortedDictionary<(string Path, long Offset, long Sequence), Func<Task>> pending = new(Comparer<(string Path, long Offset, long Sequence)>.Create((a, b) =>
        { int path = string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase); if (path != 0) return path; int offset = a.Offset.CompareTo(b.Offset); return offset != 0 ? offset : a.Sequence.CompareTo(b.Sequence); }));
        long sequence; bool running;
        public async Task<T> Enqueue<T>(string path, long offset, Func<Task<T>> operation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            (string, long, long) key;
            lock (gate)
            {
                key = (Path.GetFullPath(path), offset, sequence++);
                pending.Add(key, async () =>
                {
                    try
                    { token.ThrowIfCancellationRequested(); result.TrySetResult(await operation()); }
                    catch (OperationCanceledException error) { result.TrySetCanceled(error.CancellationToken); }
                    catch (Exception error) { result.TrySetException(error); }
                });
                if (!running)
                { running = true; _ = Task.Run(Drain); }
            }
            using var cancellation = token.Register(() => { lock (gate) if (pending.Remove(key)) result.TrySetCanceled(token); });
            return await result.Task;
        }
        async Task Drain()
        {
            while (true)
            {
                Func<Task> work;
                lock (gate)
                { if (pending.Count == 0) { running = false; return; } var first = pending.First(); pending.Remove(first.Key); work = first.Value; }
                await work();
            }
        }
    }
    sealed class Device(bool? seeks)
    {
        public readonly OrderedReads Reads = new();
        public bool Sequential => seeks == true;
        public readonly Lane Lane = seeks switch
        {
            true => new(1, 1, 50),
            false => new(8, 4, 50),
            null => new(2, 2, 50)
        };
    }
}
