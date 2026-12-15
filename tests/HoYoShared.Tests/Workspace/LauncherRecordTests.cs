using System.Buffers.Binary;
using System.Text;
using static FixtureBytes;
using HoYoShared.Core;
using static TestRun;

internal static class LauncherRecordTests
{
    public static int Run(string root)
    {
        var tests = new TestRun();
        tests.Run("MMKV reads registered game only", () => { using var j = LauncherRecords.Parse(Map(("other", Value("{}")), ("hk4e_cn", Value("{\"installPath\":\"X:\\\\Game\"}"))), "hk4e_cn"); Assert(j!.RootElement.GetProperty("installPath").GetString() == @"X:\Game"); });
        tests.Run("MMKV last write wins", () => { using var j = LauncherRecords.Parse(Map(("hk4e_cn", Value("{\"n\":1}")), ("hk4e_cn", Value("{\"n\":2}"))), "hk4e_cn"); Assert(j!.RootElement.GetProperty("n").GetInt32() == 2); });
        tests.Check("MMKV tombstone", LauncherRecords.Parse(Map(("hk4e_cn", Value("{}")), ("hk4e_cn", null)), "hk4e_cn") == null);
        tests.Run("MMKV truncation", () => Throws(() => LauncherRecords.Parse([255, 255, 255, 127, 0], "hk4e_cn")));
        tests.Check("MMKV missing game", LauncherRecords.Parse(Map(("hk4e_global", Value("{}"))), "hk4e_cn") == null);
        tests.Run("MMKV rejects non-object game records", () =>
        {
            foreach (string json in new[] { "[]", "null", "1" })
                Throws(() => LauncherRecords.Parse(Map(("hk4e_cn", Value(json))), "hk4e_cn"));
        });
        byte[] launcherOld = Map(("hk4e_cn", Value("{\"n\":1}"))), launcherNew = Map(("hk4e_cn", Value("{\"n\":2}")));
        string launcherRecord = Path.Combine(root, "launcher-record.dat");
        tests.Run("Discovery reads installation records while the launcher holds a writable handle without changing them", () =>
        {
            File.WriteAllBytes(launcherRecord, launcherNew);
            using (var writer = new FileStream(launcherRecord, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                using var record = LauncherRecords.ReadFile(launcherRecord, "hk4e_cn");
                Assert(record!.RootElement.GetProperty("n").GetInt32() == 2 && writer.CanWrite);
            }
            Assert(File.ReadAllBytes(launcherRecord).SequenceEqual(launcherNew));
        });
        tests.Run("Changing installation snapshots are retried before accepting a stable record", () =>
        {
            int reads = 0;
            using var record = LauncherRecords.ReadSnapshots(() => reads++ == 0 ? launcherOld : launcherNew, "hk4e_cn", default);
            Assert(record!.RootElement.GetProperty("n").GetInt32() == 2 && reads == 4);
        });
        tests.Run("A temporarily incomplete installation record is retried", () =>
        {
            int reads = 0;
            using var record = LauncherRecords.ReadSnapshots(() => reads++ < 2 ? [0] : launcherNew, "hk4e_cn", default);
            Assert(record!.RootElement.GetProperty("n").GetInt32() == 2 && reads == 4);
        });
        tests.Run("Continuously changing installation records stop after bounded retries", () =>
        {
            int reads = 0;
            Throws(() => LauncherRecords.ReadSnapshots(() => reads++ % 2 == 0 ? launcherOld : launcherNew, "hk4e_cn", default));
            Assert(reads == 8);
        });
        tests.Run("Cancelling installation discovery interrupts its retry wait", () =>
        {
            using var cancelled = new CancellationTokenSource();
            int reads = 0;
            byte[] Read()
            { if (++reads == 2) cancelled.CancelAfter(10); return [0]; }
            bool stopped = false;
            try
            { LauncherRecords.ReadSnapshots(Read, "hk4e_cn", cancelled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Assert(stopped && reads == 2);
        });
        tests.Run("Oversized installation record headers are rejected before allocation", () =>
        {
            File.WriteAllBytes(launcherRecord, [255, 255, 255, 255, 0]);
            Throws(() => LauncherRecords.ReadFile(launcherRecord, "hk4e_cn"));
        });
        return tests.Passed;
    }

    static byte[] Map(params (string Key, byte[]? Data)[] entries)
    {
        var records = entries.Select(item => Concat(Value(item.Key), Varint((ulong)(item.Data?.Length ?? 0)), item.Data ?? []));
        byte[] payload = Concat(Varint(0xFFFFFF), Concat(records.ToArray()));
        byte[] length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);
        return Concat(length, payload, new byte[32]);
    }

    static byte[] Value(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        return Concat(Varint((ulong)bytes.Length), bytes);
    }
}
