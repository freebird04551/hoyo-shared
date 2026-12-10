using HoYoShared.Core;

internal static class ConfigurationTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
        bool Reject(Action action) { try { action(); return false; } catch (IOException) { return true; } }
        string root = Path.Combine(temporaryRoot, "Configuration");
        var settings = Settings.Create(root, "starrail", [new("cn", Path.Combine(root, "CN"))]);
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings);
        Settings.EnsureCurrent(settings);
        Json.Write(Path.Combine(settings.DataDir, "settings.json"), settings with { Languages = ["en-us"] });
        Test("Changes made by another manager require configuration reload", () => Reject(() => Settings.EnsureCurrent(settings)));
        using (var stale = new Engine(settings, _ => { }))
            Test("Disk accounting also rejects a stale workspace configuration", () => Reject(() => stale.Usage()));
        var current = Settings.Load(root);
        Test("Reloaded configuration can proceed", () => { Settings.EnsureCurrent(current); return true; });
        string legacy = Path.Combine(settings.DataDir, "client-management.json");
        Json.Write(legacy, new { entries = new[] { new { id = "cn", phase = "stopped" } } });
        Test("Nonempty legacy pause records require an older version rather than silent reinstalls", () => Reject(() => Settings.Load(root)));
        File.WriteAllText(legacy, "null");
        Test("Invalid legacy records also stop processing", () => Reject(() => Settings.Load(root)));
        Json.Write(legacy, new { entries = Array.Empty<object>() });
        Test("Empty legacy records need no compatibility workflow", () => Settings.Load(root).ClientsInOrder.Count == 1);
        Test("Only resource maintenance commands remain supported", () => ManagerActions.Supports("update") && ManagerActions.Supports("usage") && ManagerActions.Supports("clear-cache") && !ManagerActions.Supports("launch-cn"));
        var oldConfig = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(current, Json.Options))!;
        oldConfig["cn_launcher"] = @"X:\obsolete\launcher.exe";
        oldConfig["clients"]![0]!["launcher"] = @"X:\obsolete\launcher.exe";
        File.WriteAllText(Path.Combine(settings.DataDir, "settings.json"), oldConfig.ToJsonString());
        var loaded = Settings.Load(root);
        Test("Old launcher-path metadata is ignored while client directories remain readable", () => loaded.ClientsInOrder.Single().Directory == settings.Clients[0].Directory && !System.Text.Json.JsonSerializer.Serialize(loaded, Json.Options).Contains("launcher"));
        var found = Discovery.Find(root, settings.GameId);
        Test("Discovery retains the configured workspace and its game-aware directory map", () => Paths.Equal(found.WorkRoot, root) && found.GameId == settings.GameId && Paths.Equal(found.ClientDirectories["cn"], settings.Clients[0].Directory));
        return passed;
    }
}
