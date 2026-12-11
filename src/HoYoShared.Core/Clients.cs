namespace HoYoShared.Core;

public sealed record ClientInfo(string Id, string Name, string Executable, string DataDirectory, string Channel, string Cps, string LauncherId, string GameId, string Biz, bool Overseas = false, string InstallationDirectory = "", string? LocalBiz = null)
{
    public string ApiHost => Overseas ? "sg-hyp-api.hoyoverse.com" : "hyp-api.mihoyo.com";
    public string DownloaderHost => Overseas ? "sg-downloader-api.hoyoverse.com" : "downloader-api.mihoyo.com";
    public string RecordBiz => LocalBiz ?? Biz;
    public bool NeedsChannelSdk => Channel == "14";
    public string LauncherRecord => NeedsChannelSdk ? Path.Combine("miHoYo", "HYP", "standalone", "14_0", Biz, LauncherId, "data", "gamedata.dat")
        : Path.Combine(Overseas ? "Cognosphere" : "miHoYo", "HYP", Overseas ? "1_0" : "1_1", "data", "gamedata.dat");
}

public sealed record ClientInstall(ClientInfo Info, string Directory);
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record ClientPath(string Id, string Directory);
