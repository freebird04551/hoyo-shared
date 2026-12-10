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
        return passed;
    }
}
