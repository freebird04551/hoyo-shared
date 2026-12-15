using System.Buffers.Binary;
using HoYoShared.Core;

internal static class PatchJournalTests
{
    sealed record Item(int Index, string Value);
    public static int Run(string root)
    {
        var tests = new TestRun();
        string directory = Path.Combine(root, "PatchJournal");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "records"), seed = new('a', 64);
        var journal = new PatchJournal(path, seed);
        journal.Append(new Item(1, "first"));
        byte[] first = File.ReadAllBytes(path);
        journal.Append(new Item(2, "second"));
        byte[] complete = File.ReadAllBytes(path);
        tests.Check("Patch records append without rewriting the earlier durable prefix", complete.AsSpan(0, first.Length).SequenceEqual(first)
            && complete.Length < first.Length * 3);
        tests.Check("The chained patch journal reads every record in order", new PatchJournal(path, seed).Read<Item>().Select(item => item.Index).SequenceEqual([1, 2]));
        foreach (int extra in new[] { 1, 3, 4, 9, 20 })
        {
            byte[] torn = new byte[extra];
            if (extra >= 4)
                BinaryPrimitives.WriteInt32LittleEndian(torn, 30);
            File.WriteAllBytes(path, [.. complete, .. torn]);
            tests.Check("An incomplete patch append retains every prior record at tail size " + extra,
                new PatchJournal(path, seed).Read<Item>().Count == 2);
        }
        var continued = new PatchJournal(path, seed);
        _ = continued.Read<Item>();
        continued.Append(new Item(3, "third"));
        tests.Check("Appending after a partial tail retains the complete committed prefix", new PatchJournal(path, seed).Read<Item>().Count == 3);
        bool rejected = false;
        try
        { journal.Append(new Item(4, "foreign overwrite")); }
        catch (IOException) { rejected = true; }
        tests.Check("An unexpected journal tail cannot be silently overwritten", rejected);
        rejected = false;
        try
        { _ = new PatchJournal(path, new string('b', 64)).Read<Item>(); }
        catch (IOException) { rejected = true; }
        tests.Check("Patch records cannot be transplanted to another transaction header", rejected);
        byte[] damaged = File.ReadAllBytes(path);
        damaged[8] ^= 17;
        File.WriteAllBytes(path, damaged);
        rejected = false;
        try
        { _ = new PatchJournal(path, seed).Read<Item>(); }
        catch (IOException) { rejected = true; }
        tests.Check("A complete corrupted patch record stops recovery", rejected);
        File.WriteAllBytes(path, complete);
        string alias = Path.Combine(directory, "alias");
        Native.Link(path, alias);
        rejected = false;
        try
        { _ = new PatchJournal(path, seed).Read<Item>(); }
        catch (IOException) { rejected = true; }
        tests.Check("A hard-linked patch journal cannot drive recovery", rejected);
        rejected = false;
        try
        { journal.Append(new Item(3, "third")); }
        catch (IOException) { rejected = true; }
        tests.Check("A hard-linked patch journal cannot be appended", rejected);
        return tests.Passed;
    }
}
