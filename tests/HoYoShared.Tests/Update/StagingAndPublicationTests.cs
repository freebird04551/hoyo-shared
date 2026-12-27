using static FixtureBytes;

internal static class StagingAndPublicationTests
{
    public static async Task RunAsync(TestRun tests)
    {
        static Task<bool> Rejected(Func<Task> action) => TestRun.FailsWithAsync(action,
            error => error is IOException or InvalidDataException or OperationCanceledException);
        string root = tests.PathFor("StagingAndPublication");
        var game = GameCatalog.Get("genshin");
        var data = new Dictionary<string, byte[]>();
        var rebuilt = data.AddFile("rebuilt.bin", Enumerable.Repeat((byte)71, 2 * 1024 * 1024 + 19).ToArray());
        var reconstruction = Workspace.Create(Path.Combine(root, "Reconstruction"), game.Id, [new("cn", Path.Combine(root, "UnusedClient"))]);
        string destination = Path.Combine(reconstruction.Root, rebuilt.Name);
        Engine CreateEngine(CancellationToken token = default) => new(reconstruction, _ => { }, token, new MultiGameOfficial(game, [], data));
        int reads = 0;
        using (var hashes = new Hashes(reconstruction.DataDir, progress: (_, _) => reads++))
        using (var engine = CreateEngine())
        {
            await engine.Resources.Reconstruct(rebuilt, destination, new(), hashes, default);
            int verifiedReads = reads;
            tests.Check("Reconstructed files reuse their completed whole-file verification after rename", verifiedReads > 1
                && hashes.Matches(destination, rebuilt) && reads == verifiedReads);
            string alias = destination + ".alias";
            hashes.LinkVerified(destination, alias, rebuilt);
            tests.Check("Publishing the verified file through a hardlink needs no second content read", hashes.Matches(alias, rebuilt) && reads == verifiedReads);
            tests.Check("A forced full verification still reads the reconstructed file", hashes.Matches(destination, rebuilt, true) && reads > verifiedReads);
            verifiedReads = reads;
            File.WriteAllBytes(destination, new byte[rebuilt.Size]);
            File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddSeconds(3));
            tests.Check("Changed reconstructed data invalidates the reused verification", !hashes.Matches(destination, rebuilt) && reads > verifiedReads);
            File.Delete(alias);
        }
        Write(destination, "existing destination");
        bool DestinationIntact() => File.ReadAllText(destination) == "existing destination" && !File.Exists(destination + ".hoyo-part");
        using (var engine = CreateEngine())
            tests.Check("A whole-file checksum failure cannot publish reconstructed data", await Rejected(() => engine.RebuildStandalone(rebuilt with { Md5 = new string('0', 32) }, destination, []))
                && DestinationIntact());
        string cancelledData = Path.Combine(root, "CancelledHash");
        using (var cancellation = new CancellationTokenSource())
        using (var hashes = new Hashes(cancelledData, cancellation.Token, (_, bytes) => { if (bytes > 0) cancellation.Cancel(); }))
        using (var engine = CreateEngine(cancellation.Token))
        {
            tests.Check("Cancelling reconstructed-file verification retains the destination and clears partial output",
                await Rejected(() => engine.Resources.Reconstruct(rebuilt, destination, new(), hashes, cancellation.Token))
                && DestinationIntact());
            hashes.Save();
            tests.Check("Interrupted reconstructed-file verification never seeds a completed hash", !File.Exists(Path.Combine(cancelledData, "verification.db")));
        }

