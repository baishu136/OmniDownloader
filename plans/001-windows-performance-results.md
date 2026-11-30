# Windows performance optimization: measured implementation results

Status: **DONE / independently accepted, 2026-11-29**. All five findings are implemented, measured and transferred into `F:\AGENT\Gemini\下载器`. Existing user changes and the running distribution were preserved. The original branch was not staged, committed or merged.

## 最终交付与独立复核

实现提交为 `3c6192aa34eadd6a6dfd21de9e7b823726a948eb`，位于隔离分支 `codex/windows-performance-20261129-173633`。交付后独立核对了 23 个交付文件、445 个 Release 运行文件和测量数据的 SHA-256；其余 952 个已有文件保持原样。交付记录位于 `.local/performance/transfer-manifest.json`。本报告和计划索引随后由复核者补充验收记录。

以下后台数据来自复核者重新执行的同机、同负载、预热后各 5 次实测中位数，包含真实加密、原子文件替换与最终落盘，且逐次验证持久化后的完整状态：

| 独立复测场景 | 基线 | 优化后 |
| --- | ---: | ---: |
| 空历史，100 条本地入队及落盘 | 640.9659 ms | 8.4151 ms |
| 已有历史，100 条本地入队及落盘 | 6964.9372 ms | 62.2120 ms |
| 已有历史，最大事件循环延迟的中位数 | 116.5002 ms | 6.0797 ms |
| 慢 SSE 连接下删除任务 | 200 ms 内未完成 | 0.1115 ms |

原始结果为 `.local/performance/reviewer-backend-baseline.json` 与 `reviewer-backend-optimized.json`。下文保留执行阶段原始测量，二者相互独立，均确认了提升。

复核者重新运行全部后端测试：**169 项通过**；.NET Core 测试：**53 项通过**。工作目录内的正常 Release（不包含 PerformanceProbe 类型）已再次启动，并使用隔离配置完成真实本地 HTTP MP4 下载：SSE 到达 COMPLETED，成品 12,309 字节，源文件与成品 SHA-256 相同，FFmpeg 完整解码成功。证据为 `.local/performance/canonical-live.json` 与 `canonical-download-smoke.json`。

可运行文件为 `windows/build/perf-release/OmniDownloader_WinUI.exe`。本地启动器已登记 **OmniDownloader 性能优化验收版**（登记返回 `ok: true`），通过 `.venv/Scripts/pythonw.exe tools/performance/launch_isolated.py` 启动正常客户端和更新后的源码核心，使用独立配置与下载目录。本次没有重新冻结便携后端 EXE。所有测试专用客户端、核心和监控进程已清理，原发行版客户端及核心仍在运行；未覆盖 `windows/dist`。用户按 Esc 后已停止界面控制，后续验收只使用程序与接口。

## Isolation and environment

- Original source: `F:\AGENT\Gemini\下载器` (pre-existing changes preserved; only the reviewed optimization delta was applied after hash guards; no reset, staging or commit on the original branch).
- Snapshot: `cd2c5b4a9f2d7e8ccd8c2228abc33ecfd5d8d803`; branch `codex/windows-performance-20261129-173633`.
- Optimized: `F:\AGENT\Gemini\downloader-perf-20261129-173633`.
- Baseline: `F:\AGENT\Gemini\downloader-perf-baseline-20261129-173633`.
- All 963 captured tracked/untracked nonignored files were SHA-256 verified byte-identical in both trees before edits. Manifest: optimized `.local/performance-isolation.json` (also original `.local/performance-isolation.json`). Git newline conversion was detected during the first isolation attempt; exact copies plus command-local `core.autocrlf=false` preserved source bytes before snapshotting.
- Windows 10 build19045, Intel Core i5-12600K (10 cores/16 logical),31.7GiB RAM, Python3.12.11, .NET SDK10.0.115; actual native runtime `8.0.34`. Native probes use Release/win-x64/self-contained configuration on the real WinUI dispatcher.
- Original ignored Deno/FFmpeg runtime binaries were copied SHA-identically into isolated trees to equalize availability. Existing user app PID49952/distribution was untouched. Every process used a fresh state directory and unique port.
- Baseline only adds the same compile-guarded diagnostic file and early App/project instrumentation. Probe SHA-256 identical in both trees: `c4c4178ec280c1066f6c0a8a00869bb550a1798c47f447e84fd2ae7d99891263`.

