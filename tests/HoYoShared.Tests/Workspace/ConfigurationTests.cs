internal static class ConfigurationTests
{
    public static void Run(TestRun tests)
    {
        static bool Reject(Action action) => TestRun.FailsWith(action, e => e is IOException or JsonException);
        CheckClientConfig(tests, tests.PathFor("ClientConfig"));
        string root = tests.PathFor("Configuration");
        tests.Check("User directories normalize quotes, slashes and parent segments", Paths.Equal(Paths.UserDirectory("  \"" + Path.Combine(root, "unused", "..", "管理 目录").Replace('\\', '/') + "\"  "), Path.Combine(root, "管理 目录")));
        foreach (string invalid in new[] { "", "relative", "E:relative", @"\relative", @"\\server\share", @"E:\", @"E:\folder:stream", @"E:\folder.\child", @"E:\folder \child", @"E:\CON\child", "E:\\bad\nname" })
            tests.Check("Reject ambiguous user directory " + invalid.Replace('\n', ' '), Reject(() => Paths.UserDirectory(invalid)));
        string proposed = Path.Combine(root, "Suggested");
        tests.Check("A new workspace uses the proposed root", WorkspaceLayout.AvailableRoot("starrail", proposed) == proposed);
        Directory.CreateDirectory(proposed);
        tests.Check("An empty management directory is reused", WorkspaceLayout.AvailableRoot("starrail", proposed) == proposed);
        File.WriteAllText(Path.Combine(proposed, "unrelated.txt"), "keep");
        File.WriteAllText(proposed + "-2", "occupied by file");
        tests.Check("Occupied directories and files are skipped without mutation", WorkspaceLayout.AvailableRoot("starrail", proposed) == proposed + "-3" && File.ReadAllText(proposed + "-2") == "occupied by file");
        string unrelated = WorkspaceLayout.SettingsFile(proposed);
        File.WriteAllText(unrelated, "another application");
        tests.Check("Suggestions skip unrelated settings files without replacing them",
            WorkspaceLayout.AvailableRoot("starrail", proposed) == proposed + "-3" && File.ReadAllText(unrelated) == "another application");
        string reusable = Path.Combine(root, "Reusable");
        var reusableSettings = Workspace.Create(reusable, "starrail", [new("cn", Path.Combine(root, "ReusableClient"))]);
        Json.Write(reusableSettings.Layout.ConfigFile, reusableSettings.Config);
        tests.Check("An existing valid workspace for the same game is reused", Paths.Equal(WorkspaceLayout.AvailableRoot("starrail", reusable), reusable));
        tests.Check("An existing workspace for another game is not reused", WorkspaceLayout.AvailableRoot("genshin", reusable) == reusable + "-2");
        var (channel, directory) = reusableSettings.ClientsInOrder.Single();
        var manual = Discovery.FindForPage(reusableSettings, "starrail", default, suggestMoves: true);
        tests.Check("Manual detection still reports a missing saved installation", manual.Notes.Any(note => note.Contains(directory)));
        Directory.CreateDirectory(Path.Combine(directory, channel.DataDirectory));
        File.WriteAllText(Path.Combine(directory, channel.Executable), "");
        string ini = Path.Combine(directory, "config.ini");
        File.WriteAllText(ini, "[General]\ngame_version=1.0.0\nchannel=1\n");
        var saved = Discovery.FindForPage(reusableSettings, "starrail", default, suggestMoves: false);
        tests.Check("A normal page load keeps just the configured client", saved.Workspace == reusableSettings
            && saved.ClientDirectories["cn"] == directory && saved.ClientDirectories["global"] == "");
        tests.Check("Only the current page receives detected versions without changing the CLI JSON",
            saved.Versions?["cn"] == "1.0.0" && !JsonSerializer.Serialize(saved, Json.Options).Contains("\"versions\""));
        File.WriteAllText(ini, "[General]\ngame_version=2.0.0\nchannel=1\n");
        tests.Check("Page detection re-reads versions on the next visit",
            Discovery.FindForPage(reusableSettings, "starrail", default, false).Versions?["cn"] == "2.0.0");
        tests.Check("Manual discovery passes the saved directory's current version to the page",
            Discovery.FindForPage(reusableSettings, "starrail", default, true).Versions?["cn"] == "2.0.0");
        using (File.Open(ini, FileMode.Open, FileAccess.Read, FileShare.None))
            tests.Check("Unreadable client configuration falls back to full detection",
                Discovery.FindForPage(reusableSettings, "starrail", default, false).Notes.Contains("现有资源目录：无法检查目录。"));
        tests.Check("Workspace selection honors cancellation",
            TestRun.FailsWith<OperationCanceledException>(() => WorkspaceLayout.AvailableRoot("starrail", proposed, new CancellationToken(true))));
        var settings = TestFixtures.Workspace(root, "starrail", "cn");
        Json.Write(settings.Layout.ConfigFile, settings.Config);
        settings.EnsureCurrent();
        Json.Write(settings.Layout.ConfigFile, settings.Config with { Languages = ["en-us"] });
        tests.Check("Changes made by another manager require configuration reload", Reject(() => settings.EnsureCurrent()));
        string changed = File.ReadAllText(settings.Layout.ConfigFile);
        tests.Check("A newly configured workspace cannot be claimed by an earlier empty page",
            TestRun.FailsWith(() => Discovery.Use(settings.GameId, root, settings.Clients, detected: (root, null)),
                error => error is IOException && error.Message.Contains("重新识别"))
            && File.ReadAllText(settings.Layout.ConfigFile) == changed);
        using (var stale = new Engine(settings, _ => { }))
            tests.Check("Disk accounting also rejects a stale workspace configuration", Reject(() => stale.Usage()));
        var current = Workspace.Load(root);
        tests.Run("Reloaded configuration can proceed", current.EnsureCurrent);
        var error = new IOException("日志写入测试");
        string log = Path.Combine(current.Layout.Logs, "hoyo-last-error.log");
        tests.Check("Only the current workspace can save error details",
            !settings.TryWriteErrorLog(error) && !File.Exists(log) && current.TryWriteErrorLog(error) && File.ReadAllText(log) == error.ToString());
        using (File.OpenRead(log))
            tests.Check("A blocked log replacement preserves the old log and removes its temporary file",
                !current.TryWriteErrorLog(new IOException()) && File.ReadAllText(log) == error.ToString()
                && Directory.EnumerateFiles(current.Layout.Logs).Single() == log);
        {
            string marker = current.Layout.TransactionFile;
            FixtureBytes.Write(marker, "pending");
            tests.Check("Logging leaves recovery evidence untouched for " + Path.GetFileName(marker),
                !current.TryWriteErrorLog(new IOException()) && File.ReadAllText(log) == error.ToString() && File.ReadAllText(marker) == "pending");
            File.Delete(marker);
        }
        tests.Check("Unsupported configuration versions are rejected", Reject(() => new Workspace(current.Root, current.Config with { LayoutVersion = 2 })));
        tests.Check("Null client lists fail validation before filesystem access", Reject(() => new Workspace(current.Root, current.Config with { Clients = null! })));
        tests.Check("Null client entries fail before directory access", Reject(() => new Workspace(current.Root, current.Config with { Clients = [null!] })));
        tests.Check("Incomplete client entries cannot start an operation", Reject(() => new Workspace(current.Root, current.Config with { Clients = [new("", "")] })));
        tests.Check("Only resource maintenance commands remain supported", Enum.GetValues<ManagerAction>().SequenceEqual([ManagerAction.Check, ManagerAction.Verify, ManagerAction.Update, ManagerAction.Usage, ManagerAction.ClearCache]));
        var fields = Json.Read<System.Text.Json.Nodes.JsonObject>(Path.Combine(root, "settings.json"))!;
        tests.Check("v4 persists only portable configuration at the workspace root",
            fields["layout_version"]!.GetValue<int>() == 4 &&
            fields.Select(x => x.Key).Order().SequenceEqual(["clients", "game_id", "languages", "layout_version"]));
        tests.Check("Client installations are resolved once per workspace", ReferenceEquals(current.ClientsInOrder, current.ClientsInOrder));
        foreach (var (field, _) in fields)
        {
            var incomplete = fields.DeepClone().AsObject();
            incomplete.Remove(field);
            File.WriteAllText(settings.Layout.ConfigFile, incomplete.ToJsonString());
            tests.Check("Required configuration field cannot be inferred: " + field, Reject(() => Workspace.Load(root)));
        }
        fields["cn_launcher"] = @"X:\obsolete\launcher.exe";
        File.WriteAllText(settings.Layout.ConfigFile, fields.ToJsonString());
        tests.Check("Unsupported settings fields are rejected rather than ignored", Reject(() => Workspace.Load(root)));
        fields.Remove("cn_launcher");
        fields["clients"]![0]!["launcher"] = @"X:\obsolete\launcher.exe";
        File.WriteAllText(settings.Layout.ConfigFile, fields.ToJsonString());
        tests.Check("Unsupported client fields are rejected rather than ignored", Reject(() => Workspace.Load(root)));
        Json.Write(settings.Layout.ConfigFile, current.Config);
        var found = Discovery.Find(root, settings.GameId);
        tests.Check("Discovery retains the configured workspace and its game-aware directory map", Paths.Equal(found.WorkRoot, root) && found.GameId == settings.GameId && Paths.Equal(found.ClientDirectories["cn"], settings.Clients[0].Directory));
        tests.Check("Discovery returns the validated workspace without exposing its settings in CLI output",
            found.Workspace?.GameId == current.GameId && !JsonSerializer.SerializeToElement(found, Json.Options).TryGetProperty("workspace", out _));
        string old = Path.Combine(root, "Old"), previous = Path.Combine(old, "Data");
        Directory.CreateDirectory(previous);
        string oldFile = Path.Combine(previous, "settings.json");
        File.WriteAllText(oldFile, "{\"layout_version\":3}");
        File.WriteAllText(Path.Combine(previous, "transaction.json"), "{}");
        tests.Check("v4 never reuses or migrates a prior root", Reject(() => Workspace.Load(old))
            && WorkspaceLayout.AvailableRoot("starrail", old) == old + "-2" && !File.Exists(Path.Combine(old, "settings.json")));
        string nested = Path.Combine(old, "Cache", "New");
        tests.Check("New roots inside old management directories are refused before creating files",
            Reject(() => Workspace.OpenIfConfigured(nested)) && !Directory.Exists(nested));
        tests.Check("The application uses a separate v4 index", Path.GetFileName(Library.FilePath) == "library-v4.json");
        File.Delete(current.Layout.ConfigFile);
        tests.Check("A removed profile invalidates loaded workspace operations", Reject(current.EnsureCurrent));
        using var engine = TestFixtures.CreateIdleEngine(current);
        tests.Check("Usage rejects a stale configuration under the workspace lock", Reject(() => engine.Usage()));
        tests.Run("A failed configuration check releases all workspace locks",
            () => { using var lease = WorkspaceLease.Acquire(current); });
    }

    static void CheckClientConfig(TestRun tests, string directory)
    {
        var game = GameCatalog.Get("genshin");
        var cn = game.Client("cn");
        var bili = game.Client("bili");
        Directory.CreateDirectory(Path.Combine(directory, cn.DataDirectory));
        File.WriteAllBytes(Path.Combine(directory, cn.Executable), []);
        string file = Path.Combine(directory, "config.ini");
        tests.Check("An absent client config has empty fields and cannot certify a full install",
            Paths.Version(directory) == "" && Paths.ReadConfig(directory).Count == 0 && !Discovery.IsChannel(directory, cn));

        File.WriteAllText(file, "[Other]\nchannel=14\n \uFEFF[gEnErAl] \n Game_Version = 1.2.3 \nCHANNEL=1\nchannel=14\n" +
            "sdk_version= \nSDK_VERSION=ignored\ncustom = a=b\n[Other]\ngame_biz=ignore\n[General]\nCPS = mihoyo\n");
        var config = Paths.ReadConfig(directory);
        tests.Check("General keys ignore case, BOM and whitespace and keep the first value including blanks",
            config["game_version"] == "1.2.3" && config["Channel"] == "1" && config["SDK_VERSION"] == ""
            && !config.ContainsKey("game_biz") && config["cps"] == "mihoyo" && config["custom"] == "a=b");
        tests.Check("Single and multi-field reads agree across sections and duplicate keys",
            new[] { "Game_Version", "channel", "SDK_VERSION", "game_biz", "cps", "custom" }
                .All(key => Paths.ConfigValue(directory, key) == config.GetValueOrDefault(key, "")));
        tests.Check("Identical client filenames still require the correct channel",
            Discovery.IsChannel(directory, cn) && !Discovery.IsChannel(directory, bili));
        File.WriteAllText(file, "[General]\ngame_version=1.2.3\nchannel=14\ncps=bilibili\n");
        tests.Check("A later probe reads the new channel without changing an earlier snapshot",
            config["channel"] == "1" && !Discovery.IsChannel(directory, cn) && Discovery.IsChannel(directory, bili));
    }
}
