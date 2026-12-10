# HoYo Shared 架构

## 对象关系

```text
游戏库（Library）
  └─ 工作区（Workspace：一款游戏、一个 NTFS 分区）
       ├─ 客户端（Client：区服／渠道、实际安装目录、官方启动器）
       ├─ 共享对象池（Shared）
       ├─ 官方清单与事务（Data）
       └─ 下载缓存、暂存、回滚（Cache、Backups）
```

客户端数量不再固定为两服或三服。一款游戏可仅管理一个客户端，也可管理多个区服；没有填写安装目录的渠道不参与更新。不同游戏可处于不同磁盘，同一工作区的客户端和资源管理目录仍须在同一 NTFS 分区。

每款游戏使用独立的共享池、下载缓存、校验记录和事务锁。默认不跨游戏建立硬链接，即使两个游戏偶然出现相同的文件内容。程序、登录 SDK、配置、反作弊和运行数据始终独立。

## 程序结构

```text
src/
  HoYoShared.App/
    MainWindow.cs             游戏选择、客户端目录、进度与任务取消
    ProgressBuffer.cs         有界进度缓冲，防止逐文件消息淹没界面
    UiProgressSession.cs      批量刷新、等待时长及操作结束隔离
    StaTask.cs                快捷方式 COM 的独立后台 STA
    DesktopShortcuts.cs       Windows 快捷方式与各渠道图标
    AppOptions.cs             命令行参数校验
    CommandLine.cs            JSON 输出和操作调用
  HoYoShared.Core/
    Games/
      GameCatalog.cs          已知游戏、渠道、官方 ID 与安装规则
      GameDefinition.cs       路径归一化、静态资源规则、语音记录
      ResourceSelection.cs    基础包、删除分类与资源黑名单
    Library.cs                游戏库索引、工作区归属、管理器位置
    Discovery.cs              官方安装记录、注册表和有限目录识别
    ClientManagement.cs       持久暂停／停止状态、修订及配置绑定
    OfficialUninstall.cs      打开官方启动器、用户确认及恢复管理
    WorkspaceLayout.cs        新布局与旧原神布局的兼容映射
    Official.cs               官方接口、Sophon 清单和下载
    SophonCategories.cs       按官方分类选择资源与语音
    SdkPackageCache.cs        渠道 SDK 验证、隔离缓存与解压
    Engine.cs                 重建、硬链接、暂存、事务与恢复
    StageProgress.cs          多阶段节流反馈及当前网络请求字节量
    Storage.cs / Native.cs    原子写入、路径验证、校验缓存和 NTFS
tests/
  HoYoShared.Tests/           离线资源、真实硬链接和事务测试
  HoYoShared.UiTests/         窗口、参数、进度和实际快捷方式测试
```

目前适配器是随程序发布的数据和代码，不加载远程插件。新增游戏需要声明官方渠道、可执行文件、数据目录、共享规则及本地资源选择记录；采用不同下载协议时，需要新增下载实现并完成验证。

## 推荐磁盘结构

```text
E:\Games\HoYoShared\
  Manager\HoYoShared.exe
  Games\
    Genshin\
      CN\
      Global\
      Bili\
      Shared\objects\
      Data\
      Cache\chunks\
      Cache\packages\
      Cache\staging\
      Backups\
    StarRail\
      CN\ ...
    ZenlessZoneZero\ ...
    HonkaiImpact3rd\ ...
    PetitPlanet\ ...
```

这是一套推荐布局。客户端和已有工作区都可以保留原位置，由游戏库记录真实路径；无需为了目录整齐而复制整套游戏或新增目录联接。管理器程序可以位于其他磁盘。

当前用户的原神工作区可继续位于 `E:\Games\Genshin`，直接登记进新游戏库。管理器不因改名而移动 `CN`、`Global`、`Bili` 或共享对象。

## 配置

`%LOCALAPPDATA%\HoYoShared\library.json` 保存工作区索引、最近保存配置的游戏和稳定管理器位置。它不保存账号或登录凭据。

每个工作区有自己的 `Data/settings.json`。新配置使用布局版本 3，以 `game_id` 和 `clients` 数组表达任意数量的渠道，例如：

