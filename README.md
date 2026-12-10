# HoYo Shared · 米游资源管理器

复用米家 Windows 游戏多个区服、渠道之间相同的资源，减少重复磁盘占用。**公共内容优先使用官服下载源，手动执行维护，不常驻后台。**

软件只负责资源共享与更新、文件校验、占用统计和下载缓存清理。游戏通过官方启动器或原有入口启动，启动游戏不会自动运行本工具。

兼容原有 Genshin Shared 工作区。社区工具，与米哈游、HoYoverse 无隶属关系；不包含游戏资源、账号或下载凭据。

![程序界面](assets/setup.png)

## 使用

从 [Releases](https://github.com/freebird04551/hoyo-shared/releases) 下载 Windows x64 压缩包，解压运行 HoYoShared.exe，无需另装 .NET。

1. 选择游戏，核对识别到的客户端和工作目录。
2. 仅填写需要参与维护的客户端目录，点击「使用这些目录」。保存不会搬迁游戏或更改官方启动器记录。
3. 退出游戏与官方启动器，包括托盘，执行「检查并更新」。新工作区至少需要一份完整客户端，其他已配置渠道可补齐差异文件。
4. 需要时使用「本地检查」「完整校验」「实际磁盘占用」「清理下载缓存」。

窗口支持拖动和缩放，已有配置时目录默认折叠。后来安装了新渠道，可点击「重新识别」查看建议路径并保存。不再维护的渠道应清空目录并保存；配置仍指向已删除的客户端时，手动检查更新可能重新补齐它。

新版移除了游戏启动、官方卸载协调和快捷方式管理。旧 launch-cn 等命令不再支持；旧版游戏图标需要改为指向对应游戏程序，或使用官方启动器创建的入口。工具不接管游戏启动和卸载。

## 游戏与验证范围

| 游戏 | 渠道 | 验证范围 |
| --- | --- | --- |
| 原神 | 官服、国际服、B服 | 三服文件检查；官服、国际服曾实测启动，B服登录待验证 |
| 崩坏：星穹铁道 | 官服、国际服、B服 | 官服、国际服文件检查，官方清单与离线事务测试；登录待验证 |
| 绝区零 | 官服、国际服、B服 | 官方分类清单与离线共享测试；待实机验证 |
| 崩坏3 | 官服、国际服、日服、韩服、东南亚服、繁中服 | 官方清单、版本错峰与离线事务测试；待实机验证 |
| 星布谷地 | 官服、国际服 | 已公开 Windows 清单适配、离线测试；待实机验证 |

文件或清单检查不代表实际登录和未来更新均已验证。未完成实机验证的适配器在界面标明。移动端、云游戏和未公开 Windows 资源的客户端不套用此模型。

## 目录与资源共享

每款游戏独立工作区，推荐结构：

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
~~~

游戏和工作区可保留原位置。游戏库索引位于 %LOCALAPPDATA%\HoYoShared\library.json，客户端配置位于工作区 Data/settings.json。不同游戏可使用不同磁盘；同一工作区中的客户端、资源池、缓存及备份须在同一 NTFS 分区，目录不能相互包含。旧配置中的启动器程序路径已不再使用；识别仍会读取官方安装记录以定位游戏目录。

- 只在同一游戏内，对大小、MD5 完全一致且符合规则的静态资源建立硬链接。
- 程序、配置、登录 SDK、反作弊和运行数据独立，不跨游戏共享。
- 优先复用本地与已校验缓存。公共内容使用官服实际下载块布局，独有内容使用对应区服源；B服 SDK 独立校验、缓存。
- 尊重已声明的基础包、删除分类、资源黑名单和所选语音，程序与核心文件不能借这些记录被排除。
- 需要更新时构建暂存目录、校验并记录事务，再切换目录；中断时恢复，成功后清理本次备份与无引用共享对象。
- 新工作区允许版本错峰，只共享确实一致的文件；旧原神布局保留版本同步策略。

官方更新器可能原地修改硬链接文件，或替换文件打断共享。使用官方启动器更新后，请退出启动器，再用本工具校验、检查更新以恢复共享。

已有原神目录、资源池和官方启动器兼容目录联接继续保留，不因精简而搬迁、下载或删除。暂停状态管理和恢复入口已移除；若升级其他工作区时遇到非空旧暂停记录，新版会停止处理，请先用旧版处理记录，避免误补回客户端。

## 进度、取消和占用

首次没有校验缓存时需要读盘计算 MD5。核对显示文件数量、容量和百分比，大文件报告读取进度。已完成结果定期保存，取消后可复用；部分读取的单个文件需重新校验。普通检查复用未变化文件的缓存，完整校验重新读取文件。

界面批量刷新进度，最多保留最近 160 行、48,000 个字符；无新消息时显示等待时长。关闭运行中的窗口会请求取消，安全收尾后自动退出。目录切换／回滚、暂存清理和 SDK 缓存替换须完成当前安全步骤；底层磁盘调用仍可能需要等待。

官方响应正文每次读取最多等待 60 秒，失败最多尝试 4 次；支持取消网络等待。下载显示当前请求的接收量。

资源管理器可能重复累加硬链接大小。「实际磁盘占用」按分区标识和文件 ID 去重，包含客户端、工作区和现存缓存／暂存／备份。缓存清理只删除识别出的已校验下载块，未完成更新时禁止清理，不删除未知文件或其他备份。

## 命令行与构建

游戏标识：genshin、starrail、zzz、honkai3、petitplanet。

~~~powershell
HoYoShared.exe --game starrail --detect --output detection.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" update
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" check --output check.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" verify --output verify.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" usage --output usage.json
HoYoShared.exe --root "D:\Games\HoYoShared\Games\StarRail" clear-cache
~~~

probe 获取在线清单和元数据。每次只接受一个操作；未知、冲突参数报错，失败返回非零退出码。显式指定的游戏必须与工作区匹配。配置与兼容规则见 [架构说明](docs/architecture.md)。

Windows 10/11 x64，.NET 10 SDK 或兼容后续 SDK：

~~~powershell
dotnet build HoYoShared.slnx -c Release
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
~~~

构建脚本执行核心和界面测试，生成独立 EXE、ZIP 和 SHA256 校验文件。测试覆盖真实硬链接、多游戏隔离、分类资源、SDK、事务恢复、网络停滞与取消、复制和清理中断、历史暂停记录及界面压力。离线测试不替代实机验证。独立包自带运行库，首次运行在临时目录解压 WPF 组件；EXE 尚未签名。

源码及自制图标采用 [MIT](LICENSE)。依赖、运行库许可见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 和 licenses/。协议线索参考 [Starward](https://github.com/Scighost/Starward)、[SophonDownloader](https://github.com/DangoRepo/SophonDownloader)，仅使用已验证的官方 HTTPS 接口和 CDN。公开日志前请检查个人路径。
