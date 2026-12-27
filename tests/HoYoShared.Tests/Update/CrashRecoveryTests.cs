internal static class CrashRecoveryTests
{
    public static async Task<int> Child(string root, string gameId, string boundary)
    {
        TestDirectory.RequireTestRoot(root);
        var settings = Workspace.Load(root);
        if (settings.GameId != gameId) throw new IOException("Unexpected crash-test game.");
        using var engine = TestFixtures.CreateIdleEngine(settings, Source(settings), value =>
        {
            if (value != boundary) return;
            Json.Write(Path.Combine(root, "ready.json"), new { boundary }, durable: true);
            Thread.Sleep(Timeout.Infinite);
        });
        await engine.Update();
        throw new Exception("The requested transaction boundary was not reached.");
    }

    public static async Task RunAsync(TestRun tests)
    {
        await CheckConfigEncoding(tests);
        tests.Check("Disk full and damaged compressed cache preserve the completed block on retry",
            await VolumeFailureTests.RecoverBlock(tests.PathFor("DiskFull"),
                () => throw new IOException("Full", unchecked((int)0x80070070)), () => { }));
        var repeated = Prepare(tests.PathFor("Repeated"), "genshin");
        Interrupt(repeated, "file-verified");
        Interrupt(repeated, "prepared");
        File.WriteAllText(Resource(repeated, "cn"), "damaged");
        using (var low = TestFixtures.CreateIdleEngine(repeated, Source(repeated)))
        {
            low.Context.AvailableSpace = () => Preflight.Reserve;
            tests.Check("Low space preserves the interrupted repair for retry",
                await TestRun.FailsWithAsync<Preflight.Shortage>(low.Update) && File.Exists(repeated.Layout.TransactionFile));
        }
        Interrupt(repeated, "configured");
        tests.Check("Three consecutive kills repair damaged shared data and preserve both profiles",
            await Resume(repeated) && File.ReadAllText(Resource(repeated, "cn")) == "new immutable resource fixture");
        foreach (string phase in new[] { "building", "file-verified", "prepared", "configured" })
        {
            var settings = Prepare(tests.PathFor("Restart-" + phase), "genshin");
            var identities = settings.Clients.ToDictionary(x => x.Id, x => Native.Stat(x.Directory).Id);
            Interrupt(settings, phase);
            tests.Check("A process kill leaves only a resumable record at " + phase,
                File.Exists(settings.Layout.TransactionFile) && !Directory.Exists(Path.Combine(settings.Root, "Backups"))
                && !Directory.Exists(Path.Combine(settings.CacheDir, "staging")));
            tests.Check("Resuming after " + phase + " keeps directories, personal files and sharing",
                await Resume(settings) && settings.Clients.All(x => Native.Stat(x.Directory).Id == identities[x.Id]));
        }
    }

    static async Task CheckConfigEncoding(TestRun tests)
    {
        var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        const string source = "[General]\ngame_version=1\ngame_version=2\n[User]\nnote=中文\ngame_version=私人\n";
        foreach (var encoding in new[] { gbk, new UTF8Encoding(false), Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            string label = encoding.WebName + "-" + encoding.Preamble.Length;
            var settings = Prepare(tests.PathFor(label), "genshin");
            string path = Path.Combine(settings.ClientDirectory("cn"), "config.ini");
            File.WriteAllText(path, source, encoding);
            bool completed = await Resume(settings);
            var bytes = File.ReadAllBytes(path);
            var stamp = Native.TryStamp(path);
            Native.WriteLines(path, File.ReadLines(path, encoding), encoding, stamp);
            tests.Check("Identical configuration keeps its identity and timestamps in " + label, Native.TryStamp(path) == stamp);
            string alias = path + ".alias";
            Native.Link(path, alias);
            Native.WriteLines(path, File.ReadLines(path, encoding), encoding, Native.TryStamp(path));
            tests.Check("An unchanged linked configuration is detached in " + label,
                Native.Stat(alias).Id != Native.Stat(path).Id && File.ReadAllBytes(alias).SequenceEqual(bytes));
            string text = encoding.GetString(bytes, encoding.Preamble.Length, bytes.Length - encoding.Preamble.Length);
            tests.Check("Update preserves config bytes and unrelated duplicate keys in " + label,
                completed && bytes.AsSpan().StartsWith(encoding.Preamble) && text.StartsWith("[General]\r\n")
                && text.EndsWith("[User]\r\nnote=中文\r\ngame_version=私人\r\n") && text.Split("game_version=").Length == 3);
        }
        foreach (var encoding in new[] { gbk, Encoding.UTF8, Encoding.Unicode })
        {
            var invalid = Prepare(Path.Combine(tests.Root, "BrokenEncoding", encoding.WebName), "genshin");
            string config = Path.Combine(invalid.ClientDirectory("cn"), "config.ini");
            byte[] broken = [.. encoding.Preamble, .. encoding.GetBytes(source), 0x81];
            File.WriteAllBytes(config, broken);
            using var engine = TestFixtures.CreateIdleEngine(invalid, Source(invalid));
            tests.Check("Invalid config bytes stop the update before publishing the configuration " + encoding.WebName,
                await TestRun.FailsWithAsync<IOException>(engine.Update) && File.ReadAllBytes(config).SequenceEqual(broken)
                && File.Exists(invalid.Layout.TransactionFile));
        }

    }

    internal static async Task<bool> Resume(Workspace settings)
    {
        using var engine = TestFixtures.CreateIdleEngine(Workspace.Load(settings.Root), Source(settings));
        await engine.Update();
        return !File.Exists(settings.Layout.TransactionFile)
            && settings.Clients.All(x => Paths.Version(x.Directory) == "2.0.0"
                && File.ReadAllText(Path.Combine(x.Directory, "keep.txt")) == "personal data")
            && Native.Stat(Resource(settings, "cn")).Id == Native.Stat(Resource(settings, "global")).Id;
    }
    internal static void Interrupt(Workspace settings, string boundary) =>
        Interrupt("--crash-child", settings.Root, 20, settings.GameId, boundary);

    internal static void Interrupt(string command, string root, int timeoutSeconds, params string[] arguments)
    {
        TestDirectory.RequireTestRoot(root);
        string ready = Path.Combine(root, "ready.json");
        File.Delete(ready);
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(typeof(CrashRecoveryTests).Assembly.Location);
        start.ArgumentList.Add(command);
        start.ArgumentList.Add(root);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start crash-test child.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            var timer = Stopwatch.StartNew();
            while (!File.Exists(ready) && !process.HasExited && timer.Elapsed < TimeSpan.FromSeconds(timeoutSeconds)) Thread.Sleep(20);
            if (!File.Exists(ready))
                throw new IOException(command + " did not reach " + string.Join(" ", arguments) + (process.HasExited ? ": " + error.GetAwaiter().GetResult() : " within timeout"));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(10000)) throw new IOException("Crash-test child did not terminate.");
        }
        _ = output.GetAwaiter().GetResult();
        _ = error.GetAwaiter().GetResult();
    }
    static string Resource(Workspace settings, string client) => Path.Combine(settings.ClientDirectory(client), settings.Game.Client(client).DataDirectory, "StreamingAssets", "test.blk");
    internal static Workspace Prepare(string root, string gameId)
    {
        var settings = TestFixtures.Workspace(root, gameId, "cn", "global");
        foreach (var client in settings.ClientsInOrder)
        {
            FixtureBytes.Write(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=1.0.0\nchannel=1\n");
            File.WriteAllText(Path.Combine(client.Directory, client.Info.Executable), "old executable " + client.Info.Id);
            File.WriteAllText(Path.Combine(client.Directory, "unchanged.dll"), "unchanged binary fixture");
            File.WriteAllText(Path.Combine(client.Directory, "keep.txt"), "personal data");
        }
        Json.Write(settings.Layout.ConfigFile, settings.Config);
        return settings;
    }
    internal static MultiGameOfficial Source(Workspace settings)
    {
        var data = new Dictionary<string, byte[]>();
        var manifests = settings.ClientsInOrder.ToDictionary(client => client.Info.Id, client => new Manifest
        {
            Version = "2.0.0",
            Entries =
            [
                data.AddFile(client.Info.Executable, "new executable fixture"u8.ToArray()),
                data.AddFile("unchanged.dll", "unchanged binary fixture"u8.ToArray()),
                data.AddFile(client.Info.DataDirectory + "/StreamingAssets/test.blk", "new immutable resource fixture"u8.ToArray())
            ]
        });
        return new(settings.Game, manifests, data);
    }
}
