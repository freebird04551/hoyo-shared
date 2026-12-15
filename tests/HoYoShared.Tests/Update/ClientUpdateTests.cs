using System.Text;
using HoYoShared.Core;
using static TestRun;

internal static class ClientUpdateTests
{
    public static async Task<int> RunAsync(string root)
    {
        var tests = new TestRun();
        var genshin = GameCatalog.Get("genshin");
        var (bytes, entry) = TestFixtures.LocalResource();
        string md5 = entry.Md5;
        string scenario = Path.Combine(root, "Scenario");
        var setup = TestFixtures.Workspace(scenario, "genshin", "global", "cn");
        TestFixtures.InitializeClients(setup, "1.0.0");
        string cnRoot = setup.ClientDirectory("cn");
        string ini = Path.Combine(cnRoot, "config.ini");
        File.AppendAllText(ini, "GAME_VERSION=stale\nsub_channel=7\nSub_Channel=8\n; note\n[Local]\ngame_version=custom\n[GENERAL]\ngame_version=stale\n");
        string[] personal = ["chunk/notes.txt", "staging/backup.zip", "untouched.hoyo-part"];
        foreach (string name in personal)
        {
            string path = Paths.Safe(cnRoot, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }
        File.WriteAllText(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt"), "personal runtime");
        string readonlyRuntime = Path.Combine(setup.ClientDirectory("global"), "readonly-runtime.dat");
        File.WriteAllText(readonlyRuntime, "read-only runtime fixture");
        File.SetAttributes(readonlyRuntime, FileAttributes.ReadOnly);
        byte[] executable = Encoding.UTF8.GetBytes("independent executable fixture");
        var cnFiles = TestFixtures.ClientManifest(genshin.Client("cn"), "2.0.0", "/StreamingAssets/a.blk", bytes, executable, "https://cn.mihoyo.com");
        var glFiles = TestFixtures.ClientManifest(genshin.Client("global"), "2.0.0", "/StreamingAssets/a.blk", bytes, executable, "https://global.hoyoverse.com");
        var manifests = new Dictionary<string, Manifest> { ["cn"] = cnFiles, ["global"] = glFiles };
        var data = new Dictionary<string, byte[]> { [md5] = bytes, [Hashes.Digest(executable)] = executable };
        var fake = new MultiGameOfficial(genshin, manifests, data);
        using (var updater = new Engine(setup, _ => { }, source: fake) { Context = { IdleCheck = () => { } } })
        {
            await tests.RunAsync("Full two-client update commits verified staged directories", () => updater.Update());
            tests.Check("Both config versions updated", Paths.Version(setup.ClientDirectory("cn")) == "2.0.0" && Paths.Version(setup.ClientDirectory("global")) == "2.0.0");
            tests.Check("Managed duplicate keys keep the effective subchannel and preserve unrelated sections",
                Paths.ConfigValue(cnRoot, "sub_channel") == "7" && File.ReadLines(ini).Contains("; note")
                && File.ReadLines(ini).Contains("game_version=custom") && !File.ReadAllText(ini).Contains("stale"));
            tests.Check("Untracked files survive reserved-looking names and backup deletion",
                personal.All(name => File.ReadAllText(Paths.Safe(cnRoot, name)) == name));
            tests.Run("Identical resources have pool and two-client hardlinks", () => { string a = Paths.Safe(setup.ClientDirectory("cn"), cnFiles.Entries[0].Name), b = Paths.Safe(setup.ClientDirectory("global"), glFiles.Entries[0].Name); Assert(Native.Stat(a).Id == Native.Stat(b).Id && Native.Stat(a).Links == 3); });
            tests.Check("Executables retain independent inodes", Native.Stat(Path.Combine(setup.ClientDirectory("cn"), "YuanShen.exe")).Id != Native.Stat(Path.Combine(setup.ClientDirectory("global"), "GenshinImpact.exe")).Id);
            tests.Check("Untracked runtime is preserved", File.ReadAllText(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt")) == "personal runtime");
            tests.Check("Read-only runtime survives update and backup cleanup", File.ReadAllText(readonlyRuntime) == "read-only runtime fixture" && (File.GetAttributes(readonlyRuntime) & FileAttributes.ReadOnly) != 0);
            tests.Check("Shared bytes download through CN manifest provider", fake.Requests.Any(x => x.StartsWith("https://cn.mihoyo.com/")) && !fake.Requests.Any(x => x.StartsWith("https://global.hoyoverse.com/")));
            tests.Check("Successful transaction cleans only its backups", !File.Exists(Path.Combine(setup.DataDir, "transaction.json")) && !Directory.EnumerateFileSystemEntries(setup.BackupDir).Any());
            int requests = fake.Requests.Count;
            await tests.RunAsync("Up-to-date resource maintenance requires no download", async () => { await updater.Update(); Assert(fake.Requests.Count == requests); });
            await tests.RunAsync("Replacing an installed resource can restore sharing without a download or client rebuild", async () =>
            {
                string resourcePath = Paths.Safe(setup.ClientDirectory("cn"), cnFiles.Entries[0].Name);
                string oldIdentity = Native.Stat(resourcePath).Id;
                string executableIdentity = Native.Stat(Path.Combine(setup.ClientDirectory("cn"), "YuanShen.exe")).Id;
                Native.Copy(resourcePath, resourcePath);
                Assert(Native.Stat(resourcePath).Id != oldIdentity);
                await updater.Update();
                Assert(Native.Stat(resourcePath).Id == oldIdentity && Native.Stat(resourcePath).Links == 3 && fake.Requests.Count == requests
                    && Native.Stat(Path.Combine(setup.ClientDirectory("cn"), "YuanShen.exe")).Id == executableIdentity);
            });
            await tests.RunAsync("Readiness rechecks the client version after scanning even when every file matches", async () =>
            {
                string client = setup.ClientDirectory("cn");
                bool changed = false;
                updater.Context.Journal = new TestJournal(directory =>
                {
                    if (changed || !Paths.Equal(directory, client)) return;
                    File.WriteAllText(Path.Combine(client, "config.ini"), "[General]\ngame_version=0.9.0\nchannel=1\n");
                    changed = true;
                }) { Unavailable = true };
                await updater.Update();
                Assert(changed && Paths.Version(client) == cnFiles.Version && fake.Requests.Count == requests);
            });
        }
        foreach (var incomplete in new[] { cnFiles.Entries.Take(1), cnFiles.Entries.Skip(1) })
        {
            var partial = cnFiles with { Version = "3.0.0", Entries = incomplete.ToList() };
            using var updater = new Engine(setup, _ => { }, source: new MultiGameOfficial(genshin, new(manifests) { ["cn"] = partial }, []))
                { Context = { IdleCheck = () => { } } };
            tests.Check("An incomplete client manifest cannot start a transaction without " +
                (partial.Entries.Single().Name.EndsWith(".exe") ? "data" : "the executable"),
                await FailsWithAsync(updater.Update, e => e is InvalidDataException) && !File.Exists(setup.Layout.TransactionFile)
                && Paths.Version(cnRoot) == "2.0.0");
        }
        var replaced = TestFixtures.Workspace(Path.Combine(root, "Replaced"), "genshin", "cn");
        string other = replaced.ClientDirectory("cn");
        Directory.CreateDirectory(other);
        Json.Write(replaced.Layout.ConfigFile, replaced.Config);
        string foreign = Path.Combine(other, "StarRail.exe");
        File.WriteAllText(foreign, "foreign");
        using (var updater = new Engine(Workspace.Load(replaced.Root), _ => { }, source: new CountingSource(genshin))
            { Context = { IdleCheck = () => { } } })
        {
            tests.Check("A saved path now containing another game is protected before downloads",
                await FailsWithAsync(updater.Update, e => e is IOException) && !File.Exists(replaced.Layout.TransactionFile)
                && File.ReadAllText(foreign) == "foreign");
            Directory.CreateDirectory(Path.Combine(other, "YuanShen_Data"));
            File.WriteAllText(Path.Combine(other, "config.ini"), "[General]\nchannel=14\n");
            tests.Check("Matching data directory with a different channel blocks the update",
                await FailsWithAsync(updater.Update, e => e is IOException) && !File.Exists(replaced.Layout.TransactionFile));
        }
        var swap = TestFixtures.Workspace(Path.Combine(root, "SwapBeforeCommit"), "genshin", "cn");
        TestFixtures.InitializeClients(swap, "1.0.0");
        using (var updater = new Engine(swap, _ => { }, source: new MultiGameOfficial(genshin, manifests, data))
        {
            Context = { IdleCheck = () => { }, TransactionBoundary = phase =>
            {
                if (phase != "prepared") return;
                Directory.Move(swap.ClientDirectory("cn"), Path.Combine(swap.Root, "original"));
                TestFixtures.InitializeClients(swap, "1.0.0");
            } }
        })
            tests.Check("Replacing a recognizable client directory during preparation prevents switching",
                await FailsWithAsync(updater.Update, e => e is IOException) && Paths.Version(swap.ClientDirectory("cn")) == "1.0.0"
                && Transaction.Read(swap.Layout)?.Phase == "building");
        await tests.RunAsync("Shared operation entry returns local check results", async () =>
        {
            var result = await ManagerActions.ExecuteAsync(setup, ManagerAction.Check, _ => { });
            Assert(result is CheckResult { Clients.Count: 2 } check && check.Clients[0].FailedFiles.Count == 0);
        });
        await tests.RunAsync("Shared operation entry rejects unknown actions", () => ThrowsAsync(() => ManagerActions.ExecuteAsync(setup, (ManagerAction)999, _ => { })));

        var mixed = TestFixtures.Workspace(Path.Combine(root, "MixedSeparators"), genshin.Id, "cn");
        TestFixtures.InitializeClients(mixed, "1.0.0");
        string assetName = @"YuanShen_Data\Plugins\client.dll";
        string asset = Paths.Safe(mixed.ClientDirectory("cn"), assetName);
        Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
        File.WriteAllText(asset, "old");
        var mixedManifest = cnFiles with { Entries = [cnFiles.Entries[1], TestFixtures.FileEntry(assetName, bytes)] };
        using (var updater = new Engine(mixed, _ => { }, source: new MultiGameOfficial(genshin, new() { ["cn"] = mixedManifest }, data))
            { Context = { IdleCheck = () => { } } })
        {
            await updater.Update();
            tests.Check("Runtime copying cannot overwrite a verified resource with backslash separators", File.ReadAllBytes(asset).SequenceEqual(bytes));
        }
        var sdkOverride = mixedManifest.Entries[1] with { Name = assetName.Replace('\\', '/'), Category = "channel-sdk" };
        tests.Check("Mixed separators identify one SDK override", (mixedManifest with { Sdk = new() { Files = [sdkOverride] } }).Files.SequenceEqual([cnFiles.Entries[1], sdkOverride]));
        tests.Check("Mixed separators honor manifest exclusions", (mixedManifest with { ExcludedFiles = [assetName] }).Files.SequenceEqual([cnFiles.Entries[1]]));

        var progressRoot = Path.Combine(root, "Progress");
        var progressSettings = TestFixtures.Workspace(progressRoot, "genshin", "global", "cn");
        var missing = new Manifest { Version = "1.0.0", Entries = [.. cnFiles.Entries, .. Enumerable.Range(0, 248).Select(i => entry with { Name = $"missing-{i}.bin" })] };
        Json.Write(progressSettings.Layout.Manifest("cn"), missing);
        var progressMessages = new List<string>();
        using (var checker = new Engine(progressSettings, progressMessages.Add))
        {
            await tests.RunAsync("Missing files do not flood verification progress", async () =>
            {
                var result = await checker.CheckAsync();
                Assert(progressMessages.Count <= 3 && progressMessages[0].Contains("0/250") && progressMessages[^1].Contains("250/250") && result.Clients[0].FailedFiles.Count == 250);
            });
            foreach (var invalid in new[] { new Manifest(), cnFiles with { Version = "" },
                cnFiles with { Entries = [cnFiles.Entries[0]] }, cnFiles with { Entries = [cnFiles.Entries[1]] },
                cnFiles with { Entries = [.. cnFiles.Entries, entry with { Md5 = "bad" }] },
                cnFiles with { Entries = [.. cnFiles.Entries, cnFiles.Entries[0] with { Name = cnFiles.Entries[0].Name.Replace('/', '\\') }] } })
            {
                Json.Write(progressSettings.Layout.Manifest("cn"), invalid);
                foreach (bool full in new[] { false, true })
                    tests.Check((full ? "Verify" : "Check") + " rejects incomplete or ambiguous installed manifests",
                        await FailsWithAsync(() => checker.CheckAsync(full), e => e is IOException or InvalidDataException));
            }
            string chunk = Paths.Safe(progressSettings.CacheDir, "chunks/" + md5 + ".chunk");
            Directory.CreateDirectory(Path.GetDirectoryName(chunk)!);
            File.WriteAllBytes(chunk, bytes);
            File.WriteAllText(progressSettings.Layout.Manifest("cn"), "null");
            tests.Check("Invalid installed metadata prevents cache deletion",
                FailsWith<InvalidDataException>(() => checker.ClearCache()) && File.ReadAllBytes(chunk).SequenceEqual(bytes));
        }
        byte[] retryBytes = "new invalid delivery"u8.ToArray();
        var next = manifests.ToDictionary(x => x.Key, x => x.Value with
        {
            Version = "3.0.0",
            Entries = [x.Value.Entries[0], TestFixtures.FileEntry(genshin.Client(x.Key).Executable, retryBytes, x.Value.Entries[1].Download.UrlPrefix)]
        });
        string retryId = Hashes.Digest(retryBytes);
        using (var updater = new Engine(setup, _ => { }, source: new MultiGameOfficial(genshin, next, new() { [retryId] = "corrupt delivery"u8.ToArray() }))
            { Context = { IdleCheck = () => { } } })
        {
            await tests.RunAsync("Corrupt download aborts update", () => ThrowsAsync(() => updater.Update()));
            tests.Check("Failed update retains both old versions and runtime", Paths.Version(setup.ClientDirectory("cn")) == "2.0.0" && Paths.Version(setup.ClientDirectory("global")) == "2.0.0" && File.Exists(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt")));
        }
        string obsolete = Path.Combine(setup.Layout.Stage("global"), "obsolete.tmp");
        File.WriteAllText(obsolete, "obsolete content from an interrupted attempt");
        using (var retry = new Engine(setup, _ => { }, source: new MultiGameOfficial(genshin, next, new() { [retryId] = retryBytes }))
            { Context = { IdleCheck = () => { } } })
        {
            await tests.RunAsync("Retry rebuilds staging without carrying obsolete files", async () =>
            {
                await retry.Update();
                Assert(Paths.Version(setup.ClientDirectory("cn")) == "3.0.0" && Paths.Version(setup.ClientDirectory("global")) == "3.0.0" && !File.Exists(Path.Combine(setup.ClientDirectory("global"), "obsolete.tmp")) && File.Exists(Path.Combine(setup.ClientDirectory("global"), "screenshot.txt")));
            });
        }
        string tripleRoot = Path.Combine(root, "ThreeClients");
        var triple = TestFixtures.Workspace(tripleRoot, "genshin", "global", "cn", "bili");
        foreach (var client in triple.ClientsInOrder)
        {
            Directory.CreateDirectory(Path.Combine(client.Directory, client.Info.DataDirectory));
            File.WriteAllText(Path.Combine(client.Directory, "config.ini"), $"[General]\ngame_version=\nchannel={client.Info.Channel}\ncps={client.Info.Cps}\n");
        }
        byte[] login = Encoding.UTF8.GetBytes("independent Bilibili login SDK fixture");
        var sdkBytes = TestFixtures.SdkArchive("YuanShen_Data/Plugins/PCGameSDK.dll", login);
        ChannelSdk Package(byte[] archive) => new() { Version = "5.0.4", Url = "https://launcher-webstatic.mihoyo.com/" + Hashes.Digest(archive) + ".zip", Md5 = Hashes.Digest(archive), Size = archive.Length };
        var sdkInfo = Package(sdkBytes);
        string existing = Path.Combine(tripleRoot, "personal.bin");
        File.WriteAllText(existing, "original");
        string part = Paths.Safe(triple.CacheDir, "sdk/" + sdkInfo.Md5 + ".zip.part");
        Native.Link(existing, part);
        var biliFiles = cnFiles with { Sdk = sdkInfo };
        var tripleData = new Dictionary<string, byte[]>(data) { [sdkInfo.Md5 + ".zip"] = sdkBytes };
        tests.Run("Optional Bili directory validates on the shared volume", triple.Validate);
        tests.Run("Bili directory cannot overlap another client", () => Throws(() => new Workspace(triple.Root, triple.Config with { Clients = triple.Clients.Select(x => x.Id == "bili" ? x with { Directory = triple.ClientDirectory("cn") } : x).ToList() }).Validate()));
        tests.Check("Partial Bili install is identified by its own channel", Discovery.IsChannel(triple.ClientDirectory("bili"), genshin.Client("bili"), true) && !Discovery.IsChannel(triple.ClientDirectory("bili"), genshin.Client("cn")));
        string sdkPath = Path.Combine(triple.ClientDirectory("bili"), "YuanShen_Data", "Plugins", "PCGameSDK.dll");
        using (var updateThree = new Engine(triple, _ => { }, source: new MultiGameOfficial(genshin, new(manifests) { ["bili"] = biliFiles }, tripleData))
            { Context = { IdleCheck = () => { } } })
        {
            await tests.RunAsync("Three clients and verified Bili SDK commit together", () => updateThree.Update());
            tests.Check("SDK download leaves an unrelated hardlinked part intact",
                File.ReadAllText(existing) == "original" && Native.Stat(existing).Id == Native.Stat(part).Id);
            var biliConfig = Paths.ReadConfig(triple.ClientDirectory("bili"));
            tests.Check("Bili channel and SDK version remain independent",
                biliConfig["channel"] == "14" && biliConfig["cps"] == "bilibili" && biliConfig["sdk_version"] == "5.0.4"
                && Paths.ConfigValue(triple.ClientDirectory("cn"), "channel") == "1");
            tests.Run("Three client paths and pool reference one resource", () =>
            {
                var a = Native.Stat(Paths.Safe(triple.ClientDirectory("global"), glFiles.Entries[0].Name));
                Assert(a.Links == 4 && a.Id == Native.Stat(Paths.Safe(triple.ClientDirectory("cn"), cnFiles.Entries[0].Name)).Id && a.Id == Native.Stat(Paths.Safe(triple.ClientDirectory("bili"), biliFiles.Entries[0].Name)).Id);
            });
            tests.Check("Bili executable and login components are not shared", File.ReadAllBytes(sdkPath).SequenceEqual(login) && !File.Exists(Path.Combine(triple.ClientDirectory("cn"), "YuanShen_Data", "Plugins", "PCGameSDK.dll")) && Native.Stat(sdkPath).Links == 1 && Native.Stat(Path.Combine(triple.ClientDirectory("cn"), "YuanShen.exe")).Id != Native.Stat(Path.Combine(triple.ClientDirectory("bili"), "YuanShen.exe")).Id);
            await tests.RunAsync("Local check includes Bili SDK files", async () =>
            {
                var checkedAll = (await updateThree.CheckAsync()).Clients;
                var biliCheck = checkedAll.Single(x => x.Region == "bili");
                Assert(checkedAll.Count == 3 && biliCheck.VerifiedFiles == 4 && biliCheck.FailedFiles.Count == 0);
            });
            string officialExecutableId = Native.Stat(Path.Combine(triple.ClientDirectory("cn"), "YuanShen.exe")).Id;
            File.WriteAllText(sdkPath, "corrupted login DLL fixture");
            await tests.RunAsync("SDK corruption is detected independently", async () =>
            {
                var checkedAll = (await updateThree.CheckAsync()).Clients;
                Assert(checkedAll.Single(x => x.Region == "bili").FailedFiles.Count == 1);
            });
            await tests.RunAsync("Next update repairs SDK without modifying official login", async () => { await updateThree.Update(); Assert(File.ReadAllBytes(sdkPath).SequenceEqual(login) && !File.Exists(Path.Combine(triple.ClientDirectory("cn"), "YuanShen_Data", "Plugins", "PCGameSDK.dll"))); });
            tests.Check("Repairing Bili does not rebuild the ready official client", Native.Stat(Path.Combine(triple.ClientDirectory("cn"), "YuanShen.exe")).Id == officialExecutableId);

            string tripleId = Guid.NewGuid().ToString("N");
            var tripleItems = triple.ClientsInOrder.Select(x => new SwitchItem(x.Info.Id, x.Directory, triple.Layout.Stage(x.Info.Id), triple.Layout.Backup(tripleId, x.Info.Id), true)).ToList();
            foreach (var item in tripleItems)
            { Directory.CreateDirectory(item.Stage); Json.Write(Path.Combine(item.Stage, ".hoyo-shared-stage.json"), new StageMarker("HoYoShared", tripleId, item.Region, "genshin")); }
            Directory.Move(tripleItems[0].Root, tripleItems[0].Backup);
            Directory.Move(tripleItems[0].Stage, tripleItems[0].Root);
            Directory.Move(tripleItems[1].Root, tripleItems[1].Backup);
            Json.Write(Path.Combine(triple.DataDir, "transaction.json"), new Transaction(tripleId, "switching", tripleItems));
            tests.Run("Interrupted three-client switch restores every old client", () => { updateThree.Transactions.Recover(); Assert(triple.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0") && File.ReadAllBytes(sdkPath).SequenceEqual(login)); });
        }
        tests.Check("Channel SDK resources never enter the static pool", !genshin.CanShare(entry with { Category = "channel-sdk" }));
        foreach (var invalid in new[] { TestFixtures.SdkArchive("../outside.dll", login), TestFixtures.SdkArchive("YuanShen_Data/Plugins/PCGameSDK.dll", login, false) })
        {
            var package = Package(invalid);
            using var badSource = new MultiGameOfficial(genshin, manifests, new() { [package.Md5 + ".zip"] = invalid });
            await tests.RunAsync("Malformed SDK package is rejected before game mutation", () => ThrowsAsync(() => new SdkPackageCache(badSource, Path.Combine(root, "BadSdk", package.Md5), genshin).Resolve(biliFiles with { Sdk = package }, _ => { }, default)));
        }
        return tests.Passed;
    }
}
