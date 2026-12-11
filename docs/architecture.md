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

客户端数量不再固定为两服或三服。一款游戏可仅管理一个客户端，也可管理多个区服；没有填写安装目录的渠道不参与更新。不同游戏可处于不同磁盘，同一工作区的客户端和资源目录仍须在同一 NTFS 分区。

每款游戏使用独立的共享池、下载缓存和校验记录。维护锁按实际客户端及资源路径取得，不同资源目录也不能同时处理同一客户端，互不重叠的游戏可以分别处理。默认不跨游戏建立硬链接，即使两个游戏偶然出现相同的文件内容。程序、登录 SDK、配置、反作弊和运行数据始终独立。

## 程序结构

```text
src/
  HoYoShared.App/
    MainWindow.cs             游戏选择、客户端目录、进度与任务取消
    Theme.xaml                深色界面的配色与控件模板
    WindowAppearance.cs       匹配界面颜色的原生窗口标题栏
    SoftwareUpdates.cs        单次查询 GitHub 正式版本，不下载或安装
    ProgressBuffer.cs         只保留最新进度，限制状态文字长度
    UiProgressSession.cs      定时刷新状态、等待时长及操作结束隔离
    AppOptions.cs             命令行参数校验
    CommandLine.cs            JSON 输出和操作调用
  HoYoShared.Core/
    Games/
      GameCatalog.cs          已知游戏、渠道、官方 ID 与安装规则
      GameDefinition.cs       路径归一化、静态资源规则、语音记录
      ResourceSelection.cs    基础包、删除分类与资源黑名单
    Library.cs                游戏库索引、失效记录清理、工作区归属
    Discovery.cs              官方安装记录、注册表和有限目录识别
    WorkspaceLayout.cs        统一的状态、缓存、暂存和回滚路径
    WorkspaceLease.cs         跨工作区的客户端与资源路径互斥
    Official.cs               官方接口、Sophon 清单和下载
    SophonCategories.cs       按官方分类选择资源与语音
    SdkPackageCache.cs        渠道 SDK 验证、隔离缓存与解压
    CacheMaintenance.cs       保留当前引用、回收已确认过期的缓存
    PreparationSources.cs     暂存与空间估算共用的已验证文件来源
    Engine.cs                 重建、硬链接、暂存、事务与恢复
    StageProgress.cs          多阶段节流反馈、资源准备比例与文件／下载进度
    Storage.cs / Native.cs    原子写入、路径验证、校验缓存和 NTFS
tests/
  HoYoShared.Tests/           离线资源、真实硬链接和事务测试
  HoYoShared.UiTests/         窗口、参数、进度、取消与关闭测试
```

目前适配器是随程序发布的数据和代码，不加载远程插件。新增游戏需要声明官方渠道、可执行文件、数据目录、共享规则及本地资源选择记录；采用不同下载协议时，需要新增下载实现并完成验证。

## 推荐磁盘结构

```text
E:\HoYoShared\
  HoYoShared.exe
  Games\
    Genshin\
      Shared\objects\
      Data\
      Cache\chunks\
      Cache\packages\
      Cache\staging\
      Backups\
    StarRail\
      Shared\、Data\、Cache\、Backups\
    ZenlessZoneZero\ ...
    HonkaiImpact3rd\ ...
    PetitPlanet\ ...
```

这是一套推荐布局。客户端和已有工作区都可以保留原位置，由游戏库记录真实路径；无需为了目录整齐而复制整套游戏或新增目录联接。管理器程序可以位于其他磁盘。

游戏客户端通常保留在各官方启动器的安装目录；上面的 `Games\游戏名` 用于保存工具管理的共享资源和数据。

各游戏的资源目录由游戏库登记。程序不会自动移动客户端或共享资源。

## 配置

`%LOCALAPPDATA%\HoYoShared\library.json` 保存工作区索引和最近保存配置的游戏。识别或保存目录时，会自动移除已删除资源目录的记录；磁盘未连接、目录无法访问或仅缺少配置文件时保留记录。清理与保存共用锁，并在写入前重新读取索引；索引正被其他窗口使用或无法写入时，下次读取再尝试清理。它不保存账号或登录凭据，只接受当前定义的索引字段。

保存时先在索引锁内检查客户端归属并写入索引，再原子保存目录配置；保存失败则回写原索引。首次保存被中断时，最多留下没有配置的索引记录，避免出现已生效却未登记的配置。

每个工作区有自己的 `Data/settings.json`。配置统一使用布局版本 3，以 `game_id` 和 `clients` 数组表达任意数量的渠道，例如：

