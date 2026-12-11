using System.Diagnostics;
using System.Text;
using HoYoShared.Core;

internal static class CrashRecoveryTests
{
    public static int Child(string root, string gameId, string boundary)
    {
        string relative = Path.GetRelativePath(Path.GetTempPath(), Path.GetFullPath(root));
        if (!relative.Split(Path.DirectorySeparatorChar)[0].StartsWith("HoYoSharedTests-", StringComparison.Ordinal))
            throw new IOException("Crash tests may only use an isolated test directory.");
        var settings = Settings.Load(root);
        if (settings.GameId != gameId) throw new IOException("Unexpected crash-test game.");
        if (boundary == "detach-copy")
        {
            string stage = Path.Combine(settings.CacheDir, "detach", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            Json.Write(Path.Combine(stage, "owner.json"), new DetachStage("HoYoSharedDetach", gameId, root));
            Native.MakeIndependent(Path.Combine(settings.Clients[0].Directory, "shared.dat"), Path.Combine(stage, "file"), default, (bytes, _) =>
            {
                if (bytes <= 0) return;
                Json.Write(Path.Combine(root, "ready.json"), new { boundary }, durable: true);
                Thread.Sleep(Timeout.Infinite);
            });
            throw new Exception("The detach-copy boundary was not reached.");
        }
        using var engine = new Engine(settings, _ => { }, source: new Source(settings.Game))
        {
            IdleCheck = () => { },
            TransactionBoundary = value =>
            {
                if (value != boundary) return;
                Json.Write(Path.Combine(root, "ready.json"), new { boundary }, durable: true);
                Thread.Sleep(Timeout.Infinite);
            }
        };
        engine.Update().GetAwaiter().GetResult();
        throw new Exception("The requested transaction boundary was not reached.");
    }

    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
        foreach (var game in GameCatalog.All)
            foreach (string boundary in new[] { "building", "prepared", "backed-up", "switched", "committed" })
            {
                var settings = Prepare(Path.Combine(temporaryRoot, "ProcessCrashes", game.Id, boundary), game.Id);
                var identities = settings.ClientsInOrder.ToDictionary(x => x.Info.Id, x => Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id);
                Interrupt(settings, boundary);
                using (var engine = new Engine(settings, _ => { })) engine.Recover();
                Test(game.Id + " recovers after a real process kill at " + boundary, () => settings.ClientsInOrder.All(x => boundary == "committed"
                    ? Paths.Version(x.Directory) == "2.0.0"
                    : Paths.Version(x.Directory) == "1.0.0" && Native.Stat(Path.Combine(x.Directory, x.Info.Executable)).Id == identities[x.Info.Id]));
                using (var engine = new Engine(settings, _ => { }, source: new Source(game)) { IdleCheck = () => { } }) engine.Update().GetAwaiter().GetResult();
                Test(game.Id + " resumes to a complete shared installation after " + boundary, () => !File.Exists(new WorkspaceLayout(settings).TransactionFile)
                    && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0" && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data")
                    && Native.Stat(Resource(settings, "cn")).Id == Native.Stat(Resource(settings, "global")).Id);
            }
        foreach (int code in new[] { 5, 112 })
        {
            var settings = Prepare(Path.Combine(temporaryRoot, "InjectedIoFailure", code.ToString()), "genshin");
            bool failed = false;
            using (var engine = new Engine(settings, _ => { }, source: new Source(settings.Game))
            {
                IdleCheck = () => { },
                TransactionBoundary = value => { if (value == "prepared") throw new System.ComponentModel.Win32Exception(code); }
            })
                try { engine.Update().GetAwaiter().GetResult(); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == code) { failed = true; }
            Test("Injected I/O failure " + code + " leaves all original clients intact", () => failed && settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "1.0.0"));
            using (var engine = new Engine(settings, _ => { }, source: new Source(settings.Game)) { IdleCheck = () => { } }) engine.Update().GetAwaiter().GetResult();
            Test("An update resumes after injected I/O failure " + code, () => settings.ClientsInOrder.All(x => Paths.Version(x.Directory) == "2.0.0") && !File.Exists(new WorkspaceLayout(settings).TransactionFile));
        }
        var detach = Prepare(Path.Combine(temporaryRoot, "DetachCrash"), "genshin");
        string original = Path.Combine(detach.Root, "outside.dat");
        File.WriteAllBytes(original, new byte[8 * 1024 * 1024]);
        foreach (var client in detach.Clients) Native.Link(original, Path.Combine(client.Directory, "shared.dat"));
        string identity = Native.Stat(original).Id;
        Interrupt(detach, "detach-copy");
        Test("A real process kill during independent copying preserves all original links", () => detach.Clients.All(x => Native.Stat(Path.Combine(x.Directory, "shared.dat")).Id == identity));
        using (var engine = new Engine(detach, _ => { }) { IdleCheck = () => { } }) _ = engine.Detach(true);
        Test("Independent-file recovery removes abandoned partial copies after a process kill", () => detach.Clients.All(x => Native.Stat(Path.Combine(x.Directory, "shared.dat")).Links == 1)
            && Native.Stat(original).Links == 1 && !Directory.EnumerateDirectories(Path.Combine(detach.CacheDir, "detach")).Any());
        return passed;
    }
    static void Interrupt(Settings settings, string boundary)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string argument in new[] { typeof(CrashRecoveryTests).Assembly.Location, "--crash-child", settings.Root, settings.GameId, boundary }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start crash-test child.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            var timer = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(settings.Root, "ready.json")) && !process.HasExited && timer.Elapsed < TimeSpan.FromSeconds(20)) Thread.Sleep(20);
            if (!File.Exists(Path.Combine(settings.Root, "ready.json")))
                throw new IOException("Child did not reach " + boundary + (process.HasExited ? ": " + error.GetAwaiter().GetResult() : " within timeout"));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(10000)) throw new IOException("Crash-test child did not terminate.");
        }
        _ = output.GetAwaiter().GetResult();
        _ = error.GetAwaiter().GetResult();
    }
    static string Resource(Settings settings, string client) => Path.Combine(settings.ClientDirectory(client), settings.Game.Client(client).DataDirectory, "StreamingAssets", "test.blk");
    static Settings Prepare(string root, string gameId)
    {
        var settings = Settings.Create(root, gameId, [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
        foreach (var client in settings.ClientsInOrder)
        {
            Directory.CreateDirectory(client.Directory);
            File.WriteAllText(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=1.0.0\nchannel=1\n");
            File.WriteAllText(Path.Combine(client.Directory, client.Info.Executable), "old executable " + client.Info.Id);
            File.WriteAllText(Path.Combine(client.Directory, "keep.txt"), "personal data");
        }
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings);
        return settings;
    }
    sealed class Source(GameDefinition game) : Official(game)
    {
        readonly GameDefinition profile = game;
        static readonly byte[] Executable = Encoding.UTF8.GetBytes("new executable fixture"), Resource = Encoding.UTF8.GetBytes("new immutable resource fixture");
        static Entry Entry(string name, byte[] data) => new() { Name = name, Md5 = Hashes.Digest(data), Size = data.Length,
            Chunks = [new() { Id = Hashes.Digest(data), Md5 = Hashes.Digest(data), Size = data.Length, CompressedSize = data.Length }], Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        {
            var client = profile.Client(region);
            return Task.FromResult(new Manifest { Version = "2.0.0", Entries = [Entry(client.Executable, Executable), Entry(client.DataDirectory + "/StreamingAssets/test.blk", Resource)] });
        }
        public override Task<byte[]> Get(string url, int limit, CancellationToken token) => Task.FromResult(url.EndsWith(Hashes.Digest(Resource), StringComparison.Ordinal) ? Resource : Executable);
    }
}
