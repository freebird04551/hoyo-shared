using System.Text;
using HoYoShared.Core;

internal static class StageFeedbackTests
{
    public static async Task<int> RunAsync(string temporaryRoot)
    {
        var tests = new TestRun();
        string root = Path.Combine(temporaryRoot, "StageFeedback");
        var game = GameCatalog.Get("genshin");
        var data = new Dictionary<string, byte[]>();
        Entry Entry(string name, string text) => data.AddFile(name, Encoding.UTF8.GetBytes(text));
        var manifests = game.Clients.Where(client => client.Id is "cn" or "global").ToDictionary(client => client.Id,
            client => new Manifest { Version = "2.0.0", Entries = [Entry(client.Executable, "program " + client.Id),
                Entry(client.DataDirectory + "/StreamingAssets/a.blk", "shared a"), Entry(client.DataDirectory + "/StreamingAssets/b.blk", "shared b")] });
        Workspace Setup(string name)
        {
            string directory = Path.Combine(root, name);
            var settings = TestFixtures.Workspace(directory, game.Id, "cn", "global");
            TestFixtures.InitializeClients(settings, "1.0.0");
            foreach (var client in settings.Clients)
            {
                foreach (var entry in manifests[client.Id].Entries)
                    FixtureBytes.Write(Paths.Safe(client.Directory, entry.Name), data[entry.Md5]);
                File.WriteAllText(Path.Combine(client.Directory, "prefs.txt"), "personal data");
                Json.Write(settings.Layout.Manifest(client.Id), manifests[client.Id] with { Version = "1.0.0" });
            }
            return settings;
        }
        var settings = Setup("Complete");
        var messages = new List<string>();
        long estimated = -1;
        using (var engine = new Engine(settings, messages.Add, source: new MultiGameOfficial(game, manifests, data))
        { Context = { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes } }) await engine.Update();
        tests.Check("Space estimation counts current and runtime entries without rescanning old blocks", messages.Any(message => message.StartsWith("空间估算 0.0% · 0/8 项"))
            && messages.Any(message => message.StartsWith("空间估算 100.0% · 8/8 项")) && messages.Any(message => message.StartsWith("空间估算完成"))
            && estimated == 2 * Encoding.UTF8.GetByteCount("personal data"));
        tests.Check("Ready files need no source lookups or staging index", !messages.Any(message =>
            message.StartsWith("查找本地资源·") || message.StartsWith("整理更新索引·")));
        tests.Check("Shared-resource organization reports real group totals and shared capacity", messages.Any(message => message.StartsWith("整理共享资源 0.0% · 0/2 组"))
            && messages.Any(message => message.StartsWith("整理共享资源 100.0% · 2/2 组") && message.Contains("已共享")));
        tests.Check("Saving metadata does not inherit a completed shared-resource percentage", messages.Any(message => message.StartsWith("保存已安装资源清单")));
        tests.Check("Preparation throttles file messages while preserving each client's start and complete count", new[] { "官服", "国际服" }.All(name =>
            messages.Any(message => message.StartsWith("准备" + name + " 0.0% · 0/3 文件"))
            && messages.Any(message => message.StartsWith("准备" + name + " 100.0% · 3/3 文件")))
            && messages.Count(message => message.Contains("正在准备：")) < 6);

        foreach (string stage in new[] { "空间估算", "查找本地资源·官服", "整理共享资源" })
        {
            var cancelled = Setup("Cancel-" + stage.Replace('·', '-'));
            if (stage == "查找本地资源·官服")
                File.Delete(Paths.Safe(cancelled.ClientDirectory("global"), manifests["global"].Entries[0].Name));
            var captured = new List<string>();
            using var cancellation = new CancellationTokenSource();
            bool stopped;
            using (var engine = TestFixtures.CreateIdleEngine(cancelled, new MultiGameOfficial(game, manifests, data), token: cancellation.Token, report: message =>
            {
                captured.Add(message);
                if (message.StartsWith(stage + " 0.0%")) cancellation.Cancel();
            }))
                stopped = await TestRun.FailsWithAsync(engine.Update, error => error is OperationCanceledException);
            string expectedVersion = stage == "整理共享资源" ? "2.0.0" : "1.0.0";
            tests.Check(stage + " cancellation cannot report false completion or damage runtime data", stopped
                && !captured.Any(message => message.StartsWith(stage + " 100.0%"))
                && !captured.Any(message => message.Contains("已就绪"))
                && cancelled.Clients.All(client => Paths.Version(client.Directory) == expectedVersion && File.ReadAllText(Path.Combine(client.Directory, "prefs.txt")) == "personal data"));
            using var resumed = TestFixtures.CreateIdleEngine(cancelled, new MultiGameOfficial(game, manifests, data), report: captured.Add);
            var result = await resumed.Update();
            if (stage == "查找本地资源·官服")
                tests.Check("Only the first staging index is needed to rebuild the final client",
                    captured.Any(line => line.StartsWith("整理更新索引·官服 100.0%"))
                    && !captured.Any(line => line.StartsWith("整理更新索引·国际服")));
            tests.Check(stage + " cancellation can resume through a complete update", !File.Exists(cancelled.Layout.TransactionFile)
                && result.Version == "2.0.0" && cancelled.Clients.All(x => Paths.Version(x.Directory) == result.Version));
        }

        string indexRoot = Path.Combine(root, "Index");
        Directory.CreateDirectory(indexRoot);
        var existing = Entry("present.bin", "present");
        File.WriteAllBytes(Path.Combine(indexRoot, existing.Name), data[existing.Md5]);
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        messages.Clear();
        TestFixtures.IndexAll(index, new() { Entries = [existing, existing with { Name = "missing.bin" }] }, indexRoot, report: messages.Add);
        tests.Check("Missing files count as checked index entries without registering unavailable chunks", messages[^1].StartsWith("查找本地资源 100.0% · 2/2 项")
            && messages[^1].Contains("候选块 1 个") && index.Count == 1);
        messages.Clear();
        var other = Entry("other.bin", "other");
        File.WriteAllBytes(Path.Combine(indexRoot, other.Name), data[other.Md5]);
        var wanted = new HashSet<(string, int)> { (other.Md5, other.Chunks[0].Size) };
        index.Clear();
        ResourcePreparation.AddStageIndex(index, new() { Entries = [existing, other] }, indexRoot, wanted,
            new StageProgress(messages.Add), "整理更新索引", default);
        tests.Check("Only remaining demand enters the staging index while progress covers all files",
            wanted.SetEquals(index.Keys) && messages[^1].StartsWith("整理更新索引 100.0% · 2/2 项"));
        messages.Clear();
        var counter = new StageProgress(messages.Add);
        counter.StartCount("空间估算", 2, "项");
        counter.Advance("first");
        counter.Bytes(new string('x', 300), 25, 100, true);
        tests.Check("Current-file byte progress retains the enclosing count percentage before long paths", messages[^1].StartsWith("空间估算 50.0% · 1/2 项 · 当前 25.0%"));
        counter.EndStage();
        counter.StartCount("空间估算", 2, "项", 4L << 30);
        counter.Advance("first", 1L << 30);
        counter.Report("sample", true);
        tests.Check("Estimation uses logical bytes for large files and reports speed and ETA only with a sample",
            messages[^1].StartsWith("空间估算 25.0% · 1/2 项 · 1.00/4.00 GiB")
            && StageProgress.Rate(1L << 30, 4L << 30, System.Diagnostics.Stopwatch.GetTimestamp() - 2 * System.Diagnostics.Stopwatch.Frequency).Contains("MiB/s · 约剩")
            && StageProgress.Rate(0, 0, 0) == "");
        counter.EndStage();
        counter.StartCount("整理共享资源", 0, "组");
        tests.Check("An empty shared-resource plan has a finite zero-work completion", messages[^1] == "整理共享资源 100.0% · 0/0 组");
        counter.EndStage();
        return tests.Passed;
    }
}
