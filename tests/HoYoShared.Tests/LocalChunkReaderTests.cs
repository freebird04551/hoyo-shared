using HoYoShared.Core;
using Microsoft.Win32.SafeHandles;

internal static class LocalChunkReaderTests
{
    public static int Run(string temporaryRoot) => RunAsync(temporaryRoot).GetAwaiter().GetResult();
    static async Task<int> RunAsync(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, bool ok) { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(temporaryRoot, "LocalReader"); Directory.CreateDirectory(root);
        string path = Path.Combine(root, "source.bin");
        byte[] content = new byte[65536]; new Random(29).NextBytes(content); File.WriteAllBytes(path, content);
        var handles = new List<SafeFileHandle>();
        int peak = 0;
        using var cancel = new CancellationTokenSource();
        bool cancelOnOpen = false;
        using var reader = new LocalChunkReader { OpenFile = file =>
        {
            var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess);
            handles.Add(handle); peak = Math.Max(peak, handles.Count(x => !x.IsClosed));
            if (cancelOnOpen) cancel.Cancel();
            return handle;
        } };
        var offsets = Enumerable.Range(0, 64).Select(i => i * 701).ToArray();
        var results = await Task.WhenAll(offsets.Select(offset => reader.Read(path, offset, 1024, default)));
        Test("Concurrent block reads use independent offsets on a single shared file handle", handles.Count == 1 && results.Select((bytes, i) => bytes.Span.SequenceEqual(content.AsSpan(offsets[i], 1024).ToArray())).All(x => x));
        reader.Clear();
        using (var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Test("Ending a read phase closes idle handles before source files are changed", handles.All(x => x.IsClosed) && exclusive.Length == content.Length);
        var pending = offsets.Select(offset => reader.Read(path, offset, 1024, default)).ToArray();
        reader.Clear();
        var preserved = await Task.WhenAll(pending);
        reader.Clear();
        Test("Clearing retained handles does not interrupt active or queued readers", handles.All(x => x.IsClosed)
            && preserved.Select((bytes, i) => bytes.Span.SequenceEqual(content.AsSpan(offsets[i], 1024).ToArray())).All(x => x));
        for (int i = 0; i < 40; i++)
        {
            string file = Path.Combine(root, "other-" + i); File.WriteAllBytes(file, [(byte)i]);
            if ((await reader.Read(file, 0, 1, default)).Span[0] != i) throw new Exception("Wrong source");
        }
        Test("Reading many sources evicts idle handles without exceeding the fixed limit", peak <= LocalChunkReader.MaxHandles && handles.Count(x => !x.IsClosed) == LocalChunkReader.MaxHandles);
        reader.Clear();
        Test("Clearing the bounded source cache releases every retained handle", handles.All(x => x.IsClosed));
        bool shortRead = false;
        try { await reader.Read(path, content.Length - 1, 2, default); } catch (EndOfStreamException) { shortRead = true; }
        reader.Clear();
        Test("Truncated local blocks fail without leaking a reader lease", shortRead && handles.All(x => x.IsClosed));
        cancelOnOpen = true;
        bool stopped = false;
        try { await reader.Read(path, 0, 1024, cancel.Token); } catch (OperationCanceledException) { stopped = true; }
        reader.Clear(); cancelOnOpen = false;
        Test("Cancellation after opening a source releases its lease and handle", stopped && handles.All(x => x.IsClosed));
        Test("The source reader remains usable after cancelled or failed reads", (await reader.Read(path, 0, 3, default)).Span.SequenceEqual(content[..3]));
        reader.Clear();

        var settings = Settings.Create(Path.Combine(root, "Integration"), "genshin", [new("cn", Path.Combine(root, "Integration", "CN"))]);
        Directory.CreateDirectory(settings.ClientDirectory("cn"));
        File.WriteAllText(Path.Combine(settings.ClientDirectory("cn"), "config.ini"), "[General]\ngame_version=0.0.0\n");
        var game = settings.Game;
        var parts = new[] { content[..8192], content[8192..16384] };
        Entry Entry(string name, int first, int second)
        {
            var bytes = parts[first].Concat(parts[second]).ToArray();
            return new() { Name = game.Client("cn").DataDirectory + "/StreamingAssets/" + name, Size = bytes.Length, Md5 = Hashes.Digest(bytes),
                Chunks = new[] { first, second }.Select((part, i) => new Chunk { Id = "part" + part, Md5 = Hashes.Digest(parts[part]), Size = parts[part].Length, CompressedSize = parts[part].Length, Offset = i * parts[part].Length }).ToList() };
        }
        var old = Entry("old.blk", 0, 1);
        string original = Paths.Safe(settings.ClientDirectory("cn"), old.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!); File.WriteAllBytes(original, parts[0].Concat(parts[1]).ToArray());
        var layout = new WorkspaceLayout(settings);
        Json.Write(layout.Manifest("cn"), new Manifest { Version = "0.0.0", Entries = [old] });
        var latest = new Manifest { Version = "1.0.0", Entries = [Entry("new-a.blk", 1, 0), Entry("new-b.blk", 0, 0)] };
        using var source = new LocalOnly(game, latest);
        using var engine = new Engine(settings, _ => { }, source: source) { IdleCheck = () => { } };
        await engine.Update();
        Test("Local source handles are released before switching and deleting the previous client", source.Requests == 0 && !File.Exists(original) && !File.Exists(layout.TransactionFile)
            && latest.Entries.All(entry => Hashes.Digest(Paths.Safe(settings.ClientDirectory("cn"), entry.Name)) == entry.Md5));
        var index = new Dictionary<(string, int), List<LocalChunk>> { [(Hashes.Digest(content), content.Length)] = [new(path, 0)] };
        var standalone = new Entry { Name = "standalone.bin", Size = content.Length, Md5 = Hashes.Digest(content), Chunks = [new() { Id = "local", Md5 = Hashes.Digest(content), Size = content.Length, CompressedSize = content.Length }] };
        await engine.Reconstruct(standalone, Path.Combine(root, "standalone.bin"), index, []);
        using (var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Test("Standalone reconstruction closes source handles while the engine remains alive", exclusive.Length == content.Length);
        string before = Native.Stat(path).Id;
        await engine.Reconstruct(standalone, path, index, []);
        Test("A retained read-only source does not block atomic replacement of its own name", Native.Stat(path).Id != before && Hashes.Digest(path) == standalone.Md5);
        bool rejected = false;
        try { await engine.Reconstruct(standalone with { Md5 = new string('0', 32) }, Path.Combine(root, "invalid.bin"), index, []); } catch (InvalidDataException) { rejected = true; }
        using (var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Test("Failed whole-file verification also closes retained source handles", rejected && exclusive.Length == content.Length);
        return passed;
    }
    sealed class LocalOnly(GameDefinition game, Manifest manifest) : Official(game)
    {
        public int Requests;
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(manifest);
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) { Requests++; throw new Exception("Unexpected download"); }
    }
}
