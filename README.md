# Genshin Shared · 原神双服资源管理器

用 C# / WPF 编写的 Windows 工具，让原神国服和国际服共用内容相同的静态资源。**国服优先下载，启动前自动检查两服更新。** 无需安装 Python 或 .NET 运行环境。

这是社区工具，与米哈游、HoYoverse 无隶属关系。仓库不包含游戏文件、账号数据或下载凭据。

![程序界面](assets/setup.png)

## 下载与使用

从 [Releases](https://github.com/freebird04551/genshin-shared/releases) 下载 Windows x64 压缩包，解压后运行 `GenshinShared.exe`。当前版本为 **0.2.0-beta.2**。

1. 程序读取官方启动器的本地安装记录，自动识别国服、国际服及已有共享工作目录。旧安装路径为目录联接时，会显示真实目录。
2. 核对路径，点击「使用这些目录」。已有配置直接接续；新配置仅创建管理目录，不会搬动游戏或重写官方安装记录。
3. 退出两服游戏及官方启动器，包括托盘，点击「检查并更新两服」。也可以直接点击「启动国服 / 国际服」：先检查更新，完成后启动游戏。
4. 点击「创建桌面快捷方式」。独立 EXE 会复制到工作目录的 `Manager`，快捷方式指向这个稳定位置，下载目录之后可以移动。

「两服已就绪」表示资源检查完成。通过桌面图标启动时，管理器接着调用 Windows 启动对应游戏；这期间底部显示「正在启动国服 / 国际服」，如出现 Windows 权限提示请确认。启动请求提交后，桌面入口的进度窗口自动关闭。单独检查更新结束时显示「检查完成 · 两服资源已就绪」。

至少需要一服完整安装的客户端。另一服未安装时，程序建议在工作目录中创建对应目录并补齐资源。需要官方启动器识别新客户端时，在官方启动器中选择查找/定位游戏，指向对应客户端目录。

## 自动识别与目录

识别过程只读，不访问账号数据库。按以下线索检查：命令行 `--root`、程序旁已有配置、当前用户记住的配置、HoYoPlay / 米哈游启动器 `gamedata.dat` 安装记录、Windows 安装注册表、固定磁盘上的少量常用目录。不会递归扫描整个磁盘。

已有两服目录共同上级存在 `Data/settings.json` 时，自动沿用该工作目录。新用户优先使用游戏所在分区的 `Games/GenshinShared`；遇到已有未知内容则推荐新的目录名。路径均可手动调整。不同分区的两服需要先通过官方启动器迁移到同一 NTFS 分区，软件不会自动移动整个安装。

推荐布局如下，游戏也可以放在该分区上的其他独立目录：

```text
工作目录/
  Global/             国际服程序、差异资源、运行数据
  CN/                 国服程序、差异资源、运行数据
  Shared/objects/     按内容 MD5 存储的共享资源
  Manager/            固定位置的管理器 EXE
  Data/               配置、官方清单、校验缓存、事务日志
  Cache/chunks/       已校验下载块，失败后可复用
  Cache/staging/      更新暂存目录
  Backups/            目录切换时短暂保留的旧客户端
```

程序可放在任意位置；共享池、两服、缓存和备份需位于同一 NTFS 分区。它们不能相互包含。为保留启动器兼容性，软件不删除现有的安装目录联接，不修改启动器注册信息。

## 共享和更新原理

只对两服官方清单中 **大小、MD5 均一致** 的 `StreamingAssets` 下 `.blk / .pck / .usm / .chroma` 文件创建 NTFS 硬链接。共享池和两个客户端的三个文件名指向同一份数据。程序、配置、反作弊组件和运行数据各自独立。正常读取性能与普通文件相同。

更新使用官方 Sophon 正式版本清单与下载块：

- 两服正式版本一致时才切换，版本错峰时保留旧客户端并报告。
- 优先复用本地校验通过的资源块；其次使用已校验缓存；缺少的公共内容使用国服清单中的真实下载地址和块边界。国际服独有的内容才使用国际服下载源。
- 若两服整个文件相同但块划分不同，使用国服文件的完整块布局。单块复用须同时匹配解压后的 MD5 和大小，不会简单替换 CDN 域名。
- 压缩块、解压块及重建文件分别校验；HTTPS 下载和重定向仅允许官方域名。按批次限制并发与内存。
- 新文件在暂存目录完整构建，两服均准备好后再切换目录；此工具不原地覆盖共享数据。切换中断会通过事务标记恢复旧目录。成功后仅清理本次事务的旧目录及失去引用的共享对象。
- 支持接续旧 Python 工具的 `Data/settings.json`、已安装清单及校验缓存。两版共用同一互斥锁；旧版存在未完成事务时，先用旧版恢复。

自动更新指 **通过本工具或其快捷方式启动游戏前检查并处理更新**，没有常驻后台服务，也不会自动升级管理器自身。网络故障、两服版本未同步或校验失败时会停止并显示原因，不会跳过失败后启动。

官方启动器仍可以定位客户端，但官方更新器可能原地修改硬链接文件，或替换文件导致共享失效。因此日常更新应通过本工具；如果曾直接用官方启动器更新，请退出启动器后用本工具完整校验并检查更新。未来游戏更新尚未发布，不能把测试用例当作对所有未来版本的保证。

## 磁盘占用

资源管理器的「大小」可能按每个文件名重复累加硬链接。「实际磁盘占用」按分区标识和 128 位文件 ID 去重，统计已分配空间，包括配置所指向的两服与整个工作目录。包含缓存、管理器和暂存/备份（如有）。完整校验会重新读取文件；普通检查可复用文件 ID、大小、写入时间一致的校验缓存。

「清理下载缓存」仅删除工具认可的校验块，存在未完成事务时禁止清理；不会删除未知文件和已有其他备份。

## 命令行

```powershell
GenshinShared.exe --detect --output detection.json
GenshinShared.exe --root "D:\Games\Genshin" probe --output official.json
GenshinShared.exe --root "D:\Games\Genshin" check --output check.json
GenshinShared.exe --root "D:\Games\Genshin" verify --output verify.json
GenshinShared.exe --root "D:\Games\Genshin" usage --output usage.json
GenshinShared.exe --root "D:\Games\Genshin" update
GenshinShared.exe --root "D:\Games\Genshin" launch-cn
GenshinShared.exe --root "D:\Games\Genshin" launch-global
```

`probe` 读取两服在线正式清单并缓存元数据，不改变客户端。`check` 按已保存清单检查，`verify` 强制重新计算文件 MD5。控制台自动化建议指定 `--output` 获取 JSON；失败返回非零退出码。

## 从源码构建

Windows 10/11 x64，.NET 10 SDK 或兼容的后续 SDK：

```powershell
dotnet run --project tests/GenshinShared.Tests -c Release
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
```

生成 `dist/GenshinShared.exe`、分发 ZIP 和 SHA256 校验文件。独立发行包自带 .NET，首次运行会解压 WPF 所需运行库到 Windows 用户临时目录；无需管理员服务。EXE 尚未做代码签名。

测试使用临时 NTFS 目录及离线清单，覆盖安装记录解析、路径与 URL 校验、压缩解压、国服源选择、真实硬链接、独立文件、双服事务切换、故障恢复、损坏下载和缓存清理。在线接口另行人工验证。可选的 Windows 构建流程模板位于 `ci/windows.yml`，复制到 `.github/workflows/` 后启用。

## 许可

项目源码与自制图标采用 [MIT](LICENSE)。依赖及运行库见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 和 `licenses/`。欢迎通过 Issues 报告问题；日志、配置和路径可能包含个人目录信息，公开提交前请自行检查。
