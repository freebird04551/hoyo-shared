using static TestRun;

internal static class ClientUpdateTests
{
    public static async Task RunAsync(TestRun tests)
    {
        var genshin = GameCatalog.Get("genshin");
        var (bytes, entry) = TestFixtures.LocalResource();
        var setup = TestFixtures.Workspace(tests.PathFor("Scenario"), genshin.Id, "global", "cn");
        TestFixtures.InitializeClients(setup, "1.0.0");
        string cnRoot = setup.ClientDirectory("cn"), globalRoot = setup.ClientDirectory("global");
        string screenshot = Path.Combine(globalRoot, "screenshot.txt");
        string ini = Path.Combine(cnRoot, "config.ini");
        File.AppendAllText(ini, "GAME_VERSION=stale\nsub_channel=7\nSub_Channel=8\n; note\n[Local]\ngame_version=custom\n[GENERAL]\ngame_version=stale\n");
        string[] personal = ["chunk/notes.txt", "staging/backup.zip", "untouched.hoyo-part"];
        foreach (string name in personal)
            FixtureBytes.Write(Paths.Safe(cnRoot, name), name);
        File.WriteAllText(screenshot, "personal runtime");
        string readonlyRuntime = Path.Combine(globalRoot, "readonly-runtime.dat");
        File.WriteAllText(readonlyRuntime, "read-only runtime fixture");
        File.SetAttributes(readonlyRuntime, FileAttributes.ReadOnly);
        byte[] executable = "independent executable fixture"u8.ToArray();
        var cnFiles = TestFixtures.ClientManifest(genshin.Client("cn"), "2.0.0", "/StreamingAssets/a.blk", bytes, executable, "https://cn.mihoyo.com");
        var glFiles = TestFixtures.ClientManifest(genshin.Client("global"), "2.0.0", "/StreamingAssets/a.blk", bytes, executable, "https://global.hoyoverse.com");
        var manifests = new Dictionary<string, Manifest> { ["cn"] = cnFiles, ["global"] = glFiles };
        var data = new Dictionary<string, byte[]> { [entry.Md5] = bytes, [Hashes.Digest(executable)] = executable };
        var fake = new MultiGameOfficial(genshin, manifests, data);
        var install = TestFixtures.Workspace(tests.PathFor("ConfirmInstall"), "genshin", "cn", "global");
        Directory.CreateDirectory(install.ClientDirectory("cn"));
        var offline = new CountingSource(genshin);
        using (var updater = TestFixtures.CreateIdleEngine(install, offline))
        {
            updater.Context.ConfirmInstall = targets =>
            {
                tests.Check("Empty and missing targets share one confirmation", targets.SequenceEqual(install.ClientsInOrder));
                throw new OperationCanceledException();
            };
            tests.Check("Declining install precedes network and transaction writes",
                await FailsWithAsync<OperationCanceledException>(updater.Update) && offline.Calls == 0
                && !File.Exists(install.Layout.TransactionFile) && !Directory.Exists(install.ClientDirectory("global")));
            string destination = install.ClientDirectory("global");
            updater.Context.ConfirmInstall = _ => Directory.CreateDirectory(destination);
            tests.Check("Install confirmation rechecks the destination before downloads",
                await FailsWithAsync<IOException>(updater.Update) && offline.Calls == 0 && Directory.Exists(destination));
            Directory.Delete(destination);
            updater.Context.ConfirmInstall = _ => Json.Write(install.Layout.ConfigFile, install.Config with { Clients = [install.Clients[0]] });
            tests.Check("Install confirmation rejects changed settings before downloads",
                await FailsWithAsync<IOException>(updater.Update) && offline.Calls == 0 && Workspace.Load(install.Root).Clients.Count == 1);
            File.Delete(install.Layout.ConfigFile);
            updater.Context.ConfirmInstall = _ => { };
            tests.Check("An approved unchanged installation reaches the manifest source",
                await FailsWithAsync<InvalidOperationException>(updater.Update) && offline.Calls > 0);
        }
        tests.Check("Interrupted installation reaches preparation", await TestFixtures.CancelAfterPreparation(install, new MultiGameOfficial(genshin, manifests, data)));
        using (var resume = TestFixtures.CreateIdleEngine(install, new MultiGameOfficial(genshin, manifests, data)))
        {
            resume.Context.ConfirmInstall = _ => throw new Exception("A resumed installation already has approval");
            tests.Check("Resuming an install does not repeat confirmation", (await resume.Update()).SharedFiles == 1);
        }
        using (var updater = TestFixtures.CreateIdleEngine(setup, fake))
        {
            updater.Context.ConfirmInstall = _ => throw new Exception("Existing clients do not require installation approval");
            tests.Check("Full two-client update verifies both installations", (await updater.Update()).Version == cnFiles.Version);
            tests.Check("Both config versions updated", Paths.Version(cnRoot) == "2.0.0" && Paths.Version(globalRoot) == "2.0.0");
            var lines = File.ReadAllLines(ini);
            tests.Check("Managed duplicate keys keep the effective subchannel and preserve unrelated sections",
                Paths.ConfigValue(cnRoot, "sub_channel") == "7" && lines.Contains("; note")
                && lines.Contains("game_version=custom") && !lines.Any(line => line.Contains("stale")));
            tests.Check("Untracked files with reserved-looking names survive updates",
                personal.All(name => File.ReadAllText(Paths.Safe(cnRoot, name)) == name));
            string resourcePath = Paths.Safe(cnRoot, cnFiles.Entries[0].Name);
            var sharedFile = Native.Stat(resourcePath);
            tests.Check("Identical resources have pool and two-client hardlinks",
                sharedFile.Id == Native.Stat(Paths.Safe(globalRoot, glFiles.Entries[0].Name)).Id && sharedFile.Links == 3);
            tests.Check("Executables retain independent inodes", Native.Stat(Path.Combine(cnRoot, "YuanShen.exe")).Id != Native.Stat(Path.Combine(globalRoot, "GenshinImpact.exe")).Id);
            tests.Check("Untracked runtime is preserved", File.ReadAllText(screenshot) == "personal runtime");
            tests.Check("Read-only runtime survives updates", File.ReadAllText(readonlyRuntime) == "read-only runtime fixture" && (File.GetAttributes(readonlyRuntime) & FileAttributes.ReadOnly) != 0);
            tests.Check("Shared bytes download through CN manifest provider", fake.Requests.Any(x => x.StartsWith("https://cn.mihoyo.com/")) && !fake.Requests.Any(x => x.StartsWith("https://global.hoyoverse.com/")));
            tests.Check("Successful update never creates a client backup", !File.Exists(setup.Layout.TransactionFile) && !Directory.Exists(Path.Combine(setup.Root, "Backups")));
            int requests = fake.Requests.Count;
            await updater.Update();
            tests.Check("Up-to-date resource maintenance requires no download", fake.Requests.Count == requests);
            string oldIdentity = Native.Stat(resourcePath).Id;
            string executableIdentity = Native.Stat(Path.Combine(cnRoot, "YuanShen.exe")).Id;
            Native.Copy(resourcePath, resourcePath);
            Assert(Native.Stat(resourcePath).Id != oldIdentity);
            await updater.Update();
            tests.Check("Replacing an installed resource can restore sharing without a download or client rebuild",
                Native.Stat(resourcePath).Id == oldIdentity && Native.Stat(resourcePath).Links == 3 && fake.Requests.Count == requests
                && Native.Stat(Path.Combine(cnRoot, "YuanShen.exe")).Id == executableIdentity);
            bool changed = false;
            updater.Context.Journal = new TestJournal(directory =>
            {
                if (changed || !Paths.Equal(directory, cnRoot)) return;
                File.WriteAllText(ini, "[General]\ngame_version=0.9.0\nchannel=1\n");
                changed = true;
            }) { Unavailable = true };
            await updater.Update();
            tests.Check("Readiness rechecks the client version after scanning even when every file matches",
                changed && Paths.Version(cnRoot) == cnFiles.Version && fake.Requests.Count == requests);
        }
        foreach (var incomplete in new[] { cnFiles.Entries.Take(1), cnFiles.Entries.Skip(1) })
        {
            var partial = cnFiles with { Version = "3.0.0", Entries = incomplete.ToList() };
            using var updater = TestFixtures.CreateIdleEngine(setup, new MultiGameOfficial(genshin, new(manifests) { ["cn"] = partial }, []));
            tests.Check("An incomplete client manifest cannot start a transaction without " +
                (partial.Entries.Single().Name.EndsWith(".exe") ? "data" : "the executable"),
                await FailsWithAsync<InvalidDataException>(updater.Update) && !File.Exists(setup.Layout.TransactionFile)
                && Paths.Version(cnRoot) == "2.0.0");
        }
        var replaced = TestFixtures.Workspace(tests.PathFor("Replaced"), "genshin", "cn");
        string other = replaced.ClientDirectory("cn");
        Directory.CreateDirectory(other);
        Json.Write(replaced.Layout.ConfigFile, replaced.Config);
        string foreign = Path.Combine(other, "StarRail.exe");
        File.WriteAllText(foreign, "foreign");
        using (var updater = TestFixtures.CreateIdleEngine(Workspace.Load(replaced.Root), new CountingSource(genshin)))
        {
            tests.Check("A saved path now containing another game is protected before downloads",
                await FailsWithAsync<IOException>(updater.Update) && !File.Exists(replaced.Layout.TransactionFile)
                && File.ReadAllText(foreign) == "foreign");
            Directory.CreateDirectory(Path.Combine(other, "YuanShen_Data"));
            File.WriteAllText(Path.Combine(other, "config.ini"), "[General]\nchannel=14\n");
            tests.Check("Matching data directory with a different channel blocks the update",
                await FailsWithAsync<IOException>(updater.Update) && !File.Exists(replaced.Layout.TransactionFile));
        }
        var swap = TestFixtures.Workspace(tests.PathFor("SwapBeforeCommit"), "genshin", "cn");
        TestFixtures.InitializeClients(swap, "1.0.0");
        using (var updater = TestFixtures.CreateIdleEngine(swap, new MultiGameOfficial(genshin, manifests, data), phase =>
        {
            if (phase != "prepared") return;
            Directory.Move(swap.ClientDirectory("cn"), Path.Combine(swap.Root, "original"));
            TestFixtures.InitializeClients(swap, "1.0.0");
        }))
            tests.Check("Replacing a recognizable client directory during preparation stops the update",
                await FailsWithAsync<IOException>(updater.Update) && Paths.Version(swap.ClientDirectory("cn")) == "1.0.0"
                && Transaction.Read(swap.Layout) != null);
        var operationResult = await ManagerActions.ExecuteAsync(setup, ManagerAction.Check, _ => { });
        tests.Check("Shared operation entry returns local check results",
            operationResult is CheckResult { Clients.Count: 2 } check && check.Clients[0].FailedFiles.Count == 0);
        tests.Check("Shared operation entry rejects unknown actions", await FailsWithAsync(() => ManagerActions.ExecuteAsync(setup, (ManagerAction)999, _ => { })));

        var mixed = TestFixtures.Workspace(tests.PathFor("MixedSeparators"), genshin.Id, "cn");
        TestFixtures.InitializeClients(mixed, "1.0.0");
        string assetName = @"YuanShen_Data\Plugins\client.dll";
        string asset = Paths.Safe(mixed.ClientDirectory("cn"), assetName);
        FixtureBytes.Write(asset, "old");
        var mixedManifest = cnFiles with { Entries = [cnFiles.Entries[1], TestFixtures.FileEntry(assetName, bytes)] };
        using (var updater = TestFixtures.CreateIdleEngine(mixed, new MultiGameOfficial(genshin, new() { ["cn"] = mixedManifest }, data)))
        {
            await updater.Update();
            tests.Check("Runtime copying cannot overwrite a verified resource with backslash separators", File.ReadAllBytes(asset).SequenceEqual(bytes));
        }
        var sdkOverride = mixedManifest.Entries[1] with { Name = assetName.Replace('\\', '/'), Category = "channel-sdk" };
        tests.Check("Mixed separators identify one SDK override", (mixedManifest with { Sdk = new() { Files = [sdkOverride] } }).Files.SequenceEqual([cnFiles.Entries[1], sdkOverride]));
        tests.Check("Mixed separators honor manifest exclusions", (mixedManifest with { ExcludedFiles = [assetName] }).Files.SequenceEqual([cnFiles.Entries[1]]));

        var progressRoot = tests.PathFor("Progress");
        var progressSettings = TestFixtures.Workspace(progressRoot, "genshin", "global", "cn");
        var missing = new Manifest { Version = "1.0.0", Entries = [.. cnFiles.Entries, .. Enumerable.Range(0, 248).Select(i => entry with { Name = $"missing-{i}.bin" })] };
        Json.Write(progressSettings.Layout.Manifest("cn"), missing);
        var progressMessages = new List<string>();
        using (var checker = new Engine(progressSettings, progressMessages.Add))
        {
            var result = await checker.CheckAsync();
            tests.Check("Missing files do not flood verification progress",
                progressMessages.Count <= 3 && progressMessages[0].Contains("0/250") && progressMessages[^1].Contains("250/250") && result.Clients[0].FailedFiles.Count == 250);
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
            string chunk = Paths.Safe(progressSettings.CacheDir, "chunks/" + entry.Md5 + ".chunk");
            FixtureBytes.Write(chunk, bytes);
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
        using (var updater = TestFixtures.CreateIdleEngine(setup, new MultiGameOfficial(genshin, next, new() { [retryId] = "corrupt delivery"u8.ToArray() })))
        {
            tests.Check("Corrupt download aborts update", await FailsWithAsync(updater.Update));
            tests.Check("Failed update retains both old versions and runtime", Paths.Version(cnRoot) == "2.0.0" && Paths.Version(globalRoot) == "2.0.0" && File.Exists(screenshot));
        }
        string obsolete = Path.Combine(globalRoot, "obsolete.tmp");
        File.WriteAllText(obsolete, "obsolete content from an interrupted attempt");
        using (var retry = TestFixtures.CreateIdleEngine(setup, new MultiGameOfficial(genshin, next, new() { [retryId] = retryBytes })))
        {
            await retry.Update();
            tests.Check("Retry preserves untracked files added during interruption",
                Paths.Version(cnRoot) == "3.0.0" && Paths.Version(globalRoot) == "3.0.0" && File.ReadAllText(obsolete) == "obsolete content from an interrupted attempt" && File.Exists(screenshot));
        }
        string tripleRoot = tests.PathFor("ThreeClients");
        var triple = TestFixtures.Workspace(tripleRoot, "genshin", "global", "cn", "bili");
        string tripleCn = triple.ClientDirectory("cn"), biliRoot = triple.ClientDirectory("bili");
        TestFixtures.InitializeClients(triple, "", includeCps: true);
        byte[] login = "independent Bilibili login SDK fixture"u8.ToArray();
        var sdkBytes = TestFixtures.SdkArchive("YuanShen_Data/Plugins/PCGameSDK.dll", login);
        var sdkInfo = new ChannelSdk { Version = "5.0.4", Url = "https://launcher-webstatic.mihoyo.com/sdk.zip",
            Md5 = Hashes.Digest(sdkBytes), Size = sdkBytes.Length };
        string existing = Path.Combine(tripleRoot, "personal.bin");
        File.WriteAllText(existing, "original");
        string part = Paths.Safe(triple.CacheDir, "sdk/" + sdkInfo.Md5 + ".zip.part");
        Native.Link(existing, part);
        var biliFiles = cnFiles with { Sdk = sdkInfo };
        var tripleData = new Dictionary<string, byte[]>(data) { ["sdk.zip"] = sdkBytes };
        tests.Run("Optional Bili directory validates on the shared volume", triple.Validate);
        tests.Check("Bili directory cannot overlap another client", FailsWith(() => new Workspace(triple.Root, triple.Config with { Clients = triple.Clients.Select(x => x.Id == "bili" ? x with { Directory = tripleCn } : x).ToList() })));
        tests.Check("Partial Bili install is identified by its own channel", Discovery.IsChannel(biliRoot, genshin.Client("bili"), true) && !Discovery.IsChannel(biliRoot, genshin.Client("cn")));
        string sdkPath = Path.Combine(biliRoot, "YuanShen_Data", "Plugins", "PCGameSDK.dll");
        string officialSdk = Path.Combine(tripleCn, "YuanShen_Data", "Plugins", "PCGameSDK.dll");
        using (var updateThree = TestFixtures.CreateIdleEngine(triple, new MultiGameOfficial(genshin, new(manifests) { ["bili"] = biliFiles }, tripleData)))
        {
            string stale = Path.Combine(triple.CacheDir, "chunks", Hashes.Digest(login) + ".chunk");
            FixtureBytes.Write(stale, login);
            updateThree.Context.AvailableSpace = () => File.Exists(stale) ? Preflight.Reserve : long.MaxValue;
            tests.Check("Three clients and verified Bili SDK commit together", (await updateThree.Update()).Version == cnFiles.Version);
            tests.Check("An obsolete block can fund the Bili SDK download before installation", !File.Exists(stale));
            tests.Check("SDK download leaves an unrelated hardlinked part intact",
                File.ReadAllText(existing) == "original" && Native.Stat(existing).Id == Native.Stat(part).Id);
            var biliConfig = Paths.ReadConfig(biliRoot);
            tests.Check("Bili channel and SDK version remain independent",
                biliConfig["channel"] == "14" && biliConfig["cps"] == "bilibili" && biliConfig["sdk_version"] == "5.0.4"
                && Paths.ConfigValue(tripleCn, "channel") == "1");
            var shared = Native.Stat(Paths.Safe(triple.ClientDirectory("global"), glFiles.Entries[0].Name));
            tests.Check("Three client paths and pool reference one resource", shared.Links == 4
                && shared.Id == Native.Stat(Paths.Safe(tripleCn, cnFiles.Entries[0].Name)).Id
                && shared.Id == Native.Stat(Paths.Safe(biliRoot, biliFiles.Entries[0].Name)).Id);
            tests.Check("Bili executable and login components are not shared",
                File.ReadAllBytes(sdkPath).SequenceEqual(login) && !File.Exists(officialSdk) && Native.Stat(sdkPath).Links == 1
                && Native.Stat(Path.Combine(tripleCn, "YuanShen.exe")).Id != Native.Stat(Path.Combine(biliRoot, "YuanShen.exe")).Id);
            var checkedAll = (await updateThree.CheckAsync()).Clients;
            var biliCheck = checkedAll.Single(x => x.Region == "bili");
            tests.Check("Local check includes Bili SDK files",
                checkedAll.Count == 3 && biliCheck.VerifiedFiles == 4 && biliCheck.FailedFiles.Count == 0);
            string officialExecutableId = Native.Stat(Path.Combine(tripleCn, "YuanShen.exe")).Id;
            File.WriteAllText(sdkPath, "corrupted login DLL fixture");
            checkedAll = (await updateThree.CheckAsync()).Clients;
            tests.Check("SDK corruption is detected independently",
                checkedAll.Single(x => x.Region == "bili").FailedFiles.Count == 1);
            await updateThree.Update();
            tests.Check("Next update repairs SDK without modifying official login",
                File.ReadAllBytes(sdkPath).SequenceEqual(login) && !File.Exists(officialSdk));
            tests.Check("Repairing Bili does not rebuild the ready official client", Native.Stat(Path.Combine(tripleCn, "YuanShen.exe")).Id == officialExecutableId);

            TestFixtures.MarkPending(triple);
            await updateThree.Update();
            tests.Check("Three-client resume retains SDK and version information",
                triple.Clients.All(x => Paths.Version(x.Directory) == "2.0.0") && File.ReadAllBytes(sdkPath).SequenceEqual(login));
        }
        tests.Check("Channel SDK resources never enter the static pool", !genshin.CanShare(entry with { Category = "channel-sdk" }));
        foreach (var invalid in new[] { TestFixtures.SdkArchive("../outside.dll", login), TestFixtures.SdkArchive("YuanShen_Data/Plugins/PCGameSDK.dll", login, false) })
        {
            var package = sdkInfo with { Md5 = Hashes.Digest(invalid), Size = invalid.Length };
            using var badSource = new MultiGameOfficial(genshin, manifests, new() { ["sdk.zip"] = invalid });
            tests.Check("Malformed SDK package is rejected before game mutation", await FailsWithAsync(() => new SdkPackageCache(badSource, Path.Combine(tests.Root, "BadSdk", package.Md5), genshin).Resolve(biliFiles with { Sdk = package }, _ => { }, default)));
        }
    }
}
