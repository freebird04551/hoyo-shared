# 开发与构建

需要 Windows 10/11 x64 和 .NET 10 SDK（或兼容后续 SDK）。

~~~powershell
dotnet build HoYoShared.slnx -c Release
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
~~~

要与已有发布文件分开保存，使用 `./scripts/build.ps1 -OutputDirectory dist/v0.14.0`。默认输出仍在 `dist`。构建脚本只生成独立 EXE、ZIP 与 SHA256 校验文件，不运行测试。分发包包含运行库，无需另装 .NET。

需要检查改动时，可在本机按需运行：

~~~powershell
dotnet run --project tests/HoYoShared.Tests -c Release
dotnet run --project tests/HoYoShared.UiTests -c Release
~~~

测试使用隔离目录、真实 NTFS 硬链接和模拟网络，覆盖共享策略、游戏隔离、分类资源、渠道组件、事务恢复、网络停滞、取消、复制／清理中断、目录配置变动和界面消息压力。测试不会操作用户真实游戏。

程序结构见 [架构说明](architecture.md)。界面显示用户摘要，命令行直接序列化操作结果；错误堆栈保存在资源目录 Data/logs/hoyo-last-error.log，不在用户界面展示。

测试项目可通过 HOYO_SHARED_PREVIEW 环境变量保存界面截图；生产程序不包含截图演示入口。

常规测试包含真实子进程终止后的恢复验证。管理员终端可执行 `./scripts/Test-LowDisk.ps1`，仅在隔离的小型测试 VHD 中验证真实磁盘已满行为。流程见 [测试与发布](release-acceptance.md)。

## 离线性能基准

在 Windows x64 的本地 NTFS 卷上为临时目录留出数 GiB 空间。关闭其他高负载任务，在仓库根目录运行。常规测试不会启动基准。以下示例使用独立的基线源码目录，要求本地 Git 有 `5244ee5` 这次提交。该提交在 `5e512a8` 上增加了计量和测试入口。

~~~powershell
$run = "work/trial-" + [guid]::NewGuid().ToString("N")
New-Item -ItemType Directory -Path $run | Out-Null
git archive --format=zip --output="$run/reference.zip" 5244ee5
Expand-Archive -LiteralPath "$run/reference.zip" -DestinationPath "$run/reference"
dotnet build "$run/reference/tests/HoYoShared.Tests" -c Release
dotnet build HoYoShared.slnx -c Release
$tests = "tests/HoYoShared.Tests/bin/Release/net10.0-windows/HoYoShared.Tests.dll"
$baseline = "$run/reference/$tests"
dotnet $tests --benchmark "$run/paired" daily auto $baseline
dotnet $tests --benchmark "$run/paired" delta10,install,patch,three,six,ram512,ram2048,ram8192,catalog,kill auto $baseline
dotnet $tests --benchmark "$run/recovery" cancel,stall 10
dotnet $tests --benchmark "$run/policies" policies
./scripts/Compare-Benchmarks.ps1 -Directory "$run/paired" | Format-Table
~~~

单版可执行 `dotnet $tests --benchmark "$run/single" all`。第二个参数接受 `daily`、`other`、`all` 或用逗号分隔的场景名。第三个参数为正整数或 `auto`，自动模式下日常每版 30 次，其余 10 次。第四个参数为可选的对照测试 DLL。每版独立进程各预热一次，随后每对样本反转执行顺序。两版串行运行，准备数据、清理、结果断言不计入操作耗时。每个场景生成同名 CSV 和 JSON，重复使用同一目录和场景会覆盖该场景的文件。

`candidate=0` 表示基线，`1` 表示候选版。`ms` 是总耗时，`*Ms` 是阶段耗时。`readBytes` 和 `writeBytes` 为进程逻辑 I/O，`downloadBytes` 为模拟源提供的载荷。`workingSet` 和 `handles` 为开始、结束及间隔约 20 毫秒的采样峰值。`ioPeak` 包含嵌套的调度任务，`queuePeak` 记录单个许可队列的等待峰值，`payloadPeak` 只统计载荷许可。`policies` 单独输出策略对照 CSV，其中模拟时间只描述输入轨迹。

比较脚本只读配对结果。复测时可传入多个相同条件的目录，如 `-Directory "$run/paired","$run/repeat"`，相同场景将合并全部有效样本。`Review` 标记样本不足、载荷未释放、额外请求或下载、日常中位耗时增长超过 3%、其他中位耗时增长超过 5%、P95 增长超过 10% 或采样峰值工作集中位数增长超过 5% 的项目。保留慢样本，并结合各阶段耗时查明原因。

基线在取消或停滞时可能违反载荷释放断言。上述示例单独验证新版这两项，若要复现基线失败，可在新的输出目录分别运行 `stall 10 $baseline` 和 `cancel 10 $baseline`。发生异常时检查首个工作进程报错，不把失败样本计入性能统计。

### 乱序块写入对照

[实测结果和设备识别规则](acceptance/adjacent-writes.md) 按 SSD 结果和模拟寻道结果分别统计。

`dotnet $tests --benchmark "$run/writes" reorder,gap,ram8192 30` 在临时卷上使用真实重建与发布流程。`reorder` 和 `gap` 各重建 8 个文件，每文件 64 个 16 KiB 块，每四块中的第一块分别延迟 1 或 20 毫秒。`ram8192` 使用无延迟的 32 MiB 负载。三组均向内存策略提供 8 GiB 的模拟可用内存。

`seekPenalty` 是乱序场景中目标设备报告的寻道开销，1 表示有，0 表示无，−1 表示未知。`writeOps` 是进程级逻辑写操作次数，包含元数据。`policies` 仅保留并发反馈与热缓存对照。比较写入顺序时，请在两版使用相同的新测试入口，旧测试程序缺少乱序负载。可在独立源码副本中仅将 `src/HoYoShared.Core/Resources/RebuildExecutor.cs` 换成 `347c0f3` 的版本，编译后将其测试 DLL 作为第四个参数。

GitHub 不运行自动测试，提交、拉取请求和标签推送也不会自动触发工作流。需要发布时，在 Actions 的 Release 工作流中手动选择与程序版本一致的 `v*` 标签并运行；它只校对标签、打包和上传 EXE、ZIP 与 SHA256 校验文件。
