# 开发与构建

需要 Windows 10/11 x64 和 .NET 10 SDK（或兼容后续 SDK）。

~~~powershell
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
~~~

脚本先执行 Release 构建（警告视为错误），依次运行核心和界面回归，核对退出码、通过条数和最终汇总。任一环节失败即停止，性能基准和低磁盘专项需单独运行。通过后在独立暂存目录生成自包含的单文件 EXE，核对产品版本、ZIP 文件清单及每个文件的内容、EXE 和 ZIP 的 SHA256。

默认输出到 `dist/v<版本号>`。脚本在同一分区完成校验后，一次性将包含 EXE、ZIP 和 SHA256 校验文件的目录移到目标位置。目标已存在时停止并保留原文件。重复打包请指定尚不存在的目录，例如 `./scripts/build.ps1 -OutputDirectory ("work/build-" + [guid]::NewGuid().ToString("N"))`。分发包包含运行库，无需另装 .NET。

需要检查改动时，可在本机按需运行：

~~~powershell
dotnet run --project tests/HoYoShared.Tests -c Release
dotnet run --project tests/HoYoShared.UiTests -c Release
./tests/Test-Release.ps1  # Release 构建后独立验证发布目录冲突
./tests/Test-SingleInstance.ps1  # PowerShell 7.3+，先关闭已有窗口，再验证并发启动和最小化还原
~~~

测试使用隔离目录、真实 NTFS 硬链接和模拟网络，覆盖共享策略、游戏隔离、分类资源、渠道组件、事务恢复、网络停滞、取消、复制／清理中断、目录配置变动和界面消息压力。测试不会操作用户真实游戏。

程序结构见 [架构说明](architecture.md)。界面显示用户摘要，命令行直接序列化操作结果；错误堆栈保存在资源目录 Data/logs/hoyo-last-error.log，不在用户界面展示。

测试项目可通过 HOYO_SHARED_PREVIEW 环境变量保存界面截图；生产程序不包含截图演示入口。

常规测试包含真实子进程终止后的恢复验证。管理员终端可执行 `./scripts/Test-LowDisk.ps1`，仅在隔离的小型测试 VHD 中验证真实磁盘已满行为。流程见 [测试与发布](release-acceptance.md)。

## 真实游戏验收清单

在仓库根目录用 Python 3 标准库离线复核 r10 格式的验收记录。脚本只读证据目录，不访问清单中记录的游戏路径。将示例目录换成本轮验收目录。

~~~powershell
python -B scripts/compare_acceptance.py work/acceptance-example
python -B -m unittest discover -s tests -p test_compare_acceptance.py
~~~

保留采集时的原始大小。对比 `before-inventory.json` 和 `after-inventory.json` 时，仅当两边均为普通目录且路径、修改时间、属性、文件 ID 和链接数一致，才忽略并统计目录大小差异。普通文件大小仍须一致，遇到重解析点或记录缺失即失败。另核对关键文件与各服运行文件的已存 SHA256，以及启动器记录。退出码 0 表示通过，1 表示差异或证据读取失败。

## 离线性能基准

在 Windows x64 的本地 NTFS 卷上为临时目录留出数 GiB 空间。关闭其他高负载任务，在仓库根目录运行。常规测试不会启动基准。以下示例使用独立的基线源码目录，要求本地 Git 有 `f98f081` 这次提交。该提交在 `11e61ad` 上增加了计量和测试入口。

