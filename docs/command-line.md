# 命令行

在程序目录打开 PowerShell。先用 `--detect` 查看路径，再对已保存的资源目录执行操作。每次只执行一项。

~~~powershell
.\HoYoShared.exe --game starrail --detect
.\HoYoShared.exe --root "D:\HoYoShared\Games\StarRail" check --output "$env:TEMP\check.json"
~~~

**`update` 不弹出安装确认。** 它会补齐所有已配置的区服，包括目录为空或已不存在的区服。迁移游戏后请先在界面核对并保存路径，`--detect` 不会自动改用新位置。

## 选择游戏与目录

- `--game` 支持 `genshin`、`starrail`、`zzz`、`honkai3`、`petitplanet`。
- `--root` 指向含 `settings.json` 的资源目录，可省略 `--game`。两者不匹配时报错。省略目录时优先使用该游戏最近保存且可读的配置。
- 只传游戏或目录会打开或唤回窗口。命令行任务独立运行，同一工作区仍受操作锁保护。

## 命令与结果

| 命令 | 作用 | JSON 字段 |
| --- | --- | --- |
| `--detect` | 识别游戏和目录 | `game_id`、`work_root`、`client_directories`、`existing_profile`、`notes` |
| `update` | 更新、修复并整理共享 | `version`、`shared_files`、`shared_bytes`、`saved_bytes` |
| `check` | 按本地清单检查，可复用校验记录 | `clients`、`pending_transaction` |
| `verify` | 重新读取文件并校验 | 同 `check` |
| `usage` | 按文件身份去重统计占用 | `files`、`unique_files`、`logical_bytes`、`unique_bytes`、`allocated_bytes`、`allocated_gib` |
| `clear-cache` | 清理缓存，更新中断时仅清理下载块 | `removed_bytes` |

各服版本不同时，`version` 为 `mixed`。首次使用请先完成一次 `update`，`check` 和 `verify` 均不联网刷新清单。

`clients` 每项包含 `region`、`version`、`manifest_version`、`verified_files` 和 `failed_files`。缺少清单时，清单版本和校验数量为 `null`。**判断校验通过请看退出码，不能只看失败列表。**

## 输出和退出码

结果 JSON 写入标准输出，进度和错误写入标准错误流。`--output` 另存 JSON，可能覆盖同名文件。请选择已有的本地目录，避开游戏、资源和游戏库目录，不使用目录链接或硬链接。输出路径不安全时只报告错误。

| 退出码 | 含义 |
| --- | --- |
| 0 | 操作成功，或所有区服校验通过 |
| 1 | 执行失败，错误 JSON 含 `error` |
| 2 | 文件缺失或内容不符 |
| 3 | 更新未完成、无可校验区服、缺少清单、版本未知或不匹配 |

只有 `check` 和 `verify` 会返回 2 或 3。两种情况同时出现时返回 3，已发现的异常仍列在 `failed_files` 中。

### 自动化校验示例

在 PowerShell 脚本中等待校验完成并传递退出码。

~~~powershell
$ErrorActionPreference = 'Stop'
$root = "D:\HoYoShared\Games\StarRail"
$arguments = '--root "{0}" verify' -f $root
$job = Start-Process .\HoYoShared.exe -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
exit $job.ExitCode
~~~
