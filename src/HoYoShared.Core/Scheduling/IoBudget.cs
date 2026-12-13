namespace HoYoShared.Core;

// A FIFO byte/operation budget. Queued cancellation never consumes a permit.
internal sealed class IoBudget(int capacity)
{
    readonly object gate = new();
    readonly int maximum = capacity;
    readonly LinkedList<Waiter> waiting = new();
    int used, limit = capacity;
    internal int Used { get { lock (gate) return used; } }
    void Granted(int weight)
    {
        used += weight;
        if (maximum == 512 * 1024 * 1024) OperationMetrics.Active.Value?.Payload(used);
    }
    sealed record Waiter(int Weight, TaskCompletionSource<IDisposable> Result);
    public IDisposable? TryAcquire(int weight)
    {
        if (weight < 0 || weight > maximum)
            throw new ArgumentOutOfRangeException(nameof(weight));
        lock (gate)
        {
            if (waiting.Count != 0 || used + weight > limit)
                return null;
            Granted(weight);
            return new Lease(this, weight);
        }
    }
    public async Task<IDisposable> Acquire(int weight, CancellationToken token)
    {
        if (weight < 0 || weight > maximum)
            throw new ArgumentOutOfRangeException(nameof(weight));
        token.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (gate)
        {
            if (waiting.Count == 0 && used + weight <= limit)
            { Granted(weight); return new Lease(this, weight); }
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
        while (waiting.First is { } first && used + first.Value.Weight <= limit)
        {
            waiting.RemoveFirst();
            Granted(first.Value.Weight);
            first.Value.Result.SetResult(new Lease(this, first.Value.Weight));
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
    readonly IoBudget memory = new(512 * 1024 * 1024);
    readonly Lane network = new(16, 8, 180), cpu = new(Math.Clamp(Environment.ProcessorCount, 1, 8), Math.Clamp(Environment.ProcessorCount / 2, 1, 4), 80);
    internal int ReservedBytes => memory.Used;
    public void Retry() => network.Backoff();
    public int ParallelFiles => Policy.Files;
    public int Prefetch => Policy.Available < (1L << 30) ? 2 : 4;
    public Task<IDisposable> Reserve(int bytes, CancellationToken token) { memory.Resize(Policy.PayloadBytes); return memory.Acquire(bytes, token); }
    internal IDisposable? TryReserve(int bytes) { memory.Resize(Policy.PayloadBytes); return memory.TryAcquire(bytes); }
    public Task<T> Network<T>(Func<Task<T>> operation, CancellationToken token, long bytes) => network.Run(operation, token, bytes, () => Policy.Available < (1L << 30) ? 4 : 16);
    public Task<T> Decode<T>(Func<Task<T>> operation, CancellationToken token, long bytes, Func<T, long>? measured = null) => cpu.Run(operation, token, bytes, () => Math.Min(Environment.ProcessorCount, Policy.Available < (1L << 30) ? 1 : Policy.Available < (4L << 30) ? 2 : 8), measured);
    sealed class Lane(int maximum, int initial, double target)
    {
        readonly IoBudget slots = new(maximum);
        readonly ConcurrencyFeedback feedback = new(maximum, initial, target);
        readonly object gate = new();
        public void Backoff() { lock (gate) slots.Resize(feedback.Backoff()); }
        public async Task<T> Run<T>(Func<Task<T>> operation, CancellationToken token, long bytes, Func<int> ceiling, Func<T, long>? measured = null)
        {
            lock (gate)
                slots.Resize(feedback.Constrain(ceiling()));
            using var lease = await slots.Acquire(1, token);
            OperationMetrics.Active.Value?.StartTask();
            feedback.Started();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            bool ok = false;
            try
            { var result = await operation(); bytes = measured?.Invoke(result) ?? bytes; ok = true; return result; }
            finally
            {
                OperationMetrics.Active.Value?.EndTask();
                lock (gate)
                    slots.Resize(feedback.Completed(bytes, timer.Elapsed.TotalMilliseconds, ok));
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
    public Task<T> Read<T>(string path, long offset, Func<Task<T>> operation, CancellationToken token, long bytes = 0)
    {
        var device = For(path);
        return device.Sequential ? device.Reads.Enqueue(path, offset, () => Run(device, operation, token, bytes, null), token) : Run(device, operation, token, bytes, null);
    }
    public Task<T> Run<T>(string path, Func<Task<T>> operation, CancellationToken token, long bytes = 0, Func<T, long>? measured = null) => Run(For(path), operation, token, bytes, measured);
    static async Task<T> Run<T>(Device device, Func<Task<T>> operation, CancellationToken token, long bytes, Func<T, long>? measured)
    {
        using var lease = await device.Slots.Acquire(1, token);
        token.ThrowIfCancellationRequested();
        OperationMetrics.Active.Value?.StartTask();
        device.Feedback.Started();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        bool ok = false;
        try
        { var result = await operation(); bytes = measured?.Invoke(result) ?? bytes; ok = true; return result; }
        finally { OperationMetrics.Active.Value?.EndTask(); device.Completed(bytes, timer.Elapsed.TotalMilliseconds, ok); }
    }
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
    sealed class Device
    {
        public readonly IoBudget Slots;
        public readonly OrderedReads Reads = new();
        public readonly bool Sequential;
        public readonly ConcurrencyFeedback Feedback;
        readonly object gate = new();
        public void Completed(long bytes, double elapsed, bool success)
        { lock (gate) Slots.Resize(Feedback.Completed(bytes, elapsed, success)); }
        public Device(bool? seeks)
        {
            Sequential = seeks == true;
            int maximum = seeks == true ? 1 : seeks == false ? 8 : 2;
            int current = seeks == false ? 4 : Math.Min(2, maximum);
            Feedback = new(maximum, current, 50);
            Slots = new(maximum);
            Slots.Resize(current);
        }
    }
}
