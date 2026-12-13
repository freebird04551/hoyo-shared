using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using HoYoShared.Core;
using ZstdSharp;

if (args is ["--crash-child", var childRoot, var childGame, var childBoundary]) return CrashRecoveryTests.Child(childRoot, childGame, childBoundary);
if (args is ["--low-disk-volume", var volumeRoot]) return VolumeFailureTests.Run(volumeRoot);
if (args is ["--rebuild-child", var rebuildRoot, var removeRecord]) return NtfsOptimizationTests.Child(rebuildRoot, bool.Parse(removeRecord));
if (args is ["--patch-child", var patchRoot, var patchPhase]) return SharedPatchTests.Child(patchRoot, patchPhase);

int count = 0;
void Test(string name, Action action) { action(); count++; Console.WriteLine("PASS " + name); }
void Assert(bool ok) { if (!ok) throw new Exception("Assertion failed"); }
void Throws(Action action) { try { action(); } catch (Exception e) when (e is IOException or InvalidDataException or OverflowException or ArgumentException) { return; } throw new Exception("Expected rejection"); }
byte[] V(ulong n) { List<byte> b = []; do { byte x = (byte)(n & 127); n >>= 7; b.Add((byte)(x | (n > 0 ? 128 : 0))); } while (n > 0); return b.ToArray(); }
byte[] Cat(params byte[][] arrays) => arrays.SelectMany(x => x).ToArray();
byte[] B(int n, byte[] b) => Cat(V((ulong)(n * 8 + 2)), V((ulong)b.Length), b);
byte[] S(int n, string s) => B(n, Encoding.UTF8.GetBytes(s));
byte[] N(int n, ulong value) => Cat(V((ulong)(n * 8)), V(value));
byte[] Map(params (string, byte[]?)[] entries)
{
    byte[] payload = Cat(V(0xFFFFFF), Cat(entries.Select(x => Cat(V((ulong)Encoding.UTF8.GetByteCount(x.Item1)), Encoding.UTF8.GetBytes(x.Item1), V((ulong)(x.Item2?.Length ?? 0)), x.Item2 ?? [])).ToArray()));
    byte[] length = new byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);
    return Cat(length, payload, new byte[32]);
}
byte[] Value(string s) { byte[] b = Encoding.UTF8.GetBytes(s); return Cat(V((ulong)b.Length), b); }

