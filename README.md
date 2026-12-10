# HoYo Shared · 米游资源管理器

管理米家 Windows 游戏的多个区服和渠道客户端，复用相同资源，减少重复磁盘占用。**优先使用官服下载源，启动前检查更新，不常驻后台。**

由 Genshin Shared 扩展而来，保留已有原神共享配置与资源池。社区工具，与米哈游、HoYoverse 无隶属关系；不包含游戏资源、账号数据或下载凭据。

![程序界面](assets/setup.png)

## 游戏与验证状态

| 游戏 | 已登记渠道 | 验证范围 |
| --- | --- | --- |
| 原神 | 官服、国际服、B服 | 三服文件检查；官服、国际服已实测启动，B服登录待验证 |
| 崩坏：星穹铁道 | 官服、国际服、B服 | 官方清单与离线更新、共享测试；待实机验证 |
| 绝区零 | 官服、国际服、B服 | 官方分类清单与离线更新、共享测试；待实机验证 |
| 崩坏3 | 官服、国际服、日服、韩服、东南亚服、繁中服 | 官方清单、区服错峰与离线事务测试；待实机验证 |
| 星布谷地 | 官服、国际服 | 已公开 Windows 清单适配、离线测试；待实机验证 |

清单验证不代表已经实际登录或实测未来更新。新增游戏在界面中明确显示待实机验证。当前范围是官方已公开提供 Windows 资源的游戏，移动端、云游戏和未公开客户端的作品不套用这套资源共享模型。

## 下载与使用

