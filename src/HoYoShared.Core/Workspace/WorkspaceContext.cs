namespace HoYoShared.Core;

// Shared operation inputs and write guard. Content caches and transaction state
// belong to their services, not to this context.
internal sealed class WorkspaceContext(Workspace settings, Action<string> report, CancellationToken token, Official? source)
{
    public Workspace Workspace { get; } = settings;
    public Official Official { get; } = source ?? new StreamingOfficial(settings.Game);
    public SdkPackageCache SdkCache => field ??= new(Official, Workspace.CacheDir, Workspace.Game) { FreeSpace = this.FreeSpace };
    public CancellationToken Token { get; } = token;
    public StageProgress Progress { get; } = new(report);
    long lastCheck = Stopwatch.GetTimestamp();
    readonly object gate = new();
    public bool Updating { get; set { field = value; drive = null; } }
    public Action<IReadOnlyList<ClientInstall>>? ConfirmInstall { get; set; }
    public Action IdleCheck { get; set; } = () => EnsureIdle(settings.Game);
    public Action<string> TransactionBoundary { get; set; } = _ => { };
    public IChangeJournal Journal { get; set; } = new ChangeJournal();
    public Func<long>? AvailableSpace { get; set; }
    DriveInfo? drive;
    public long FreeSpace() => AvailableSpace?.Invoke() ?? (drive ??= new(Native.VolumeRoot(Workspace.CacheDir))).AvailableFreeSpace;
    public void ReportCleanup(string message) { BeforeWrite(); Progress.Report(message); }
    public void Log(string message)
    {
        BeforeWrite();
        Progress.ReportNow(message);
    }
    public void BeforeWrite(bool force = false)
    {
        Token.ThrowIfCancellationRequested();
        bool Due() => Updating && (force || Stopwatch.GetElapsedTime(Volatile.Read(ref lastCheck)) >= TimeSpan.FromSeconds(1));
        if (!Due()) return;
        lock (gate)
        {
            if (!Due()) return;
            IdleCheck();
            Volatile.Write(ref lastCheck, Stopwatch.GetTimestamp());
        }
    }
    static void EnsureIdle(GameDefinition game)
    {
        var names = game.Clients.Select(x => Path.GetFileNameWithoutExtension(x.Executable))
            .Concat(["launcher", "HYP"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> active = [];
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { continue; }
                if (names.Remove(name)) active.Add(name);
            }
        if (active.Count > 0)
            throw new IOException("请先退出各服游戏和官方启动器（包括托盘）：" + string.Join("、", active));
    }
}
