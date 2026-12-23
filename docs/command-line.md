# 命令行

仅传入 `--game` 或 `--root` 会请求打开界面。同一用户会话已有窗口时，程序会唤回该窗口，保留原页面和目录。要独立执行任务，请指定下方的操作命令或 `--detect`。同一工作区仍受操作锁保护。

支持的游戏标识有 `genshin`、`starrail`、`zzz`、`honkai3`、`petitplanet`。指定已配置的 `--root` 时，程序优先使用该目录，可省略 `--game`。如果两者不匹配，包括 `--detect` 在内的所有操作都会报错。未指定目录时，程序优先选择该游戏最近保存且配置可读的工作区。

自动识别输出游戏标识、资源目录、各服目录、现有配置状态及必要提示。

~~~powershell
HoYoShared.exe --game starrail --detect --output detection.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" update
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" check --output check.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" verify --output verify.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" usage --output usage.json
HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" clear-cache
~~~

- update：检查更新并整理共享资源。
- check：按已保存清单检查本地文件，可复用校验缓存。
- verify：重新读取文件并校验内容。
- usage：按真实文件标识去重统计占用。
- clear-cache 清理符合命名规则的下载块和程序可识别的重建缓存。已安装清单齐全时，还会清理过期的 SDK 包、清单缓存和校验记录。更新未完成时无法清理。

更新时会自动检查目录权限、硬链接和可用空间，无需单独执行预检。

命令行 `update` 保持非交互运行，会补齐所有已保存的客户端，包括目标为空或路径已不存在的区服。迁移游戏后请先在界面中重新确认并保存路径。`--detect` 保留已配置的路径，不自动改用迁移候选目录。

从 0.16.1 及更早版本升级后，先在目标工作区成功执行一次 `update`，写入当前渠道的官方文件插件版本和生效后的文件摘要。`check` 和 `verify` 都读取已保存的清单，即使执行完整校验也不会联网刷新插件信息。

## 输出和退出码

`check` 和 `verify` 根据所有已配置区服的结果返回退出码。自 0.16.3 起，客户端版本无法确认或与已保存清单不一致时，即使 `failed_files` 为空也返回 3。脚本应以退出码 0 判断校验通过。其他命令成功返回 0，执行失败返回 1。

| 退出码 | 含义 | 条件 |
|---|---|---|
| 0 | 校验通过 | 所有区服均已校验，文件正常且没有未完成的更新 |
| 1 | 执行失败 | 参数错误、清单损坏、读写失败等，错误 JSON 包含 `error` |
| 2 | 发现异常 | 校验已完成，至少有一个文件缺失或内容不符 |
| 3 | 无法完整校验 | 有未完成的更新、没有可校验的区服、缺少已安装清单，或任一区服的客户端版本与清单版本不一致或无法确认 |

退出码 3 优先于 2，已发现的异常仍列在 `failed_files` 中。0、2、3 的结果 JSON 写入标准输出，进度与执行错误写入标准错误流。`--output` 可将 JSON 写入指定文件。

请把输出放在已有的本地目录中，避开游戏目录、工作区和游戏库目录。输出路径不能经过目录链接，也不能指向硬链接。程序在执行前和写入前都检查路径，使用同目录临时文件原子替换普通结果文件。无法确认工作区或输出路径安全时，错误仅写入标准错误流。

| 操作 | 结果字段 |
| --- | --- |
| `update` | `version`、`shared_files`、`shared_bytes`、`saved_bytes` |
| `check`、`verify` | `clients`、`pending_transaction` |
| `usage` | `files`、`unique_files`、`logical_bytes`、`unique_bytes`、`allocated_bytes`、`allocated_gib` |
| `clear-cache` | `removed_bytes` |

更新结果中的 `version` 在版本不一致时为 `mixed`。检查结果中的客户端包含 `region`、`version`、`manifest_version`、`verified_files` 和 `failed_files`。缺少已安装清单时，清单版本和验证数量为 `null`，失败列表为空。这时尚未完成检查，不能根据空列表认定文件完好。

### 自动化校验示例

以下 PowerShell 脚本等待程序退出并直接传递退出码。

~~~powershell
$ErrorActionPreference = 'Stop'
$root = "D:\HoYoShared\Games\StarRail"
$arguments = '--root "{0}" verify' -f $root
$job = Start-Process .\HoYoShared.exe -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
exit $job.ExitCode
~~~

`--root` 指向包含 v4 `settings.json` 的目录。`--detect` 只展示识别结果，不导出工作区内部对象。
