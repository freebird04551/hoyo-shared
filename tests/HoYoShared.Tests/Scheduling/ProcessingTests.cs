using System.Security.AccessControl;

internal static class ProcessingTests
{
    sealed class ErrorOnce(int status, int seconds) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage((HttpStatusCode)(++Calls == 1 ? status : 200));
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return Task.FromResult(response);
        }
    }
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.CreateDirectory("Processing");
        string source = Path.Combine(root, "source.bin"), target = Path.Combine(root, "target.bin");
        var content = FixtureBytes.Seeded(73, 8 * 1024 * 1024);
        File.WriteAllBytes(source, content); File.WriteAllText(target, "old destination");
        bool DestinationIntact() => File.ReadAllText(target) == "old destination" && !Directory.EnumerateFiles(root, "*.copy").Any();
        using (var cancellation = new CancellationTokenSource())
        {
            tests.Check("Cancelling a native copy preserves the old destination and removes its temporary name",
                TestRun.FailsWith<OperationCanceledException>(() => Native.Copy(source, target, cancellation.Token, (_, _) => cancellation.Cancel())) && DestinationIntact());
        }
        using (File.OpenRead(target))
            tests.Check("Blocked runtime publication preserves the old file and removes the temporary copy",
                TestRun.FailsWith<System.ComponentModel.Win32Exception>(() => Native.Copy(source, target,
                    published: _ => throw new Exception("Unexpected publication"))) && DestinationIntact());
        string alias = Path.Combine(root, "alias.bin");
        foreach (bool runtime in new[] { false, true })
        {
            tests.Check(runtime ? "Runtime publication rejects a linked temporary copy without deleting its alias"
                : "Independent copies reject a linked temporary file before overwriting the destination",
                TestRun.FailsWith<IOException>(() => Native.Copy(source, target, progress: (done, total) =>
                {
                    if (done == total) Native.Link(Directory.EnumerateFiles(root, "*.copy").Single(), alias);
                }, published: runtime ? _ => throw new Exception("Unexpected publication") : null))
                && File.ReadAllText(target) == "old destination" && File.ReadAllBytes(alias).SequenceEqual(content)
                && !Directory.EnumerateFiles(root, "*.copy").Any());
            File.Delete(alias);
        }
        foreach (bool replace in new[] { false, true })
        {
            var staged = new FileInfo(replace ? target : Path.Combine(root, "staged.bin"));
            string? prior = Native.TryStamp(staged.FullName)?.Id;
            Action? restore = null;
            try
            {
                tests.Check(replace ? "An unreadable runtime copy preserves the existing destination and its identity"
                    : "An unreadable runtime file cannot receive a proof after rename",
                    TestRun.FailsWith(() => Native.Copy(source, staged.FullName, progress: (done, total) =>
                    {
                        if (done != total) return;
                        var temp = new FileInfo(Directory.EnumerateFiles(root, "*.copy").Single());
                        restore = TestDirectory.DenyAccess(temp.GetAccessControl(), acl => (File.Exists(temp.FullName) ? temp : staged).SetAccessControl(acl),
                            FileSystemRights.ReadData);
                    }, published: _ => throw new Exception("Unexpected proof")), e => e is System.ComponentModel.Win32Exception { NativeErrorCode: 5 })
                    && restore != null && staged.Exists && File.ReadAllBytes(source).SequenceEqual(content)
                    && !Directory.EnumerateFiles(root, "*.copy").Any()
                    && (!replace || Native.Stat(target).Id == prior && File.ReadAllText(target) == "old destination"));
            }
            finally { if (staged.Exists && Native.Stat(staged.FullName).Id != prior) restore?.Invoke(); }
        }
        string late = Path.Combine(root, "late.bin");
        tests.Check("A runtime destination created during copying is never overwritten",
            TestRun.FailsWith<System.ComponentModel.Win32Exception>(() => Native.Copy(source, late,
                progress: (done, total) => { if (done == total) File.WriteAllText(late, "late file"); },
                published: _ => throw new Exception("Unexpected proof")))
            && File.ReadAllText(late) == "late file" && !Directory.EnumerateFiles(root, "*.copy").Any());
        string? temporary = null;
        Native.Copy(source, target, progress: (_, _) => temporary ??= Directory.EnumerateFiles(root, "*.copy").Single(),
            published: _ => File.WriteAllText(temporary!, "new owner"));
        tests.Check("A reused temporary name is left alone after runtime publication",
            File.ReadAllText(temporary!) == "new owner" && File.ReadAllBytes(target).SequenceEqual(content));
        File.SetAttributes(source, FileAttributes.ReadOnly);
        long copied = 0;
        Native.Copy(source, target, progress: (done, _) => copied = done);
        tests.Check("Native copy reports bytes while preserving file data, time and read-only metadata", copied == content.Length
            && File.ReadAllBytes(target).SequenceEqual(content) && File.GetLastWriteTimeUtc(target) == File.GetLastWriteTimeUtc(source)
            && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));

        string tree = Path.Combine(root, "Tree");
        Directory.CreateDirectory(Path.Combine(tree, "Nested"));
        File.WriteAllText(Path.Combine(tree, "a"), "a"); File.WriteAllText(Path.Combine(tree, "Nested", "b"), "b");
        using (var cancellation = new CancellationTokenSource())
            tests.Check("Directory validation can cancel before any cleanup mutation", TestRun.FailsWith<OperationCanceledException>(() => Paths.DeleteTree(tree, root, cancellation.Token, _ => cancellation.Cancel())) && Paths.Files(tree).Count() == 2);
        using (var cancellation = new CancellationTokenSource())
        {
            bool cancelled = TestRun.FailsWith<OperationCanceledException>(() => Paths.DeleteTree(tree, root, cancellation.Token, message => { if (message.StartsWith("清理文件")) cancellation.Cancel(); }));
            bool remains = Directory.Exists(tree);
            Paths.DeleteTree(tree, root);
            tests.Check("A partially completed owned cleanup can be cancelled and resumed", cancelled && remains && !Directory.Exists(tree));
        }

        var networkEvents = new List<TransferProgress>();
        using (var network = new Official(GameCatalog.Get("genshin"), new StreamHandler(_ => new MemoryStream(content))) { Progress = networkEvents.Add })
            tests.Check("Official downloads report received bytes without a live network", (await network.Get("https://fixture.mihoyo.com/a", content.Length, default)).SequenceEqual(content)
                && networkEvents.Any(x => x.Bytes > 0 && x.Bytes < content.Length) && networkEvents[^1].Bytes == content.Length
                && networkEvents.Sum(x => x.Received) == content.Length);
        foreach (var (status, seconds, retry) in new[] { (404, 0, false), (408, 0, true), (429, 0, true), (503, 120, false) })
        {
            var handler = new ErrorOnce(status, seconds);
            using var network = new Official(GameCatalog.Get("genshin"), handler) { RetryDelay = _ => TimeSpan.Zero };
            bool failed = await TestRun.FailsWithAsync<HttpRequestException>(() => network.Get("https://fixture.mihoyo.com/data", 128, default));
            tests.Check($"HTTP {status} respects retry limits and server delays", failed != retry && handler.Calls == (retry ? 2 : 1));
        }
        var limited = new ErrorOnce(429, 5);
        using (var network = new StreamingOfficial(GameCatalog.Get("genshin"), limited))
        {
            var file = TestFixtures.FileEntry("part.bin", [1], "https://cn.mihoyo.com");
            var peer = file with { Download = new() { UrlPrefix = "https://global.hoyoverse.com" } };
            var part = file.Chunks.Single();
            var plan = new TaskReadPlan { Alternatives = new(() => new() { [part.Key] = (peer, part) }) };
            tests.Check("Explicit throttling hands off to a matching alternate before waiting",
                await TestRun.FailsWithAsync<HttpRequestException>(() => network.DownloadChunk(file, part, default, plan)) && limited.Calls == 1);
        }
        var stalled = new StreamHandler(_ => new StalledStream());
        int retries = 0;
        using (var network = new Official(GameCatalog.Get("genshin"), stalled) { ReadTimeout = TimeSpan.FromMilliseconds(25), RetryDelay = _ => TimeSpan.Zero, Progress = x => { if (x.Retry) retries++; } })
        {
            bool timedOut = await TestRun.FailsWithAsync<TimeoutException>(
                () => network.Get("https://fixture.mihoyo.com/stalled", 1024, default));
            tests.Check("A response body that stops returning data has a bounded timeout and retry count", timedOut && stalled.Calls == 4 && retries == 3);
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var entered = TestRun.Signal();
            var handler = new StreamHandler(_ => new StalledStream(entered));
            using var network = new Official(GameCatalog.Get("genshin"), handler);
            var pending = network.Get("https://fixture.mihoyo.com/cancel", 1024, cancellation.Token);
            await entered.Task;
            cancellation.Cancel();
            tests.Check("Cancelling a pending response body exits without retrying",
                await TestRun.FailsWithAsync<OperationCanceledException>(() => pending) && handler.Calls == 1);
        }

        var settings = TestFixtures.Workspace(Path.Combine(root, "Workspace"), "genshin", "cn", "global");
        byte[] small = [1, 2, 3, 4];
        Entry Entry(string name) => TestFixtures.FileEntry(name, small, chunkId: "chunk");
        Manifest Manifest(ClientInfo client) => new() { Version = "1.0.0", Entries = [Entry(client.Executable), Entry(client.DataDirectory + "/StreamingAssets/AssetBundles/resource.blk")] };
        var manifests = settings.ClientsInOrder.ToDictionary(x => x.Info.Id, x => Manifest(x.Info));
        MultiGameOfficial Fixture() => new(settings.Game, manifests, new() { ["chunk"] = small });
        using (var cancellation = new CancellationTokenSource())
        using (var engine = new Engine(settings, message => { if (message.StartsWith("校验重建文件")) cancellation.Cancel(); }, cancellation.Token, Fixture()))
            tests.Check("Cancellation during final reconstruction validation keeps the destination unmodified",
                await TestRun.FailsWithAsync<OperationCanceledException>(() => engine.RebuildStandalone(Entry("a.bin"), Path.Combine(root, "reconstructed"), []))
                && !File.Exists(Path.Combine(root, "reconstructed")) && !File.Exists(Path.Combine(root, "reconstructed.hoyo-part")));
        var messages = new List<string>();
        using (var cancellation = new CancellationTokenSource())
        using (var engine = TestFixtures.CreateIdleEngine(settings, Fixture(), token: cancellation.Token, report: message =>
        {
            messages.Add(message);
            if (message.StartsWith("检查可清理的共享资源")) cancellation.Cancel();
        }))
            tests.Check("Completion state is not published before cancellable pool maintenance has finished",
                await TestRun.FailsWithAsync<OperationCanceledException>(engine.Update) && !messages.Any(x => x.Contains("已就绪")));
        using (var engine = TestFixtures.CreateIdleEngine(settings, Fixture(), report: messages.Add))
        {
            string oldState = Path.Combine(settings.DataDir, "state.json");
            File.WriteAllText(oldState, "untouched");
            var result = await engine.Update();
            tests.Check("An update cancelled after commit can resume through sharing and cleanup", result.SharedFiles > 0 && !File.Exists(settings.Layout.TransactionFile)
                && messages.Any(x => x.StartsWith("共享资源检查完成")) && messages.Any(x => x.StartsWith("保存已安装资源清单")));
            await engine.CheckAsync();
            tests.Check("No reads or writes depend on a historical state file", File.ReadAllText(oldState) == "untouched");
            messages.Clear(); engine.Usage();
            tests.Check("Disk usage scans have explicit start and completion feedback", messages[0].StartsWith("正在统计游戏") && messages[^1].StartsWith("占用统计完成"));
            messages.Clear(); engine.ClearCache();
            tests.Check("Cache cleanup has explicit scanning and completion feedback", messages[0].StartsWith("扫描并清理") && messages[^1].StartsWith("下载缓存清理完成"));
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var index = new Dictionary<ChunkKey, List<LocalChunk>>();
            tests.Check("Resource indexing observes cancellation while walking manifest entries", TestRun.FailsWith<OperationCanceledException>(() => TestFixtures.IndexAll(index, manifests["cn"], settings.Clients[0].Directory, cancellation.Token, _ => cancellation.Cancel())));
        }
    }

    sealed class StalledStream(TaskCompletionSource? entered = null) : ReadOnlyStream
    {
        public override long Position => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered?.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