```json
{
  "game_id": "starrail",
  "clients": [
    { "id": "cn", "directory": "E:\\Program Files\\miHoYo Launcher\\games\\Star Rail Game" },
    { "id": "global", "directory": "E:\\Program Files\\HoYoPlay\\games\\Star Rail Games" }
  ],
  "shared_dir": "E:\\HoYoShared\\Games\\StarRail\\Shared",
  "data_dir": "E:\\HoYoShared\\Games\\StarRail\\Data",
  "cache_dir": "E:\\HoYoShared\\Games\\StarRail\\Cache",
  "backup_dir": "E:\\HoYoShared\\Games\\StarRail\\Backups",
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
4. 根据已验证的可复用文件、实际需要写入的独立副本和缺失下载块检查暂存空间。仅为需要更新的客户端构建暂存目录；本客户端中未变化、无需改写且没有其他硬链接的清单文件可直接链接到暂存目录，减少复制。其他区服和 SDK 缓存中的非共享文件仍独立复制，配置及运行数据保留独立处理。中断后保留归属明确且校验通过的已准备文件，刷新运行数据并移除过期暂存文件。文件、块和渠道 SDK 分别校验；重建文件的完整校验结果写入同一份校验缓存，改名和硬链接后按文件标识、大小与修改时间复用，文件变化后重新读取。语音记录在新工作区中按适配器规则生成。
5. 所有参与客户端准备好后，记录事务并切换目录。失败时恢复原目录，成功后清理本次备份。
6. 仅在同一游戏内对允许共享且大小、MD5 完全相同的资源建立硬链接，保存各客户端的独立版本状态。

各游戏均允许区服版本错峰，只共享内容确实一致的文件。

准备阶段按当前客户端已校验完成的清单文件字节量显示比例和文件数，续用的已准备文件也计入；全部为零字节时按文件数计算。下载块和当前文件的字节进度单独显示，完成下载不会提前增加已校验总量。百分比位于文件路径之前，切换阶段或异常退出时清除准备进度。

缺失文件采用两个文件并行重建，每个文件最多保留四个待读取／写入块，维持总计八个原始块的缓冲上限。资源块滚动读取，已完成的块写入后补充下一块，本地块使用异步随机读取。完整文件仍先落盘、校验再原子发布；共享池发布和目录切换按顺序执行。校验缓存的并发访问与检查点写入使用同一把锁，校验读取本身可并行；失败或取消时先取消并等待其余工作结束，再清理临时文件。

操作开始、目录切换和共享整理前检查游戏与官方启动器进程；长时间写入期间定期复查，发现启动后停止后续修改。同版本重新整理共享也执行检查。进程检查无法代替官方启动器提供的跨程序锁，维护期间仍应关闭游戏和启动器。维护由用户手动执行，无游戏启动、卸载或快捷方式操作，不安装常驻后台服务。

成功维护或清理缓存时，按当前清单保留仍在使用的 SDK、远端清单和校验记录，回收能确认过期的缓存；主动清理还会删除可重新下载的资源块。归属不明的文件保留。损坏的可重建校验及远端清单缓存会重新生成；设置、游戏库索引、已安装清单和事务记录损坏时仍停止处理。

## 元数据职责

- `settings.json`：游戏 ID、客户端列表、资源路径和下载设置。
- `state.json`：最近一次成功维护的版本与共享总量。
- `hashes.json`：按文件标识、大小和修改时间保存已完成的内容校验。
- `transaction.json`：更新期间参与切换的客户端、暂存路径、备份路径和阶段；成功清理后删除。
- `.hoyo-pool.json`、`.hoyo-shared-stage.json`、`.hoyo-sdk-cache.json`：分别确认对象池、暂存客户端和登录组件缓存的归属。

只接受当前格式，字段和路径不一致时停止处理；不加载旧版路径、状态或标记。清理回滚备份前先验证所有参与客户端的归属，避免验证到一半才发现异常。

## 运行范围

窗口首次打开并完成目录识别后，异步检查一次软件版本；底部入口支持手动重试。检查独立于游戏维护，自动检查失败时只更新入口提示，不弹窗或覆盖维护进度。关闭窗口会取消请求。检查仅查询固定仓库的 [最新正式版本接口](https://docs.github.com/en/rest/releases/releases#get-the-latest-release)，采用有时限、有大小上限的匿名请求；版本按数字比较。发布页地址固定，不使用接口返回的外部链接。没有定时轮询、自动下载或后台服务。

资源模型面向 Windows PC 客户端，使用同一 NTFS 分区上的硬链接共享静态文件。各游戏的更新协议和目录规则由对应适配器处理；移动端和云游戏不使用此模型。程序不管理账号或登录凭据。

官方协议线索参考 [Starward](https://github.com/Scighost/Starward) 与 [SophonDownloader](https://github.com/DangoRepo/SophonDownloader)，运行时使用各游戏的官方接口与 CDN。没有复制或分发游戏资源。

工作区操作会比较磁盘上的目录配置，拒绝其他窗口修改后留下的过期设置。