从 [Releases](https://github.com/freebird04551/hoyo-shared/releases) 下载 Windows x64 压缩包，解压并运行 `HoYoShared.exe`，无需另装 .NET。

1. 在游戏列表中选择游戏，查看识别到的客户端与工作区。
2. 核对路径。仅管理填写目录的渠道；留空的渠道不会安装或更新。新工作区至少需要一份完整客户端，其他渠道可补齐。
3. 点击「使用这些目录」保存配置，不会移动游戏或重写官方启动器记录。
4. 退出当前游戏和官方启动器，包括托盘，执行检查更新或对应渠道的启动操作。
5. 「创建桌面快捷方式」使用稳定管理器位置，分别指定游戏、渠道和图标。B服优先使用带角标的启动器图标。

桌面游戏入口先检查对应工作区，提交游戏启动请求后关闭窗口。直接打开管理器可切换游戏、本地检查、完整校验、统计占用和清理已校验下载块。

窗口支持正常拖动和缩放，顶部深色区域也可拖动，双击最大化或还原。已有配置时安装目录默认折叠。后来安装了新渠道，可点击「重新识别」查看建议路径，确认后保存。

## 工作区结构

每款游戏使用独立工作区，推荐布局：

~~~text
HoYoShared/
  Manager/HoYoShared.exe
  Games/
    Genshin/
      CN/
      Global/
      Bili/
      Shared/objects/
      Data/
      Cache/chunks/
      Cache/packages/
      Cache/staging/
      Backups/
    StarRail/...
    ZenlessZoneZero/...
    HonkaiImpact3rd/...
    PetitPlanet/...
~~~

已有游戏和工作区可以保留原位置，由游戏库登记真实路径，不强制搬迁或新增目录联接。不同游戏可位于不同磁盘；同一工作区中的客户端、共享池、缓存和备份须在同一 NTFS 分区，且不能相互包含。

游戏库索引位于 `%LOCALAPPDATA%\HoYoShared\library.json`。每个工作区的 `Data/settings.json` 记录游戏及其客户端数组。对象关系、配置示例与兼容规则见 [架构说明](docs/architecture.md)。

## 共享与更新

- 仅在**同一游戏**内，对官方清单中大小、MD5 一致且符合适配器规则的静态资源创建 NTFS 硬链接。
- 程序、配置、登录 SDK、反作弊和运行数据独立；默认不跨游戏共享资源。读取硬链接不需要后台服务。
- 优先复用本地及校验通过的缓存；公共内容使用官服的实际下载块布局，海外独有内容使用对应区服源。
- 根据官方完整资源分类及已选语音组合清单，包括绝区零章节分类和崩坏3独立资源包。尊重已声明的基础包、删除分类和资源黑名单；不能通过这些记录跳过程序或核心文件。
- B服使用对应游戏自己的清单和渠道 SDK，验证压缩包、内部清单和文件内容，缓存相互隔离。
- 仅为需要更新的客户端构建暂存目录，校验后记录事务并切换。中断时恢复，成功后清理本次备份和失去引用的共享对象。
- 新工作区允许区服版本错峰，各自使用正式版本，只共享内容确实一致的文件。旧原神布局保留原有的版本同步策略。

工作区分别使用独立互斥锁。没有常驻后台监控，不会自动升级管理器自身。网络、清单或校验失败时停止，不跳过错误启动游戏。

官方更新器可能原地修改硬链接文件，或替换文件而打断共享。直接使用官方启动器更新后，应退出启动器，再用管理器校验和检查更新以恢复共享。

## 原神旧版兼容

读取旧版记住的工作目录和 `Data/settings.json`，继续使用现有 `CN`、`Global`、`Bili` 及共享池。软件改名不会自动迁移游戏、重新下载资源或删除官方启动器兼容联接。

旧布局的事务标记、安装清单、校验缓存和互斥锁保持兼容，存在未完成事务时先恢复。原有 `--root ... launch-cn` 等命令仍可使用。新快捷方式额外指定 `--game genshin`。

## 占用与缓存

资源管理器可能按多个文件名重复累加硬链接大小。「实际磁盘占用」按分区标识和 128 位文件 ID 去重，包含所选工作区、客户端和现存缓存／暂存／备份。

普通检查可复用文件 ID、大小和写入时间一致的校验缓存；完整校验重新读取文件。缓存清理仅删除识别出的已校验块，未完成更新时禁止清理，不删除未知文件及其他备份。SDK 缓存用于后续校验和修复。

## 命令行

游戏标识：`genshin`、`starrail`、`zzz`、`honkai3`、`petitplanet`。

~~~powershell
HoYoShared.exe --game starrail --detect --output detection.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" probe --output official.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" check --output check.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" verify --output verify.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" usage --output usage.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" update
HoYoShared.exe --root "D:\Games\Genshin" --game genshin launch-bili
~~~

从工作区配置判断游戏；显式指定 `--game` 时必须匹配。启动命令为 `launch-` 加渠道标识，如 `cn`、`global`、`bili`，崩坏3还提供 `jp`、`kr`、`sea`、`tw`，仅支持已配置渠道。

`probe` 获取在线清单和缓存元数据；`check` 按安装清单检查，`verify` 强制计算 MD5。每次只接受一个操作，未知或冲突参数明确报错。命令行自动化建议使用 `--output` 获取 JSON，失败返回非零退出码。

## 从源码构建

Windows 10/11 x64，.NET 10 SDK 或兼容后续 SDK：

~~~powershell
dotnet build HoYoShared.slnx -c Release
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
~~~

脚本执行核心及界面回归测试，再生成独立 EXE、分发 ZIP 和 SHA256 校验文件。源码分为 App、Core、游戏适配定义与测试。独立包自带运行库，首次运行在用户临时目录解压 WPF 组件，无需管理员后台服务。EXE 尚未签名。

测试覆盖真实 NTFS 硬链接、多游戏隔离、单客户端、版本错峰、官方分类与本地资源选择、渠道 SDK、下载边界、事务恢复，以及界面进度、路径检查和实际 Windows 快捷方式。离线测试不等同于实机游戏测试。

## 许可

源码及自制几何图标采用 [MIT](LICENSE)。依赖、运行库和第三方许可见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `licenses/`。

协议线索参考 [Starward](https://github.com/Scighost/Starward) 和 [SophonDownloader](https://github.com/DangoRepo/SophonDownloader)，运行时仅使用验证过的官方 HTTPS 接口与 CDN，不分发游戏资源。公开反馈日志前请检查个人路径。
