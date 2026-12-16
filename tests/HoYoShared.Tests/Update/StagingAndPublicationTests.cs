using System.Text;
using HoYoShared.Core;

internal static class StagingAndPublicationTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        static Task<bool> Rejected(Func<Task> action) => TestRun.FailsWithAsync(action,
            error => error is IOException or InvalidDataException or OperationCanceledException);
        string root = Path.Combine(temporaryRoot, "StagingAndPublication");
        var game = GameCatalog.Get("genshin");
        var data = new Dictionary<string, byte[]>();
        static void Write(string path, byte[] bytes) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, bytes); }
        var rebuilt = data.AddFile("rebuilt.bin", Enumerable.Repeat((byte)71, 2 * 1024 * 1024 + 19).ToArray());
        var reconstruction = Workspace.Create(Path.Combine(root, "Reconstruction"), game.Id, [new("cn", Path.Combine(root, "UnusedClient"))]);
        string destination = Path.Combine(reconstruction.Root, rebuilt.Name);
        int reads = 0;
        using (var hashes = new Hashes(reconstruction.DataDir, progress: (_, _) => reads++))
        using (var engine = new Engine(reconstruction, _ => { }, source: new MultiGameOfficial(game, [], data)))
        {
            await engine.Resources.Reconstruct(rebuilt, destination, [], [], [], hashes, default);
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
        Write(destination, Encoding.UTF8.GetBytes("existing destination"));
        using (var engine = new Engine(reconstruction, _ => { }, source: new MultiGameOfficial(game, [], data)))
            tests.Check("A whole-file checksum failure cannot publish reconstructed data", await Rejected(() => engine.RebuildStandalone(rebuilt with { Md5 = new string('0', 32) }, destination, []))
                && File.ReadAllText(destination) == "existing destination" && !File.Exists(destination + ".hoyo-part"));
        string cancelledData = Path.Combine(root, "CancelledHash");
        using (var cancellation = new CancellationTokenSource())
        using (var hashes = new Hashes(cancelledData, cancellation.Token, (_, bytes) => { if (bytes > 0) cancellation.Cancel(); }))
        using (var engine = new Engine(reconstruction, _ => { }, cancellation.Token, new MultiGameOfficial(game, [], data)))
        {
            tests.Check("Cancelling reconstructed-file verification retains the destination and clears partial output",
                await Rejected(() => engine.Resources.Reconstruct(rebuilt, destination, [], [], [], hashes, cancellation.Token))
                && File.ReadAllText(destination) == "existing destination" && !File.Exists(destination + ".hoyo-part"));
            hashes.Save();
            tests.Check("Interrupted reconstructed-file verification never seeds a completed hash", !File.Exists(Path.Combine(cancelledData, "verification.db")));
        }

        var settings = Workspace.Create(Path.Combine(root, "Staging"), game.Id,
            [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
        var layout = settings.Layout;
        byte[] program = Enumerable.Repeat((byte)21, 32768).ToArray(), plugin = Enumerable.Repeat((byte)22, 16384).ToArray();
        byte[] asset = [1, 2, 3], patch = [4, 5, 6, 7], coupled = [8, 9, 10];
        byte[] preferences = Encoding.UTF8.GetBytes("personal preferences");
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
            Write(Path.Combine(client.Directory, "config.ini"), Encoding.UTF8.GetBytes("[General]\ngame_version=1.0.0\nchannel=1\n"));
            original[client.Info.Id] = Native.Stat(Path.Combine(client.Directory, client.Info.Executable)).Id;
        }
        string cn = settings.ClientDirectory("cn"), global = settings.ClientDirectory("global");
        Native.Link(Path.Combine(cn, "coupled.dll"), Path.Combine(global, "coupled.dll"));
        File.SetAttributes(Path.Combine(cn, game.Client("cn").Executable), FileAttributes.ReadOnly);
        long estimated = -1;
        using (var cancellation = new CancellationTokenSource())
        using (var engine = TestFixtures.CreateIdleEngine(settings, new MultiGameOfficial(game, manifests, data),
            phase => { if (phase == "prepared") cancellation.Cancel(); }, cancellation.Token))
        {
            engine.Context.SpaceEstimate = bytes => estimated = bytes;
            tests.Check("Cancelling preparation preserves the original clients while reusing their own executable",
                await TestRun.FailsWithAsync(engine.Update, e => cancellation.IsCancellationRequested && e is OperationCanceledException)
                && settings.Clients.All(x => Paths.Version(x.Directory) == "1.0.0")
                && Native.Stat(Path.Combine(layout.Stage("cn"), game.Client("cn").Executable)).Id == original["cn"]);
        }
        tests.Check("Space estimates exclude linked own files and duplicate chunk-cache writes", estimated == 2 * patch.Length + 2 * coupled.Length + 2 * preferences.Length);
        string stagedPlugin = Paths.Safe(layout.Stage("cn"), game.Client("cn").DataDirectory + "/Plugins/PCGameSDK.dll");
        string ownPlugin = Paths.Safe(cn, game.Client("cn").DataDirectory + "/Plugins/PCGameSDK.dll");
        tests.Check("Unchanged login files reuse only their own client's independent file", Native.Stat(stagedPlugin).Id == Native.Stat(ownPlugin).Id
            && Native.Stat(stagedPlugin).Id != Native.Stat(Paths.Safe(global, game.Client("global").DataDirectory + "/Plugins/PCGameSDK.dll")).Id);
        tests.Check("Runtime data remains an independent staged copy", Native.Stat(Path.Combine(layout.Stage("cn"), "prefs.txt")).Id != Native.Stat(Path.Combine(cn, "prefs.txt")).Id
            && File.ReadAllText(Path.Combine(cn, "config.ini")).Contains("game_version=1.0.0"));
        tests.Check("Pre-existing cross-client links on program files are detached during staging", Native.Stat(Path.Combine(layout.Stage("cn"), "coupled.dll")).Id != Native.Stat(Path.Combine(cn, "coupled.dll")).Id);
        string extra = Path.Combine(root, "extra-plugin.dll");
        Native.Link(stagedPlugin, extra);
        using (var engine = TestFixtures.CreateIdleEngine(settings, new MultiGameOfficial(game, manifests, data),
            phase => { if (phase == "backed-up") throw new IOException("fixture switch failure"); }))
            tests.Check("A failed switch restores linked original files and their previous configurations", await Rejected(engine.Update)
                && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "1.0.0"
                    && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == original[x.Info.Id])
                && File.Exists(layout.TransactionFile));
        Write(Path.Combine(cn, "prefs.txt"), Encoding.UTF8.GetBytes("latest preferences"));
        var preparationMessages = new List<string>();
        using (var engine = new Engine(settings, preparationMessages.Add, source: new MultiGameOfficial(game, manifests, data)) { Context = { IdleCheck = () => { } } })
            await engine.Update();
        tests.Check("Resuming verified staging advances each client's real preparation count to completion", new[] { "官服", "国际服" }
            .All(name => preparationMessages.Any(message => message.StartsWith("准备" + name + " 100.0% · 5/5 文件"))));
        tests.Check("Resuming commits reused own files and preserves read-only attributes", settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0"
            && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == original[x.Info.Id])
            && File.GetAttributes(Path.Combine(cn, game.Client("cn").Executable)).HasFlag(FileAttributes.ReadOnly));
        tests.Check("A resumed independent plugin loses unrelated links acquired after preparation",
            Native.Stat(ownPlugin).Links == 1 && Native.Stat(extra).Id != Native.Stat(ownPlugin).Id && File.ReadAllBytes(extra).SequenceEqual(plugin));
        tests.Check("Completed updates retain independent programs and clear only transaction backups", Native.Stat(Path.Combine(cn, "coupled.dll")).Id != Native.Stat(Path.Combine(global, "coupled.dll")).Id
            && File.ReadAllText(Path.Combine(cn, "prefs.txt")) == "latest preferences"
            && !File.Exists(layout.TransactionFile) && !Directory.EnumerateFileSystemEntries(settings.BackupDir).Any());

        // A packaged config must never replace the launcher's local settings.
        var configSettings = Workspace.Create(Path.Combine(root, "Config"), game.Id, [new("cn", Path.Combine(root, "ConfigClient"))]);
        string configPath = Path.Combine(configSettings.ClientDirectory("cn"), "config.ini");
        byte[] oldConfig = Encoding.UTF8.GetBytes("[General]\ngame_version=1.0.0\nchannel=1\n");
        Write(configPath, oldConfig);
        Directory.CreateDirectory(Path.Combine(configSettings.ClientDirectory("cn"), game.Client("cn").DataDirectory));
        var configManifest = new Manifest { Version = "2.0.0", Entries = [data.AddFile("config.ini", oldConfig),
            data.AddFile(game.Client("cn").Executable, program), data.AddFile(game.Client("cn").DataDirectory + "/test.bin", asset)] };
        string stagedConfig = Path.Combine(configSettings.Layout.Stage("cn"), "config.ini");
        Task<bool> CancelConfigUpdate() => TestFixtures.CancelAfterPreparation(configSettings,
            new MultiGameOfficial(game, new() { ["cn"] = configManifest }, data));
        tests.Check("Rewriting a manifest-listed staged config cannot alter the original configuration",
            await CancelConfigUpdate() && File.ReadAllBytes(configPath).SequenceEqual(oldConfig)
            && Native.Stat(configPath).Id != Native.Stat(stagedConfig).Id);
        Native.Link(configPath, stagedConfig);
        configManifest.Entries.RemoveAt(0);
        tests.Check("Resuming replaces a linked staged config without changing the live client",
            await CancelConfigUpdate() && File.ReadAllBytes(configPath).SequenceEqual(oldConfig)
            && Paths.Version(configSettings.Layout.Stage("cn")) == "2.0.0");
        var packaged = data.AddFile("CONFIG.INI", "packaged"u8.ToArray());
        var nested = data.AddFile(game.Client("cn").DataDirectory + "/config.ini", "resource"u8.ToArray());
        configManifest.Entries.AddRange([packaged, nested]);
        var overlay = configManifest with { Sdk = new() { Files = [packaged] } };
        tests.Check("SDK overlay selection also excludes the root launcher config",
            !overlay.Files.Contains(packaged) && overlay.Files.Contains(nested));
        using (var source = new MultiGameOfficial(game, new() { ["cn"] = configManifest }, data))
        using (var engine = TestFixtures.CreateIdleEngine(configSettings, source))
        {
            await engine.Update();
            File.AppendAllText(configPath, "user_option=keep\n");
            tests.Check("Only the root launcher config is excluded from local and full verification",
                (await engine.CheckAsync()).Clients.Single() is { VerifiedFiles: 3, FailedFiles.Count: 0 }
                && (await engine.CheckAsync(true)).Clients.Single() is { VerifiedFiles: 3, FailedFiles.Count: 0 });
            engine.Context.TransactionBoundary = _ => throw new Exception("Unexpected second switch");
            int requests = source.Requests.Count;
            await engine.Update();
            tests.Check("A packaged launcher config causes neither downloads nor a second directory switch",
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
        return tests.Passed;
    }
}
