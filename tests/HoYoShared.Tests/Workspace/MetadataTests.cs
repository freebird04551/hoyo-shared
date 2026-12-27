using System.ComponentModel;
using System.Security.AccessControl;

internal static class MetadataTests
{
    public static void Run(TestRun tests)
    {
        string root = tests.CreateDirectory("Metadata");
        var empty = new Entry { Md5 = Hashes.Digest([]) };
        tests.Check("Manifest syntax checks reject traversal, rooted paths, streams and device names",
            new[] { "", "../x", "/x", "C:/x", "a/../b", "a/./b", "a//b", "a:stream", "a./b", "a /b", "CON.txt", "LPT1/x", "a?b", "a\0b", "a\\..\\b" }
            .All(name => TestRun.FailsWith<IOException>(() => ManifestParser.Validate(empty with { Name = name }))));
        ManifestParser.Validate(empty with { Name = "资源\\Blocks/a.blk" });
        tests.Check("Mixed separators and case cannot hide device names or empty components",
            new[] { @"dir\com0.txt", @"dir/LpT9.bin", @"a\/b", @"a\", @"a\NuL" }
            .All(name => TestRun.FailsWith<IOException>(() => Paths.ReadPath(root, name))));
        tests.Check("Manifest validation accepts safe Unicode paths with either separator",
            Paths.Inside(Paths.Safe(root, "资源\\Blocks/a.blk"), root));

        string target = Path.Combine(root, "target"), link = Path.Combine(root, "link");
        Directory.CreateDirectory(target);
        TestDirectory.CreateJunction(link, target);
        try
        {
            string relative = Path.GetRelativePath(Path.GetTempPath(), Path.Combine(link, "a.blk"));
            ManifestParser.Validate(empty with { Name = relative });
            tests.Check("Manifest syntax is independent of unrelated temporary-directory links",
                TestRun.FailsWith<IOException>(() => Paths.Safe(root, "link/a.blk")));
            tests.Check("Combined file metadata rejects reparse points instead of following them",
                TestRun.FailsWith<IOException>(() => Native.TryStat(link)));
            File.WriteAllBytes(Path.Combine(target, "a.blk"), [1]);
            using var pruning = new Hashes(Path.Combine(root, "Pruning"));
            tests.Check("Retention rejects a redirected parent even if the leaf is a regular file",
                TestRun.FailsWith<IOException>(() => pruning.Keep([Path.Combine(link, "a.blk")])));
            tests.Check("Retention never follows a reparse point at the leaf",
                TestRun.FailsWith<IOException>(() => pruning.Keep([link])));
        }
        finally { Directory.Delete(link); }

        string file = Path.Combine(root, "sample.bin"), alias = Path.Combine(root, "alias.bin");
        File.WriteAllBytes(file, [1, 2, 3]);
        Native.Link(file, alias);
        tests.Check("Combined metadata preserves physical identity, allocation and link counts",
            Native.TryStat(file) == Native.Stat(file) && Native.TryStat(alias) == Native.Stat(file) && Native.Stat(file).Links == 2);
        using var hashes = new Hashes(Path.Combine(root, "Data"));
        var sample = new Entry { Name = "sample.bin", Size = 3, Md5 = Hashes.Digest([1, 2, 3]) };
        tests.Check("Missing files, missing parents and directories are not resource matches",
            !hashes.Matches(Path.Combine(root, "absent"), sample) && !hashes.Matches(Path.Combine(root, "absent", "file"), sample) && !hashes.Matches(root, empty));
        tests.Check("Wrong-sized files are rejected before hashing", !hashes.Matches(file, sample with { Size = 4 }));
        tests.Check("Valid hardlinks share cached verification and forced checks still verify bytes",
            hashes.Matches(file, sample) && hashes.Matches(alias, sample) && hashes.Matches(alias, sample, force: true));
        tests.Check("Invalid native paths remain errors rather than missing resources",
            TestRun.FailsWith(() => Native.TryStat(Path.Combine(root, "invalid|name")), e => e is Win32Exception { NativeErrorCode: 123 }));

        string denied = Path.Combine(root, "denied.bin");
        File.WriteAllBytes(denied, [1, 2, 3]);
        var info = new FileInfo(denied);
        var restore = TestDirectory.DenyAccess(info.GetAccessControl(), info.SetAccessControl,
            FileSystemRights.ReadData | FileSystemRights.ReadAttributes);
        try
        {
            tests.Check("Real read permission failures remain explicit errors",
                TestRun.FailsWith(() => hashes.Matches(denied, sample), e => e is Win32Exception { NativeErrorCode: 5 } or UnauthorizedAccessException));
        }
        finally { restore(); }
        int observed = 0;
        hashes.Keep(Enumerable.Repeat(file, VerificationScan.BatchSize + 1).Append(Path.Combine(root, "absent")), _ => observed++);
        tests.Check("Cache pruning skips missing files and ignores stale slots in the last batch",
            observed == VerificationScan.BatchSize + 1 && hashes.Matches(alias, sample));
    }
}
