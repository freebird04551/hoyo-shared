# 命令行

游戏标识：genshin、starrail、zzz、honkai3、petitplanet。可省略 --game，通过资源目录的配置判断游戏；显式指定时必须与配置匹配。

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

## 输出和退出码

每次接受一个操作，成功时退出码为 0，直接输出结果对象。`--output` 可将 JSON 写入指定文件。错误返回非零退出码和 `error` 字段。进度信息通过标准错误流输出。

请把输出放在已有的本地目录中，避开游戏目录、工作区和游戏库目录。输出路径不能经过目录链接，也不能指向硬链接。程序在执行前和写入前都检查路径，使用同目录临时文件原子替换普通结果文件。无法确认工作区或输出路径安全时，错误仅写入标准错误流。

| 操作 | 结果字段 |
| --- | --- |
| `update` | `version`、`shared_files`、`shared_bytes`、`saved_bytes` |
| `check`、`verify` | `clients`、`pending_transaction` |
| `usage` | `files`、`unique_files`、`logical_bytes`、`unique_bytes`、`allocated_bytes`、`allocated_gib` |
| `clear-cache` | `removed_bytes` |

更新结果中的 `version` 在版本不一致时为 `mixed`。检查结果中的客户端包含 `region`、`version`、`manifest_version`、`verified_files` 和 `failed_files`。缺少已安装清单时，清单版本和验证数量为 `null`，失败列表为空。这时尚未完成检查，不能根据空列表认定文件完好。

原先读取 `success` 或历史状态的脚本需要改为判断退出码并读取上述字段。`--root` 指向包含 v4 `settings.json` 的目录。`--detect` 只展示识别结果，不导出工作区内部对象。