```json
{
  "game_id": "starrail",
  "clients": [
    { "id": "cn", "directory": "E:\\Games\\HoYoShared\\Games\\StarRail\\CN", "launcher": "" },
    { "id": "global", "directory": "E:\\Games\\HoYoShared\\Games\\StarRail\\Global", "launcher": "" }
  ],
  "shared_dir": "E:\\Games\\HoYoShared\\Games\\StarRail\\Shared",
  "data_dir": "E:\\Games\\HoYoShared\\Games\\StarRail\\Data",
  "cache_dir": "E:\\Games\\HoYoShared\\Games\\StarRail\\Cache",
  "backup_dir": "E:\\Games\\HoYoShared\\Games\\StarRail\\Backups",
  "resource_download_source": "cn",
  "languages": ["zh-cn"],
  "layout_version": 3
}
```

`clients` 中的 ID 在对应游戏内解析，不把另一款游戏的 `cn`、`bili` 当成同一客户端。官方 ID、数据目录和可执行文件由适配器提供，不从普通工作区配置加载任意执行命令。

## 共享与更新

1. 获取当前游戏的各渠道正式清单，按官方资源分类和已选语音组合文件列表。
2. 读取客户端的基础包、已删除章节和资源黑名单，保留用户的资源选择。程序和登录组件不能通过这些记录被排除。
3. 从本地、共享池和校验通过的下载缓存复用内容；公共内容优先使用官服的真实下载块布局。
4. 仅为需要更新的客户端构建暂存目录。文件、块和渠道 SDK 分别校验；语音记录在新工作区中按适配器规则生成。
5. 所有参与客户端准备好后，记录事务并切换目录。失败时恢复原目录，成功后清理本次备份。
6. 仅在同一游戏内对允许共享且大小、MD5 完全相同的资源建立硬链接，保存各客户端的独立版本状态。

新工作区允许区服版本错峰，只共享内容确实一致的文件。旧原神布局继续沿用原有“正式版本一致才更新”的行为，以免改变已有安装的更新策略。

同一游戏运行或官方启动器仍打开时停止修改客户端。不安装常驻后台服务；从管理器或其桌面入口启动时检查更新。

## 官方卸载协调

`Data/client-management.json` 独立保存客户端管理状态，不改写原有游戏目录配置。无记录代表管理中；`pending` 代表等待用户在官方界面卸载并确认；`stopped` 代表用户已确认停止管理。记录绑定游戏、渠道、真实目录和会话 ID，包含修订号，使用原子写入。

开始前获取工作区互斥锁、拒绝未完成更新、要求退出游戏，并核对启动器文件名及 `[hyp]` 渠道配置。先保存 `pending`，再用 ShellExecute 打开 `launcher.exe`，不传卸载参数。打开失败也保留暂停，避免 Windows 权限提示取消后又被其他入口自动修复。

更新、启动及清单获取在工作区锁内核对修订号，拒绝另一窗口保存的旧管理状态。仅活动客户端参与资源修复；官服即使停止本地管理，仍可作为其他客户端的下载清单提供方。完成／恢复必须匹配当前会话，不能误确认另一轮操作。重新识别和保存配置保留停管记录，路径不能借此被悄悄换掉。

停止后保留已配置路径作为恢复记录，不从原神旧字段回退重建已卸载的客户端。全部停止也是有效工作区。旧桌面入口显示恢复界面；显式恢复后才允许后续更新重新安装。统计包含已登记路径中的残留，工作区归属检查仍防止其与其他工作区重叠。

完成按钮记录用户确认，不推断官方卸载器的结果，也不删游戏、目录联接、共享池或缓存。共享池中最后失去客户端引用的对象可在以后正常更新时依原有规则回收；不在确认卸载时自行删除。官方卸载期间禁止清理下载缓存。无后台常驻或进程结束检测。

## 兼容原神旧版

- 读取旧 `GenshinShared/profile.json`，找到现有工作区。
- 未更改旧配置时，保留原文件和布局版本，不重建共享资源。
- `WorkspaceLayout` 继续识别旧事务、对象池标记、暂存目录和校验缓存。
- `--root ... launch-cn` 等原命令继续可用；新快捷方式同时指定游戏和渠道。
- 三个官方启动器的旧目录联接继续保留。软件改名不会重写官方启动器的安装记录。

## 验证边界

游戏目录识别、官方清单校验、离线更新事务和实际登录是不同层次的验证。原神已有三服文件检查及官服、国际服启动验证；B服登录及其他游戏仍需实机验证。其余游戏在界面中标记为待实机验证，公开说明清单与离线测试的范围。未公开 Windows 客户端的作品、移动端和云游戏不套用此资源模型。

官方协议线索参考 [Starward](https://github.com/Scighost/Starward) 与 [SophonDownloader](https://github.com/DangoRepo/SophonDownloader)，运行时使用各游戏的官方接口与 CDN。没有复制或分发游戏资源。
