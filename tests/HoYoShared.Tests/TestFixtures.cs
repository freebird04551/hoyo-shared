using System.IO.Compression;

internal static class TestFixtures
{
    public static Engine CreateIdleEngine(Workspace settings, Official? source = null,
        Action<string>? onBoundary = null, CancellationToken token = default, Action<string>? report = null)
    {
        var engine = new Engine(settings, report ?? (_ => { }), token, source) { Context = { IdleCheck = () => { } } };
        if (onBoundary != null) engine.Context.TransactionBoundary = onBoundary;
        return engine;
    }

    public static async Task<OperationMetrics> MeasureUpdate(Engine engine)
    {
        using var metrics = OperationMetrics.Start();
        await engine.Update();
        return metrics;
    }

    public static async Task<bool> CancelAfterPreparation(Workspace settings, Official source)
    {
        using var stop = new CancellationTokenSource();
        using var engine = CreateIdleEngine(settings, source, phase => { if (phase == "prepared") stop.Cancel(); }, stop.Token);
        return await TestRun.FailsWithAsync(engine.Update, error => stop.IsCancellationRequested && error is OperationCanceledException);
    }

    public static async Task RebuildStandalone(this Engine engine, Entry entry, string target,
        Dictionary<ChunkKey, List<LocalChunk>> index)
    {
        var context = engine.Context;
        var resources = engine.Resources;
        try
        {
            var windows = TaskReadPlan.Create(index, resources.Scheduler.Policy.WindowBytes, context.Token);
            using var hashes = new Hashes(context.Workspace.DataDir, context.Token,
                (e, read) => context.Progress.Bytes($"校验重建文件 {e.Name}", read, e.Size));
            await resources.Reconstruct(entry, target, new() { Index = index, Windows = windows },
                hashes, context.Token, Native.TryStamp(target, confirmPath: true));
        }
        finally { resources.Resolver.LocalChunks.Clear(); }
    }

    public static HashSet<ChunkKey> ChunkKeys(IEnumerable<Entry> targets) =>
        targets.SelectMany(file => file.Chunks).Select(chunk => chunk.Key).ToHashSet();

    public static void IndexAll(Dictionary<ChunkKey, List<LocalChunk>> index, Manifest manifest, string root,
        CancellationToken token = default, Action<string>? report = null)
    {
        using var cache = new ResourceIndex(root);
        cache.Add(index, manifest, root, ChunkKeys(manifest.Entries), token, report);
    }

    // Preserve caller order. Some tests deliberately put the global client first.
    public static Workspace Workspace(string root, string game, params string[] regions) =>
        HoYoShared.Core.Workspace.Create(root, game, regions.Select(id => new ClientPath(id, Path.Combine(root, id switch
        {
            "cn" => "CN", "global" => "Global", "bili" => "Bili",
            _ => throw new ArgumentOutOfRangeException(nameof(regions))
        }))));

    public static (byte[] Bytes, Entry Entry) LocalResource()
    {
        var bytes = "reusable game resource fixture"u8.ToArray();
        return (bytes, FileEntry("GenshinImpact_Data/StreamingAssets/AssetBundles/a.blk", bytes, "", "chunk-id"));
    }

    public static bool CanOpenExclusively(string path, long? expectedLength = null)
    {
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return !file.IsInvalid && (expectedLength == null || RandomAccess.GetLength(file) == expectedLength);
        }
        catch (IOException) { return false; }
    }

    public static bool WriterBlocked(string path) => TestRun.FailsWith<IOException>(() =>
    {
        using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    });

    public static void InitializeClients(Workspace workspace, string version, bool includeCps = false)
    {
        foreach (var client in workspace.ClientsInOrder)
        {
            Directory.CreateDirectory(Path.Combine(client.Directory, client.Info.DataDirectory));
            string config = $"[General]\ngame_version={version}\nchannel={client.Info.Channel}\n";
            if (includeCps) config += $"cps={client.Info.Cps}\n";
            File.WriteAllText(Path.Combine(client.Directory, "config.ini"), config);
        }
    }

    public static void MarkPending(Workspace settings) =>
        Json.Write(settings.Layout.TransactionFile, new Transaction(settings.GameId,
            settings.Clients.ToDictionary(x => x.Id, x => Native.Stat(x.Directory).Id)));

    public static Entry InstallProgram(Workspace workspace)
    {
        var client = workspace.ClientsInOrder.Single();
        byte[] program = "existing test executable"u8.ToArray();
        File.WriteAllBytes(Path.Combine(client.Directory, client.Info.Executable), program);
        return FileEntry(client.Info.Executable, program);
    }

    public static byte[] SdkArchive(string path, byte[] content, bool manifestMatches = true)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var output = zip.CreateEntry(path).Open()) output.Write(content);
            using var writer = new StreamWriter(zip.CreateEntry("sdk_pkg_version").Open());
            string md5 = manifestMatches ? Hashes.Digest(content) : new string('0', 32);
            writer.WriteLine(JsonSerializer.Serialize(new { remoteName = path, fileSize = content.Length, md5 }));
        }
        return memory.ToArray();
    }

    public static Entry AddFile(this Dictionary<string, byte[]> payloads, string name, byte[] bytes)
    {
        var entry = FileEntry(name, bytes);
        payloads[entry.Md5] = bytes;
        return entry;
    }

    public static Chunk CompressedChunk(string id, byte[] raw, byte[] encoded) =>
        new() { Id = id, Size = raw.Length, Md5 = Hashes.Digest(raw), CompressedSize = encoded.Length, CompressedMd5 = Hashes.Digest(encoded) };

    public static Chunk ChunkAt(byte[] data, int offset, int size, string id = "") =>
        new() { Id = id, Offset = offset, Size = size, Md5 = Hashes.DigestMemory(data.AsMemory(offset, size)) };

    public static Entry FileEntry(string name, byte[] data, string prefix = "https://fixture.mihoyo.com", string? chunkId = null)
    {
        string digest = Hashes.Digest(data);
        return new()
        {
            Name = name, Md5 = digest, Size = data.Length,
            Chunks = [new() { Id = chunkId ?? digest, Md5 = digest, Size = data.Length, CompressedSize = data.Length }],
            Download = new() { UrlPrefix = prefix }
        };
    }

    public static Entry ChunkedEntry(string name, byte[][] blocks, string idPrefix = "")
    {
        var chunks = new List<Chunk>(blocks.Length);
        long offset = 0;
        foreach (var (i, block) in blocks.Index())
        {
            chunks.Add(new() { Id = idPrefix + i, Offset = offset, Size = block.Length, CompressedSize = block.Length, Md5 = Hashes.Digest(block) });
            offset += block.Length;
        }
        return new() { Name = name, Size = offset, Md5 = Hashes.Digest(FixtureBytes.Concat(blocks)),
            Chunks = chunks, Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
    }

    public static Manifest ClientManifest(ClientInfo client, string version, string resourceName,
        byte[] resource, byte[] executable, string prefix) => new()
    {
        Version = version,
        Entries = [FileEntry(client.DataDirectory + resourceName, resource, prefix), FileEntry(client.Executable, executable, prefix)]
    };
}

