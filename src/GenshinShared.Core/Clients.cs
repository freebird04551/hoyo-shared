namespace GenshinShared.Core;

public sealed record ClientInfo(string Id, string Name, string Executable, string DataDirectory, string Channel, string Cps, string LauncherId, string GameId, string Biz, bool Overseas = false)
{
    public string ApiHost => Overseas ? "sg-hyp-api.hoyoverse.com" : "hyp-api.mihoyo.com";
    public string DownloaderHost => Overseas ? "sg-downloader-api.hoyoverse.com" : "downloader-api.mihoyo.com";
}

public sealed record ClientInstall(ClientInfo Info, string Directory, string Launcher);

public static class Clients
{
    public static ClientInfo Cn { get; } = new("cn", "官服", "YuanShen.exe", "YuanShen_Data", "1", "mihoyo", "jGHBHlcOq1", "1Z8W5NHUQb", "hk4e_cn");
    public static ClientInfo Global { get; } = new("global", "国际服", "GenshinImpact.exe", "GenshinImpact_Data", "1", "hoyoverse", "VYTpXlbWo8", "gopR6Cufr3", "hk4e_global", true);
    public static ClientInfo Bili { get; } = new("bili", "B服", "YuanShen.exe", "YuanShen_Data", "14", "bilibili", "umfgRO5gh5", "T2S0Gz4Dr2", "hk4e_cn");
    public static ClientInfo Get(string id) => id switch { "cn" => Cn, "global" => Global, "bili" => Bili, _ => throw new ArgumentException("游戏区域无效：" + id) };
}
