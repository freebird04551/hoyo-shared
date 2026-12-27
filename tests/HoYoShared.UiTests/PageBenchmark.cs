using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using HoYoShared.App;
using HoYoShared.Core;

namespace HoYoShared.UiTests;

internal static class PageBenchmark
{
    public static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("HoYoSharedPages-");
        Workspace Setup(string game)
        {
            string folder = Path.Combine(root.FullName, game);
            var saved = Workspace.Create(folder, game, GameCatalog.Get(game).Clients.Select(c => new ClientPath(c.Id, Path.Combine(folder, c.Id))));
            foreach (var (client, path) in saved.ClientsInOrder)
            {
                Directory.CreateDirectory(Path.Combine(path, client.DataDirectory));
                File.WriteAllText(Path.Combine(path, client.Executable), "fixture");
                File.WriteAllText(Path.Combine(path, "config.ini"), $"[General]\ngame_version=1.0.0\nchannel={client.Channel}\ngame_biz={client.RecordBiz}\n");
            }
            Json.Write(saved.Layout.ConfigFile, saved.Config);
            return saved;
        }
        try
        {
            var first = Setup("genshin");
            var second = Setup("honkai3");
            for (int i = 0; i < 1000; i++)
            {
                string file = Path.Combine(first.ClientDirectory("cn"), $"{i}.bin");
                File.WriteAllText(file, "asset");
                Native.Link(file, Path.Combine(first.ClientDirectory("global"), $"{i}.bin"));
            }
            Console.WriteLine("run,startupMs,switchMs,usageMs,layouts");
            for (int run = 0; run <= 6; run++)
            {
                int layouts = 0;
                var watch = Stopwatch.StartNew();
                var window = new MainWindow(first.Root)
                {
                    DirectoryFinder = (saved, game, token, suggest) => Discovery.FindForPage(
                        game == second.GameId ? Workspace.Load(second.Root) : saved, game, token, suggest),
                    SoftwareUpdateChecker = _ => Task.FromResult(new Version(0, 0, 0))
                };
                window.LayoutUpdated += (_, _) => layouts++;
                var loaded = Program.Signal();
                window.work.TextChanged += (_, _) => loaded.TrySetResult();
                Program.ShowOffscreen(window);
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                double startup = watch.Elapsed.TotalMilliseconds;
                if (window.work.Text != first.Root) throw new InvalidDataException();
                loaded = Program.Signal();
                watch.Restart();
                window.games.SelectedValue = second.Game;
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                double switching = watch.Elapsed.TotalMilliseconds;
                if (window.work.Text != second.Root || window.fields.Items.Count != 6 || window.versions.Text.Split("1.0.0").Length != 7) throw new InvalidDataException();
                window.Close();
                using var engine = new Engine(first, _ => { });
                watch.Restart();
                var usage = engine.Usage();
                if (usage.Files - usage.UniqueFiles != 1000 || usage.LogicalBytes - usage.UniqueBytes != 5000) throw new InvalidDataException();
                Console.WriteLine(FormattableString.Invariant($"{run},{startup:F2},{switching:F2},{watch.Elapsed.TotalMilliseconds:F2},{layouts}"));
            }
        }
        finally { Paths.DeleteTree(root.FullName, root.Parent!.FullName); }
    }
}