internal abstract class FixtureOfficial(GameDefinition game) : Official(game)
{
    internal override async Task DownloadPackage(ChannelSdk package, FileStream output, CancellationToken token)
    {
        var data = await Get(package.Url, checked((int)package.Size), token);
        if (data.Length != package.Size || Hashes.Digest(data) != package.Md5)
            throw new InvalidDataException("官方组件下载不完整，请重试。");
        await output.WriteAsync(data, token);
    }
}

internal class MultiGameOfficial(GameDefinition game, Dictionary<string, Manifest> manifests, Dictionary<string, byte[]> data) : FixtureOfficial(game)
{
    public Manifest this[string region] => manifests[region];
    public Dictionary<string, byte[]> Data { get; } = data;
    public List<string> Requests { get; } = [];
    public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(this[region]);
    public override Task<byte[]> Get(string url, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (Requests) Requests.Add(url);
        return Task.FromResult(Data[url.Split('/').Last()]);
    }
}

internal sealed class CountingSource(GameDefinition game) : Official(game)
{
    public int Calls { get; private set; }
    public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
    {
        Calls++;
        throw new InvalidOperationException("Network must not be reached.");
    }
}

internal sealed class TestJournal(Action<string>? onCapture = null) : IChangeJournal
{
    public JournalPoint Point = new(1, 0, 10);
    public List<FileChange> Changes = [];
    public bool Lost, Unavailable;
    public async Task Update(Workspace settings, Official source, Action? beforeSharing, Action<string>? report = null)
    {
        string sharing = $"整理{settings.ScopeName}共享资源关系…";
        using var engine = TestFixtures.CreateIdleEngine(settings, source, report: message =>
        {
            report?.Invoke(message);
            if (message == sharing) beforeSharing?.Invoke();
        });
        engine.Context.Journal = this;
        await engine.Update();
    }
    public JournalPoint? Capture(string root)
    {
        onCapture?.Invoke(root);
        return Unavailable ? null : Point;
    }
    public bool Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token, Func<FileChange, bool> visit) =>
        !Lost && current.Covers(previous) && Changes.All(visit);
}

internal sealed class StreamHandler(Func<int, Stream> open, long? contentLength = null) : HttpMessageHandler
{
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var content = new StreamContent(open(Interlocked.Increment(ref Calls)));
        if (contentLength.HasValue) content.Headers.ContentLength = contentLength;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

internal sealed class Fragmented(byte[] bytes, int maximum) : MemoryStream(bytes, writable: false)
{
    int reads;
    public override bool CanSeek => false; // StreamContent must not infer a missing Content-Length.
    public Action<int>? ReadCompleted { get; init; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        int count = await base.ReadAsync(buffer[..Math.Min(maximum, buffer.Length)], token);
        ReadCompleted?.Invoke(++reads);
        return count;
    }
}

internal sealed class LateReadStream : MemoryStream
{
    public readonly TaskCompletionSource Entered = TestRun.Signal(), Release = TestRun.Signal(), Finished = TestRun.Signal();
    public int Calls;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        Calls++;
        Entered.TrySetResult();
        await Release.Task;
        buffer.Span.Fill(0x3c);
        Finished.TrySetResult();
        return buffer.Length;
    }
}
