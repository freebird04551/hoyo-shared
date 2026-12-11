using HoYoShared.Core;

internal static class ChunkRequestTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok) { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        var requests = new ChunkRequests();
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
        bool stopped = false;
        try { await first; } catch (OperationCanceledException) { stopped = true; }
        Test("Cancelling one consumer leaves the shared read alive for its other consumers", stopped && reads == 1 && followers.All(x => !x.IsCompleted));
        release.SetResult();
        var results = await Task.WhenAll(followers);
        Test("Concurrent consumers share one verified payload without copying the buffer", reads == 1 && results.All(x => ReferenceEquals(x, bytes)));
        await requests.Get(key, Read, timeout.Token);
        Test("Completed payloads are released rather than kept in an unbounded memory cache", reads == 2);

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
        try { await Task.WhenAll(cancelledTasks).WaitAsync(timeout.Token); } catch (OperationCanceledException) { }
        Test("The last cancelled consumer cancels and drains the underlying read", drained && cancelledTasks.All(x => x.IsCanceled) && !timeout.IsCancellationRequested);
        Test("An all-cancelled chunk can be requested again", ReferenceEquals(await requests.Get(key, Read, timeout.Token), bytes));

        var fail = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        Task<byte[]> Fail(CancellationToken _) { attempts++; return fail.Task; }
        var failing = Enumerable.Range(0, 4).Select(_ => requests.Get(key, Fail, timeout.Token)).ToArray();
        var error = new InvalidDataException("shared chunk failed");
        fail.SetException(error);
        try { await Task.WhenAll(failing); } catch (InvalidDataException) { }
        Test("A failed shared request reaches every consumer without duplicate retries", attempts == 1 && failing.All(x => ReferenceEquals(x.Exception!.InnerException, error)));
        Test("Failed requests are removed so a later attempt can succeed", ReferenceEquals(await requests.Get(key, Read, timeout.Token), bytes));

        string root = Path.Combine(temporaryRoot, "SharedChunkIntegration");
        var settings = Settings.Create(root, "genshin", [new("cn", Path.Combine(root, "CN"))]);
        Directory.CreateDirectory(settings.ClientDirectory("cn"));
        File.WriteAllText(Path.Combine(settings.ClientDirectory("cn"), "config.ini"), "[General]\ngame_version=0.0.0\n");
        using var source = new RepeatedSource(settings.Game);
        using (var engine = new Engine(settings, _ => { }, timeout.Token, source) { IdleCheck = () => { } }) await engine.Update();
        Test("Two rebuilt files download their eight concurrent identical chunks only once", source.Requests == 1);
        Test("Request sharing retains whole-file verification and a reusable chunk cache", source.Manifest.Entries.All(entry => Hashes.Digest(Paths.Safe(settings.ClientDirectory("cn"), entry.Name)) == entry.Md5)
            && Hashes.Digest(Paths.Safe(settings.CacheDir, "chunks/" + source.Chunk.Md5 + ".chunk")) == source.Chunk.Md5
            && !Paths.Files(settings.CacheDir).Any(path => path.EndsWith(".part")));
        return passed;
    }

    sealed class RepeatedSource : Official
    {
        readonly byte[] bytes = new byte[65536];
        public Chunk Chunk { get; }
        public Manifest Manifest { get; }
        public int Requests;
        public RepeatedSource(GameDefinition game) : base(game)
        {
            new Random(57).NextBytes(bytes);
            Chunk = new() { Id = "shared", Md5 = Hashes.Digest(bytes), Size = bytes.Length, CompressedSize = bytes.Length };
            var content = Enumerable.Range(0, 4).SelectMany(_ => bytes).ToArray();
            Manifest = new() { Version = "1.0.0", Entries = Enumerable.Range(0, 2).Select(i => new Entry
            {
                Name = game.Client("cn").DataDirectory + "/StreamingAssets/" + i + ".blk", Size = content.Length, Md5 = Hashes.Digest(content),
                Chunks = Enumerable.Range(0, 4).Select(part => Chunk with { Offset = part * bytes.Length }).ToList(), Download = new() { UrlPrefix = "https://fixture.mihoyo.com" }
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
