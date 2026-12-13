using System.Security.AccessControl;
using System.Security.Principal;
using HoYoShared.Core;

internal static class ReleaseSafetyTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
        bool Rejected(Action action) { try { action(); return false; } catch (IOException) { return true; } }
        string root = Path.Combine(temporaryRoot, "ReleaseSafety");
        var settings = TestFixtures.Workspace(root, "genshin", "cn", "global");
        foreach (var client in settings.Clients) Directory.CreateDirectory(client.Directory);
        foreach (string folder in new[] { settings.CacheDir, settings.DataDir, settings.SharedDir, settings.BackupDir }) Directory.CreateDirectory(folder);
        foreach (var invalid in new[] { settings.Config with { Languages = null! }, settings.Config with { Clients = null! },
            settings.Config with { GameId = null! }, settings.Config with { Languages = [] } })
            Test("Incomplete settings fail with a readable configuration error", () => Rejected(() => new Workspace(root, invalid)));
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
            using var engine = new Engine(settings, _ => { }, source: source) { Context = { IdleCheck = () => { } } };
            Test("A real directory access denial stops an update before any network request", () => Rejected(() => engine.Update().GetAwaiter().GetResult()) && source.Calls == 0);
        }
        finally
        {
            var restored = clientDirectory.GetAccessControl();
            restored.SetSecurityDescriptorSddlForm(originalAcl.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
            clientDirectory.SetAccessControl(restored);
        }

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
            Test("Copying over a read-only destination preserves other links", () => File.ReadAllText(alias) == "independent replacement"
                && File.ReadAllText(replacement) == "new" && File.GetAttributes(replacement).HasFlag(FileAttributes.ReadOnly) && Native.Stat(alias).Links == 1);
        }
        finally { File.SetAttributes(old, FileAttributes.Normal); File.SetAttributes(replacement, FileAttributes.Normal); }
        return passed;
    }
    sealed class CountingSource(GameDefinition game) : Official(game)
    {
        public int Calls { get; private set; }
        public override Task<Manifest> Metadata(string region, string[] languages, string cache, CancellationToken token)
        { Calls++; throw new Exception("Network must not be reached"); }
    }
}
