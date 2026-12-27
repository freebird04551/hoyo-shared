internal static class PublicationJournalTests
{
    public static void Run(TestRun tests)
    {
        string root = tests.CreateDirectory("PublicationJournal");
        string identity = new string('a', 64), path = Path.Combine(root, identity + ".journal");
        bool[] completed = new bool[8192];
        ResumeJournal OpenJournal() => new(root, identity, completed.Length);
        var journal = OpenJournal();
        string foreign = Path.Combine(root, "personal.txt"), next = Path.ChangeExtension(path, ".next");
        File.WriteAllText(foreign, "keep");
        Native.Link(foreign, next);
        tests.Check("Resume snapshots never truncate a hardlinked temporary file",
            TestRun.FailsWith<IOException>(() => journal.Append([3], completed)) && File.ReadAllText(foreign) == "keep" && File.Exists(next));
        File.Delete(next);
        File.WriteAllText(next, "personal");
        tests.Check("An unknown snapshot is never reused as scratch space",
            TestRun.FailsWith<IOException>(() => journal.Append([3], completed)) && File.ReadAllText(next) == "personal");
        tests.Check("Journal retirement preserves an unrelated snapshot",
            TestRun.FailsWith<IOException>(journal.Delete) && File.ReadAllText(next) == "personal");
        File.Delete(next);
        journal.Read(); completed[3] = true; journal.Append([3], completed);
        byte[] snapshot = File.ReadAllBytes(path);
        File.Delete(path);
        foreach (int length in new[] { 0, 5, 48, snapshot.Length - 1 })
        {
            byte[] torn = snapshot[..length];
            File.WriteAllBytes(next, torn);
            string id = Native.Stat(next).Id;
            journal = OpenJournal();
            var flags = journal.Read();
            flags[7] = true;
            journal.Append([7], flags);
            var retry = OpenJournal();
            tests.Check("A torn snapshot cannot block or supply a new checkpoint at " + length,
                retry.Read().SequenceEqual(flags) && !flags[3]);
            retry.Delete();
            tests.Check("Journal cleanup preserves the torn snapshot at " + length,
                !File.Exists(path) && Native.Stat(next).Id == id && File.ReadAllBytes(next).SequenceEqual(torn));
        }
        File.WriteAllBytes(next, snapshot);
        journal = OpenJournal();
        journal.Read();
        journal.Append([3], completed);
        tests.Check("A complete interrupted snapshot permits a safe restart", !File.Exists(next) && File.ReadAllBytes(path).SequenceEqual(snapshot));
        completed[7] = true; journal.Append([7], completed);
        byte[] first = File.ReadAllBytes(path);
        completed[3] = false; journal.Append([3], completed);
        byte[] second = File.ReadAllBytes(path);
        tests.Check("Resume changes append without rewriting the committed snapshot", first.Length == snapshot.Length + 24 && second.Length == first.Length + 24 && second.AsSpan(0, snapshot.Length).SequenceEqual(snapshot));
        var recovered = OpenJournal().Read();
        tests.Check("Resume journal replays completion and invalidation records", !recovered[3] && recovered[7] && recovered.Count(x => x) == 1);
        foreach (int bytes in new[] { 1, 8, 23 })
        {
            File.WriteAllBytes(path, second[..(first.Length + bytes)]);
            var reader = OpenJournal();
            var flags = reader.Read();
            tests.Check("A torn resume tail preserves its verified prefix at " + bytes + " bytes", flags[3] && flags[7]);
            flags[9] = true; reader.Append([9], flags);
            recovered = OpenJournal().Read();
            tests.Check("A resume append replaces only the torn tail at " + bytes + " bytes", recovered[3] && recovered[7] && recovered[9]);
        }
        foreach (bool afterAppend in new[] { false, true })
        {
            File.WriteAllBytes(path, first);
            journal.Read();
            if (afterAppend) journal.Append([3], completed);
            var time = File.GetLastWriteTimeUtc(path);
            byte[] edited = File.ReadAllBytes(path);
            edited[48] ^= 1;
            File.WriteAllBytes(path, edited);
            File.SetLastWriteTimeUtc(path, time);
            tests.Check("An equal-length edit stops resume append, afterAppend=" + afterAppend,
                TestRun.FailsWith<IOException>(() => journal.Append([9], completed)) && File.ReadAllBytes(path).SequenceEqual(edited));
        }
        foreach (var unexpected in new[] { first, second.Append((byte)1).ToArray() })
        {
            File.WriteAllBytes(path, second);
            journal.Read();
            File.WriteAllBytes(path, unexpected);
            tests.Check("An unexpected resume length is preserved before append " + unexpected.Length,
                TestRun.FailsWith<IOException>(() => journal.Append([9], completed)) && File.ReadAllBytes(path).SequenceEqual(unexpected));
        }
        byte[] corrupt = (byte[])second.Clone(); corrupt[^1] ^= 1; File.WriteAllBytes(path, corrupt);
        recovered = OpenJournal().Read();
        tests.Check("A corrupt resume record is ignored after the valid prefix", recovered[3] && recovered[7]);
        File.WriteAllBytes(path, [.. snapshot, .. second.AsSpan(first.Length)]);
        recovered = OpenJournal().Read();
        tests.Check("An out-of-order resume record cannot advance the bitmap", recovered[3] && !recovered[7]);
        File.WriteAllBytes(path, second);
        journal = OpenJournal(); journal.Read();
        File.WriteAllBytes(path, [1]);
        recovered = journal.Read();
        journal.Append([11], recovered);
        tests.Check("A reread of a truncated journal discards stale in-memory chain state", OpenJournal().Read().All(x => !x));
        journal = OpenJournal(); completed = journal.Read();
        bool Replays(int deltas) => new FileInfo(path).Length == snapshot.Length + deltas * 24
            && OpenJournal().Read().SequenceEqual(completed);
        int[] batch = Enumerable.Range(0, 2700).ToArray();
        foreach (int i in batch) completed[i] = true;
        journal.Append(batch, completed);
        tests.Check("A run of 2700 completions costs one delta and replays all bits", Replays(1));
        foreach (int i in batch) completed[i] = false;
        File.WriteAllBytes(next, snapshot[..48]);
        journal.Append(batch.Reverse().ToArray(), completed);
        tests.Check("A reverse-order contiguous invalidation also costs one delta", Replays(2));
        int[] mixedRuns = [12, 11, 5, 4, 3, 2, 1];
        completed[1] = completed[2] = completed[5] = completed[11] = completed[12] = true;
        journal.Append(mixedRuns, completed);
        tests.Check("Out-of-order deltas preserve gaps and opposite states between adjacent runs", Replays(6));
        var sparse = Enumerable.Range(0, 512).Select(i => 2 * i + 100).ToArray();
        foreach (int i in sparse) completed[i] = true;
        journal.Append(sparse, completed);
        tests.Check("Fragmented deltas compact into a snapshot without losing completed blocks", Replays(0));
        var scattered = Enumerable.Range(0, 3000).Select(i => 2 * i).ToArray();
        foreach (int i in scattered) completed[i] = true;
        journal.Append(scattered, completed);
        tests.Check("Compaction bypasses an interrupted snapshot without overwriting it",
            File.ReadAllBytes(next).SequenceEqual(snapshot[..48]) && Directory.EnumerateFiles(root, "*.next").Single() == next);
        File.Delete(next);
        tests.Check("Resume deltas compact at a bounded size and retain the latest state", new FileInfo(path).Length <= snapshot.Length + 65536 && OpenJournal().Read().SequenceEqual(completed));
        string alias = Path.Combine(root, "journal-alias"); Native.Link(path, alias);
        bool rejected = TestRun.FailsWith<IOException>(() => OpenJournal().Read());
        tests.Check("A linked resume journal is rejected without modifying the other name", rejected && File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(alias)));
        File.Delete(path);
        File.WriteAllText(path, "replacement");
        bool refused = TestRun.FailsWith<IOException>(() => journal.Append([1], completed));
        journal.Delete();
        tests.Check("Resume append and retirement preserve a substituted journal", refused && File.ReadAllText(path) == "replacement");

        string data = Path.Combine(root, "Data"), source = Path.Combine(root, "source"), target = Path.Combine(root, "target");
        var content = FixtureBytes.Seeded(913, 2 * 1024 * 1024);
        var entry = new Entry { Name = "payload", Size = content.Length, Md5 = Hashes.Digest(content) };
        File.WriteAllBytes(source, content); File.WriteAllText(target, "original");
        int reads = 0;
        using var hashes = new Hashes(data, progress: (_, bytes) => { if (bytes > 0) reads++; });
        using (var verified = hashes.VerifyForPublish(source, entry, true)!)
        {
            bool blocked = TestRun.FailsWith<IOException>(() => File.OpenWrite(source).Dispose());
            int before = reads;
            verified.Publish(target, false);
            tests.Check("Verification retains its write guard through publication without rehashing", blocked && before > 0 && reads == before && Hashes.Digest(target) == entry.Md5 && !File.Exists(source));
        }
        int prior = reads;
        tests.Check("Publication primes the final file identity for later checks", hashes.Matches(target, entry) && reads == prior);
        File.WriteAllBytes(source, content);
        using (var verified = hashes.VerifyForPublish(source, entry, true)!)
        {
            string moved = source + ".moved"; File.Move(source, moved); File.WriteAllText(source, "replacement");
            rejected = TestRun.FailsWith<IOException>(() => verified.Publish(target, false));
            tests.Check("Changing the source name after verification preserves the live target", rejected && Hashes.Digest(target) == entry.Md5 && File.ReadAllText(source) == "replacement");
        }
        File.WriteAllBytes(source, content);
        tests.Check("A failed publication checksum returns no lease", hashes.VerifyForPublish(source, entry with { Md5 = new string('0', 32) }, true) == null);
        using (var writer = File.OpenWrite(source)) tests.Check("A failed verification releases its write guard", writer.CanWrite);
        using var cancel = new CancellationTokenSource();
        using (var verified = hashes.VerifyForPublish(source, entry, true, cancel.Token)!)
        {
            cancel.Cancel();
            bool stopped = TestRun.FailsWith<OperationCanceledException>(() => verified.Publish(target, false));
            tests.Check("Cancellation between verification and publication preserves both names", stopped && File.Exists(source) && Hashes.Digest(target) == entry.Md5);
        }
    }
}
