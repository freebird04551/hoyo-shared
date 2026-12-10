namespace HoYoShared.Core;

public static class GameCatalog
{
    const string ChinaLauncher = "jGHBHlcOq1", GlobalLauncher = "VYTpXlbWo8";

    static ClientInfo China(string executable, string data, string id, string biz, string folder) =>
        new("cn", "官服", executable, data, "1", "gw_PC", ChinaLauncher, id, biz, InstallationDirectory: folder);
    static ClientInfo Global(string executable, string data, string id, string biz, string folder) =>
        new("global", "国际服", executable, data, "1", "hoyoverse", GlobalLauncher, id, biz, true, folder);
    static ClientInfo Bili(string executable, string data, string launcher, string id, string biz, string folder) =>
        new("bili", "B服", executable, data, "14", "bilibili", launcher, id, biz, InstallationDirectory: folder);

    public static IReadOnlyList<GameDefinition> All { get; } =
    [
        new("genshin", "原神", "Genshin",
        [
            China("YuanShen.exe", "YuanShen_Data", "1Z8W5NHUQb", "hk4e_cn", "Genshin Impact Game"),
            Global("GenshinImpact.exe", "GenshinImpact_Data", "gopR6Cufr3", "hk4e_global", "Genshin Impact game"),
            Bili("YuanShen.exe", "YuanShen_Data", "umfgRO5gh5", "T2S0Gz4Dr2", "hk4e_cn", "Genshin Impact Game")
        ], Experimental: false, AudioScanPath: "Persistent/audio_lang_14", BlacklistPath: "CutsceneBlockList.jsonl"),
        new("starrail", "崩坏：星穹铁道", "StarRail",
        [
            China("StarRail.exe", "StarRail_Data", "64kMb5iAWu", "hkrpg_cn", "Star Rail Game"),
            Global("StarRail.exe", "StarRail_Data", "4ziysqXOQ8", "hkrpg_global", "Star Rail Games"),
            Bili("StarRail.exe", "StarRail_Data", "6P5gHMNyK3", "EdtUqXfCHh", "hkrpg_cn", "Star Rail Game")
        ], AudioScanPath: "Persistent/AudioLaucherRecord.txt", BlacklistPath: "DATA/Persistent/DownloadBlacklist.json", AdditionalSharedExtensions: [".block"]),
        new("zzz", "绝区零", "ZenlessZoneZero",
        [
            China("ZenlessZoneZero.exe", "ZenlessZoneZero_Data", "x6znKlJ0xK", "nap_cn", "ZenlessZoneZero Game"),
            Global("ZenlessZoneZero.exe", "ZenlessZoneZero_Data", "U5hbdsT9W7", "nap_global", "ZenlessZoneZero Game"),
            Bili("ZenlessZoneZero.exe", "ZenlessZoneZero_Data", "xV0f4r1GT0", "HXAFlmYa17", "nap_cn", "ZenlessZoneZero Game")
        ], AudioScanPath: "Persistent/audio_lang_launcher", CategoryRecordPath: "DATA/Persistent/res_category_launcher", ScenarioPath: "DATA/Persistent/KBasePackage"),
        new("honkai3", "崩坏3", "HonkaiImpact3rd",
        [
            China("BH3.exe", "BH3_Data", "osvnlOc0S8", "bh3_cn", "Honkai Impact 3rd Game"),
            Global("BH3.exe", "BH3_Data", "5TIVvvcwtM", "bh3_global", "Honkai Impact 3rd game"),
            new("jp", "日服", "BH3.exe", "BH3_Data", "1", "hoyoverse", GlobalLauncher, "g0mMIvshDb", "bh3_global", true, "Houkai3rd game", "bh3_jp"),
            new("kr", "韩服", "BH3.exe", "BH3_Data", "1", "hoyoverse", GlobalLauncher, "uxB4MC7nzC", "bh3_global", true, "Honkai Impact 3rd kr game", "bh3_kr"),
            new("sea", "东南亚服", "BH3.exe", "BH3_Data", "1", "hoyoverse", GlobalLauncher, "bxPTXSET5t", "bh3_global", true, "Honkai Impact 3 game", "bh3_os"),
            new("tw", "繁中服", "BH3.exe", "BH3_Data", "1", "hoyoverse", GlobalLauncher, "wkE5P5WsIf", "bh3_global", true, "Honkai Impact 3rd asia game", "bh3_asia")
        ], HasAudioPackages: false),
        new("petitplanet", "星布谷地", "PetitPlanet",
        [
            China("PetitPlanet.exe", "PetitPlanet_Data", "ERYDdvf0w8", "hyg_cn", "PetitPlanet Game"),
            Global("PetitPlanet.exe", "PetitPlanet_Data", "viiywh5G2H", "hyg_global", "Petit Planet Game")
        ], AudioScanPath: "Persistent/audio_lang")
    ];

    public static GameDefinition Get(string id) => All.SingleOrDefault(x => x.Id == id)
        ?? throw new ArgumentException("未知游戏：" + id);
}
