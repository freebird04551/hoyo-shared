using System.Net;
using HoYoShared.Core;

internal static class ProcessingTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "Processing");
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.bin"), target = Path.Combine(root, "target.bin");
        byte[] content = new byte[8 * 1024 * 1024];
        new Random(73).NextBytes(content);
        File.WriteAllBytes(source, content); File.WriteAllText(target, "old destination");
        using (var cancellation = new CancellationTokenSource())
        {
            tests.Check("Cancelling a native copy preserves the old destination and removes its temporary name", () =>
                TestRun.FailsWith<OperationCanceledException>(() => Native.Copy(source, target, cancellation.Token, (_, _) => cancellation.Cancel()))
                && File.ReadAllText(target) == "old destination" && !Directory.EnumerateFiles(root, "*.copy").Any());
        }
        File.SetAttributes(source, FileAttributes.ReadOnly);
        long copied = 0;
        Native.Copy(source, target, progress: (done, _) => copied = done);
        tests.Check("Native copy reports bytes while preserving file data, time and read-only metadata", () => copied == content.Length
            && File.ReadAllBytes(target).SequenceEqual(content) && File.GetLastWriteTimeUtc(target) == File.GetLastWriteTimeUtc(source)
            && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));

        string tree = Path.Combine(root, "Tree");
        Directory.CreateDirectory(Path.Combine(tree, "Nested"));
        File.WriteAllText(Path.Combine(tree, "a"), "a"); File.WriteAllText(Path.Combine(tree, "Nested", "b"), "b");
        using (var cancellation = new CancellationTokenSource())
            tests.Check("Directory validation can cancel before any cleanup mutation", () => TestRun.FailsWith<OperationCanceledException>(() => Paths.DeleteTree(tree, root, cancellation.Token, _ => cancellation.Cancel())) && Paths.Files(tree).Count() == 2);
        using (var cancellation = new CancellationTokenSource())
            tests.Check("A partially completed owned cleanup can be cancelled and resumed", () =>
            {
                bool cancelled = TestRun.FailsWith<OperationCanceledException>(() => Paths.DeleteTree(tree, root, cancellation.Token, message => { if (message.StartsWith("清理文件")) cancellation.Cancel(); }));
                bool remains = Directory.Exists(tree);
                Paths.DeleteTree(tree, root);
                return cancelled && remains && !Directory.Exists(tree);
            });

        var networkEvents = new List<TransferProgress>();
        using (var network = new Official(GameCatalog.Get("genshin"), new Handler(_ => new MemoryStream(content))) { Progress = networkEvents.Add })
            tests.Check("Official downloads report received bytes without a live network", () => network.Get("https://fixture.mihoyo.com/a", content.Length, default).GetAwaiter().GetResult().SequenceEqual(content)
                && networkEvents.Any(x => x.Bytes > 0 && x.Bytes < content.Length) && networkEvents[^1].Bytes == content.Length);
        var stalled = new Handler(_ => new StalledStream());
        int retries = 0;
        using (var network = new Official(GameCatalog.Get("genshin"), stalled) { ReadTimeout = TimeSpan.FromMilliseconds(25), RetryDelay = _ => TimeSpan.Zero, Progress = x => { if (x.Retry) retries++; } })
        {
            bool timedOut = false;
            try { network.Get("https://fixture.mihoyo.com/stalled", 1024, default).GetAwaiter().GetResult(); }
            catch (TimeoutException) { timedOut = true; }
            tests.Check("A response body that stops returning data has a bounded timeout and retry count", () => timedOut && stalled.Calls == 4 && retries == 3);
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new Handler(_ => new StalledStream(entered));
            using var network = new Official(GameCatalog.Get("genshin"), handler);
            var pending = network.Get("https://fixture.mihoyo.com/cancel", 1024, cancellation.Token);
            entered.Task.GetAwaiter().GetResult(); cancellation.Cancel();
            tests.Check("Cancelling a pending response body exits without retrying", () => TestRun.FailsWith<OperationCanceledException>(() => pending.GetAwaiter().GetResult()) && handler.Calls == 1);
        }

        var settings = TestFixtures.Workspace(Path.Combine(root, "Workspace"), "genshin", "cn", "global");
        byte[] small = [1, 2, 3, 4];
        Entry Entry(string name) => new() { Name = name, Size = small.Length, Md5 = Hashes.Digest(small), Chunks = [new() { Id = "chunk", Md5 = Hashes.Digest(small), Size = small.Length, CompressedSize = small.Length }], Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        Manifest Manifest(ClientInfo client) => new() { Version = "1.0.0", Entries = [Entry(client.Executable), Entry(client.DataDirectory + "/StreamingAssets/AssetBundles/resource.blk")] };
        using var fixture = new Source(settings, small, Manifest);
        using (var cancellation = new CancellationTokenSource())
        using (var engine = new Engine(settings, message => { if (message.StartsWith("校验重建文件")) cancellation.Cancel(); }, cancellation.Token, fixture))
            tests.Check("Cancellation during final reconstruction validation keeps the destination unmodified", () => TestRun.FailsWith<OperationCanceledException>(() => engine.Reconstruct(Entry("a.bin"), Path.Combine(root, "reconstructed"), [], []).GetAwaiter().GetResult())
                && !File.Exists(Path.Combine(root, "reconstructed")) && !File.Exists(Path.Combine(root, "reconstructed.hoyo-part")));
        var messages = new List<string>();
        using (var cancellation = new CancellationTokenSource())
        using (var engine = new Engine(settings, message => { messages.Add(message); if (message.StartsWith("检查可清理的共享资源")) cancellation.Cancel(); }, cancellation.Token, fixture) { Context = { IdleCheck = () => { } } })
            tests.Check("Completion state is not published before cancellable pool maintenance has finished", () => TestRun.FailsWith<OperationCanceledException>(() => engine.Update().GetAwaiter().GetResult()) && !messages.Any(x => x.Contains("已就绪")));
        using (var engine = new Engine(settings, messages.Add, source: fixture) { Context = { IdleCheck = () => { } } })
        {
            string oldState = Path.Combine(settings.DataDir, "state.json");
            File.WriteAllText(oldState, "untouched");
            var result = engine.Update().GetAwaiter().GetResult();
            tests.Check("An update cancelled after commit can resume through sharing and cleanup", () => result.SharedFiles > 0 && !File.Exists(settings.Layout.TransactionFile)
                && messages.Any(x => x.StartsWith("共享资源检查完成")) && messages.Any(x => x.StartsWith("保存已安装资源清单")));
            engine.CheckAsync().GetAwaiter().GetResult();
            tests.Check("No reads or writes depend on a historical state file", () => File.ReadAllText(oldState) == "untouched");
            messages.Clear(); engine.Usage();
            tests.Check("Disk usage scans have explicit start and completion feedback", () => messages[0].StartsWith("正在统计游戏") && messages[^1].StartsWith("占用统计完成"));
            messages.Clear(); engine.ClearCache();
            tests.Check("Cache cleanup has explicit scanning and completion feedback", () => messages[0].StartsWith("扫描并清理") && messages[^1].StartsWith("下载缓存清理完成"));
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var index = new Dictionary<(string, int), List<LocalChunk>>();
            tests.Check("Resource indexing observes cancellation while walking manifest entries", () => TestRun.FailsWith<OperationCanceledException>(() => ResourcePreparation.AddIndex(index, Manifest(settings.Game.Client("cn")), settings.Clients[0].Directory, cancellation.Token, _ => cancellation.Cancel())));
        }
        return tests.Passed;
    }

    sealed class Handler(Func<HttpRequestMessage, Stream> stream) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream(request)) });
        }
    }
    sealed class StalledStream(TaskCompletionSource? entered = null) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered?.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    sealed class Source(Workspace settings, byte[] data, Func<ClientInfo, Manifest> manifest) : Official(settings.Game)
    {
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(manifest(settings.Game.Client(region)));
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.FromResult(data); }
    }
}
