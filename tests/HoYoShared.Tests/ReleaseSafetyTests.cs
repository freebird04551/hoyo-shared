using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using HoYoShared.Core;

internal static class ReleaseSafetyTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
        bool Rejected(Action action) { try { action(); return false; } catch (IOException) { return true; } }
        string root = Path.Combine(temporaryRoot, "ReleaseSafety");
        var settings = Settings.Create(root, "genshin", [new("cn", Path.Combine(root, "CN")), new("global", Path.Combine(root, "Global"))]);
        foreach (var client in settings.Clients) Directory.CreateDirectory(client.Directory);
        foreach (string folder in new[] { settings.CacheDir, settings.DataDir, settings.SharedDir, settings.BackupDir }) Directory.CreateDirectory(folder);
        foreach (var invalid in new[] { settings with { Languages = null! }, settings with { DataDir = null! }, settings with { GameId = null! }, settings with { SharedDir = "" } })
            Test("Incomplete settings fail with a readable configuration error", () => Rejected(invalid.Validate));
        string index = Path.Combine(root, "BadLibrary", "library.json");
        foreach (string json in new[] { "null", "{\"workspaces\":null}", "{\"workspaces\":[null]}", "{\"workspaces\":[{\"root\":\"E:\\\\Game\"}]}", "{\"selected_game\":\"unknown\"}", "{broken" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(index)!);
            File.WriteAllText(index, json);
            Test("Malformed library records are rejected without overwriting the source", () => Rejected(() => Library.Load(index)) && File.ReadAllText(index) == json);
        }
        Preflight.Check(settings, default, _ => { });
        Test("Permission probes leave no files in game or management folders", () => !Directory.EnumerateDirectories(root, ".hoyo-preflight-*", SearchOption.AllDirectories).Any());
        var clientDirectory = new DirectoryInfo(settings.Clients[0].Directory);
        var originalAcl = clientDirectory.GetAccessControl();
        var blockedAcl = clientDirectory.GetAccessControl();
        blockedAcl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles, AccessControlType.Deny));
        try
        {
            clientDirectory.SetAccessControl(blockedAcl);
            using var source = new CountingSource(settings.Game);
            using var engine = new Engine(settings, _ => { }, source: source) { IdleCheck = () => { } };
            Test("A real directory access denial stops an update before any network request", () => Rejected(() => engine.Update().GetAwaiter().GetResult()) && source.Calls == 0);
        }
        finally
        {
            var restored = clientDirectory.GetAccessControl();
            restored.SetSecurityDescriptorSddlForm(originalAcl.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
            clientDirectory.SetAccessControl(restored);
        }

        byte[] data = Enumerable.Range(0, 65536).Select(x => (byte)x).ToArray();
        string outside = Path.Combine(root, "outside.dat");
        File.WriteAllBytes(outside, data);
        string a = Path.Combine(settings.Clients[0].Directory, "shared.dat"), b = Path.Combine(settings.Clients[1].Directory, "shared.dat");
        Native.Link(outside, a); Native.Link(outside, b);
        File.SetAttributes(outside, FileAttributes.ReadOnly);
        try
        {
            using var engine = new Engine(settings, _ => { }) { IdleCheck = () => { } };
            var plan = JsonSerializer.SerializeToElement(engine.Detach(false), Json.Options);
            Test("Detach planning does not break links or create staging files", () => plan.GetProperty("files").GetInt32() == 2
                && Native.Stat(a).Id == Native.Stat(outside).Id && !Directory.Exists(Path.Combine(settings.CacheDir, "detach")));
            _ = engine.Detach(true);
            Test("Restoring independent files preserves read-only data and outside hardlinks", () => File.ReadAllBytes(a).SequenceEqual(data) && File.ReadAllBytes(b).SequenceEqual(data)
                && Native.Stat(a).Links == 1 && Native.Stat(b).Links == 1 && Native.Stat(a).Id != Native.Stat(b).Id
                && Native.Stat(outside).Links == 1 && File.GetAttributes(a).HasFlag(FileAttributes.ReadOnly) && File.GetAttributes(outside).HasFlag(FileAttributes.ReadOnly));
            Test("Successful detach leaves no operation staging directories", () => !Directory.EnumerateDirectories(Path.Combine(settings.CacheDir, "detach")).Any());
        }
        finally { foreach (string path in new[] { a, b, outside }) File.SetAttributes(path, FileAttributes.Normal); }
        string temporary = Path.Combine(settings.CacheDir, "cancelled-independent");
        Native.Link(outside, a);
        using (var cancelled = new CancellationTokenSource())
        {
            bool stopped = false;
            try { Native.MakeIndependent(a, temporary, cancelled.Token, (_, _) => cancelled.Cancel()); }
            catch (OperationCanceledException) { stopped = true; }
            Test("Cancelling independent-file copying preserves the old link and clears partial data", () => stopped && Native.Stat(a).Id == Native.Stat(outside).Id
                && !Directory.EnumerateFiles(settings.CacheDir, "cancelled-independent*").Any());
        }
        string resumable = Path.Combine(settings.CacheDir, "detach", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resumable);
        Json.Write(Path.Combine(resumable, "owner.json"), new DetachStage("HoYoSharedDetach", settings.GameId, settings.Root));
        File.WriteAllText(Path.Combine(resumable, "partial.copy"), "partial data");
        using (var engine = new Engine(settings, _ => { }) { IdleCheck = () => { } })
        {
            _ = engine.Detach(true);
            Test("Detach retries remove only their owned abandoned cache and finish independence", () => !Directory.Exists(resumable) && Native.Stat(a).Links == 1);
            string transaction = new WorkspaceLayout(settings).TransactionFile;
            File.WriteAllText(transaction, "{}");
            Test("Detach refuses an unfinished update without touching client data", () => Rejected(() => engine.Detach(true)) && File.ReadAllBytes(a).SequenceEqual(data) && File.ReadAllText(transaction) == "{}");
            File.Delete(transaction);
        }
        string badStage = Path.Combine(settings.CacheDir, "detach", Guid.NewGuid().ToString("N"));
        string old = Path.Combine(root, "readonly-old"), alias = Path.Combine(root, "readonly-alias"), replacement = Path.Combine(root, "replacement");
        File.WriteAllText(old, "old"); File.WriteAllText(replacement, "new"); Native.Link(old, alias);
        File.SetAttributes(old, FileAttributes.ReadOnly);
        try
        {
            Native.Link(replacement, alias);
            Test("Sharing can replace a read-only destination without changing its surviving original links", () => File.ReadAllText(old) == "old"
                && File.GetAttributes(old).HasFlag(FileAttributes.ReadOnly) && Native.Stat(alias).Id == Native.Stat(replacement).Id);
            File.SetAttributes(replacement, FileAttributes.ReadOnly);
            string input = Path.Combine(root, "copy-input"); File.WriteAllText(input, "independent replacement");
            Native.Copy(input, alias);
            Test("Independent copying replaces a read-only destination without changing other links", () => File.ReadAllText(alias) == "independent replacement"
                && File.ReadAllText(replacement) == "new" && File.GetAttributes(replacement).HasFlag(FileAttributes.ReadOnly) && Native.Stat(alias).Links == 1);
        }
        finally { File.SetAttributes(old, FileAttributes.Normal); File.SetAttributes(replacement, FileAttributes.Normal); }
        Directory.CreateDirectory(badStage);
        File.WriteAllText(Path.Combine(badStage, "personal.txt"), "keep");
        using (var engine = new Engine(settings, _ => { }) { IdleCheck = () => { } })
            Test("Detach retains unrecognized staging data", () => Rejected(() => engine.Detach(true)) && File.ReadAllText(Path.Combine(badStage, "personal.txt")) == "keep");
        return passed;
    }
    sealed class CountingSource(GameDefinition game) : Official(game)
    {
        public int Calls { get; private set; }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        { Calls++; throw new Exception("Network must not be reached"); }
    }
}
