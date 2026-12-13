using System.Text;
using HoYoShared.Core;

internal static class StagingAndPublicationTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException) { return true; }
        }
        string root = Path.Combine(temporaryRoot, "StagingAndPublication");
        var game = GameCatalog.Get("genshin");
        var data = new Dictionary<string, byte[]>();
        Entry Entry(string name, byte[] bytes)
        {
            string digest = Hashes.Digest(bytes);
            data[digest] = bytes;
            return new() { Name = name, Size = bytes.Length, Md5 = digest,
                Chunks = [new() { Id = digest, Md5 = digest, Size = bytes.Length, CompressedSize = bytes.Length }],
                Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        }
        static void Write(string path, byte[] bytes) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, bytes); }
        var rebuilt = Entry("rebuilt.bin", Enumerable.Repeat((byte)71, 2 * 1024 * 1024 + 19).ToArray());
        var reconstruction = Workspace.Create(Path.Combine(root, "Reconstruction"), game.Id, [new("cn", Path.Combine(root, "UnusedClient"))]);
        string destination = Path.Combine(reconstruction.Root, rebuilt.Name);
        int reads = 0;
        using (var hashes = new Hashes(reconstruction.DataDir, progress: (_, _) => reads++))
        using (var engine = new Engine(reconstruction, _ => { }, source: new MultiGameOfficial(game, [], data)))
        {
            engine.Reconstruct(rebuilt, destination, [], [], hashes).GetAwaiter().GetResult();
            int verifiedReads = reads;
            Test("Reconstructed files reuse their completed whole-file verification after rename", () => verifiedReads > 1
                && hashes.Matches(destination, rebuilt) && reads == verifiedReads);
            string alias = destination + ".alias";
            hashes.PublishVerified(destination, alias, rebuilt, true);
            Test("Publishing the verified file through a hardlink needs no second content read", () => hashes.Matches(alias, rebuilt) && reads == verifiedReads);
            Test("A forced full verification still reads the reconstructed file", () => hashes.Matches(destination, rebuilt, true) && reads > verifiedReads);
            verifiedReads = reads;
            File.WriteAllBytes(destination, new byte[rebuilt.Size]);
            File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddSeconds(3));
            Test("Changed reconstructed data invalidates the reused verification", () => !hashes.Matches(destination, rebuilt) && reads > verifiedReads);
            File.Delete(alias);
        }
        Write(destination, Encoding.UTF8.GetBytes("existing destination"));
        using (var engine = new Engine(reconstruction, _ => { }, source: new MultiGameOfficial(game, [], data)))
            Test("A whole-file checksum failure cannot publish reconstructed data", () => Rejected(() => engine.Reconstruct(rebuilt with { Md5 = new string('0', 32) }, destination, [], []).GetAwaiter().GetResult())
                && File.ReadAllText(destination) == "existing destination" && !File.Exists(destination + ".hoyo-part"));
        string cancelledData = Path.Combine(root, "CancelledHash");
        using (var cancellation = new CancellationTokenSource())
        using (var hashes = new Hashes(cancelledData, cancellation.Token, (_, bytes) => { if (bytes > 0) cancellation.Cancel(); }))
        using (var engine = new Engine(reconstruction, _ => { }, cancellation.Token, new MultiGameOfficial(game, [], data)))
        {
            Test("Cancelling reconstructed-file verification retains the destination and clears partial output", () => Rejected(() => engine.Reconstruct(rebuilt, destination, [], [], hashes).GetAwaiter().GetResult())
                && File.ReadAllText(destination) == "existing destination" && !File.Exists(destination + ".hoyo-part"));
            hashes.Save();
            Test("Interrupted reconstructed-file verification never seeds a completed hash", () => !File.Exists(Path.Combine(cancelledData, "verification.db")));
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
            var files = new List<Entry> { Entry("patch.bin", patch), Entry(client.Info.Executable, program),
                Entry(client.Info.DataDirectory + "/Plugins/PCGameSDK.dll", plugin), Entry("coupled.dll", coupled),
                Entry(client.Info.DataDirectory + "/StreamingAssets/a.blk", asset) };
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
        using (var engine = new Engine(settings, _ => { }, cancellation.Token, new MultiGameOfficial(game, manifests, data))
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes, TransactionBoundary = phase => { if (phase == "prepared") cancellation.Cancel(); } } })
        {
            Test("Cancelling preparation preserves the original clients while reusing their own executable", () => Rejected(() => engine.Update().GetAwaiter().GetResult())
                && settings.Clients.All(x => Paths.Version(x.Directory) == "1.0.0")
                && Native.Stat(Path.Combine(layout.Stage("cn"), game.Client("cn").Executable)).Id == original["cn"]);
        }
        Test("Space estimates exclude linked own files and duplicate chunk-cache writes", () => estimated == 2 * patch.Length + 2 * coupled.Length + 2 * preferences.Length);
        string stagedPlugin = Paths.Safe(layout.Stage("cn"), game.Client("cn").DataDirectory + "/Plugins/PCGameSDK.dll");
        string ownPlugin = Paths.Safe(cn, game.Client("cn").DataDirectory + "/Plugins/PCGameSDK.dll");
        Test("Unchanged login files reuse only their own client's independent file", () => Native.Stat(stagedPlugin).Id == Native.Stat(ownPlugin).Id
            && Native.Stat(stagedPlugin).Id != Native.Stat(Paths.Safe(global, game.Client("global").DataDirectory + "/Plugins/PCGameSDK.dll")).Id);
        Test("Runtime data remains an independent staged copy", () => Native.Stat(Path.Combine(layout.Stage("cn"), "prefs.txt")).Id != Native.Stat(Path.Combine(cn, "prefs.txt")).Id
            && File.ReadAllText(Path.Combine(cn, "config.ini")).Contains("game_version=1.0.0"));
        Test("Pre-existing cross-client links on program files are detached during staging", () => Native.Stat(Path.Combine(layout.Stage("cn"), "coupled.dll")).Id != Native.Stat(Path.Combine(cn, "coupled.dll")).Id);
        using (var engine = new Engine(settings, _ => { }, source: new MultiGameOfficial(game, manifests, data))
        { Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == "backed-up") throw new IOException("fixture switch failure"); } } })
            Test("A failed switch restores linked original files and their previous configurations", () => Rejected(() => engine.Update().GetAwaiter().GetResult())
                && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "1.0.0"
                    && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == original[x.Info.Id])
                && File.Exists(layout.TransactionFile));
        Write(Path.Combine(cn, "prefs.txt"), Encoding.UTF8.GetBytes("latest preferences"));
        var preparationMessages = new List<string>();
        using (var engine = new Engine(settings, preparationMessages.Add, source: new MultiGameOfficial(game, manifests, data)) { Context = { IdleCheck = () => { } } })
            engine.Update().GetAwaiter().GetResult();
        Test("Resuming verified staging advances each client's real preparation count to completion", () => new[] { "官服", "国际服" }
            .All(name => preparationMessages.Any(message => message.StartsWith("准备" + name + " 100.0% · 5/5 文件"))));
        Test("Resuming commits reused own files and preserves read-only attributes", () => settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0"
            && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == original[x.Info.Id])
            && File.GetAttributes(Path.Combine(cn, game.Client("cn").Executable)).HasFlag(FileAttributes.ReadOnly));
        Test("Completed updates retain independent programs and clear only transaction backups", () => Native.Stat(Path.Combine(cn, "coupled.dll")).Id != Native.Stat(Path.Combine(global, "coupled.dll")).Id
            && File.ReadAllText(Path.Combine(cn, "prefs.txt")) == "latest preferences"
            && !File.Exists(layout.TransactionFile) && !Directory.EnumerateFileSystemEntries(settings.BackupDir).Any());

        // A manifest-listed config still needs a copy, because WriteConfig changes it.
        var configSettings = Workspace.Create(Path.Combine(root, "Config"), game.Id, [new("cn", Path.Combine(root, "ConfigClient"))]);
        string configPath = Path.Combine(configSettings.ClientDirectory("cn"), "config.ini");
        byte[] oldConfig = Encoding.UTF8.GetBytes("[General]\ngame_version=1.0.0\nchannel=1\n");
        Write(configPath, oldConfig);
        var configManifest = new Manifest { Version = "2.0.0", Entries = [Entry("config.ini", oldConfig), Entry(game.Client("cn").Executable, program)] };
        using (var cancellation = new CancellationTokenSource())
        using (var engine = new Engine(configSettings, _ => { }, cancellation.Token, new MultiGameOfficial(game, new() { ["cn"] = configManifest }, data))
        { Context = { IdleCheck = () => { }, TransactionBoundary = phase => { if (phase == "prepared") cancellation.Cancel(); } } })
            Test("Rewriting a manifest-listed staged config cannot alter the original configuration", () => Rejected(() => engine.Update().GetAwaiter().GetResult())
                && File.ReadAllBytes(configPath).SequenceEqual(oldConfig)
                && Native.Stat(configPath).Id != Native.Stat(Path.Combine(configSettings.Layout.Stage("cn"), "config.ini")).Id);
        return passed;
    }
}
