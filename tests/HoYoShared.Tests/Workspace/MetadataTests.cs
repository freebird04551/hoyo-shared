using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using HoYoShared.Core;

internal static class MetadataTests
{
    public static int Run(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "Metadata");
        Directory.CreateDirectory(root);
        var empty = new Entry { Md5 = Hashes.Digest([]) };
        tests.Check("Manifest syntax checks reject traversal, rooted paths, streams and device names", () =>
            new[] { "", "../x", "/x", "C:/x", "a/../b", "a/./b", "a//b", "a:stream", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b", "a\0b", "a\\..\\b" }
            .All(name => TestRun.FailsWith<IOException>(() => ManifestParser.Validate(empty with { Name = name }))));
        ManifestParser.Validate(empty with { Name = "资源\\Blocks/a.blk" });
        tests.Check("Manifest validation accepts safe Unicode paths with either separator", () =>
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
            tests.Check("Manifest syntax is independent of unrelated temporary-directory links", () =>
                TestRun.FailsWith<IOException>(() => Paths.Safe(root, "link/a.blk")));
            tests.Check("Combined file metadata rejects reparse points instead of following them", () =>
                TestRun.FailsWith<IOException>(() => Native.TryStat(link)));
        }
        finally { Directory.Delete(link); }

        string file = Path.Combine(root, "sample.bin"), alias = Path.Combine(root, "alias.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        Native.Link(file, alias);
        tests.Check("Combined metadata preserves physical identity, allocation and link counts", () =>
            Native.TryStat(file) == Native.Stat(file) && Native.TryStat(alias) == Native.Stat(file) && Native.Stat(file).Links == 2);
        using var hashes = new Hashes(Path.Combine(root, "Data"));
        var sample = new Entry { Name = "sample.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        tests.Check("Missing files, missing parents and directories are not resource matches", () =>
            !hashes.Matches(Path.Combine(root, "absent"), sample) && !hashes.Matches(Path.Combine(root, "absent", "file"), sample) && !hashes.Matches(root, empty));
        tests.Check("Wrong-sized files are rejected before hashing", () => !hashes.Matches(file, sample with { Size = 4 }));
        tests.Check("Valid hardlinks share cached verification and forced checks still verify bytes", () =>
            hashes.Matches(file, sample) && hashes.Matches(alias, sample) && hashes.Matches(alias, sample, force: true));
        bool failed = false;
        try { Native.TryStat(Path.Combine(root, "invalid|name")); }
        catch (Win32Exception error) { failed = error.NativeErrorCode == 123; }
        tests.Check("Invalid native paths remain errors rather than missing resources", () => failed);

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
        tests.Check("Real read permission failures remain explicit errors", () => failed);
        hashes.Keep([file, Path.Combine(root, "absent")]);
        tests.Check("Cache pruning tolerates missing files while preserving live identities", () => hashes.Matches(alias, sample));
        return tests.Passed;
    }
}
