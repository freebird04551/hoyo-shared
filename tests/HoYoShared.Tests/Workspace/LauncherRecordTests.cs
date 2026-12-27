using System.Buffers.Binary;
using static FixtureBytes;
using static TestRun;

internal static class LauncherRecordTests
{
    public static void Run(TestRun tests)
    {
        var registered = Map(("other", Value("{}")), ("hk4e_cn", Value("{\"installPath\":\"X:\\\\Game\"}")));
        tests.Check("MMKV reads registered game only", LauncherRecords.Parse(registered, "hk4e_cn")?.GetProperty("installPath").GetString() == @"X:\Game");
        var updated = Map(("hk4e_cn", Value("{\"n\":1}")), ("hk4e_cn", Value("{\"n\":2}")));
        tests.Check("MMKV last write wins", LauncherRecords.Parse(updated, "hk4e_cn")?.GetProperty("n").GetInt32() == 2);
        tests.Check("MMKV tombstone", LauncherRecords.Parse(Map(("hk4e_cn", Value("{}")), ("hk4e_cn", null)), "hk4e_cn") == null);
        tests.Check("MMKV truncation", FailsWith(() => LauncherRecords.Parse([255, 255, 255, 127, 0], "hk4e_cn")));
        tests.Check("MMKV missing game", LauncherRecords.Parse(Map(("hk4e_global", Value("{}"))), "hk4e_cn") == null);
        tests.Check("MMKV rejects non-object game records", new[] { "[]", "null", "1" }.All(json =>
            FailsWith(() => LauncherRecords.Parse(Map(("hk4e_cn", Value(json))), "hk4e_cn"))));
        byte[] launcherOld = Map(("hk4e_cn", Value("{\"n\":1}"))), launcherNew = Map(("hk4e_cn", Value("{\"n\":2}")), ("hk4e_global", Value("{\"n\":3}")));
        string launcherRecord = tests.PathFor("launcher-record.dat");
        tests.Run("Discovery reads installation records while the launcher holds a writable handle without changing them", () =>
        {
            File.WriteAllBytes(launcherRecord, launcherNew);
            using (var writer = new FileStream(launcherRecord, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                Assert(new LauncherRecords(launcherRecord).Read("hk4e_cn")?.GetProperty("n").GetInt32() == 2 && writer.CanWrite);
            Assert(File.ReadAllBytes(launcherRecord).SequenceEqual(launcherNew));
        });
        foreach (var (name, initial, attempts) in new[]
        {
            ("Changing installation snapshots are retried before accepting a stable record", launcherOld, 1),
            ("A temporarily incomplete installation record is retried", new byte[] { 0 }, 2)
        })
        {
            int reads = 0;
            var records = new LauncherRecords(() => reads++ < attempts ? initial : launcherNew);
            tests.Check(name, records.Read("hk4e_cn")?.GetProperty("n").GetInt32() == 2 && reads == 4
                && records.Read("hk4e_global")?.GetProperty("n").GetInt32() == 3 && reads == 4);
        }
        tests.Run("One stable launcher map keeps all five Honkai overseas regions independent", () =>
        {
            var regions = GameCatalog.Get("honkai3").Clients.Where(c => c.Overseas).Select(c => c.RecordBiz).ToArray();
            var data = Map(regions.Select(id => (id, (byte[]?)Value($"{{\"region\":\"{id}\"}}"))).ToArray());
            int reads = 0;
            var records = new LauncherRecords(() => { reads++; return data; }, regions);
            Assert(regions.Length == 5 && regions.All(id => records.Read(id)?.GetProperty("region").GetString() == id) && reads == 2);
        });
        int unstableReads = 0;
        var unstable = new LauncherRecords(() => unstableReads++ % 2 == 0 ? launcherOld : launcherNew);
        tests.Check("Continuously changing installation records stop after bounded retries",
            FailsWith(() => unstable.Read("hk4e_cn")) && unstableReads == 8);
        tests.Run("Cancelling installation discovery interrupts its retry wait", () =>
        {
            using var cancelled = new CancellationTokenSource();
            int reads = 0;
            byte[] Read()
            { if (++reads == 2) cancelled.CancelAfter(10); return [0]; }
            var records = new LauncherRecords(Read);
            Assert(FailsWith<OperationCanceledException>(() => records.Read("hk4e_cn", cancelled.Token)) && reads == 2);
        });
        File.WriteAllBytes(launcherRecord, [255, 255, 255, 255, 0]);
        tests.Check("Oversized installation record headers are rejected before allocation",
            FailsWith(() => new LauncherRecords(launcherRecord).Read("hk4e_cn")));
    }

    static byte[] Map(params (string Key, byte[]? Data)[] entries)
    {
        var records = entries.Select(item => Concat(Value(item.Key), LengthPrefixed(item.Data ?? [])));
        byte[] payload = Concat(records.Prepend(Varint(0xFFFFFF)));
        byte[] length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);
        return Concat(length, payload, new byte[32]);
    }

    static byte[] Value(string value) => LengthPrefixed(Encoding.UTF8.GetBytes(value));
}
