# Changelog

## 0.17.1

**本项目的原创内容仅限非商业使用。** 详见[非商业使用许可](https://github.com/freebird04551/hoyo-shared/blob/v0.17.1/LICENSE)。第三方内容适用各自的许可条款。

- 独立 EXE 内嵌许可全文，可在「属性 → 详细信息 → 版权」中查看使用限制。
- ZIP 内的程序与独立 EXE 完全一致，许可文件与本版源码标签一致。
- 游戏资源管理功能和配置格式保持不变。

## 0.17.0

**本次重新发布的 EXE 和 ZIP 中的项目原创内容仅限非商业使用。** 详见[非商业使用许可](https://github.com/freebird04551/hoyo-shared/blob/main/LICENSE)。第三方内容适用各自的许可条款。

- 游戏资源改为按块修复，不再备份客户端或旧数据块，无法回退。更新中断后请再次执行「检查并更新」。不迁移旧版更新记录。
- 仅清理校验通过的过期静态资源。更新未完成时可清理下载块，保留续传记录。
- 收起目录后运行日志填满剩余空间，更新摘要不再显示预计节省量。

## 0.16.3

**从 0.12.7 升级请先读这里。游戏可以留在原处，旧版资源目录不能直接沿用。** 0.16.3 使用 v4 工作区，不会转换 0.12.7 的 v3 配置。已使用 v4 且更新完成的用户可沿用原工作区。

### 从 0.12.7 升级到 0.16.3

1. 先保留旧程序、资源目录和备份。关闭游戏及托盘中的启动器。若上次更新中断，请用 **0.12.7 在原工作区**完成「检查并更新」。恢复失败请暂停升级，保留错误信息和事务记录。
2. 完全退出旧程序。下载 Windows x64 独立 EXE 或 ZIP，再下载同批次的 `SHA256SUMS.txt`。用 PowerShell 执行 `Get-FileHash .\HoYoShared.exe -Algorithm SHA256`，下载 ZIP 时将文件名换成 `HoYoShared-v0.16.3-windows-x64.zip`。摘要一致后再运行或解压，确认快捷方式指向新版。
3. 为每款游戏核对区服和现有客户端目录。不维护的区服留空。**资源目录选在游戏所在的同一 NTFS 分区，使用旧工作区之外的新空目录**，然后点「保存目录」。
4. 点击「检查并更新」建立共享并刷新官方插件信息。已有游戏却提示安装时，请取消并核对路径。成功后建议执行「完整校验」。不要让新旧程序交替维护同一客户端，也不要自行删除旧共享池或备份。

使用脚本的用户请先更新 `--root` 和 JSON 解析逻辑。`update` 不弹窗确认安装，直接返回更新结果。`check` 和 `verify` 退出码为 0 表示通过，1 表示执行失败，2 表示发现异常，3 表示无法完整校验。即使 `failed_files` 为空，也要检查退出码。

### 本版改进

- 保存目录后再执行维护。同一 NTFS 分区内迁移客户端时，确认旧目录已移走、区服匹配且恢复已完成后，可重新关联新路径。
- 首次安装到空目录或不存在的目录前会提示确认，继续已有安装时免去重复确认。
- 客户端版本未知或与清单不一致时明确提示校验不完整。检查软件更新时保留恢复提示，提醒用户注意保留的备份，分别显示共享资源大小和预计节省空间。
- 直接读取文件计算摘要前复核文件身份，校验缓存查询限定在当前批次。

## 0.16.2

- Omit the Core PDB path from Release builds to keep the build machine's local directory out of the executable. Earlier builds have the same version number. Check the SHA256 sums for the files you received.
- Apply official file plugins for the selected game and channel. Keep plugin files independent across clients and leave packages that require an installer to the official launcher.
- Save the effective file digests for offline checks. A plugin version change can keep a matching DLL without downloading it again.
- Release the first client file handle before repairing shared links and recheck the target before replacement.
- Finish pending updates with the original executable. Existing v4 workspaces need no migration. Run `update` once after upgrading to refresh plugin metadata.

## 0.16.1

- Reuse the existing window in the same Windows user session. Launching again restores a minimized window and preserves unsaved edits. CLI commands still run independently.
- Accumulate USN changes across batches and discard the entire result if a batch is invalid. Reuse normalized manifest paths during incremental checks.
- Skip local read planning when there are no requested chunks or no indexed sources.
- Keep the v4 workspace layout and recovery formats. Finish pending updates with the original executable before switching versions.

## 0.16.0

- Finish pending updates with the original executable before upgrading. Completed v4 workspaces can be reused without moving game files or clearing the cache.
- Show unfinished updates and affected files in the window. Preserve unsaved directory edits when a game switch is declined and avoid duplicate confirmation prompts.
- Display the full prerelease version. Offer a stable release to a matching release candidate without prompting users who already have the stable version.
- Recheck runtime copies during directory switches and preserve recovery data if a file, its identity or its alternate data streams change.
- Directory transactions now use schema 6 to detect in-place edits to backups. Committed schema 5 transactions still publish verified manifests and retain backups. Workspace configuration remains at v4.
- Recheck client resources before retiring backups and block conflicting ownership when a registered workspace loses its settings during recovery.

## 0.15.0

- Batch shared-object verification, validate resolved paths on read handles and avoid allocation queries for ordinary identity checks.
- Reuse the runtime inventory for staging cleanup, rescan before copying and check remaining disk space on growth.
- Stream installed-manifest comparisons and rebuild identities. Leave historical JSON files untouched.
- Finish any pending update with the original executable before upgrading. Completed v4 workspaces, download checkpoints and patch logs remain usable. Directory transactions now use schema 5.
- Protect personal files during interrupted directory switches. Verify backup file identities and recover installed manifests offline before retiring backups. Committed schema 3 and 4 transactions retain their backups. A nonempty interrupted switch from those versions may require the original executable.
- Stop on unexpected hard links or changed directory ownership. Keep existing release packages intact if a publication path is occupied.
- Prefer the most recently saved valid workspace for the selected game. An explicit configured root takes priority. Detection now rejects a conflicting `--game` just like other commands.
- Breaking CLI change for `check` and `verify`. Exit codes are 0 for a clean result, 1 for an execution error, 2 for file failures and 3 for an incomplete check. Incomplete checks take precedence over file failures. JSON fields are unchanged.
- Use synchronous reads and writes during patch recovery. Keep the existing SSD and HDD scheduling policies.
- Extend offline NTFS benchmarks with filesystem counters, large workloads, alias repair and repeated checks.

## 0.14.0

- Reuse resolved manifest views and signatures within each update. Restrict staging indexes and read plans to blocks still needed by later clients.
- Advance clean scan cursors without rewriting identical snapshots. Skip worker dispatch on verification cache hits and keep full verification independent of cached matches.
- Separate chunk lookup from bounded reconstruction and publication. Wait for cancelled producers to finish before releasing their workspace and memory.
- Share scheduler lanes and memory limits across resource operations. Add opt-in NTFS benchmarks and policy comparisons to the core test runner.
- Continue using 0.13.0 workspaces, recovery records and CLI output unchanged.

## 0.13.0

- **Breaking** — select existing clients again and start with an empty resource directory. Version 4 stores only the game, clients, languages and format version in root-level settings.json. The new library-v4.json is independent of the old index.
- Finish pending updates with their original version. Directory transactions and incremental patch journals now require schema 2. Old workspaces remain on disk.
- Return typed statistics directly from update and both checks. CLI consumers should use the exit code and result fields. Historical state files are no longer read or written.
- Share validated workspaces across discovery, UI and CLI. Protect cache ownership and reject newer database formats before rebuilding.

## 0.12.7

- Keep normal button, input and tab opacity throughout game-page loading while retaining disabled controls and guards against conflicting saves, maintenance and repeated switching.
- Scope the loading appearance to the active tab-discovery task and restore ordinary disabled styling on completion, cancellation or failure; game maintenance keeps its existing busy appearance.
- Cover rendered control pixels, loading opacity, cancellation, completion and rejected concurrent operations locally.

## 0.12.6

- Keep selected game titles gold regardless of keyboard focus.
- Keep the page mounted while switching game tabs and retain its fields and history until installation discovery completes; restore the original selection when discovery is cancelled.
- Coalesce pending size adjustments and fit the window from fixed page content plus minimum log height, avoiding iterative native-window resizing while retaining compact pages and expanding task records.

## 0.12.5

- Build immutable, per-client preparation plans containing file actions and write requirements; compute space totals from those plans and produce new snapshots when shared patches fall back or become verified.
- Give the update transaction sole responsibility for workspace locking, write lifetime, stage ownership, patch application, directory commit and failure recovery.
- Remove transaction dependencies from client preparation and maintenance; explicitly save installed metadata before retiring recovery data and running final maintenance.
- Preserve existing public operations, configuration and journal formats, source priority, reconstruction policies and shared resources; cover plan isolation and metadata-save failures after commit locally.

## 0.12.4

- Separate update coordination, client preparation, resource reconstruction, shared-pool publication, transaction recovery and workspace maintenance behind the existing Engine entry points.
- Record preparation decisions in an explicit update plan; source resolution revalidates files without implicitly changing reconstruction targets.
- Separate settings, atomic JSON storage, path validation and content verification without changing configuration, journals, cache formats, resource locations or existing update policies.

## 0.12.3

- Skip the ready-state content scan when a client's recorded version already differs from the target; keep complete validation during resource reuse, reconstruction and shared patching, and keep normal ready-state checks for matching versions.
- Fall back to reconstruction in the same operation when exclusive source verification rejects a cold-cache patch candidate, without writing that candidate's live bytes.
- Recompute remaining space after fallback and roll back earlier shared patches if reconstruction cannot fit; retain existing whole-file digests, memory limits, journaling and interrupted-update recovery.

## 0.12.2

- Plan shared patches from protected metadata and cached verification only; defer missing whole-source verification to the exclusive update scan.
- Compute small-file digests in sequence and retain parallel original/target hashing for files of at least 8 MiB on multiple cores.
- Adapt retained replacement data to the available-memory policy, up to 128 MiB; reserve payloads, scan scratch and concurrent provider headroom together, falling back without waiting for speculative memory.
- Prefetch only the next eligible file while processing the current one; drain and release all speculative work on cancellation or failure.
- Append checksummed recovery records chained to the durable transaction header instead of rewriting the growing snapshot; preserve backup-before-log-before-live-write ordering, reject corruption and accept incomplete final appends and existing snapshot recovery records.

## 0.12.1

- Prefetch at most 32 MiB of changed payloads with bounded concurrency, then compute the complete original and proposed target MD5 digests during one source scan, alongside durable undo capture.
- Read back every written byte after flushing; retain the original exclusive file object through publication so unchanged ranges and validated output cannot be rewritten between proof and commit.
- Lend protected verification views without reopening the file, while keeping forced verification and independent borrowed-view lifetimes.
- Check NTFS change time before payload capture, preserve the existing large-change path, and retain undo ordering, whole-image digest checks and interrupted-update recovery.

## 0.12.0

- Patch eligible shared files in place when all managed references require the same target content, file size and chunk boundaries are unchanged, and undo plus target writes are smaller than reconstruction.
- Persist checksummed undo ranges before modifying live bytes, retain exclusive write ownership, verify the complete output, and integrate commit or rollback with directory transactions.
- Preserve shared file identities across official, global and Bili clients; prefer CN chunk sources, reuse verified small chunks, and fall back to reconstruction for unknown links, changed layouts, read-only files and differing targets.
- Recover interrupted writes, directory switches and interrupted rollback; preserve recovery data on checksum, ownership or file-identity mismatch.

## 0.11.4

- Overlap bounded input, synchronous decode/checksum and destination stages; network and buffer waits no longer hold CPU decode permits.
- Retain pooled pages until every stage has drained after failure or cancellation, preserve terminal destination errors, and validate partial, empty and concatenated compressed frames.
- Stream per-file SHA256 signatures through reusable JSON writers and compose catalog signatures from those digests instead of allocating complete manifest JSON payloads twice.
- Insert block metadata in prepared batches of up to 64 rows within the existing atomic catalog transaction; retain parameterized names, delta rollback and unchanged-row reuse.
- Preserve per-file signature and cache schema formats; switching catalog composition updates the catalog record without rewriting unchanged block rows.

## 0.11.3

- Update source catalogs per changed, added or removed file in one transaction, retaining untouched block rows and rolling back per-file and catalog signatures together.
- Reuse one transfer deadline controller across reads, avoid completed-read task allocations, and drain response tails through transport-owned scratch; retain caller cancellation, bounded reads and isolation from late transports.
- Skip buffered-write synchronization for offset writes when no buffered data is pending, while retaining mixed-write coordination, durable checkpoints and whole-file verification.
- Rebuild owned previous-format disposable source indexes with per-file signatures; preserve foreign or hardlinked databases and current user settings.
- Cover catalog deltas, rollback and cancellation, timeout reset and late reads, and concurrent mixed-write checkpoint recovery locally.

## 0.11.2

- Coalesce short stream reads into complete 1 MiB destination pages, retaining bounded buffers, per-read cancellation, block digests and terminal write-error handling.
- Reuse one incremental hash context and digest buffer during a resume scan, reset it after every examined block and skip content scanning for newly allocated partial files.
- Cover fragmented responses, truncated and extra output, cancellation while filling a page, destination failures and mixed valid/damaged/empty resume blocks locally.

## 0.11.1

- Compare only previously written streamed ranges during retries, skipping matching bytes while retaining block and whole-file validation.
- Consume completed prefetch work without waiting behind a slow first request, with bounded adjacent-write coalescing and existing byte/request limits.
- Skip unchanged pool, cache and hash-index cleanup only when a checksummed checkpoint, actual directory identities, resource selections and complete NTFS journal coverage agree; fall back to full cleanup otherwise.
- Tune network, decode and disk concurrency by aggregate throughput and slow-operation latency, rolling back ineffective probes and checking whether fewer permits preserve throughput.
- Remove the obsolete whole-block decoder and redundant scan/index state; locally cover retries, cancelled and failed ready work, cleanup invalidation and concurrency feedback.

## 0.11.0

- Plan source reads across target files, merge adjacent ranges up to 1 MiB, and order queued HDD reads by source and offset.
- Stream large blocks through bounded download, decode, checksum and destination pages; share active transfers and preserve buffered sequential writes for small blocks.
- Adapt independent network, decode and physical-disk queues, payload reservations, hot-block cache and file concurrency to measured latency and available memory.
- Persist source-block catalogs and query only needed blocks, retaining physical-source checks and per-block validation.
- Save checksummed scan snapshots and NTFS journal cursors atomically; skip covered unchanged files and verify afresh when coverage is lost, without elevation or a background service.
- Prefer blocks needed again when evicting hot data, adapt durable rebuild checkpoints to throughput, and select unbuffered large-file reads only after a bounded per-volume comparison shows a benefit.
- Retain final file checksums, durable data-before-journal ordering, atomic publication and crash recovery; cover stream ownership, mixed writes, journal invalidation, corruption, cancellation and direct reads locally.

## 0.10.2

- Schedule initial and full verification by physical storage, keeping seek-heavy reads serial and bounding SSD concurrency; drain cancelled or failed scans before releasing read guards.
- Fetch exact verification keys in parameterized batches from guarded files instead of warming unrelated historical rows; preserve first-batch transactions and cache ownership checks.
- Recognize already-correct sharing through verified pool content and current physical file identities, avoiding redundant publication without trusting stale state records.
- Carry read-only memory slices through local block reuse and reconstruction instead of copying each block from a coalesced window. Account shared backing arrays once within the bounded hot cache and retain payloads safely after window eviction.
- Aggregate concurrent verification progress and retain manifest-order results, content checksums, cancellation and source-name replacement protection.

## 0.10.1

- Load verification-index rows according to scan size; keep point lookups lazy and commit first-time schema creation with the first result batch.
- Append checksummed, sequenced resume changes instead of repeatedly serializing the full completion bitmap; compact bounded logs and recover valid prefixes after torn writes. Data still reaches disk before its completion record.
- Retain one read-only handle from whole-file verification through publication, reducing repeated opens while preserving cancellation, writer exclusion and source/target identity checks.
- Cover first-transaction rollback, interrupted and corrupt journals, bounded compaction, hardlink rejection and publication races with isolated local checks.

## 0.10.0

- Resume partially rebuilt files from verified ranges, including after process termination or a lost checkpoint record; keep live clients untouched until complete-file verification and atomic publication.
- Use owned sparse partial storage during reconstruction and publish ordinary files; periodically commit data before resume metadata, and reclaim owned rebuild artifacts after success or explicit cache cleanup.
- Avoid new per-block disk-cache copies, reuse existing checked caches, and estimate only additional target allocation and necessary independent copies.
- Reuse verified blocks in a bounded task cache and durable range index, and merge identical shareable file builds across the task.
- Bound queued payload memory and schedule I/O by physical storage, seek penalty and observed latency.
- Preallocate known-length responses, use a fast buffered path for small blocks and stream larger blocks through bounded Zstandard decoding; preserve official compressed and raw checksums, retries, timeouts and cancellation.
- Store verification results in incremental SQLite transactions using the Windows SQLite engine, with a bounded warm index, corruption recovery and ownership checks; use per-file USN identity when available and fall back without elevation or background services.

## 0.9.18

- Throttle ordinary per-file preparation messages before formatting, retaining cancellation, running-game checks, stage starts and completed totals.
- Reuse bounded temporary buffers when reading compressed cache blocks; decode only the file's actual bytes and return buffers after success, corruption, cancellation or callback failure.
- Keep decoded results independently owned and raw-cache reads unchanged, with no new interface, setting or background process.

## 0.9.17

- Skip interpolation and byte-progress formatting before throttled messages are built; retain forced updates, completed-item counts and final stage messages.
- Plan adjacent local source ranges in batches of up to 256 KiB, share in-flight reads and retain two bounded windows per source; verify every returned block and fall back independently for corrupt or missing ranges.
- Keep smaller official Zstandard blocks compressed in the download cache, reducing cache writes while preserving checked raw-cache reuse, cancellation/resume and cleanup of both representations.
- Avoid redundant position changes during sequential reconstruction writes, allowing the existing output buffer to batch writes; retain durable flushes, whole-file checks and atomic publication.

## 0.9.16

- Start native final-path queries with a small buffer and grow it to the required length, reducing temporary allocations while preserving long paths and native error handling.
- Skip installed-manifest writes only when their complete serialized contents match the existing file; retain same-version changes to downloads, chunks, SDK and resource selections.
- Reuse the existing atomic JSON publication path, preserve durable writes elsewhere, and keep the original manifest on cancellation, read failures or blocked replacement.
- Cover long-path growth, multi-buffer comparisons, unchanged read-only files, failure cleanup and complete no-op updates with isolated regression tests.

## 0.9.15

- Reuse per-task source plans across space estimation and preparation, including normalized-name matches, sharing eligibility, SDK membership and official-server download preference; continue resolving and verifying actual files on every lookup.
- Reuse up to sixteen local source handles with eight offset-based reads at a time, evict idle handles and release them before file publication and directory switching, on cancellation and after standalone reconstruction.
- Cover source changes, newly introduced junctions, concurrent offsets, bounded handle reuse, active-reader cleanup and complete offline client switching with regression tests.

## 0.9.14

- Share in-flight resource-block reads by checksum and size, avoiding duplicate downloads, decompression and cache writes during concurrent reconstruction.
- Keep cancellation independent for each consumer; cancel and drain the underlying request when its last consumer leaves, and release completed or failed requests without retaining a memory cache.
- Batch hash-cache changes with 30-second checkpoints instead of rewriting after every 64 results; retain explicit phase and disposal saves, and skip rewrites for unchanged forced-verification results.
- Cover shared payloads, cancellation, retries, complete reconstruction and checkpoint behavior with isolated regression tests; record process file-write measurements in the release documentation.

## 0.9.13

- Validate manifest relative-path syntax without accessing the temporary directory; retain canonical containment and nested-link checks when resolving actual resource paths.
- Combine file existence, size and physical identity queries for cached verification and cache pruning; preserve allocation accounting, before/after fingerprints, forced checks and cancellation.
- Reject resource links and report permission or invalid-path errors explicitly; cover missing files, hardlinks, junctions and real read-access denial with isolated regression tests.

## 0.9.12

- Show counted progress during update-space estimation, local-resource indexing and shared-resource organization in the existing status area.
- Keep the active stage percentage visible during file and cached-chunk verification; report registered candidate blocks and completed sharing groups with capacity.
- Reuse already loaded metadata and the existing runtime-file traversal for progress totals, without adding another disk scan; account for skipped or missing entries and clear stage state on cancellation.
- Consolidate counted progress reporting with preparation feedback and remove the redundant direct progress callback.

## 0.9.11

- Overlap two reconstructed files with a four-chunk rolling window each, keeping the previous total limit of eight retained raw chunks while overlapping reads, downloads, writes and checksum work.
- Use asynchronous random-access reads for local chunks and throttle repeated process scans during staging; retain forced checks before live directory switching and sharing maintenance.
- Protect concurrent hash-cache updates and checkpoints, and cancel and drain pending work before returning from a failed or cancelled reconstruction.
- Retain resource-block checksums, durable file flushes, whole-file verification and atomic publication; cover bounded concurrency, corrupt chunks, rolling reads and independent cancellation in regression tests.

## 0.9.10

- Show per-client preparation percentage and verified file counts throughout copying, reconstruction, downloads and checksum reads, including already prepared resources on resume.
- Put percentages and byte counts before long paths; distinguish resource-block download progress from completed preparation.
- Keep incomplete preparation below 100%, handle zero-byte resources and clear the preparation context on completion, cancellation or failure.

## 0.9.9

- Reuse completed whole-file reconstruction checks through the existing fingerprint cache after rename and hardlink publication; changed files and forced verification still read the content.
- Link verified, unchanged files from the same client into staging when they have no other hardlinks and will not be rewritten; keep cross-client programs, SDK cache files, configuration and runtime data independent.
- Account for staged file reuse in disk-space estimates and cover cancellation, read-only files, switch failures and real process-crash recovery.
- Remove the obsolete Manager directory reservation and redundant manifest-category accumulation.

## 0.9.8

- Read official launcher installation records with read/write/delete sharing so normal launcher activity does not block discovery.
- Compare consecutive read-only snapshots and briefly retry incomplete or changing records, with cancellation and bounded allocation.
- Reject malformed non-object game records cleanly; cover shared writable handles, concurrent changes, retries and cancellation in regression tests.

## 0.9.7

- Make the outer icon corners transparent, removing the square dark surround while preserving the original rounded tile and linked-square artwork.

## 0.9.6

- Remove the unused scrollbar template and obsolete directory-header decoration left behind by interface simplification.

## 0.9.5

- Keep software update check results in the footer and tooltip without adding them to game task records.
- Move tab spacing inside the template so rounded backgrounds and selection indicators render without clipping.

## 0.9.4

- Keep the directory heading and chevron warm gold regardless of keyboard focus.
- Fit the compact window width to one contiguous action row without wrapping or spreading buttons apart.
- Remove the game-tab focus outline, keeping the selected background and gold underline.
- Remove cloud test workflows and automatic release triggers; keep tests available for local use on demand.
- Make the release workflow manual and limit it to version validation, packaging and publication.

## 0.9.3

- Keep the complete directory card in the page flow instead of cropping it in a separate scrolling area.
- Retain expanding task records in taller windows and use whole-page scrolling on short screens without a visible scrollbar.
- Replace the directory header's full-width keyboard-focus background with a text and chevron accent.

## 0.9.2

- Let task records expand with the window and reclaim unused space when maximized.
- Keep actions and task records visible in short windows; scroll long directory lists independently without a visible scrollbar.
- Hide the task-history scrollbar while retaining mouse-wheel and keyboard scrolling.

## 0.9.0

- Refresh the interface with a HoYoPlay-inspired graphite palette, warm gold accents, rounded controls and selected-tab indicators.
- Unify input, button, expander, scrollbar and tooltip styling; give task records and directory settings clearer hierarchy.
- Match the native title bar to the dark interface while retaining standard dragging, resizing and window controls.
- Preserve all maintenance actions, automatic software checks and configuration behavior; add coverage for the styled expander interaction.

## 0.8.4

- Add compact game portraits before tab names, showing the portrait area without the company-name strip.
- Embed all five icons for offline use and retain readable game names for accessibility.
- Document official icon sources and artwork ownership.

## 0.8.3

- Show installation and manual-directory guidance below setup buttons when no regional client is detected.
- Refresh the regional version row after saving directories, replacing the guidance once clients are configured.

## 0.8.2

- Check for a new software version once after opening the window, without blocking game maintenance or installing a background service.
- Add compact footer controls to check again and visit the fixed GitHub release page; users download and replace the program themselves.
- Keep automatic failures quiet, report manual failures, cancel requests on close and bound request duration and response size.
- Add 34 regression tests for update metadata, numeric version comparison, cancellation, failures and UI behavior.

## 0.8.1

- Remove unnecessary client-object projections in discovery, preflight, recovery validation, disk usage and cache maintenance.
- Reuse ownership-check path collections and transaction paths instead of repeatedly enumerating or allocating them.
- Keep features, sharing rules, configuration format and protection checks unchanged.

## 0.8.0

- Publish the first regular release with resource sharing and updating, local and full verification, disk usage accounting and cache cleanup.
- Document supported games and channels with concise setup and maintenance instructions.
- Remove candidate-release labels and the manual acceptance-status gate; retain automated core, UI, disk-full and release tag checks.

## 0.8.0-rc.7

- Reuse preparation path lookups and the official download catalog instead of rebuilding them for each file or client.
- Avoid redundant client projections, shared-object path resolution and cache-cleanup arrays.
- Inline the single-use runtime-file forwarding helper and remove checks already performed immediately before the same operation.
- Keep the existing interface, maintenance protections and supported actions unchanged.

## 0.8.0-rc.6

- Recheck game and launcher activity at write boundaries and during long preparation and sharing operations, including same-version maintenance.
- Serialize access by actual client and resource paths across workspaces; register the workspace before atomically saving settings and roll back the index if saving fails.
- Estimate required space from reusable files, hardlinks, unique staged copies and missing chunk downloads instead of whole client sizes.
- Resume owned update stages by verifying and reusing prepared files, refreshing runtime data and removing obsolete staged files.
- Rebuild damaged disposable caches; reclaim obsolete owned SDK packages, remote manifests, chunks and hash fingerprints while preserving current and unrecognized files.
- Add 23 isolated regression tests without adding interface actions or background processes.

## 0.8.0-rc.5

- Remove the unused aggregate version from update journals; retain per-client versions in manifests and completion state.
- Use the common workspace layout directly throughout update and recovery code, removing redundant path forwarding helpers.

## 0.8.0-rc.4

- Keep the five resource maintenance actions and automatic directory detection; remove standalone metadata probes and permission-check commands while retaining update preflight internally.
- Remove unused signing plumbing, hidden root overrides and an obsolete default-directory search rule.
- Simplify discovery results and remove unused manifest and transfer fields, redundant UI states and allocations.

## 0.8.0-rc.3

- Remove independent-file recovery commands, implementation and their release gate; keep resource sharing and maintenance focused.
- Simplify uninstall documentation to use official launchers and resource-directory cleanup.

## 0.8.0-rc.2

- Allow verified hardlink and independent-copy replacements of read-only destination names without changing the content or attributes of surviving links.
- Add read-only re-sharing and replacement regression coverage; retain the release-readiness features and acceptance gates from rc.1.
- Packages are unsigned; code signing is optional and is not a stable-release requirement.

## 0.8.0-rc.1

- Check write, hardlink and directory-switch access before requesting downloads; validate incomplete current-format settings and library records without overwriting them.
- Add offline detach-plan and detach maintenance commands to restore independent client files with verified copying, cancellation recovery and read-only metadata preservation; retain the existing compact UI.
- Flush transaction journals before switching clients and add real process-kill recovery coverage across five games, ACL denial tests and isolated NTFS disk-full validation tooling.
- Configure Windows checks and tag releases with pinned actions, version checks and stable-release acceptance gates.
- Publish explicit experimental support and acceptance status, official-launcher hardlink-write behavior, configuration recovery and stop-sharing instructions.

## 0.7.0-preview.4

- Deduplicate installation-folder scans and avoid revalidating already identified clients during discovery; read regional edition hints once per directory.
- Avoid allocating a discarded workspace list before deciding whether index cleanup is needed, while retaining locked re-reads before writes.
- Remove the redundant game-profile alias in SDK caching and correct the library module description.

## 0.7.0-preview.3

- Automatically remove library entries for deleted resource directories when discovering or saving workspaces; retain entries on unavailable disks or when directory access cannot be confirmed.
- Serialize cleanup with workspace saves, re-read the latest index before writing, and defer cleanup when the index is busy or read-only.
- Reset the remembered game when its final workspace is removed, without touching game files or other workspace data.

## 0.7.0-preview.2

- Remove implicit Genshin defaults from download and resource-matching helpers; every call now identifies its game explicitly.
- Remove the configurable hash-cache name and redundant per-workspace marker getters, keeping the current metadata filenames unchanged.
- Inline obsolete single-use wrappers, remove repeated empty-client checks already covered by settings validation, and rename the test-only screenshot environment variable to HOYO_SHARED_PREVIEW.

## 0.7.0-preview.1

- Require one configuration schema for all games: explicit game ID, client list and layout version 3; reject unknown and incomplete settings instead of importing legacy fields.
- Remove legacy profiles, state/transaction/stage names, fingerprint-cache imports and SDK marker fallbacks; use one set of metadata names throughout.
- Validate every committed client marker before removing any rollback backup, and reject malformed recovery item lists or paths before directory operations.
- Add multi-game interrupted-rollback and backup-ownership tests, mixed-version Genshin coverage and restoration of sharing after an externally replaced file.

## 0.6.0-preview.14

- Reduce the default width from 640 to 610 device-independent pixels based on the measured operation-button row, removing excess right-hand space while keeping the standard six buttons on one line.

## 0.6.0-preview.13

- Open the first game tab on normal startup instead of restoring the library's selected game; preserve explicit game/workspace arguments.

## 0.6.0-preview.12

- Shrink as well as grow the window when changing game pages or collapsing/expanding directory settings, while keeping the full log visible when screen space permits.
- Re-measure wrapping after scrollbar changes to avoid excess height or clipped content.
- Remove the duplicate game/configuration heading beneath the game tabs.

## 0.6.0-preview.11

- Replace the game dropdown with named tabs, retaining separate log histories for each game and blocking page switches while a task runs.
- Grow the default window to fit expanded directory settings, operation buttons and the full log; keep the width and cap growth to the available screen height.
- Fit longer client lists when switching games and keep scrolling available on smaller screens.
- Display client versions in catalog order: official, overseas, then Bilibili for three-channel games.

## 0.6.0-preview.10

- Open directory settings expanded on startup and game changes, and preserve their expansion state after saving.

## 0.6.0-preview.9

- Remove the in-window title banner, retain the native Windows title bar and reduce the default window to 640×480 device-independent pixels.
- Place the resource-directory explanation directly beneath its field and client versions beneath the detect/save buttons; align all three rows to the left.
- Tighten typography, spacing and log height while retaining resizable windows and scrolling for longer client lists.

## 0.6.0-preview.8

- Remove the download-source hint from directory setup and use neutral resource-list progress text; keep download-source selection unchanged.

## 0.6.0-preview.7

- Keep live file progress in the status bar and record only task starts, results, cancellations and errors in the desktop log.
- Replace the progress queue with a bounded latest-value buffer, retaining responsive cancellation, waiting feedback and protection against late reports.
- Shorten setup, completion and error messages; retain full exceptions in diagnostic logs and keep command-line progress unchanged.
- Show completed update sharing totals and concise file-check, disk-usage and cache-cleanup results.

## 0.6.0-preview.6

- Use “资源目录” consistently in the desktop setup, status and error messages, README and related documentation; preserve all existing paths and per-game layouts.
- Remove the compatibility banner and its unused presentation metadata; refresh the README screenshot.

## 0.6.0-preview.4

- Default new management directories to `<volume>:\HoYoShared\Games\<Game>` and use the same collision-aware suggestion for discovery and manual folder selection.
- Normalize quoted paths, slash direction and absolute paths consistently for saved directories and command-line roots; reject ambiguous or invalid Windows paths.
- Keep existing workspace locations compatible without automatically moving game resources.

## 0.6.0-preview.3

- Replace development/history-oriented setup text with concise end-user directory and progress messages; keep compatibility limits and file-protection guidance visible.
- Show readable verification, disk-usage and cache-cleanup summaries in the desktop app instead of raw JSON; preserve detailed JSON for command-line users.
- Keep stack traces in local error logs and show actionable network, permission, disk and file-use messages in dialogs, including startup failures.
- Distinguish user cancellation from exhausted network timeouts so failures are not labelled as cancelled tasks.
- Rework the README as a user guide and move command-line, build and upgrade details into dedicated documentation.

## 0.6.0-preview.2

- Remove unused launcher-executable discovery, persisted launcher paths, Genshin-only discovery/result wrappers and test-only policy facades left after game-management removal.
- Use one game-aware client-directory map and one configuration-save API; ignore obsolete launcher metadata in existing files without changing their game paths.
- Share the desktop task lifecycle for discovery, configuration and resource operations, retaining bounded progress, cancellation and automatic close behavior.
- Avoid duplicate configuration validation and directory projection; perform the usage snapshot check under the workspace lock.

## 0.6.0-preview.1

- Focus the application on resource sharing, updates, verification, disk accounting and download-cache cleanup.
- Remove game launch actions and launch commands, official-uninstall integration, shortcut creation/deployment and the background shortcut STA worker.
- Remove pause-state management and recovery UI as well; refuse workspaces with nonempty old pause records instead of silently reinstalling their clients.
- Remove obsolete executable-deployment metadata and replace feature-specific tests with focused resource-maintenance and legacy-state coverage.
- Game entry points no longer run maintenance automatically. Use the official launchers or direct game shortcuts and run HoYo Shared manually when resource maintenance is needed.

## 0.5.0-preview.4

- Move directory discovery/configuration I/O and shortcut installation off the UI thread; use a background STA for Windows shortcut COM work.
- Reuse the bounded UI progress pump for auxiliary operations, display elapsed waiting during silent steps and automatically close after cancellation finishes safely.
- Add byte progress and safe cancellation to native file copies; expose reconstruction, SDK, indexing, sharing, backup cleanup, pool maintenance, usage and cache-cleanup phases.
- Add a 60-second response-body idle-read timeout and bounded retries, with received-byte reporting and cancellation.
- Keep directory switching/rollback and ownership-sensitive cleanup at explicit safe cancellation boundaries; publish completion state only after maintenance finishes.

## 0.5.0-preview.3

- Replace per-file Dispatcher callbacks with a thread-safe bounded progress buffer drained every 200 ms at background priority, keeping UI input responsive during large update bursts.
- Bound displayed logs by stored lines and characters rather than the WPF layout-dependent LineCount, and batch text updates instead of repeatedly forcing layout for each file.
- Flush and close each operation's progress buffer before showing completion or cancellation, so old progress cannot hide the final result.
- Add 30,000-message UI stress, input responsiveness, cancellation and concurrent-reporting regression coverage.

## 0.5.0-preview.2

- Show per-client file counts, checked capacity and percentage during readiness checks and staging-space scans, including within a single large file.
- Hash files in pooled sequential buffers and honor cancellation between reads; apply the same progress to local/full verification.
- Checkpoint completed hash results during long scans and save them on cancellation or failure, so the next run can reuse verified files without trusting a partial hash.

## 0.5.0-preview.1

- Add an official-launcher uninstall entry: persist a client repair pause before opening its validated launcher, then let the user confirm completion or restore management.
- Retain pending/stopped states across restarts, directory rediscovery and desktop launches; reject stale-window updates and stale uninstall confirmations, including when every client has stopped.
- Keep deletion in the official launcher. Preserve client files, junctions, pool and caches; disclose residual directories and leave unrelated clients managed.
- Cover launcher failures, update locks, remaining-client repairs, real hardlink preservation and recovery UI using isolated fixtures without uninstalling real games.

## 0.4.0-preview.2

- Use 官服 consistently in the interface, progress messages and documentation; derive client labels from the channel definition and refresh shortcut descriptions.

## 0.4.0-preview.1

- Rename the application and projects to HoYo Shared and add a multi-game library.
- Add game/channel definitions for Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Honkai Impact 3rd regional clients and Petit Planet's published Windows packages.
- Support arbitrary configured channel counts, isolated game workspaces, independent versions, domestic download preference and legacy Genshin layouts.
- Select complete Sophon resource categories and chapter audio; preserve base-package choices, category deletions and story-resource blacklists.
- Isolate game-specific channel SDK roots and caches; create game-aware shortcuts with the correct icons.
- Decode small Zstandard frames into bounded declared-size buffers, including frames without a content-size header.
- Mark non-Genshin adapters as pending real-client validation; retain existing game directories and avoid background monitoring.

## 0.3.0-beta.3

- Consolidate client launch dispatch, launcher lookup, directory setup and client-count labels.
- Move Windows shortcut creation out of the window class; retain each client's existing icon selection.
- Reject unsaved Bilibili directory changes; keep optional-client suggestions separate from saved startup paths.
- Remove redundant async forwarding and temporary tuples; derive the download user-agent version from the assembly.
- Update general documentation and status messages for all configured clients.

## 0.3.0-beta.2

- Use the Bilibili launcher's channel-badged icon for Bilibili desktop shortcuts instead of the shared base game's icon.
- Report three-client shortcut creation correctly when Bilibili is configured.

## 0.3.0-beta.1

- Add optional Bilibili-client discovery, including standalone HYP records, channel-14 classification and incomplete downloads.
- Use the Bilibili official Sophon manifest and separately verified channel SDK; preserve Bilibili login components and channel configuration independently.
- Extend staging, version checks, sharing, verification, disk accounting and crash recovery to two or three configured clients.
- Add Bilibili launch actions and three-client shortcuts while retaining existing two-client profiles.
- Preserve surviving hard-link attributes when cleaning read-only transaction files.

## 0.2.0-beta.4

- Share operation dispatch between the desktop and command-line entry points; avoid repeated installation discovery.
- Separate startup, window UI, official manifest models/parsing and native Windows file APIs; remove embedded preview/demo and one-off debug entry points.
- Remove obsolete checks against freshly recreated staging directories, reuse metadata-fetch logic and avoid repeated failure-progress logging.
- Validate command-line arguments explicitly and read the package version from the shared project configuration; package known inputs directly without a persistent staging copy.

## 0.2.0-beta.3

- Use a compact default window that fits the available desktop area; allow smaller sizes while keeping standard title-bar controls and resizing.
- Support dragging the header and double-clicking it to maximize or restore; collapse existing installation paths until needed.
- Remove implementation-language and prerelease-version labels from the window and README introduction.

## 0.2.0-beta.2

- Show the current operation stage in the footer, including the wait for Windows to submit a game launch after resource verification finishes.
- Show distinct completion messages for update-only, launch, checks, disk usage and cache cleanup; ignore late progress after completion or cancellation.
- Add WPF UI regression tests for pending launches, completion, cancellation and stale progress, plus launch-request reporting tests.

## 0.2.0-beta.1

- Reimplemented the manager in C# / WPF with a self-contained Windows x64 executable.
- Added read-only discovery from official HYP installation records, registry, saved workspaces and bounded common locations; resolves directory junctions to real paths.
- Added automatic workspace recommendation, collision avoidance and existing-profile adoption.
- Preserved CN-first chunk sourcing, local chunk reuse, content-addressed hardlink pool, staged two-client updates and crash recovery.
- Added local verification, unique disk usage, cache cleanup, stable desktop shortcuts and JSON CLI commands.
- The earlier Python prototype was not published; its installed profile format remains readable.
