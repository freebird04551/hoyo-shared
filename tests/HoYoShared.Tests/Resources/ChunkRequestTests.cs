using HoYoShared.Core;

internal static class ChunkRequestTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        var requests = new ChunkRequests<(string, int), byte[]>();
        byte[] bytes = [1, 2, 3];
        var key = (Hashes.Digest(bytes), bytes.Length);
        int reads = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<byte[]> Read(CancellationToken token) { Interlocked.Increment(ref reads); await release.Task.WaitAsync(token); return bytes; }
        using var cancelled = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = requests.Get(key, Read, cancelled.Token);
        var followers = Enumerable.Range(0, 7).Select(_ => requests.Get(key, Read, timeout.Token)).ToArray();
        cancelled.Cancel();
        bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => first);
        tests.Check("Cancelling one consumer leaves the shared read alive for its other consumers", stopped && reads == 1 && followers.All(x => !x.IsCompleted));
        release.SetResult();
        var results = await Task.WhenAll(followers);
        tests.Check("Concurrent consumers share one verified payload without copying the buffer", reads == 1 && results.All(x => ReferenceEquals(x, bytes)));
        await requests.Get(key, Read, timeout.Token);
        tests.Check("Completed payloads are released rather than kept in an unbounded memory cache", reads == 2);

        using var allCancelled = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool drained = false;
        async Task<byte[]> Slow(CancellationToken token)
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return bytes; }
            finally { drained = true; }
        }
        var cancelledTasks = Enumerable.Range(0, 4).Select(_ => requests.Get(key, Slow, allCancelled.Token)).ToArray();
        await entered.Task.WaitAsync(timeout.Token);
        allCancelled.Cancel();
        tests.Check("The last cancelled consumer cancels and drains the underlying read",
            await TestRun.FailsWithAsync<OperationCanceledException>(() => Task.WhenAll(cancelledTasks).WaitAsync(timeout.Token))
            && drained && cancelledTasks.All(x => x.IsCanceled) && !timeout.IsCancellationRequested);
        tests.Check("An all-cancelled chunk can be requested again", ReferenceEquals(await requests.Get(key, Read, timeout.Token), bytes));

        var fail = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        Task<byte[]> Fail(CancellationToken _) { attempts++; return fail.Task; }
        var failing = Enumerable.Range(0, 4).Select(_ => requests.Get(key, Fail, timeout.Token)).ToArray();
        var error = new InvalidDataException("shared chunk failed");
        fail.SetException(error);
        tests.Check("A failed shared request reaches every consumer without duplicate retries",
            await TestRun.FailsWithAsync<InvalidDataException>(() => Task.WhenAll(failing))
            && attempts == 1 && failing.All(x => ReferenceEquals(x.Exception?.InnerException, error)));
        tests.Check("Failed requests are removed so a later attempt can succeed", ReferenceEquals(await requests.Get(key, Read, timeout.Token), bytes));

        string root = Path.Combine(temporaryRoot, "SharedChunkIntegration");
        var settings = TestFixtures.Workspace(root, "genshin", "cn");
        TestFixtures.InitializeClients(settings, "0.0.0");
        using var source = new RepeatedSource(settings.Game);
        source.Manifest.Entries.Add(TestFixtures.InstallProgram(settings));
        using (var engine = TestFixtures.CreateIdleEngine(settings, source, token: timeout.Token))
            tests.Check("Identical files in one client do not count as cross-client sharing",
                await engine.Update() is { SharedFiles: 0, SharedBytes: 0, SavedBytes: 0 });
        tests.Check("Two rebuilt files download their eight concurrent identical chunks only once", source.Requests == 1);
        tests.Check("Request sharing retains whole-file verification without a duplicate chunk-cache write", source.Manifest.Entries.All(entry => Hashes.Digest(Paths.Safe(settings.ClientDirectory("cn"), entry.Name)) == entry.Md5)
            && !File.Exists(Paths.Safe(settings.CacheDir, "chunks/" + source.Chunk.Md5 + ".chunk"))
            && !Paths.Files(settings.CacheDir).Any(path => path.EndsWith(".part")));
        using var blocked = new StalledSource(settings.Game);
        using var stop = new CancellationTokenSource();
        using var pendingEngine = new Engine(settings, _ => { }, stop.Token, blocked);
        using var hashes = new Hashes(settings.DataDir);
        var entry = TestFixtures.FileEntry(settings.Game.Client("cn").DataDirectory + "/StreamingAssets/drain.blk", [8, 9, 10]);
        string target = Path.Combine(root, "cancel.bin");
        var pending = pendingEngine.Resources.Reconstruct(entry, target, [], [], [], hashes, stop.Token);
        await blocked.Started.Task.WaitAsync(timeout.Token);
        stop.Cancel();
        try
        {
            await blocked.Stopping.Task.WaitAsync(timeout.Token);
            tests.Check("The shared file producer keeps its lease and waits for a cancelled transfer",
                !pending.IsCompleted && pendingEngine.Resources.Scheduler.ReservedBytes > 0);
        }
        finally { blocked.Release.TrySetResult(); }
        tests.Check("Cancelled file publication drains all payloads before returning",
            await TestRun.FailsWithAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token))
            && pending.IsCanceled && !timeout.IsCancellationRequested && pendingEngine.Resources.Scheduler.ReservedBytes == 0 && !File.Exists(target));
        return tests.Passed;
    }

    sealed class StalledSource(GameDefinition game) : Official(game)
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); return []; }
            finally { Stopping.TrySetResult(); await Release.Task; }
        }
    }

    sealed class RepeatedSource : Official
    {
        readonly byte[] bytes = FixtureBytes.Seeded(57, 65536);
        public Chunk Chunk { get; }
        public Manifest Manifest { get; }
        public int Requests;
        public RepeatedSource(GameDefinition game) : base(game)
        {
            Chunk = new() { Id = "shared", Md5 = Hashes.Digest(bytes), Size = bytes.Length, CompressedSize = bytes.Length };
            const int repeats = 4;
            string digest = Hashes.Digest(FixtureBytes.Concat(Enumerable.Repeat(bytes, repeats)));
            Manifest = new() { Version = "1.0.0", Entries = Enumerable.Range(0, 2).Select(i => new Entry
            {
                Name = game.Client("cn").DataDirectory + "/StreamingAssets/" + i + ".blk", Size = repeats * bytes.Length, Md5 = digest,
                Chunks = Enumerable.Range(0, repeats).Select(part => Chunk with { Offset = part * bytes.Length }).ToList(), Download = new() { UrlPrefix = "https://fixture.mihoyo.com" }
            }).ToList() };
        }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(Manifest);
        public override async Task<byte[]> Get(string url, int limit, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            await Task.Delay(100, token);
            return bytes;
        }
    }
}