## Implemented findings

1. Shared cover fetches use inserted Lazy task ownership. Completion publishes the bounded cache and identity-removes the fetch independently of canceled subscribers; faults are observed. Tests exercise cancellation of all waiters, concurrent sharing, replacements, synchronous success and synchronous/asynchronous failure.
2. Per-ID trailing SSE coalescing batches UI work without discarding other tasks' final progress. Hidden windows retain authoritative updates/snapshots; restore works even when the backend is offline. Epochs protect delete/clear/shutdown, snapshots supersede old pending progress and preserve post-request updates/new-task creation order.
3. Task/card indices and unchanged-position reconciliation remove repeated history scans. Copied presentation values skip unchanged formatting while preserving object identity, fresh command data, mutable-task updates, selection/expansion, filtering, collections, language changes and authoritative progress rollback. Recent candidates use an ordered index, including WAITING_FOR_AUTH.
4. Batch/dedup/history stores use ordered coalescing writers with immutable captured snapshots, off-loop serialization/encryption/atomic I/O, durable synchronous callers, failure retention/retry, cancellation-safe flush and awaited graceful shutdown. Dedup reservations stay immediately visible; profile-directory writes retain their destinations.
5. One bounded SSE overflow policy supplies the existing compatible tasks_cleared resync marker and newest payload. Delete/clear do not block on stalled consumers; deleted producers cannot resurrect tasks. Download and retiring batch producers are awaited before final persistence.

## Repeated native measurements

One warmup per measured operation followed by five raw repetitions; medians below. `unchanged` is actual production TasksViewModel snapshot reconciliation; `burst` is200 progress updates; `home` is200 recent-card updates; `statusTransitions` is60 status changes (baseline repeated production singles; optimized the production batch method). These are dispatcher view-model execution times, **not rendered FPS**.

| Groups | Operation | Baseline ms | Optimized ms | Time reduction | Baseline allocated bytes | Optimized allocated bytes |
|---:|---|---:|---:|---:|---:|---:|
| 100 | unchanged | 0.5189 | 0.2078 | 60.0% | 290,408 | 57,648 |
| 100 | burst | 0.5530 | 0.2086 | 62.3% | 166,176 | 153,376 |
| 100 | home | 0.3729 | 0.4627 | -24.1% | 222,048 | 216,032 |
| 100 | statusTransitions | 29.5383 | 0.7969 | 97.3% | 17,479,008 | 393,680 |
| 1000 | unchanged | 2.7385 | 1.7508 | 36.1% | 2,895,304 | 567,344 |
| 1000 | burst | 2.3375 | 0.1985 | 91.5% | 175,840 | 163,040 |
| 1000 | home | 1.2238 | 0.4441 | 63.7% | 224,032 | 225,632 |
| 1000 | statusTransitions | 167.7493 | 1.8618 | 98.9% | 173,360,016 | 1,340,192 |
| 5000 | unchanged | 28.2239 | 8.1586 | 71.1% | 14,429,344 | 2,789,384 |
| 5000 | burst | 13.4335 | 0.4295 | 96.8% | 175,840 | 172,640 |
| 5000 | home | 4.7959 | 0.7266 | 84.8% | 224,032 | 244,832 |
| 5000 | statusTransitions | 1713.5265 | 9.0267 | 99.5% | 863,488,776 | 3,539,352 |

For96 distinct delayed localhost256KiB images with all subscribers canceled before completion, every one of five baseline repetitions retained96 completed fetch tasks/25,165,824bytes; every optimized repetition retained0/0. Optimized cache publication stayed at16,777,216bytes (16MiB);24 simultaneous same-key waiters made exactly one HTTP request in both versions. Median managed bytes after GC: baseline27,680,736; optimized19,992,000. The retained-task count/bytes are the primary memory evidence; this is not an idle resident-memory claim. Image wall times include diagnostic completion settling and are not used for a download-speed claim.

