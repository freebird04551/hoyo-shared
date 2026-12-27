// Kill a real worker while one raw block is still arriving. Only the HTTP server is simulated.
internal sealed class InterruptedDownload(string root, string mode = "") : HttpMessageHandler
{
    internal const int Size = 32 << 20, Prefix = 12 << 20;
    readonly byte[] bytes = FixtureBytes.Seeded(1201, Size);
    public readonly Workspace Settings = TestFixtures.Workspace(root, "genshin", "cn");
    public int Requests;
    public long Received;
    public int Outstanding;
    long? firstOffset;
    string? notice;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests++;
        int start = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
        if (mode == "ignored") start = 0;
        if (mode == "416" && start > 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        var response = new HttpResponseMessage(start == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(bytes, start, Size - start) };
        if (start > 0) response.Content.Headers.ContentRange = new(mode == "wrong" ? 0 : start, Size - 1, Size);
        return Task.FromResult(response);
    }
    public async Task Run()
    {
        var file = TestFixtures.FileEntry("large.bin", bytes);
        string target = Path.Combine(root, file.Name);
        var source = new StreamingOfficial(Settings.Game, this);
        using var engine = TestFixtures.CreateIdleEngine(Settings, source, report: message =>
        {
            if (message.StartsWith("续传：")) notice = message;
        });
        source.Progress = progress =>
        {
            if (progress.Received > 0) firstOffset ??= progress.Bytes - progress.Received;
            Received += progress.Received;
        };
        if (mode == "kill")
        {
            using var session = engine.Resources.Rebuilds.Open(file, target);
            await source.StreamChunk(file, file.Chunks[0], async (offset, data, token) =>
            {
                await session.WriteRange(0, offset, data, token);
                if (offset + data.Length != Prefix) return;
                File.WriteAllText(Path.Combine(root, "ready.json"), "true");
                await Task.Delay(Timeout.Infinite, token);
            }, engine.Resources.Scheduler, default);
            throw new InvalidOperationException("Expected worker termination");
        }
        if (mode is "corrupt" or "wrong" or "ignored" or "416")
        {
            using var session = engine.Resources.Rebuilds.Open(file, target);
            var prefix = bytes[..Prefix];
            if (mode == "corrupt") prefix[0] ^= 1;
            await session.WriteRange(0, 0, prefix, default);
        }
        await engine.RebuildStandalone(file, target, []);
        Outstanding = engine.Resources.Scheduler.ReservedBytes;
    }
    public void Validate()
    {
        if (firstOffset != (mode is "wrong" or "ignored" or "416" ? 0 : Prefix) ||
            notice == null || !notice.Contains($"{12:F1} MiB 待校验") || !notice.Contains($"还需下载 {20:F1} MiB"))
            throw new InvalidDataException($"Incorrect resume progress: {firstOffset}, {notice}");
        if (Outstanding != 0 || Hashes.Digest(Path.Combine(root, "large.bin")) != Hashes.Digest(bytes))
            throw new InvalidDataException("Incomplete range recovery");
    }
}
