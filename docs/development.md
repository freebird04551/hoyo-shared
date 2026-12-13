# 开发与构建

需要 Windows 10/11 x64 和 .NET 10 SDK（或兼容后续 SDK）。

~~~powershell
dotnet build HoYoShared.slnx -c Release
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
~~~

要与已有发布文件分开保存，使用 `./scripts/build.ps1 -OutputDirectory dist/v0.13.0`。默认输出仍在 `dist`。构建脚本只生成独立 EXE、ZIP 与 SHA256 校验文件，不运行测试。分发包包含运行库，无需另装 .NET。

需要检查改动时，可在本机按需运行：

~~~powershell
dotnet run --project tests/HoYoShared.Tests -c Release
dotnet run --project tests/HoYoShared.UiTests -c Release
~~~

测试使用隔离目录、真实 NTFS 硬链接和模拟网络，覆盖共享策略、游戏隔离、分类资源、渠道组件、事务恢复、网络停滞、取消、复制／清理中断、目录配置变动和界面消息压力。测试不会操作用户真实游戏。

程序结构见 [架构说明](architecture.md)。界面显示用户摘要，命令行直接序列化操作结果；错误堆栈保存在资源目录 Data/logs/hoyo-last-error.log，不在用户界面展示。

测试项目可通过 HOYO_SHARED_PREVIEW 环境变量保存界面截图；生产程序不包含截图演示入口。

常规测试包含真实子进程终止后的恢复验证。管理员终端可执行 `./scripts/Test-LowDisk.ps1`，仅在隔离的小型测试 VHD 中验证真实磁盘已满行为。流程见 [测试与发布](release-acceptance.md)。

GitHub 不运行自动测试，提交、拉取请求和标签推送也不会自动触发工作流。需要发布时，在 Actions 的 Release 工作流中手动选择与程序版本一致的 `v*` 标签并运行；它只校对标签、打包和上传 EXE、ZIP 与 SHA256 校验文件。