        var settings = Workspace.Create(Path.Combine(root, "Staging"), game.Id,
            [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
        var layout = settings.Layout;
        byte[] program = Enumerable.Repeat((byte)21, 32768).ToArray(), plugin = Enumerable.Repeat((byte)22, 16384).ToArray();
        byte[] asset = [1, 2, 3], patch = [4, 5, 6, 7], coupled = [8, 9, 10];
        byte[] preferences = "personal preferences"u8.ToArray();
        byte[] oldConfig = "[General]\ngame_version=1.0.0\nchannel=1\n"u8.ToArray();
        var manifests = new Dictionary<string, Manifest>();
        var original = new Dictionary<string, string>();
        foreach (var client in settings.ClientsInOrder)
        {
            var files = new List<Entry> { data.AddFile("patch.bin", patch), data.AddFile(client.Info.Executable, program),
                data.AddFile(client.Info.DataDirectory + "/Plugins/PCGameSDK.dll", plugin), data.AddFile("coupled.dll", coupled),
                data.AddFile(client.Info.DataDirectory + "/StreamingAssets/a.blk", asset) };
            manifests[client.Info.Id] = new() { Version = "2.0.0", Entries = files };
            foreach (var file in files.Skip(1)) Write(Paths.Safe(client.Directory, file.Name), data[file.Md5]);
            Write(Path.Combine(client.Directory, "prefs.txt"), preferences);
            Write(Path.Combine(client.Directory, "config.ini"), oldConfig);
            original[client.Info.Id] = Native.Stat(Path.Combine(client.Directory, client.Info.Executable)).Id;
        }
        string cn = settings.ClientDirectory("cn"), global = settings.ClientDirectory("global");
        Native.Link(Path.Combine(cn, "coupled.dll"), Path.Combine(global, "coupled.dll"));
        File.SetAttributes(Path.Combine(cn, game.Client("cn").Executable), FileAttributes.ReadOnly);
        string ownPlugin = Paths.Safe(cn, game.Client("cn").DataDirectory + "/Plugins/PCGameSDK.dll");
        string extra = Path.Combine(root, "extra-plugin.dll");
        string prefsId = Native.Stat(Path.Combine(cn, "prefs.txt")).Id;
        tests.Check("Cancellation before config publication keeps private files and user data in place",
            await TestFixtures.CancelAfterPreparation(settings, new MultiGameOfficial(game, manifests, data))
            && Native.Stat(Path.Combine(cn, "prefs.txt")).Id == prefsId && Paths.Version(cn) == "1.0.0");
        using (var resume = TestFixtures.CreateIdleEngine(settings, new MultiGameOfficial(game, manifests, data),
            phase => { if (phase == "prepared") Native.Link(ownPlugin, extra); }))
            tests.Check("A fully prepared resume rechecks private link counts before writing the version",
                await TestRun.FailsWithAsync<IOException>(resume.Update) && Paths.Version(cn) == "1.0.0" && File.Exists(extra));
        Write(Path.Combine(cn, "prefs.txt"), "latest preferences");
        var preparationMessages = new List<string>();
        using (var engine = TestFixtures.CreateIdleEngine(settings, new MultiGameOfficial(game, manifests, data), report: preparationMessages.Add))
            await engine.Update();
        tests.Check("Resuming verified files advances each client's real preparation count to completion", new[] { "官服", "国际服" }
            .All(name => preparationMessages.Any(message => message.StartsWith("准备" + name + " 100.0% · 5/5 文件"))));
        tests.Check("Resuming commits reused own files and preserves read-only attributes", settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0"
            && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == original[x.Info.Id])
            && File.GetAttributes(Path.Combine(cn, game.Client("cn").Executable)).HasFlag(FileAttributes.ReadOnly));
        tests.Check("A resumed independent plugin loses unrelated links acquired after preparation",
            Native.Stat(ownPlugin).Links == 1 && Native.Stat(extra).Id != Native.Stat(ownPlugin).Id && File.ReadAllBytes(extra).SequenceEqual(plugin));
        tests.Check("Completed updates retain independent programs and clear the pending update record", Native.Stat(Path.Combine(cn, "coupled.dll")).Id != Native.Stat(Path.Combine(global, "coupled.dll")).Id
            && File.ReadAllText(Path.Combine(cn, "prefs.txt")) == "latest preferences"
            && !File.Exists(layout.TransactionFile) && !Directory.Exists(Path.Combine(settings.Root, "Backups")));

        // A packaged config must never replace the launcher's local settings.
        var configSettings = Workspace.Create(Path.Combine(root, "Config"), game.Id, [new("cn", Path.Combine(root, "ConfigClient"))]);
        string configPath = Path.Combine(configSettings.ClientDirectory("cn"), "config.ini");
        Write(configPath, oldConfig);
        Directory.CreateDirectory(Path.Combine(configSettings.ClientDirectory("cn"), game.Client("cn").DataDirectory));
        var configManifest = new Manifest { Version = "2.0.0", Entries = [data.AddFile("config.ini", oldConfig),
            data.AddFile(game.Client("cn").Executable, program), data.AddFile(game.Client("cn").DataDirectory + "/test.bin", asset)] };
        Task<bool> CancelConfigUpdate() => TestFixtures.CancelAfterPreparation(configSettings,
            new MultiGameOfficial(game, new() { ["cn"] = configManifest }, data));
        tests.Check("A manifest-listed launcher config survives interruption",
            await CancelConfigUpdate() && File.ReadAllBytes(configPath).SequenceEqual(oldConfig));
        string externalConfig = Path.Combine(root, "config-copy");
        Native.Link(configPath, externalConfig);
        configManifest.Entries.RemoveAt(0);
        var packaged = data.AddFile("CONFIG.INI", "packaged"u8.ToArray());
        var nested = data.AddFile(game.Client("cn").DataDirectory + "/config.ini", "resource"u8.ToArray());
        configManifest.Entries.AddRange([packaged, nested]);
        var overlay = configManifest with { Sdk = new() { Files = [packaged] } };
        tests.Check("SDK overlay selection also excludes the root launcher config",
            !overlay.Files.Contains(packaged) && overlay.Files.Contains(nested));
        var source = new MultiGameOfficial(game, new() { ["cn"] = configManifest }, data);
        using (var engine = TestFixtures.CreateIdleEngine(configSettings, source))
        {
            await engine.Update();
            tests.Check("Config publication preserves external aliases", File.ReadAllBytes(externalConfig).SequenceEqual(oldConfig));
            File.AppendAllText(configPath, "user_option=keep\n");
            tests.Check("Only the root launcher config is excluded from local and full verification",
                (await engine.CheckAsync()).Clients.Single() is { VerifiedFiles: 3, FailedFiles.Count: 0 }
                && (await engine.CheckAsync(true)).Clients.Single() is { VerifiedFiles: 3, FailedFiles.Count: 0 });
            engine.Context.TransactionBoundary = _ => throw new Exception("Unexpected second update");
            int requests = source.Requests.Count;
            await engine.Update();
            tests.Check("A packaged launcher config causes neither downloads nor a second update",
                source.Requests.Count == requests && !source.Requests.Any(url => url.EndsWith(packaged.Md5))
                && Paths.ConfigValue(configSettings.ClientDirectory("cn"), "user_option") == "keep");
            File.WriteAllText(Paths.Safe(configSettings.ClientDirectory("cn"), nested.Name), "changed");
            tests.Check("Nested config resources remain protected by full verification",
                (await engine.CheckAsync(true)).Clients.Single().FailedFiles.SequenceEqual([nested.Name]));
        }
        string audio = Paths.Safe(cn, game.Client("cn").DataDirectory + "/" + game.AudioScanPath);
        string aliasAudio = Path.Combine(root, "original-audio");
        Native.Link(audio, aliasAudio);
        string previousAudio = File.ReadAllText(aliasAudio);
        game.WriteAudioRecord(cn, game.Client("cn"), [], ["ja-jp"]);
        tests.Check("Language record replacement does not modify an existing alias",
            File.ReadAllText(aliasAudio) == previousAudio && File.ReadAllText(audio).Contains("Japanese"));
    }
}
