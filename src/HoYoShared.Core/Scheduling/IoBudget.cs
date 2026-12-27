namespace HoYoShared.Core;

// A FIFO byte/operation budget. Queued cancellation never consumes a permit.
internal sealed class IoBudget(int capacity, bool payload = false)
{
    public IoBudget(int capacity, int initial) : this(capacity) => Resize(initial);
    readonly object gate = new();
    readonly int maximum = capacity;
    readonly LinkedList<Waiter> waiting = new();
    int used, limit = capacity;
    internal int Used { get { lock (gate) return used; } }
    Lease Grant(int weight)
    {
        used += weight;
        if (payload) OperationMetrics.Current?.Payload(used);
        return new Lease(this, weight);
    }
    sealed record Waiter(int Weight, TaskCompletionSource<IDisposable> Result);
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
            OperationMetrics.Current?.Queue(waiting.Count);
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
            if (Interlocked.Exchange(ref remaining, null) is { } value)
                lock (value.gate) { value.used -= weight; value.Drain(); }
        }
    }
}

internal sealed class IoScheduler(Func<string, (string Id, bool? Seeks)>? describe = null)
{
    readonly ConcurrentDictionary<string, Device> devices = new();
    readonly ConcurrentDictionary<string, Device> directories = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, (string Id, bool? Seeks)> volumes = new(StringComparer.OrdinalIgnoreCase);
    internal MemoryPolicy Policy { get; set; } = new();
    readonly IoBudget memory = new(MemoryPolicy.MaximumPayload, payload: true);
    readonly Lane network = new(16, 8, 180), cpu = new(Math.Clamp(Environment.ProcessorCount, 1, 8), Math.Clamp(Environment.ProcessorCount / 2, 1, 4), 80);
    internal int ReservedBytes => memory.Used;
    public void Retry() => network.Backoff();
    internal static async Task Complete<T>(TaskCompletionSource<T> result, Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        try { token.ThrowIfCancellationRequested(); result.TrySetResult(await operation(token)); }
        catch (OperationCanceledException error) { result.TrySetCanceled(error.CancellationToken); }
        catch (Exception error) { result.TrySetException(error); }
    }
    public Task<IDisposable> Reserve(int bytes, CancellationToken token) { memory.Resize(Policy.PayloadBytes); return memory.Acquire(bytes, token); }
    public Task<T> Network<T>(Func<Task<T>> operation, CancellationToken token, long bytes) => network.Run(operation, token, bytes, ceiling: Policy.Network);
    public Task<T> Decode<T>(Func<Task<T>> operation, CancellationToken token, long bytes, Func<T, long>? measured = null) => cpu.Run(operation, token, bytes, measured, Policy.Decode);
    // Serialize feedback and resizing together. Never hold the gate while waiting or doing I/O.
    sealed class Lane(int maximum, int initial, double target)
    {
        readonly IoBudget slots = new(maximum, initial);
        readonly ConcurrencyFeedback feedback = new(maximum, initial, target);
        readonly object gate = new();
        public int Limit { get { lock (gate) return feedback.Limit; } }
        public void Backoff() { lock (gate) slots.Resize(feedback.Backoff()); }
        public async Task<T> Run<T>(Func<Task<T>> operation, CancellationToken token, long bytes,
            Func<T, long>? measured = null, int? ceiling = null)
        {
            if (ceiling.HasValue) lock (gate) slots.Resize(feedback.Constrain(ceiling.Value));
            using var lease = await slots.Acquire(1, token);
            token.ThrowIfCancellationRequested();
            lock (gate) feedback.Started();
            var metrics = OperationMetrics.Current;
            metrics?.StartTask();
            long start = Stopwatch.GetTimestamp();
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
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                metrics?.EndTask();
                lock (gate) slots.Resize(feedback.Completed(bytes, elapsed, ok));
            }
        }
    }
    Device For(string path)
    {
        var names = directories.GetAlternateLookup<ReadOnlySpan<char>>();
        if (names.TryGetValue(Path.GetDirectoryName(path.AsSpan()), out var known)) return known;
        return directories.GetOrAdd(Path.GetDirectoryName(Path.GetFullPath(path))!, directory =>
        {
            string volume = Native.VolumeRoot(directory);
            var (id, seeks) = volumes.GetOrAdd(volume, describe ?? Native.StorageDevice);
            return devices.GetOrAdd(id, _ => new(seeks));
        });
    }
    public bool HasSeekPenalty(string path) => For(path).Reads != null;
    const int ParallelThreshold = 32;
    public bool CanPrefetch(string path, int count) => count >= ParallelThreshold && For(path).SolidState;
    // Independent read-only checks. Each worker owns one slot in the caller's batch.
    public void Inspect(string root, int count, CancellationToken token, Action<int> inspect, bool ssdOnly = false, bool serial = false)
    {
        var device = serial || count < ParallelThreshold ? null : For(root);
        int width = device == null || ssdOnly && !device.SolidState ? 1 : Math.Min(4, device.Lane.Limit);
        // Large metadata-only passes can use the SSD's full width unless the lane has backed off.
        if (count >= VerificationScan.LargeBatch && width == 4 && device!.SolidState)
            width = count >= 1024 ? Math.Clamp(Environment.ProcessorCount, 8, 16) : 8;
        if (width == 1)
        {
            for (int i = 0; i < count; i++) { token.ThrowIfCancellationRequested(); inspect(i); }
            return;
        }
        try { Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = width, CancellationToken = token }, inspect); }
        catch (AggregateException error)
        {
            ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
        }
    }
    public Func<int> ReadAhead(string path)
    {
        var disk = For(path).Lane;
        // Leave a network slot for the next file even if this one starts first.
        return () => Math.Clamp(Math.Min(network.Limit, Policy.Network) - 1, 2, Math.Min(8, disk.Limit * 2));
    }
    public Task<T> Read<T>(string path, long offset, Func<Task<T>> operation, CancellationToken token, long bytes = 0)
    {
        var device = For(path);
        Task<T> RunRead(CancellationToken ct) => device.Lane.Run(operation, ct, bytes);
        return device.Reads?.Enqueue(path, offset, RunRead, token) ?? RunRead(token);
    }
    public Task<T> Run<T>(string path, Func<Task<T>> operation, CancellationToken token, long bytes = 0, Func<T, long>? measured = null) => For(path).Lane.Run(operation, token, bytes, measured);
    sealed class OrderedReads
    {
        readonly object gate = new();
        readonly SortedDictionary<(string Path, long Offset, long Sequence), Func<Task>> pending = new(Comparer<(string Path, long Offset, long Sequence)>.Create((a, b) =>
        { int path = string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase); if (path != 0) return path; int offset = a.Offset.CompareTo(b.Offset); return offset != 0 ? offset : a.Sequence.CompareTo(b.Sequence); }));
        long sequence; bool running;
        public async Task<T> Enqueue<T>(string path, long offset, Func<CancellationToken, Task<T>> operation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            (string, long, long) key;
            lock (gate)
            {
                key = (Path.GetFullPath(path), offset, sequence++);
                pending.Add(key, () => Complete(result, operation, token));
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
        public readonly bool SolidState = seeks == false;
        public readonly OrderedReads? Reads = seeks == true ? new() : null;
        public readonly Lane Lane = seeks switch
        {
            true => new(1, 1, 50),
            false => new(8, 4, 50),
            null => new(2, 2, 50)
        };
    }
}
