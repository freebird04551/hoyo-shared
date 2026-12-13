using System.Text;
using HoYoShared.Core;

internal static class StageFeedbackTests
{
    public static int Run(string temporaryRoot)
    {
        int passed = 0;
        void Test(string name, Func<bool> check) { if (!check()) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string root = Path.Combine(temporaryRoot, "StageFeedback");
        var game = GameCatalog.Get("genshin");
        var data = new Dictionary<string, byte[]>();
        Entry Entry(string name, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            string md5 = Hashes.Digest(bytes);
            data[md5] = bytes;
            return new() { Name = name, Md5 = md5, Size = bytes.Length,
                Chunks = [new() { Id = md5, Md5 = md5, Size = bytes.Length, CompressedSize = bytes.Length }],
                Download = new() { UrlPrefix = "https://fixture.mihoyo.com" } };
        }
        var manifests = game.Clients.Where(client => client.Id is "cn" or "global").ToDictionary(client => client.Id,
            client => new Manifest { Version = "2.0.0", Entries = [Entry(client.Executable, "program " + client.Id),
                Entry(client.DataDirectory + "/StreamingAssets/a.blk", "shared a"), Entry(client.DataDirectory + "/StreamingAssets/b.blk", "shared b")] });
        Settings Setup(string name)
        {
            string directory = Path.Combine(root, name);
            var settings = Settings.Create(directory, game.Id, [new("cn", Path.Combine(directory, "CN")), new("global", Path.Combine(directory, "Global"))]);
            foreach (var client in settings.Clients)
            {
                foreach (var entry in manifests[client.Id].Entries)
                {
                    string path = Paths.Safe(client.Directory, entry.Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, data[entry.Md5]);
                }
                File.WriteAllText(Path.Combine(client.Directory, "config.ini"), "[General]\ngame_version=1.0.0\nchannel=1\n");
                File.WriteAllText(Path.Combine(client.Directory, "prefs.txt"), "personal data");
                Json.Write(new WorkspaceLayout(settings).Manifest(client.Id), manifests[client.Id] with { Version = "1.0.0" });
            }
            return settings;
        }
        var settings = Setup("Complete");
        var messages = new List<string>();
        long estimated = -1;
        using (var engine = new Engine(settings, messages.Add, source: new MultiGameOfficial(game, manifests, data))
        { IdleCheck = () => { }, SpaceEstimate = bytes => estimated = bytes }) engine.Update().GetAwaiter().GetResult();
        Test("Space estimation counts current and runtime entries without rescanning old blocks", () => messages.Any(message => message.StartsWith("空间估算 0.0% · 0/8 项"))
            && messages.Any(message => message.StartsWith("空间估算 100.0% · 8/8 项")) && messages.Any(message => message.StartsWith("空间估算完成"))
            && estimated == 2 * Encoding.UTF8.GetByteCount("personal data"));
        Test("Both client indexes report totals without registering blocks when complete sources exist", () => new[] { "官服", "国际服" }.All(name =>
            messages.Any(message => message.StartsWith("查找本地资源·" + name + " 0.0% · 0/3 项"))
            && messages.Any(message => message.StartsWith("查找本地资源·" + name + " 100.0% · 3/3 项") && message.Contains("候选块 0 个"))));
        Test("Prepared-stage indexing also reports a complete manifest count", () => messages.Any(message => message.StartsWith("整理更新索引·官服 100.0% · 3/3 项")));
        Test("Shared-resource organization reports real group totals and shared capacity", () => messages.Any(message => message.StartsWith("整理共享资源 0.0% · 0/2 组"))
            && messages.Any(message => message.StartsWith("整理共享资源 100.0% · 2/2 组") && message.Contains("已共享")));
        Test("Saving metadata does not inherit a completed shared-resource percentage", () => messages.Any(message => message.StartsWith("保存已安装资源清单")));
        Test("Preparation throttles file messages while preserving each client's start and complete count", () => new[] { "官服", "国际服" }.All(name =>
            messages.Any(message => message.StartsWith("准备" + name + " 0.0% · 0/3 文件"))
            && messages.Any(message => message.StartsWith("准备" + name + " 100.0% · 3/3 文件")))
            && messages.Count(message => message.Contains("正在准备：")) < 6);

        foreach (string stage in new[] { "空间估算", "查找本地资源·官服", "整理共享资源" })
        {
            var cancelled = Setup("Cancel-" + stage.Replace('·', '-'));
            var captured = new List<string>();
            using var cancellation = new CancellationTokenSource();
            bool stopped = false;
            using (var engine = new Engine(cancelled, message =>
            {
                captured.Add(message);
                if (message.StartsWith(stage + " 0.0%")) cancellation.Cancel();
            }, cancellation.Token, new MultiGameOfficial(game, manifests, data)) { IdleCheck = () => { } })
                try { engine.Update().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { stopped = true; }
            string expectedVersion = stage == "整理共享资源" ? "2.0.0" : "1.0.0";
            Test(stage + " cancellation cannot report false completion or damage runtime data", () => stopped
                && !captured.Any(message => message.StartsWith(stage + " 100.0%"))
                && !File.Exists(new WorkspaceLayout(cancelled).StateFile)
                && cancelled.Clients.All(client => Paths.Version(client.Directory) == expectedVersion && File.ReadAllText(Path.Combine(client.Directory, "prefs.txt")) == "personal data"));
            using (var engine = new Engine(cancelled, _ => { }, source: new MultiGameOfficial(game, manifests, data)) { IdleCheck = () => { } }) engine.Update().GetAwaiter().GetResult();
            Test(stage + " cancellation can resume through a complete update", () => !File.Exists(new WorkspaceLayout(cancelled).TransactionFile)
                && Json.Read<System.Text.Json.JsonElement>(new WorkspaceLayout(cancelled).StateFile).GetProperty("ready").GetBoolean());
        }

        string indexRoot = Path.Combine(root, "Index");
        Directory.CreateDirectory(indexRoot);
        var existing = Entry("present.bin", "present");
        File.WriteAllBytes(Path.Combine(indexRoot, existing.Name), data[existing.Md5]);
        var index = new Dictionary<(string, int), List<LocalChunk>>();
        messages.Clear();
        Engine.AddIndex(index, new() { Entries = [existing, existing with { Name = "missing.bin" }] }, indexRoot, report: messages.Add);
        Test("Missing files count as checked index entries without registering unavailable chunks", () => messages[^1].StartsWith("查找本地资源 100.0% · 2/2 项")
            && messages[^1].Contains("候选块 1 个") && index.Count == 1);
        messages.Clear();
        Engine.AddIndex(index, null, indexRoot, report: messages.Add);
        Test("An unavailable manifest is reported without an invented percentage", () => messages.Count == 1 && messages[0].Contains("暂无可用清单") && !messages[0].Contains('%'));
        messages.Clear();
        var counter = new StageProgress(messages.Add);
        counter.StartCount("空间估算", 2, "项");
        counter.Advance("first");
        counter.Bytes(new string('x', 300), 25, 100, true);
        Test("Current-file byte progress retains the enclosing count percentage before long paths", () => messages[^1].StartsWith("空间估算 50.0% · 1/2 项 · 当前 25.0%"));
        counter.EndStage();
        counter.StartCount("整理共享资源", 0, "组");
        Test("An empty shared-resource plan has a finite zero-work completion", () => messages[^1] == "整理共享资源 100.0% · 0/0 组");
        counter.EndStage();
        return passed;
    }
}