SSE burst1200 events/60IDs: baseline0/60 latest foreground values eventually delivered; optimized60/60. Hidden state transitions plus an actual production REST snapshot caused11,456 baseline card property notifications versus0 optimized. Restore against an unavailable backend converged60/60 in both versions (optimized retained the hidden snapshot). Delete/clear invalidation passed; singleton-collection progress failed baseline and passed optimized. Selection, expansion, collection aggregates, filters, deletion, localization, rollback, in-place mutation and fresh object references passed optimized. Production TasksPage rendered at1083.43×600 logical pixels in both probes; reviewer separately observed the actual normal MainWindow screenshot/UIA with the completed localhost MP4 card.

## Repeated backend measurements

One warmup plus five measured repetitions. Workload:100 synthetic local enqueue operations through production BatchManager/RuleStore, with real DPAPI and atomic replacement; no internet downloads. Populated fixture contains19 prior100-row batches and4900 dedup entries. Setup excluded; **final durable drain included**. High-resolution heartbeat callbacks posted every2ms from a thread measure actual event-loop callback lateness; this avoids Windows loop.time resolution artifacts.

| Fixture | Metric | Baseline ms | Optimized ms |
|---|---|---:|---:|
| empty_history | elapsed_ms | 468.5535 | 9.4834 |
| empty_history | heartbeat_max_lateness_ms | 9.6065 | 0.1446 |
| empty_history | graceful_flush_ms | 0.0023 | 2.1583 |
| populated_history | elapsed_ms | 7044.3659 | 71.2736 |
| populated_history | heartbeat_max_lateness_ms | 112.2303 | 5.9982 |
| populated_history | graceful_flush_ms | 0.0027 | 55.0996 |

Optimized final drain median2.1583ms empty/55.0996ms populated is included in9.4834/71.2736ms total. Baseline202 batch replacements plus100 dedup replacements became one each; timing and decrypted restart/final-state verification, not write counts alone, establish the improvement. Every run verified100 final batch rows and100/5000 dedup records.

Stalled full256-slot SSE listener: baseline delete and clear each failed to complete within200ms (measured timeout medians201.3559/201.2286ms); optimized completed in0.1793/0.1208ms with healthy-listener delivery and retained resync. The baseline times are timeout lower bounds, not completed action latencies.

## Gates and actual client/download verification

- Final executor backend suite:169 passed,8 warnings in33.44s (`.local/backend-tests.log`). The shutdown-producer regression was corrected to actually execute its async scenario and passed both targeted and full reruns.
- Core .NET tests:53 passed (`.local/performance/dotnet-tests.log`). Baseline Core47 passed. Baseline backend initially160 passed/1 failed because ignored Deno was missing; after identical runtime copies, the failing diagnostics case passed its targeted rerun (reviewer evidence).
- Normal Release publish exit0 (`.local/performance/release-publish.log`), executable `windows/build/perf-release/OmniDownloader_WinUI.exe`. PE metadata independently verified PerformanceProbe type absent from normal Release. Probe has an early guarded startup branch before single-instance/autostart/backend/clipboard setup.
- Normal production MainWindow launched against updated isolated source core via the monitored launcher. Fresh profile disables rule/clipboard watching, skips onboarding and uses its own state/download directory. Reviewer inspected legacy autostart entries read-only and confirmed absent before launch. Live metadata: `.local/performance/live.json`.
- Real local HTTP MP4 smoke completed via actual `/api/download` and `/api/events`: PENDING→DOWNLOADING→PROCESSING→COMPLETED. Output12,309bytes, SHA-256 exactly matched source (`5cea119044634939f2d966f8e2ff94cb2bd39b95d40a049e3d2109fe8eef7c04`), and FFmpeg fully decoded the result. Raw `.local/performance/local-download-smoke.json`. No network download throughput claim is made.
- Independent reviewer reruns:169 backend tests passed in35.31s,53 Core tests passed in219ms; normal Release probe exclusion, smoke SHA/SSE/decode and real MainWindow appearance verified. User Escape stopped Computer Use afterward; no further UI automation is used.
- `git -c core.whitespace=cr-at-eol diff --check` passed. One intermediate probe publish failed during an in-progress edit/compile race (Core built before TryApply was added); subsequent stable-source publish/probes and normal publish passed. No failed gate is treated as a pass.

