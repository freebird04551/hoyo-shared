namespace HoYoShared.Core;

public static class GameCatalog
{
    const string ChinaLauncher = "jGHBHlcOq1", GlobalLauncher = "VYTpXlbWo8";

    static ClientInfo China(string app, string id, string biz, string folder) =>
        new("cn", "官服", app + ".exe", app + "_Data", "1", "gw_PC", ChinaLauncher, id, biz, InstallationDirectory: folder);
    static ClientInfo Global(string app, string id, string biz, string folder) =>
        new("global", "国际服", app + ".exe", app + "_Data", "1", "hoyoverse", GlobalLauncher, id, biz, true, folder);
    static IReadOnlyList<ClientInfo> WithBili(ClientInfo cn, ClientInfo global, string launcher, string id) =>
        [cn, global, cn with { Id = "bili", Name = "B服", Channel = "14", Cps = "bilibili", LauncherId = launcher, GameId = id }];

    static ClientInfo HonkaiRegion(string region, string name, string id, string folder, string? localBiz = null) =>
        new(region, name, "BH3.exe", "BH3_Data", "1", "hoyoverse", GlobalLauncher, id, "bh3_global", true, folder, localBiz);

    public static IReadOnlyList<GameDefinition> All { get; } =
    [
        new("genshin", "原神", "Genshin", WithBili(
            China("YuanShen", "1Z8W5NHUQb", "hk4e_cn", "Genshin Impact Game"),
            Global("GenshinImpact", "gopR6Cufr3", "hk4e_global", "Genshin Impact game"),
            "umfgRO5gh5", "T2S0Gz4Dr2"),
            AudioScanPath: "Persistent/audio_lang_14", BlacklistPath: "CutsceneBlockList.jsonl"),
        new("starrail", "崩坏：星穹铁道", "StarRail", WithBili(
            China("StarRail", "64kMb5iAWu", "hkrpg_cn", "Star Rail Game"),
            Global("StarRail", "4ziysqXOQ8", "hkrpg_global", "Star Rail Games"),
            "6P5gHMNyK3", "EdtUqXfCHh"),
            AudioScanPath: "Persistent/AudioLaucherRecord.txt", BlacklistPath: "DATA/Persistent/DownloadBlacklist.json", AdditionalSharedExtensions: [".block"]),
        new("zzz", "绝区零", "ZenlessZoneZero", WithBili(
            China("ZenlessZoneZero", "x6znKlJ0xK", "nap_cn", "ZenlessZoneZero Game"),
            Global("ZenlessZoneZero", "U5hbdsT9W7", "nap_global", "ZenlessZoneZero Game"),
            "xV0f4r1GT0", "HXAFlmYa17"),
            AudioScanPath: "Persistent/audio_lang_launcher", CategoryRecordPath: "DATA/Persistent/res_category_launcher", ScenarioPath: "DATA/Persistent/KBasePackage"),
        new("honkai3", "崩坏3", "HonkaiImpact3rd",
        [
            China("BH3", "osvnlOc0S8", "bh3_cn", "Honkai Impact 3rd Game"),
            HonkaiRegion("global", "欧美服", "5TIVvvcwtM", "Honkai Impact 3rd game"),
            HonkaiRegion("jp", "日服", "g0mMIvshDb", "Houkai3rd game", "bh3_jp"),
            HonkaiRegion("kr", "韩服", "uxB4MC7nzC", "Honkai Impact 3rd kr game", "bh3_kr"),
            HonkaiRegion("sea", "东南亚服", "bxPTXSET5t", "Honkai Impact 3 game", "bh3_os"),
            HonkaiRegion("tw", "繁中服", "wkE5P5WsIf", "Honkai Impact 3rd asia game", "bh3_asia")
        ], HasAudioPackages: false),
        new("petitplanet", "星布谷地", "PetitPlanet",
        [
            China("PetitPlanet", "ERYDdvf0w8", "hyg_cn", "PetitPlanet Game"),
            Global("PetitPlanet", "viiywh5G2H", "hyg_global", "Petit Planet Game")
        ], AudioScanPath: "Persistent/audio_lang")
    ];

    public static GameDefinition Get(string id) => All.SingleOrDefault(x => x.Id == id)
        ?? throw new ArgumentException("未知游戏：" + id);
}
