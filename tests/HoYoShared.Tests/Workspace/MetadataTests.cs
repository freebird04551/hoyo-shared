using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using HoYoShared.Core;

internal static class MetadataTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check)
        {
            if (!check()) throw new Exception(name);
            passed++;
            Console.WriteLine("PASS " + name);
        }
        bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
        }
        string root = Path.Combine(temporaryRoot, "Metadata");
        Directory.CreateDirectory(root);
        var empty = new Entry { Md5 = Hashes.Digest([]) };
        Test("Manifest syntax checks reject traversal, rooted paths, streams and device names", () =>
            new[] { "", "../x", "/x", "C:/x", "a/../b", "a/./b", "a//b", "a:stream", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b", "a\0b", "a\\..\\b" }
            .All(name => Rejected(() => ManifestParser.Validate(empty with { Name = name }))));
        ManifestParser.Validate(empty with { Name = "资源\\Blocks/a.blk" });
        Test("Manifest validation accepts safe Unicode paths with either separator", () =>
            Paths.Inside(Paths.Safe(root, "资源\\Blocks/a.blk"), root));

        string target = Path.Combine(root, "target"), link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            process.WaitForExit();
            if (process.ExitCode != 0) throw new Exception("Cannot create isolated junction fixture: " + process.StandardError.ReadToEnd());
        }
        try
        {
            string relative = Path.GetRelativePath(Path.GetTempPath(), Path.Combine(link, "a.blk"));
            ManifestParser.Validate(empty with { Name = relative });
            Test("Manifest syntax is independent of unrelated temporary-directory links", () =>
                Rejected(() => Paths.Safe(root, "link/a.blk")));
            Test("Combined file metadata rejects reparse points instead of following them", () =>
                Rejected(() => Native.TryStat(link)));
        }
        finally { Directory.Delete(link); }

        string file = Path.Combine(root, "sample.bin"), alias = Path.Combine(root, "alias.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        Native.Link(file, alias);
        Test("Combined metadata preserves physical identity, allocation and link counts", () =>
            Native.TryStat(file) == Native.Stat(file) && Native.TryStat(alias) == Native.Stat(file) && Native.Stat(file).Links == 2);
        using var hashes = new Hashes(Path.Combine(root, "Data"));
        var sample = new Entry { Name = "sample.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        Test("Missing files, missing parents and directories are not resource matches", () =>
            !hashes.Matches(Path.Combine(root, "absent"), sample) && !hashes.Matches(Path.Combine(root, "absent", "file"), sample) && !hashes.Matches(root, empty));
        Test("Wrong-sized files are rejected before hashing", () => !hashes.Matches(file, sample with { Size = 4 }));
        Test("Valid hardlinks share cached verification and forced checks still verify bytes", () =>
            hashes.Matches(file, sample) && hashes.Matches(alias, sample) && hashes.Matches(alias, sample, force: true));
        bool failed = false;
        try { Native.TryStat(Path.Combine(root, "invalid|name")); }
        catch (Win32Exception error) { failed = error.NativeErrorCode == 123; }
        Test("Invalid native paths remain errors rather than missing resources", () => failed);

        string denied = Path.Combine(root, "denied.bin");
        File.WriteAllBytes(denied, [1, 2, 3]);
        var info = new FileInfo(denied);
        var originalAcl = info.GetAccessControl();
        var blockedAcl = info.GetAccessControl();
        blockedAcl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData | FileSystemRights.ReadAttributes, AccessControlType.Deny));
        failed = false;
        try
        {
            info.SetAccessControl(blockedAcl);
            try { hashes.Matches(denied, sample); }
            catch (Win32Exception error) when (error.NativeErrorCode == 5) { failed = true; }
            catch (UnauthorizedAccessException) { failed = true; }
        }
        finally { info.SetAccessControl(originalAcl); }
        Test("Real read permission failures remain explicit errors", () => failed);
        hashes.Keep([file, Path.Combine(root, "absent")]);
        Test("Cache pruning tolerates missing files while preserving live identities", () => hashes.Matches(alias, sample));
        return passed;
    }
}