## Exact reproduction commands

From `F:\AGENT\Gemini\downloader-perf-20261129-173633` in PowerShell, with the same ignored runtime binaries present:

```powershell
$perfPython = 'F:\AGENT\Gemini\下载器\.venv\Scripts\python.exe'
& $perfPython -m pytest windows/tests -q
dotnet test windows/winui3/tests/OmniDownloader.WinUI.Tests/OmniDownloader.WinUI.Tests.csproj -c Release -v minimal
& $perfPython tools/performance/backend_benchmark.py --root 'F:\AGENT\Gemini\downloader-perf-baseline-20261129-173633' --output .local/performance/backend-baseline.json
& $perfPython tools/performance/backend_benchmark.py --root 'F:\AGENT\Gemini\downloader-perf-20261129-173633' --output .local/performance/backend-optimized.json
& $perfPython tools/performance/native_probe.py --root 'F:\AGENT\Gemini\downloader-perf-20261129-173633' --label optimized --output .local/performance/native-optimized.json --build
& $perfPython tools/performance/native_probe.py --root 'F:\AGENT\Gemini\downloader-perf-baseline-20261129-173633' --label baseline --output .local/performance/native-baseline.json --prepare-baseline --build
dotnet publish windows/winui3/src/OmniDownloader.WinUI/OmniDownloader.WinUI.csproj -c Release -r win-x64 -p:Platform=x64 -p:PerformanceProbe=false --self-contained true -p:WindowsAppSDKSelfContained=true -o windows/build/perf-release -v minimal
& $perfPython tools/performance/launch_isolated.py --python $perfPython
# In another shell while that monitored launcher/client remain open:
& $perfPython tools/performance/local_download_smoke.py --metadata .local/performance/live.json --output .local/performance/local-download-smoke.json
```

Raw files under `F:\AGENT\Gemini\downloader-perf-20261129-173633\.local\performance`: native-baseline.json, native-optimized.json, backend-baseline.json, backend-optimized.json, local-download-smoke.json; native build logs and normal publish/test logs are adjacent. The native runner fails optimized correctness gates (latest values, hidden work, memory ownership, deduplication, singleton collection and positive rendered dimensions); it intentionally records expected baseline regressions. `--prepare-baseline` installs only identical compile-guarded measurement instrumentation.

## Limits and tradeoffs

- These fixed localhost/synthetic fixtures establish retained-memory, model-reconciliation and persistence/event-loop improvements, not internet throughput, whole-app idle CPU or display FPS. Native workload uses100/1000/5000 single-card groups plus separate collection correctness cases.
-100-card Home progress median increased0.3729→0.4627ms (0.0898ms); at5000 history entries it fell4.7959→0.7266ms. Its5000-history allocation median rose224,032→244,832bytes per200 updates. These small-case/extra-index tradeoffs are disclosed rather than hidden.
- Filesystem caching, tiered JIT, existing user processes and scheduling introduce noise. Same hardware/runtime/compiler/instrumentation and repeated medians constrain comparisons; raw runs remain available.
- Graceful durability is measured; sudden process/OS termination before a scheduled flush is not claimed durable. The launcher monitors its own client and gracefully drains only its own unique core on close/failure, with an existing parent watchdog as crash cleanup.
- Launcher uses the specified original Python environment or resolves root-local venv/sys.executable; this is a tested source-core distribution, not a newly frozen backend binary. Existing distribution and real user state remain untouched.
