using Microsoft.Win32.SafeHandles;

internal static class LocalChunkReaderTests
{
    public static async Task RunAsync(TestRun tests)
    {
        string root = tests.CreateDirectory("LocalReader");
        string path = Path.Combine(root, "source.bin");
        var content = FixtureBytes.Seeded(29, 65536); File.WriteAllBytes(path, content);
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
        tests.Check("Concurrent block reads use independent offsets on a single shared file handle", handles.Count == 1
            && results.Index().All(x => x.Item.Span.SequenceEqual(content.AsSpan(offsets[x.Index], 1024))));
        reader.Clear();
        tests.Check("Ending a read phase closes idle handles before source files are changed",
            handles.All(x => x.IsClosed) && TestFixtures.CanOpenExclusively(path, content.Length));
        string sibling = Path.Combine(root, "sibling.bin");
        File.WriteAllBytes(sibling, [7]);
        await reader.Read(path, 0, 1, default);
        await reader.Read(sibling, 0, 1, default);
        int opened = handles.Count;
        reader.Clear(path);
        File.WriteAllBytes(path, [9]);
        tests.Check("Targeted eviction reopens the changed file and keeps the unrelated reader",
            (await reader.Read(sibling, 0, 1, default)).Span[0] == 7 && handles.Count == opened
            && (await reader.Read(path, 0, 1, default)).Span[0] == 9 && handles.Count == opened + 1);
        reader.Clear();
        File.WriteAllBytes(path, content);
        var pending = offsets.Select(offset => reader.Read(path, offset, 1024, default)).ToArray();
        reader.Clear();
        var preserved = await Task.WhenAll(pending);
        reader.Clear();
        tests.Check("Clearing retained handles does not interrupt active or queued readers", handles.All(x => x.IsClosed)
            && preserved.Index().All(x => x.Item.Span.SequenceEqual(content.AsSpan(offsets[x.Index], 1024))));
        for (int i = 0; i < 40; i++)
        {
            string file = Path.Combine(root, "other-" + i); File.WriteAllBytes(file, [(byte)i]);
            if ((await reader.Read(file, 0, 1, default)).Span[0] != i) throw new Exception("Wrong source");
        }
        tests.Check("Reading many sources evicts idle handles without exceeding the fixed limit", peak <= LocalChunkReader.MaxHandles && handles.Count(x => !x.IsClosed) == LocalChunkReader.MaxHandles);
        reader.Clear();
        tests.Check("Clearing the bounded source cache releases every retained handle", handles.All(x => x.IsClosed));
        bool shortRead = await TestRun.FailsWithAsync<EndOfStreamException>(
            () => reader.Read(path, content.Length - 1, 2, default));
        reader.Clear();
        tests.Check("Truncated local blocks fail without leaking a reader lease", shortRead && handles.All(x => x.IsClosed));
        cancelOnOpen = true;
        bool stopped = await TestRun.FailsWithAsync<OperationCanceledException>(() => reader.Read(path, 0, 1024, cancel.Token));
        reader.Clear(); cancelOnOpen = false;
        tests.Check("Cancellation after opening a source releases its lease and handle", stopped && handles.All(x => x.IsClosed));
        tests.Check("The source reader remains usable after cancelled or failed reads", (await reader.Read(path, 0, 3, default)).Span.SequenceEqual(content.AsSpan(0, 3)));
        reader.Clear();

        var settings = TestFixtures.Workspace(Path.Combine(root, "Integration"), "genshin", "cn");
        TestFixtures.InitializeClients(settings, "0.0.0");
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
        byte[] repeated = [.. parts[0], .. parts[1], .. parts[0]];
        old = old with { Size = repeated.Length, Md5 = Hashes.Digest(repeated),
            Chunks = [.. old.Chunks, old.Chunks[0] with { Offset = 2 * parts[0].Length }] };
        FixtureBytes.Write(original, repeated);
        var layout = settings.Layout;
        var program = TestFixtures.InstallProgram(settings);
        Json.Write(layout.Manifest("cn"), new Manifest { Version = "0.0.0", Entries = [old, program] });
        var latest = new Manifest { Version = "1.0.0", Entries = [Entry("new-a.blk", 1, 0), Entry("new-b.blk", 0, 0)] };
        var source = new MultiGameOfficial(game, new() { ["cn"] = latest }, []);
        latest.Entries.Add(program);
        using var engine = TestFixtures.CreateIdleEngine(settings, source);
        var present = new List<bool>();
        engine.Context.TransactionBoundary = step => { if (step == "file-verified") present.Add(File.Exists(original)); };
        await engine.Update();
        tests.Check("Only the last verified consumer releases its obsolete block source", present.SequenceEqual([true, false]));
        tests.Check("Local source handles are released before removing obsolete resources", source.Requests.Count == 0 && !File.Exists(original) && !File.Exists(layout.TransactionFile)
            && latest.Entries.All(entry => Hashes.Digest(Paths.Safe(settings.ClientDirectory("cn"), entry.Name)) == entry.Md5));
        var index = new Dictionary<ChunkKey, List<LocalChunk>> { [(Hashes.Digest(content), content.Length)] = [new(path, 0)] };
        var standalone = TestFixtures.FileEntry("standalone.bin", content, "", "local");
        var key = standalone.Chunks.Single().Key;
        await engine.RebuildStandalone(standalone, Path.Combine(root, "fallback.bin"),
            new() { [key] = [new(Path.Combine(root, "retired"), 0) { Aliases = [path] }] });
        tests.Check("A retired primary still uses the linked source without downloading", source.Requests.Count == 0);
        await engine.RebuildStandalone(standalone, Path.Combine(root, "standalone.bin"), index);
        tests.Check("Standalone reconstruction closes source handles while the engine remains alive", TestFixtures.CanOpenExclusively(path, content.Length));
        string before = Native.Stat(path).Id;
        await engine.RebuildStandalone(standalone, path, index);
        tests.Check("A retained read-only source does not block atomic replacement of its own name", Native.Stat(path).Id != before && Hashes.Digest(path) == standalone.Md5);
        bool rejected = await TestRun.FailsWithAsync<InvalidDataException>(
            () => engine.RebuildStandalone(standalone with { Md5 = new string('0', 32) }, Path.Combine(root, "invalid.bin"), index));
        tests.Check("Failed whole-file verification also closes retained source handles", rejected && TestFixtures.CanOpenExclusively(path, content.Length));
    }
}