string root = Path.Combine(Path.GetTempPath(), "HoYoSharedTests-" + Guid.NewGuid().ToString("N"));
var genshin = GameCatalog.Get("genshin");
Directory.CreateDirectory(root);
try
{
    count += PatchPayloadTests.Run(root);
    count += PatchJournalTests.Run(root);
    count += SharedPatchTests.Run(root);
    count += FlowOptimizationTests.Run(root);
    count += DeltaOptimizationTests.Run(root);
    count += PagePipelineTests.Run(root);
    count += PerformanceTuningTests.Run(root);
    Test("MMKV reads registered game only", () => { using var j = Discovery.ReadLauncher(Map(("other", Value("{}")), ("hk4e_cn", Value("{\"installPath\":\"X:\\\\Game\"}"))), "hk4e_cn"); Assert(j!.RootElement.GetProperty("installPath").GetString() == @"X:\Game"); });
    Test("MMKV last write wins", () => { using var j = Discovery.ReadLauncher(Map(("hk4e_cn", Value("{\"n\":1}")), ("hk4e_cn", Value("{\"n\":2}"))), "hk4e_cn"); Assert(j!.RootElement.GetProperty("n").GetInt32() == 2); });
    Test("MMKV tombstone", () => Assert(Discovery.ReadLauncher(Map(("hk4e_cn", Value("{}")), ("hk4e_cn", null)), "hk4e_cn") == null));
    Test("MMKV truncation", () => Throws(() => Discovery.ReadLauncher([255, 255, 255, 127, 0], "hk4e_cn")));
    Test("MMKV missing game", () => Assert(Discovery.ReadLauncher(Map(("hk4e_global", Value("{}"))), "hk4e_cn") == null));
    Test("MMKV rejects non-object game records", () =>
    {
        foreach (string json in new[] { "[]", "null", "1" })
            Throws(() => Discovery.ReadLauncher(Map(("hk4e_cn", Value(json))), "hk4e_cn"));
    });
    byte[] launcherOld = Map(("hk4e_cn", Value("{\"n\":1}"))), launcherNew = Map(("hk4e_cn", Value("{\"n\":2}")));
    string launcherRecord = Path.Combine(root, "launcher-record.dat");
    Test("Discovery reads installation records while the launcher holds a writable handle without changing them", () =>
    {
        File.WriteAllBytes(launcherRecord, launcherNew);
        using (var writer = new FileStream(launcherRecord, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            using var record = Discovery.ReadLauncherFile(launcherRecord, "hk4e_cn");
            Assert(record!.RootElement.GetProperty("n").GetInt32() == 2 && writer.CanWrite);
        }
        Assert(File.ReadAllBytes(launcherRecord).SequenceEqual(launcherNew));
    });
    Test("Changing installation snapshots are retried before accepting a stable record", () =>
    {
        int reads = 0;
        using var record = Discovery.ReadLauncherSnapshots(() => reads++ == 0 ? launcherOld : launcherNew, "hk4e_cn", default);
        Assert(record!.RootElement.GetProperty("n").GetInt32() == 2 && reads == 4);
    });
    Test("A temporarily incomplete installation record is retried", () =>
    {
        int reads = 0;
        using var record = Discovery.ReadLauncherSnapshots(() => reads++ < 2 ? [0] : launcherNew, "hk4e_cn", default);
        Assert(record!.RootElement.GetProperty("n").GetInt32() == 2 && reads == 4);
    });
    Test("Continuously changing installation records stop after bounded retries", () =>
    {
        int reads = 0;
        Throws(() => Discovery.ReadLauncherSnapshots(() => reads++ % 2 == 0 ? launcherOld : launcherNew, "hk4e_cn", default));
        Assert(reads == 8);
    });
    Test("Cancelling installation discovery interrupts its retry wait", () =>
    {
        using var cancelled = new CancellationTokenSource();
        int reads = 0;
        byte[] Read()
        { if (++reads == 2) cancelled.CancelAfter(10); return [0]; }
        bool stopped = false;
        try
        { Discovery.ReadLauncherSnapshots(Read, "hk4e_cn", cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Assert(stopped && reads == 2);
    });
    Test("Oversized installation record headers are rejected before allocation", () =>
    {
        File.WriteAllBytes(launcherRecord, [255, 255, 255, 255, 0]);
        Throws(() => Discovery.ReadLauncherFile(launcherRecord, "hk4e_cn"));
    });
    Test("Varint overflow", () => Throws(() => { int p = 0; BinaryData.Varint(Enumerable.Repeat((byte)255, 10).ToArray(), ref p); }));
    foreach (string bad in new[] { "../escape", "/root", "C:/file", "a/../b", "a/./b", "a//b", "a:ads", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b" })
        Test("Reject path " + bad, () => Throws(() => Paths.Safe(root, bad)));
    Test("Safe Unicode path", () => Assert(Paths.Inside(Paths.Safe(root, "YuanShen_Data/截图/a.blk"), root)));
    Test("Canonical nonexistent path", () => Assert(Paths.Equal(Paths.Canonical(Path.Combine(root, "new", "path")), Path.Combine(root, "new", "path"))));
    foreach (string u in new[] { "http://autopatchcn.yuanshen.com/a", "https://mihoyo.com.attacker.invalid/a", "https://user@mihoyo.com/a", "https://example.org/a" })
        Test("Reject URL " + u, () => Throws(() => Official.ValidateUrl(new Uri(u))));
    Test("Allow official CDN", () => Official.ValidateUrl(new Uri("https://autopatchcn.yuanshen.com/a")));
    byte[] bytes = Encoding.UTF8.GetBytes("reusable game resource fixture");
    string md5 = Hashes.Digest(bytes);
    var chunk = new Chunk { Id = "chunk-id", Md5 = md5, Offset = 0, Size = bytes.Length, CompressedSize = bytes.Length };
    var entry = new Entry { Name = "GenshinImpact_Data/StreamingAssets/AssetBundles/a.blk", Size = bytes.Length, Md5 = md5, Chunks = [chunk] };
    byte[] cm = Cat(S(1, "chunk-id"), S(2, md5), N(4, (ulong)bytes.Length), N(5, (ulong)bytes.Length));
    byte[] em = Cat(S(1, entry.Name), B(2, cm), N(4, (ulong)bytes.Length), S(5, md5));
    Test("Parse real protobuf field layout", () => { var e = ManifestParser.Parse(B(1, em)).Single(); Assert(e.Name == entry.Name && e.Chunks[0].Id == "chunk-id" && e.Chunks[0].Md5 == md5 && e.Size == bytes.Length); });
    Test("Reject incomplete protobuf", () => Throws(() => ManifestParser.Fields([10, 255])));
    Test("Reject uncovered file", () => Throws(() => ManifestParser.Validate(entry with { Size = bytes.Length + 1 })));
    Test("Reject overlapping chunks", () => Throws(() => ManifestParser.Validate(entry with { Chunks = [chunk, chunk] })));
    Test("Reject oversized chunks", () => Throws(() => ManifestParser.Validate(entry with { Chunks = [chunk with { Size = 70 * 1024 * 1024 }] })));
    Test("Static assets only", () => Assert(genshin.CanShare(entry) && !genshin.CanShare(entry with { Name = "GenshinImpact.exe" }) && !genshin.CanShare(entry with { Name = "GenshinImpact_Data/Persistent/a.blk" })));
    var national = entry with
    {
        Name = entry.Name.Replace("GenshinImpact_Data", "YuanShen_Data"),
        Chunks = [chunk with { Id = "cn-id" }]
    };
    Test("CN chunk provider identity", () => Assert(Engine.Providers(new() { Entries = [national] })[(md5, bytes.Length)].Item2.Id == "cn-id"));
    using (var compressor = new Compressor())
    {
        byte[] compressed = compressor.Wrap(bytes).ToArray();
        Test("Zstandard decompression", () => Assert(Official.Decode(compressed, new() { Compression = 1 }, bytes.Length).SequenceEqual(bytes)));
        Test("Decompression size bound", () => Throws(() => Official.Decode(bytes, new() { Compression = 0 }, bytes.Length + 1)));
    }
    var settings = Settings.Create(root, "genshin", [new("global", Path.Combine(root, "Global")), new("cn", Path.Combine(root, "CN"))]);
    foreach (var p in new[] { settings.ClientDirectory("global"), settings.ClientDirectory("cn"), settings.DataDir, settings.CacheDir, settings.SharedDir, settings.BackupDir })
        Directory.CreateDirectory(p);
    Test("Same NTFS volume configuration", settings.Validate);
    Test("Reject overlapping configuration", () => Throws(() => (settings with { Clients = [new("cn", settings.ClientDirectory("global")), new("global", settings.ClientDirectory("global"))] }).Validate()));
    string source = Path.Combine(root, "source.dat"), linked = Path.Combine(root, "linked.dat");
    File.WriteAllBytes(source, bytes);
    Test("Native hardlink identity", () => { Native.Link(source, linked); Assert(Native.Stat(source).Id == Native.Stat(linked).Id && Native.Stat(source).Links == 2); });
    Test("Atomic copy never mutates linked inode", () => { string other = Path.Combine(root, "other.dat"); File.WriteAllText(other, "replacement"); Native.Copy(other, linked); Assert(File.ReadAllBytes(source).SequenceEqual(bytes) && Native.Stat(source).Id != Native.Stat(linked).Id); });
    Test("Owned backup cleanup preserves read-only surviving links", () =>
    {
        string backup = Path.Combine(root, "ReadonlyBackup");
        Directory.CreateDirectory(backup);
        string retained = Path.Combine(root, "retained-readonly.dat");
        File.WriteAllBytes(retained, bytes);
        Native.Link(retained, Path.Combine(backup, "old.dat"));
        File.SetAttributes(retained, FileAttributes.ReadOnly);
        try
        { Paths.DeleteTree(backup, root); Assert(File.ReadAllBytes(retained).SequenceEqual(bytes) && (File.GetAttributes(retained) & FileAttributes.ReadOnly) != 0 && Native.Stat(retained).Links == 1); }
        finally { File.SetAttributes(retained, FileAttributes.Normal); }
    });
    Test("Lock excludes second manager", () => { using var first = Engine.Lock(settings); Throws(() => { using var second = Engine.Lock(settings); }); });
    var index = new Dictionary<(string, int), List<LocalChunk>>();
    Engine.AddIndex(index, new()
    {
        Entries = [entry with { Name = "source.dat" }]
    }, root);
    Test("Local verified chunk index", () => Assert(index[(md5, bytes.Length)].Single().Path == source));
    using (var engine = new Engine(settings, _ => { }))
    {
        Test("Reconstruct from local chunks without network", () => { string dest = Path.Combine(root, "rebuilt.dat"); engine.Reconstruct(entry, dest, index, []).GetAwaiter().GetResult(); Assert(File.ReadAllBytes(dest).SequenceEqual(bytes)); });
        Directory.CreateDirectory(Path.Combine(settings.CacheDir, "chunks"));
        File.WriteAllBytes(Path.Combine(settings.CacheDir, "chunks", md5 + ".chunk"), bytes);
        Test("Verified cached chunks without network", () => engine.Reconstruct(entry, Path.Combine(root, "cached.dat"), [], []).GetAwaiter().GetResult());
        Test("Final file checksum rejects corrupt reconstruction", () => Throws(() => engine.Reconstruct(entry with { Md5 = new string('0', 32) }, Path.Combine(root, "bad.dat"), index, []).GetAwaiter().GetResult()));
        Test("Failed reconstruction removes temporary file", () => Assert(!File.Exists(Path.Combine(root, "bad.dat.hoyo-part"))));
        Test("Cache cleaner removes owned partial data and preserves unrelated files", () =>
        {
            string unknown = Path.Combine(settings.CacheDir, "chunks", "keep.txt");
            File.WriteAllText(unknown, "keep");
            Assert(engine.ClearCache() >= bytes.Length && File.Exists(unknown)
            && !Paths.Files(Path.Combine(settings.CacheDir, "rebuild")).Any(path => path.EndsWith(".data")));
        });
        string id = Guid.NewGuid().ToString("N");
        var items = new List<SwitchItem>();
        foreach (var r in new[] { "global", "cn" })
            items.Add(new(r, settings.ClientDirectory(r), new WorkspaceLayout(settings).Stage(r), new WorkspaceLayout(settings).Backup(id, r), true));
        var tx = new Transaction(id, "switching", items);
        foreach (var item in items)
        {
            File.WriteAllText(Path.Combine(item.Root, "old.txt"), item.Region);
            Directory.CreateDirectory(item.Stage);
            Json.Write(Path.Combine(item.Stage, ".hoyo-shared-stage.json"), new StageMarker("HoYoShared", id, item.Region, "genshin"));
        }
        Directory.Move(items[0].Root, items[0].Backup);
        Directory.Move(items[0].Stage, items[0].Root);
        Directory.Move(items[1].Root, items[1].Backup);
        Json.Write(Path.Combine(settings.DataDir, "transaction.json"), tx);
        Test("Crash between directory renames rolls both clients back", () => { engine.Recover(); Assert(File.ReadAllText(Path.Combine(settings.ClientDirectory("global"), "old.txt")) == "global" && File.ReadAllText(Path.Combine(settings.ClientDirectory("cn"), "old.txt")) == "cn"); Assert(Directory.Exists(items[0].Stage) && Directory.Exists(items[1].Stage)); });
        Test("Recovery refuses forged external backup path", () => { Json.Write(Path.Combine(settings.DataDir, "transaction.json"), tx with { Items = [items[0] with { Backup = Path.GetTempPath() }, items[1]] }); Throws(engine.Recover); });
    }
    string scenario = Path.Combine(root, "Scenario");
    var setup = Settings.Create(scenario, "genshin", [new("global", Path.Combine(scenario, "Global")), new("cn", Path.Combine(scenario, "CN"))]);
    Directory.CreateDirectory(setup.ClientDirectory("cn"));
    Directory.CreateDirectory(setup.ClientDirectory("global"));
    File.WriteAllText(Path.Combine(setup.ClientDirectory("cn"), "config.ini"), "[General]\ngame_version=1.0.0\n");
    File.WriteAllText(Path.Combine(setup.ClientDirectory("global"), "config.ini"), "[General]\ngame_version=1.0.0\n");
    File.WriteAllText(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt"), "personal runtime");
    string readonlyRuntime = Path.Combine(setup.ClientDirectory("global"), "readonly-runtime.dat");
    File.WriteAllText(readonlyRuntime, "read-only runtime fixture");
    File.SetAttributes(readonlyRuntime, FileAttributes.ReadOnly);
    Entry Make(string name, byte[] content, string prefix) => new()
    {
        Name = name,
        Md5 = Hashes.Digest(content),
        Size = content.Length,
        Chunks = [new() { Id = Hashes.Digest(content), Md5 = Hashes.Digest(content), Size = content.Length, CompressedSize = content.Length }],
        Download = new()
        {
            UrlPrefix = prefix
        }
    };
    byte[] executable = Encoding.UTF8.GetBytes("independent executable fixture");
    var cnFiles = new Manifest { Version = "2.0.0", Entries = [Make("YuanShen_Data/StreamingAssets/a.blk", bytes, "https://cn.mihoyo.com"), Make("YuanShen.exe", executable, "https://cn.mihoyo.com")] };
    var glFiles = new Manifest { Version = "2.0.0", Entries = [Make("GenshinImpact_Data/StreamingAssets/a.blk", bytes, "https://global.hoyoverse.com"), Make("GenshinImpact.exe", executable, "https://global.hoyoverse.com")] };
    var fake = new FixtureOfficial(cnFiles, glFiles, new() { { md5, bytes }, { Hashes.Digest(executable), executable } });
    using (var updater = new Engine(setup, _ => { }, source: fake) { IdleCheck = () => { } })
    {
        Test("Full two-client update commits verified staged directories", () => updater.Update().GetAwaiter().GetResult());
        Test("Both config versions updated", () => Assert(Paths.Version(setup.ClientDirectory("cn")) == "2.0.0" && Paths.Version(setup.ClientDirectory("global")) == "2.0.0"));
        Test("Identical resources have pool and two-client hardlinks", () => { string a = Paths.Safe(setup.ClientDirectory("cn"), cnFiles.Entries[0].Name), b = Paths.Safe(setup.ClientDirectory("global"), glFiles.Entries[0].Name); Assert(Native.Stat(a).Id == Native.Stat(b).Id && Native.Stat(a).Links == 3); });
        Test("Executables retain independent inodes", () => Assert(Native.Stat(Path.Combine(setup.ClientDirectory("cn"), "YuanShen.exe")).Id != Native.Stat(Path.Combine(setup.ClientDirectory("global"), "GenshinImpact.exe")).Id));
        Test("Untracked runtime is preserved", () => Assert(File.ReadAllText(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt")) == "personal runtime"));
        Test("Read-only runtime survives update and backup cleanup", () => Assert(File.ReadAllText(readonlyRuntime) == "read-only runtime fixture" && (File.GetAttributes(readonlyRuntime) & FileAttributes.ReadOnly) != 0));
        Test("Shared bytes download through CN manifest provider", () => Assert(fake.Requests.Any(x => x.StartsWith("https://cn.mihoyo.com/")) && !fake.Requests.Any(x => x.StartsWith("https://global.hoyoverse.com/"))));
        Test("Successful transaction cleans only its backups", () => Assert(!File.Exists(Path.Combine(setup.DataDir, "transaction.json")) && !Directory.EnumerateFileSystemEntries(setup.BackupDir).Any()));
        int requests = fake.Requests.Count;
        Test("Up-to-date resource maintenance requires no download", () => { updater.Update().GetAwaiter().GetResult(); Assert(fake.Requests.Count == requests); });
        Test("Replacing an installed resource can restore sharing without a download or client rebuild", () =>
        {
            string resourcePath = Paths.Safe(setup.ClientDirectory("cn"), cnFiles.Entries[0].Name);
            string oldIdentity = Native.Stat(resourcePath).Id;
            string executableIdentity = Native.Stat(Path.Combine(setup.ClientDirectory("cn"), "YuanShen.exe")).Id;
            Native.Copy(resourcePath, resourcePath);
            Assert(Native.Stat(resourcePath).Id != oldIdentity);
            updater.Update().GetAwaiter().GetResult();
            Assert(Native.Stat(resourcePath).Id == oldIdentity && Native.Stat(resourcePath).Links == 3 && fake.Requests.Count == requests
                && Native.Stat(Path.Combine(setup.ClientDirectory("cn"), "YuanShen.exe")).Id == executableIdentity);
        });
    }
    Test("Shared operation entry returns local check results", () =>
    {
        var result = ManagerActions.ExecuteAsync(setup, ManagerAction.Check, _ => { }).GetAwaiter().GetResult();
        var json = System.Text.Json.JsonSerializer.SerializeToElement(result, Json.Options);
        Assert(json.GetProperty("clients").GetArrayLength() == 2 && json.GetProperty("clients")[0].GetProperty("failed_files").GetArrayLength() == 0);
    });
    Test("Shared operation entry rejects unknown actions", () => Throws(() => ManagerActions.ExecuteAsync(setup, (ManagerAction)999, _ => { }).GetAwaiter().GetResult()));

    var progressRoot = Path.Combine(root, "Progress");
    var progressSettings = Settings.Create(progressRoot, "genshin", [new("global", Path.Combine(progressRoot, "Global")), new("cn", Path.Combine(progressRoot, "CN"))]);
    var missing = new Manifest { Version = "1.0.0", Entries = Enumerable.Range(0, 250).Select(i => entry with { Name = $"missing-{i}.bin" }).ToList() };
    Json.Write(Path.Combine(progressSettings.DataDir, "manifests", "installed-cn-manifest.json"), missing);
    var progressMessages = new List<string>();
    using (var checker = new Engine(progressSettings, progressMessages.Add))
    {
        Test("Missing files do not flood verification progress", () =>
        {
            var result = System.Text.Json.JsonSerializer.SerializeToElement(checker.Check(), Json.Options);
            Assert(progressMessages.Count <= 3 && progressMessages[0].Contains("0/250") && progressMessages[^1].Contains("250/250") && result.GetProperty("clients")[0].GetProperty("failed_files").GetArrayLength() == 250);
        });
    }
    var broken = cnFiles with
    {
        Version = "3.0.0",
        Entries = [Make("YuanShen.exe", Encoding.UTF8.GetBytes("new invalid delivery"), "https://cn.mihoyo.com")]
    };
    var brokenGlobal = glFiles with
    {
        Version = "3.0.0",
        Entries = [Make("GenshinImpact.exe", Encoding.UTF8.GetBytes("new invalid delivery"), "https://global.hoyoverse.com")]
    };
    using (var updater = new Engine(setup, _ => { }, source: new FixtureOfficial(broken, brokenGlobal, [])) { IdleCheck = () => { } })
    {
        Test("Corrupt download aborts update", () => Throws(() => updater.Update().GetAwaiter().GetResult()));
        Test("Failed update retains both old versions and runtime", () => Assert(Paths.Version(setup.ClientDirectory("cn")) == "2.0.0" && Paths.Version(setup.ClientDirectory("global")) == "2.0.0" && File.Exists(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt"))));
    }
    string obsolete = Path.Combine(new WorkspaceLayout(setup).Stage("global"), "obsolete.tmp");
    File.WriteAllText(obsolete, "obsolete content from an interrupted attempt");
    byte[] retryBytes = Encoding.UTF8.GetBytes("new invalid delivery");
    using (var retry = new Engine(setup, _ => { }, source: new FixtureOfficial(broken, brokenGlobal, new() { { Hashes.Digest(retryBytes), retryBytes } })) { IdleCheck = () => { } })
    {
        Test("Retry rebuilds staging without carrying obsolete files", () =>
        {
            retry.Update().GetAwaiter().GetResult();
            Assert(Paths.Version(setup.ClientDirectory("cn")) == "3.0.0" && Paths.Version(setup.ClientDirectory("global")) == "3.0.0" && !File.Exists(Path.Combine(setup.ClientDirectory("global"), "obsolete.tmp")) && File.Exists(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt")));
        });
    }
    string tripleRoot = Path.Combine(root, "ThreeClients");
    var triple = Settings.Create(tripleRoot, "genshin", [new("global", Path.Combine(tripleRoot, "Global")), new("cn", Path.Combine(tripleRoot, "CN")), new("bili", Path.Combine(tripleRoot, "Bili"))]);
    foreach (var client in triple.ClientsInOrder)
    {
        Directory.CreateDirectory(client.Directory);
        File.WriteAllText(Path.Combine(client.Directory, "config.ini"), $"[General]\ngame_version=\nchannel={client.Info.Channel}\ncps={client.Info.Cps}\n");
    }
    Directory.CreateDirectory(Path.Combine(triple.ClientDirectory("bili"), "YuanShen_Data"));
    byte[] login = Encoding.UTF8.GetBytes("independent Bilibili login SDK fixture");
    byte[] SdkArchive(string sdkPath, byte[] content, bool manifestMatches = true)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var output = zip.CreateEntry(sdkPath).Open())
                output.Write(content);
            using var writer = new StreamWriter(zip.CreateEntry("sdk_pkg_version").Open());
            writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { remoteName = sdkPath, fileSize = content.Length, md5 = manifestMatches ? Hashes.Digest(content) : new string('0', 32) }));
        }
        return memory.ToArray();
    }
    var sdkBytes = SdkArchive("YuanShen_Data/Plugins/PCGameSDK.dll", login);
    ChannelSdk Package(byte[] archive) => new() { Version = "5.0.4", Url = "https://launcher-webstatic.mihoyo.com/" + Hashes.Digest(archive) + ".zip", Md5 = Hashes.Digest(archive), Size = archive.Length };
    var sdkInfo = Package(sdkBytes);
    var biliFiles = cnFiles with { Sdk = sdkInfo };
    var tripleData = new Dictionary<string, byte[]> { { md5, bytes }, { Hashes.Digest(executable), executable }, { sdkInfo.Md5 + ".zip", sdkBytes } };
    Test("Optional Bili directory validates on the shared volume", triple.Validate);
    Test("Bili directory cannot overlap another client", () => Throws(() => (triple with { Clients = triple.Clients.Select(x => x.Id == "bili" ? x with { Directory = triple.ClientDirectory("cn") } : x).ToList() }).Validate()));
    Test("Partial Bili install is identified by its own channel", () => Assert(Discovery.IsChannel(triple.ClientDirectory("bili"), genshin.Client("bili"), true) && !Discovery.IsChannel(triple.ClientDirectory("bili"), genshin.Client("cn"))));
    string sdkPath = Path.Combine(triple.ClientDirectory("bili"), "YuanShen_Data", "Plugins", "PCGameSDK.dll");
    using (var updateThree = new Engine(triple, _ => { }, source: new FixtureOfficial(cnFiles, glFiles, tripleData, biliFiles)) { IdleCheck = () => { } })
    {
        Test("Three clients and verified Bili SDK commit together", () => updateThree.Update().GetAwaiter().GetResult());
        Test("Bili channel and SDK version remain independent", () => Assert(Paths.ConfigValue(triple.ClientDirectory("bili"), "channel") == "14" && Paths.ConfigValue(triple.ClientDirectory("bili"), "cps") == "bilibili" && Paths.ConfigValue(triple.ClientDirectory("bili"), "sdk_version") == "5.0.4" && Paths.ConfigValue(triple.ClientDirectory("cn"), "channel") == "1"));
        Test("Three client paths and pool reference one resource", () =>
        {
            var a = Native.Stat(Paths.Safe(triple.ClientDirectory("global"), glFiles.Entries[0].Name));
            Assert(a.Links == 4 && a.Id == Native.Stat(Paths.Safe(triple.ClientDirectory("cn"), cnFiles.Entries[0].Name)).Id && a.Id == Native.Stat(Paths.Safe(triple.ClientDirectory("bili"), biliFiles.Entries[0].Name)).Id);
        });
        Test("Bili executable and login components are not shared", () => Assert(File.ReadAllBytes(sdkPath).SequenceEqual(login) && !File.Exists(Path.Combine(triple.ClientDirectory("cn"), "YuanShen_Data", "Plugins", "PCGameSDK.dll")) && Native.Stat(sdkPath).Links == 1 && Native.Stat(Path.Combine(triple.ClientDirectory("cn"), "YuanShen.exe")).Id != Native.Stat(Path.Combine(triple.ClientDirectory("bili"), "YuanShen.exe")).Id));
        Test("Local check includes Bili SDK files", () =>
        {
            var checkedAll = System.Text.Json.JsonSerializer.SerializeToElement(updateThree.Check(), Json.Options).GetProperty("clients");
            var biliCheck = checkedAll.EnumerateArray().Single(x => x.GetProperty("region").GetString() == "bili");
            Assert(checkedAll.GetArrayLength() == 3 && biliCheck.GetProperty("verified_files").GetInt32() == 4 && biliCheck.GetProperty("failed_files").GetArrayLength() == 0);
        });
        string officialExecutableId = Native.Stat(Path.Combine(triple.ClientDirectory("cn"), "YuanShen.exe")).Id;
        File.WriteAllText(sdkPath, "corrupted login DLL fixture");
        Test("SDK corruption is detected independently", () =>
        {
            var checkedAll = System.Text.Json.JsonSerializer.SerializeToElement(updateThree.Check(), Json.Options).GetProperty("clients");
            Assert(checkedAll.EnumerateArray().Single(x => x.GetProperty("region").GetString() == "bili").GetProperty("failed_files").GetArrayLength() == 1);
        });
        Test("Next update repairs SDK without modifying official login", () => { updateThree.Update().GetAwaiter().GetResult(); Assert(File.ReadAllBytes(sdkPath).SequenceEqual(login) && !File.Exists(Path.Combine(triple.ClientDirectory("cn"), "YuanShen_Data", "Plugins", "PCGameSDK.dll"))); });
        Test("Repairing Bili does not rebuild the ready official client", () => Assert(Native.Stat(Path.Combine(triple.ClientDirectory("cn"), "YuanShen.exe")).Id == officialExecutableId));

        string tripleId = Guid.NewGuid().ToString("N");
        var tripleItems = triple.ClientsInOrder.Select(x => new SwitchItem(x.Info.Id, x.Directory, new WorkspaceLayout(triple).Stage(x.Info.Id), new WorkspaceLayout(triple).Backup(tripleId, x.Info.Id), true)).ToList();
        foreach (var item in tripleItems)
        { Directory.CreateDirectory(item.Stage); Json.Write(Path.Combine(item.Stage, ".hoyo-shared-stage.json"), new StageMarker("HoYoShared", tripleId, item.Region, "genshin")); }
        Directory.Move(tripleItems[0].Root, tripleItems[0].Backup);
        Directory.Move(tripleItems[0].Stage, tripleItems[0].Root);
        Directory.Move(tripleItems[1].Root, tripleItems[1].Backup);
        Json.Write(Path.Combine(triple.DataDir, "transaction.json"), new Transaction(tripleId, "switching", tripleItems));
        Test("Interrupted three-client switch restores every old client", () => { updateThree.Recover(); Assert(triple.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0") && File.ReadAllBytes(sdkPath).SequenceEqual(login)); });
    }
    Test("Channel SDK resources never enter the static pool", () => Assert(!genshin.CanShare(entry with { Category = "channel-sdk" })));
    foreach (var invalid in new[] { SdkArchive("../outside.dll", login), SdkArchive("YuanShen_Data/Plugins/PCGameSDK.dll", login, false) })
    {
        var package = Package(invalid);
        using var badSource = new FixtureOfficial(cnFiles, glFiles, new() { { package.Md5 + ".zip", invalid } });
        Test("Malformed SDK package is rejected before game mutation", () => Throws(() => new SdkPackageCache(badSource, Path.Combine(root, "BadSdk", package.Md5), genshin).Resolve(biliFiles with { Sdk = package }, _ => { }, default).GetAwaiter().GetResult()));
    }
    count += MaintenanceTests.Run(root);
    count += MultiGameTests.Run(root);
    count += ConfigurationTests.Run(root);
    count += LibraryTests.Run(root);
    count += ReleaseSafetyTests.Run(root);
    count += VerificationTests.Run(root);
    count += MetadataTests.Run(root);
    count += HashIndexTests.Run(root);
    count += ManifestSaveTests.Run(root);
    count += ProcessingTests.Run(root);
    count += NtfsOptimizationTests.Run(root);
    count += NtfsUpgradeTests.Run(root);
    count += PublicationJournalTests.Run(root);
    count += ScanOptimizationTests.Run(root);
    count += UpdateOptimizationTests.Run(root);
    count += ReconstructionTests.Run(root);
    count += ChunkRequestTests.Run(root);
    count += SourcePlanTests.Run(root);
    count += LocalChunkReaderTests.Run(root);
    count += RemainingOptimizationTests.Run(root);
    count += StageFeedbackTests.Run(root);
    count += RecoveryTests.Run(root);
    count += CrashRecoveryTests.Run(root);
    Console.WriteLine($"{count} tests passed.");
    return 0;
}
finally { if (Directory.Exists(root) && Path.GetFileName(root).StartsWith("HoYoSharedTests-")) Paths.DeleteTree(root, Path.GetTempPath()); }

sealed class FixtureOfficial(Manifest cn, Manifest global, Dictionary<string, byte[]> data, Manifest? bili = null) : Official(GameCatalog.Get("genshin"))
{
    public List<string> Requests { get; } = [];
    public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token) => Task.FromResult(region switch { "cn" => cn, "global" => global, "bili" => bili ?? throw new InvalidOperationException("Missing Bili fixture"), _ => throw new ArgumentException() });
    public override Task<byte[]> Get(string url, int limit, CancellationToken token)
    {
        lock (Requests)
            Requests.Add(url);
        return Task.FromResult(data.GetValueOrDefault(url.Split('/').Last()) ?? Encoding.UTF8.GetBytes("corrupt delivery"));
    }
}
