using System.IO.Compression;
using System.Text.Json;
using HoYoShared.Core;

internal static class TestFixtures
{
    public static Engine CreateIdleEngine(Workspace settings, Official? source = null,
        Action<string>? onBoundary = null, CancellationToken token = default, Action<string>? report = null)
    {
        var engine = new Engine(settings, report ?? (_ => { }), token, source) { Context = { IdleCheck = () => { } } };
        if (onBoundary != null) engine.Context.TransactionBoundary = onBoundary;
        return engine;
    }

    public static async Task<bool> CancelAfterPreparation(Workspace settings, Official source)
    {
        using var stop = new CancellationTokenSource();
        using var engine = CreateIdleEngine(settings, source, phase => { if (phase == "prepared") stop.Cancel(); }, stop.Token);
        return await TestRun.FailsWithAsync(engine.Update, error => stop.IsCancellationRequested && error is OperationCanceledException);
    }

    public static async Task RebuildStandalone(this Engine engine, Entry entry, string target,
        Dictionary<(string, int), List<LocalChunk>> index)
    {
        var context = engine.Context;
        var resources = engine.Resources;
        try
        {
            var windows = resources.PlanReads(ChunkKeys([entry]), index);
            using var hashes = new Hashes(context.Workspace.DataDir, context.Token,
                (e, read) => context.Progress.Bytes($"校验重建文件 {e.Name}", read, e.Size));
            var executor = new RebuildExecutor(context, resources.Resolver, resources.Rebuilds,
                entry, index, [], windows, resources.Scheduler.Policy.Files);
            await executor.Run(target, hashes, context.Token);
        }
        finally { resources.Resolver.Clear(); }
    }

    public static HashSet<(string, int)> ChunkKeys(IEnumerable<Entry> targets) =>
        targets.SelectMany(file => file.Chunks).Select(chunk => (chunk.Md5, chunk.Size)).ToHashSet();

    public static void IndexAll(Dictionary<(string, int), List<LocalChunk>> index, Manifest manifest, string root,
        CancellationToken token = default, Action<string>? report = null) =>
        ResourcePreparation.AddStageIndex(index, manifest, root, ChunkKeys(manifest.Entries),
            new StageProgress(report ?? (_ => { })), "查找本地资源", token);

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

    public static void Recover(Workspace settings)
    {
        using var engine = CreateIdleEngine(settings);
        engine.Transactions.Recover();
    }

    // The first client has switched, the second is between renames, the rest are untouched.
    public static Transaction InterruptSwitch(Workspace workspace)
    {
        string id = Guid.NewGuid().ToString("N");
        var layout = workspace.Layout;
        var items = new List<SwitchItem>();
        foreach (var client in workspace.Clients)
        {
            string stage = layout.Stage(client.Id);
            Directory.CreateDirectory(stage);
            Json.Write(Path.Combine(stage, WorkspaceLayout.StageMarker),
                new StageMarker(WorkspaceLayout.MarkerTool, id, client.Id, workspace.GameId));
            items.Add(new(client.Id, client.Directory, stage, layout.Backup(id, client.Id), true)
                { OriginalId = Native.Stat(client.Directory).Id, StageId = Native.Stat(stage).Id });
        }
        Directory.Move(items[0].Root, items[0].Backup);
        Directory.Move(items[0].Stage, items[0].Root);
        Directory.Move(items[1].Root, items[1].Backup);
        var transaction = new Transaction(id, "switching", items) { Schema = 4 };
        Json.Write(layout.TransactionFile, transaction);
        return transaction;
    }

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

internal sealed class MultiGameOfficial(GameDefinition game, Dictionary<string, Manifest> manifests, Dictionary<string, byte[]> data) : Official(game)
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
    public JournalPoint? Capture(string root)
    {
        onCapture?.Invoke(root);
        return Unavailable ? null : Point;
    }
    public IReadOnlyList<FileChange>? Read(string root, JournalPoint previous, JournalPoint current, CancellationToken token) =>
        Lost || previous.Id != current.Id || previous.Next < current.First ? null : Changes;
}

internal sealed class StreamHandler(Func<int, Stream> open, long? contentLength = null) : HttpMessageHandler
{
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var content = new StreamContent(open(Interlocked.Increment(ref Calls)));
        if (contentLength.HasValue) content.Headers.ContentLength = contentLength;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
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
    public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