~~~powershell
$run = "work/trial-" + [guid]::NewGuid().ToString("N")
New-Item -ItemType Directory -Path $run | Out-Null
git archive --format=zip --output="$run/reference.zip" f98f081
Expand-Archive -LiteralPath "$run/reference.zip" -DestinationPath "$run/reference"
# Keep the workload identical for both builds, including the private executable case.
Copy-Item -Path tests/HoYoShared.Tests/Benchmarks/*.cs -Destination "$run/reference/tests/HoYoShared.Tests/Benchmarks" -Force
Copy-Item -LiteralPath src/HoYoShared.Core/Storage/ReadOnlyStream.cs -Destination "$run/reference/tests/HoYoShared.Tests/Benchmarks" -Force
Copy-Item -LiteralPath src/HoYoShared.Core/Scheduling/OperationMetrics.cs -Destination "$run/reference/src/HoYoShared.Core/Scheduling" -Force
Copy-Item -LiteralPath tests/HoYoShared.Tests/TestDirectory.cs,tests/HoYoShared.Tests/FixtureBytes.cs -Destination "$run/reference/tests/HoYoShared.Tests" -Force
dotnet build "$run/reference/tests/HoYoShared.Tests" -c Release
dotnet build HoYoShared.slnx -c Release
$tests = "tests/HoYoShared.Tests/bin/Release/net10.0-windows/HoYoShared.Tests.dll"
$baseline = "$run/reference/$tests"
dotnet $tests --benchmark "$run/paired" daily auto $baseline
dotnet $tests --benchmark "$run/paired" other auto $baseline
dotnet $tests --benchmark "$run/paired" extended auto $baseline
./scripts/Compare-Benchmarks.ps1 -Directory "$run/paired" | Format-Table
~~~

单版可执行 `dotnet $tests --benchmark "$run/single" all`。第二个参数接受 `daily`、`other`、`all`（前两组合并）、`extended` 或用逗号分隔的场景名。第三个参数为正整数或 `auto`，自动模式下日常每版 30 次，`soak` 每版连续检查 100 次，其余 10 次。第四个参数为可选的对照测试 DLL。两版使用独立进程串行运行。为减少短任务的启动偏差，正式采样前每个进程在 `check` 预热 20 次，在 `catalog` 预热 6 次，其余场景预热 1 次。预热照常执行断言，结果不计入样本。准备数据、清理和结果断言不计入操作耗时。每个场景生成同名 CSV 和 JSON，重复使用同一目录和场景会覆盖该场景的文件。

配对测试用固定种子安排先后顺序。每四对中各版先跑两次，后两对调换前两对的顺序，使各版均分每四次执行中的四个位置。尾组先跑次数最多相差一次。第四个参数后加 `candidate-first` 可反转启动、预热和每对执行顺序，结果标签不变。JSON 记录 `seed`、`reverse`、`same_version` 和每进程预热次数 `warmups`，逐次数据中的 `position` 为对内顺序。

### 环境监测与补测

调度进程在场景初始化前和每次正式采样前观察 250 毫秒。系统 CPU 使用率达到 20%、临时目录所在卷忙碌率达到 25% 或可用物理内存低于 1 GiB 时暂停，直到一个观察窗口恢复正常。等待时间不计入操作耗时。每次最多等 60 秒。

工作进程收到请求后正常执行到结束。调度进程每 500 毫秒及请求结束时采样，覆盖本轮准备、执行和断言。`utcMs` 为请求发出时的 Unix 毫秒，`externalCpuPct` 为扣除当前工作进程后的 CPU 使用率峰值估计，`minFreeMiB` 为最低可用内存。卷忙碌率峰值 `diskBusyPct` 达到 25% 时，工作进程返回后额外观察 250 毫秒。`diskAfterPct` 仍达到 25% 则标记磁盘干扰，低于 25% 则记录 `suspectedDisk=1`。后者可能来自基准自身的读写，单凭此标记不排除、不补测。

原始 CSV 和 JSON 保留所有正式尝试。`interference` 各位分别为 CPU 1、磁盘 2、内存 4，可相加。任一侧的 `interference` 非零时整对 `excluded=1`，按原顺序重新采集，`sample` 为唯一尝试序号。单版仅排除受影响的那次。等待超时或连续三次受干扰时停止并返回退出码 2。正式采样阶段会保存已有行，含未配完的一侧。JSON 的 `requested` 和 `accepted` 分别记录目标和有效次数，`summary` 只统计有效行。

比较脚本以全部有效对（`Pairs`）计算中位数、P95 和判定结果。`Suspected` 统计有效对中至少一侧疑似的对数。`FilteredPairs` 和 `Filtered*` 耗时及变化率另行排除这些整对，对应 JSON 的 `without_suspected`。若全部疑似，过滤后的耗时留空，JSON 返回空数组。旧结果没有疑似标记，建议分开分析。

`Excluded` 仅统计已排除的尝试。未完成的批次标为 `Inconclusive`。被排除的完整配对仍检查请求、下载量与许可，未标记的慢样本一律保留。可单独运行 `./tests/Test-Benchmarks.ps1` 验证统计逻辑。

### 指标与场景

`candidate=0` 表示基线，`1` 表示候选版。`ms` 是总耗时，`*Ms` 是阶段耗时。`readBytes` 和 `writeBytes` 为进程逻辑 I/O，`downloadBytes` 为模拟源提供的载荷。`workingSet` 和 `handles` 为开始、结束及间隔约 20 毫秒的采样峰值。`ioPeak` 包含嵌套的调度任务，`queuePeak` 记录单个许可队列的等待峰值，`payloadPeak` 只统计载荷许可。
`nativeOpens` 统计文件和目录的原生打开尝试，包含非缓冲直接读取，不含卷设备探测。与旧报告对比时，需注意旧版未计入直接读取的打开次数。`metadataQueries` 统计已计量的属性、真实路径、身份和分配查询。`directoryScans` 统计 Paths.Files 实际枚举的目录数，`runtimeScans` 统计运行文件遍历轮数，`sqlReads` 统计已计量的 SQLite 读取命令。这些计数只覆盖应用埋点，不能代表系统调用总量。

用 `dotnet $tests --benchmark "$run/install" install,install-alloc 10` 分别测量流式全新安装和整块分配压力。两者使用相同的 1 GiB 资源和校验清单。`install` 直接向管线缓冲区分段生成数据，`install-alloc` 保留每块分配一个 4 MiB 数组的旧负载。比较 Core 版本时，两边都要使用同一版基准，旧版 `install` 的结果不能与新版流式样本混合统计。

用 `dotnet $tests --benchmark "$run/paired" adopt 10 $baseline` 对照首次接管两份已有客户端的开销。每轮使用空校验索引，两服各有 16 个独立的 8 MiB 资源文件，内容相同，版本号落后。重点比较规划阶段 `planMs`、总耗时 `ms` 和实际哈希读取量 `hashBytes`。每轮要求成功共享，且无需下载或重建。测试文件刚写入，可能命中系统文件缓存。

用 `dotnet $tests --benchmark "$run/paired" resume 30 $baseline` 测量双服资源准备完成后取消、再启动续做的开销。中断在计时前注入，每轮都要求无需下载或重建。旧基线复制计量类型仅用于编译，未埋点的新增指标不可比较。比较持久化开销时，两版须包含同样的计量代码。

`planMs` 汇总首次规划的 `transactionMs`、`patchPlanMs`、`runtimeScanMs`、`estimateMs` 和 `spaceCheckMs`。事务内的 `transactionFlushMs` 已包含在 `transactionMs` 中。补丁失败后的重算仍计入 `patchMs`。`flushCount` 和 `flushMs` 统计显式同步刷盘次数和累计等待，`durableJsonBytes` 统计强制刷盘的 JSON 字节，`checkpointWaitMs` 统计重建检查点等待缓冲区和状态锁的时间，`sqlCommits` 统计两个索引显式提交的持久化事务。并行等待可重叠，均不能直接叠加到总耗时。

单独运行完整校验对照可用 `dotnet $tests --benchmark "$run/paired" verify 10 $baseline`。两版测试程序都需支持 `verify`。该场景使用固定的模拟 USN 游标和已有快照，双服各 5,001 个文件，每个 256 字节。每轮均断言没有跳过文件、实际哈希读取 2,560,512 字节且没有下载。它用于观察大量小文件的校验开销，不能代表真实游戏大文件的读取吞吐。

扩展场景需要较长时间及额外的 NTFS 空间。`large` 为双服共 50,000 个共享资源条目，`deltaLarge` 为每服 10,000 个文件变化 1%，`runtime` 在国服另加一万份用户文件，`mixed` 同时使用小块、4 MiB 流式块和本地复用。`broken` 随机拆开 1% 的共享关系，`independent` 拆开一个，均断言修复。`private` 以同内容文件替换独立客户端程序并断言不被链接或改写。`soak` 禁用基准程序在采样前的主动 GC。

比较脚本只读配对结果。复测时可传入多个相同条件的目录，如 `-Directory "$run/paired","$run/repeat"`，相同场景将合并全部有效样本。`Review` 标记样本不足、载荷未释放、额外请求或下载、日常中位耗时增长超过 3%、其他中位耗时增长超过 5%、P95 增长超过 10% 或采样峰值工作集中位数增长超过 5% 的项目。保留慢样本，并结合各阶段耗时查明原因。

建议每块盘独立做同版对照。重点看 P95 时每批至少跑 20 对，10 对的 P95 等于最大值。下例中 `paired`、`aa` 和 `reverse` 必须在同一测试卷、同一负载下采集。

~~~powershell
dotnet $tests --benchmark "$run/aa" install 20 $tests
dotnet $tests --benchmark "$run/reverse" install 20 $tests candidate-first
./scripts/Compare-Benchmarks.ps1 -Directory "$run/aa","$run/reverse"
./scripts/Compare-Benchmarks.ps1 -Directory "$run/paired/install.json" -ControlDirectory "$run/aa","$run/reverse"
~~~

同一 DLL 路径自动识别为 AA，旧数据可显式加 `-SameVersion`。百分比保留方向，AA 判定按较大值除以较小值检查双向偏差。`SecondVsFirstPct` 比较每对后跑和先跑的耗时中位数，超过场景阈值标记 `order`。任一批超限时合并结果保留 `batch`，需复测（Recheck）。版本比较（AB）可用 `-ControlDirectory` 指定独立对照，缺少对应场景或对照未通过时标为 Inconclusive，保留原始差值，不扣除对照偏差。

取消和停滞场景可能在不同的并发请求启动时点中断。若请求数有出入，应同时核对已传输字节和未释放许可，保留每对原始记录。

### 乱序块写入对照

[实测结果和设备识别规则](acceptance/adjacent-writes.md) 按 SSD 结果和模拟寻道结果分别统计。

`dotnet $tests --benchmark "$run/writes" reorder,gap,ram8192 30` 在临时卷上使用真实重建与发布流程。`reorder` 和 `gap` 各重建 8 个文件，每文件 64 个 16 KiB 块，每四块中的第一块分别延迟 1 或 20 毫秒。`ram8192` 使用无延迟的 32 MiB 负载。三组均向内存策略提供 8 GiB 的模拟可用内存。

`seekPenalty` 是乱序场景中目标设备报告的寻道开销，1 表示有，0 表示无，−1 表示未知。`writeOps` 是进程级逻辑写操作次数，包含元数据。比较写入顺序时，请在两版使用相同的新测试入口，旧测试程序缺少乱序负载。可在独立源码副本中仅将 `src/HoYoShared.Core/Resources/RebuildExecutor.cs` 换成 `347c0f3` 的版本，编译后将其测试 DLL 作为第四个参数。

## 发布检查

获准对外发布后，只允许推送 `refs/heads/main` 和本次已核对的单个正式版本标签 `refs/tags/vX.Y.Z`（例如 `refs/tags/v0.16.3`）。显式指定这两个引用，使用 `--no-follow-tags`，不要使用 `--all`、`--tags`、`--follow-tags` 或 `--mirror`。其他分支、候选版标签、`refs/tags/baseline/*`、`refs/archive/*` 和 `refs/codex/*` 均不在发布范围内。

推送范围内的提交历史也会公开。发布前请复核历史文件、提交信息和标签说明，单独检查已冻结的附件。后续提交中的脱敏不会改变旧提交、既有标签或压缩包。

在 Actions 中手动运行 **Release checks**，运行分支选择已包含新工作流的默认分支，`tag` 输入待检查的现有标签（如 `v0.16.3`）。工作流读取默认分支的发布说明，并对标签源码执行 Release 构建和核心、界面回归。提交、拉取请求和标签推送均不会自动触发。打包、验收和草稿核对见[发布流程](release-acceptance.md#发布流程)。
