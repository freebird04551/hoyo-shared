# 开发与构建

在 Windows 10/11 x64 上安装支持项目目标框架的 .NET SDK。程序版本和目标框架见根目录 `Directory.Build.props`。以下命令均在仓库根目录的 PowerShell 中运行。

## 构建与测试

~~~powershell
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
~~~

脚本按 Release 配置编译，警告视为错误。核心和界面回归通过后，生成自包含 EXE、ZIP 和 `SHA256SUMS.txt`，核对产品版本、包内文件及摘要。

默认输出到 `dist/v<版本号>`，已有目录不会被覆盖。重复打包可指定新目录。

~~~powershell
./scripts/build.ps1 -OutputDirectory ("work/build-" + [guid]::NewGuid().ToString("N"))
~~~

按需单独运行测试。后两项需先完成 Release 构建。

~~~powershell
dotnet run --project tests/HoYoShared.Tests -c Release
dotnet run --project tests/HoYoShared.UiTests -c Release
./tests/Test-Release.ps1         # 验证输出目录冲突
./tests/Test-SingleInstance.ps1  # 需 PowerShell 7.3+，先关闭已有窗口
~~~

常规回归使用隔离目录、NTFS 硬链接和模拟网络。低空间、真实游戏和发布验收见[测试与发布](release-acceptance.md)。

## 离线性能基准

在本地 NTFS 卷预留数 GiB 空间，关闭其他高负载任务。两版使用相同的场景、数据和计量方式。在同一 PowerShell 会话中先保存基线，再修改代码、构建候选版。

~~~powershell
$run = "work/trial-" + [guid]::NewGuid().ToString("N")
dotnet build tests/HoYoShared.Tests -c Release -o "$run/reference"
$baseline = "$run/reference/HoYoShared.Tests.dll"

# 修改代码后继续
dotnet build HoYoShared.slnx -c Release
$tests = dotnet msbuild tests/HoYoShared.Tests -p:Configuration=Release -getProperty:TargetPath
dotnet $tests --benchmark "$run/paired" daily auto $baseline
./scripts/Compare-Benchmarks.ps1 -Directory "$run/paired" | Format-Table
~~~

`daily` 可换为 `other`、`all`（前两组合并）、`extended` 或逗号分隔的场景名。省略 `$baseline` 可测单版。每个场景输出 CSV 和 JSON，重复使用同一目录会覆盖同名结果。

- `auto` 每版执行日常场景 30 次、`soak` 100 次、其余 10 次，也可指定次数。`check` 预热 20 次、`catalog` 6 次、其余 1 次。准备、预热和断言不计入耗时。
- 配对测试在独立进程中串行运行，按固定种子平衡先后顺序。追加 `candidate-first` 可反转顺序。
- 界面基准用 `dotnet run --project tests/HoYoShared.UiTests -c Release -- --benchmark-pages`，测量窗口就绪、切换游戏和硬链接统计，预热后取中位数。

### 常用场景

| 场景 | 重点检查 |
| --- | --- |
| `install`、`install-alloc` | 比较流式安装和每块分配数组的内存开销 |
| `adopt`、`resume` | 首次接管已有客户端，或准备完成后中断恢复，均无需重新下载或重建 |
| `partial` | 模拟写入 32 MiB 块中的 12 MiB 后终止进程，恢复时只请求一次剩余的 20 MiB |
| `six-large` | 六服共用的 256 MiB 资源只下载一份，主程序保持独立 |
| `verify`、`verify-linked`、`delta-linked` | 完整读取、硬链接复用和单块增量更新 |
| `broken`、`independent`、`private` | 修复断开的共享关系，保护独立文件 |
| `reorder`、`gap`、`ram8192` | 比较乱序写入和连续写入，按设备寻道特性分别统计 |

完整场景见 `tests/HoYoShared.Tests/Benchmarks/Benchmark.cs`。

### 如何读结果

| 指标 | 含义 |
| --- | --- |
| `candidate`、`ms`、`*Ms` | 0 为基线，1 为候选版。总耗时与阶段耗时分开看，并行阶段不可直接相加 |
| `readBytes`、`writeBytes`、`downloadBytes` | 进程逻辑读写量、模拟源传输量 |
| `hashBytes`、`aliasBytes`、`provenGroups` | 实际哈希读取量、复用摘要的字节数、直接确认的共享组数 |
| `workingSet`、`handles`、`payloadPeak` | 工作集和句柄的采样峰值、载荷许可峰值 |
| `diskPeakBytes`、`diskNetBytes`、`diskTemporaryBytes` | 分区最大占用增量、最终净增长、临时占用估算。`partial` 从恢复开始计量 |

比较脚本保留慢样本，以全部有效对计算中位数和 P95。任一侧确认有环境干扰时，整对标记为 `excluded` 并补测。仅标记 `suspectedDisk` 的样本仍参与判定，`Filtered*` 指标供对照。超时或连续三次受干扰时停止，退出码为 2。

出现 `Review` 时，检查样本数、未释放的许可、额外请求、下载量、耗时和内存变化。取消或停滞时请求数可能波动，需同时核对传输量。判定阈值见 `scripts/Compare-Benchmarks.ps1`，统计逻辑可用 `./tests/Test-Benchmarks.ps1` 验证。

### 同版对照

在同一块盘用相同 DLL 正反各跑一批，排查执行顺序的影响。比较 P95 时建议每批至少 20 对。

~~~powershell
dotnet $tests --benchmark "$run/paired" install 20 $baseline
dotnet $tests --benchmark "$run/aa" install 20 $tests
dotnet $tests --benchmark "$run/reverse" install 20 $tests candidate-first
./scripts/Compare-Benchmarks.ps1 -Directory "$run/aa","$run/reverse"
./scripts/Compare-Benchmarks.ps1 -Directory "$run/paired/install.json" -ControlDirectory "$run/aa","$run/reverse"
~~~

`Recheck` 表示同版结果需复测。批次不完整或指定的对照缺失、未通过时，结果为 `Inconclusive`。

## 发布检查

发布授权、标签核对、GitHub Actions 和草稿复核统一见[发布流程](release-acceptance.md#发布流程)。
