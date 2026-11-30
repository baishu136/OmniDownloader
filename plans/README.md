# Windows performance optimization

Requested 2026-11-29. Baseline: commit `29ab203` **plus the current dirty working tree**, including untracked Windows client/core additions. Preserve all pre-existing work.

| Plan | Priority | Depends on | Status |
| --- | --- | --- | --- |
| [001](001-windows-performance.md) | P1 | none | DONE |
| [002](002-windows-motion.md) | P1 | 001 | DONE |
| [003](003-windows-backdrops.md) | P1 | 002 | DONE |
| [004](004-windows-glass-visual.md) | P1 | 003 | DONE（本机范围；见验证边界） |

2026-11-30 背景材质与启动二次优化完成：Acrylic/Aero 减少表面叠加、320ms 切换和 420ms 重叠入场；58 组实拍最低文字对比度 4.66:1。连续切换 CPU 在 60Hz/240Hz 实测分别降低 30.0%/9.5%，普通 Release 真实下载通过。[本轮结果及未验证项](004-windows-glass-visual-results.md)。独立验收入口仍为 `tools/performance/launch_backdrop.cmd`；安装版和用户数据未替换。

2026-11-30 完成四种背景材质、240ms 切换、280ms 首次入场与异步壁纸采样。Windows 10 的 60Hz/240Hz、深浅色及纯黑、39 项原生检查和真实下载均通过，Windows 11 实机验证按用户要求取消。[材质验收数据及局部回退](003-windows-backdrops-results.md)。入口：`tools/performance/launch_backdrop.cmd`。

动画与渲染优化已完成：[本轮实测与验收](002-windows-motion-results.md)。连续导航压力下 UI 调度 P95 从 111.027ms 降至 52.437ms，CPU 时间降低 19.9%；20 项原生动效检查通过。启动 `tools/performance/launch_motion.cmd` 可打开独立验收配置，正式客户端为 `windows/build/motion-release/OmniDownloader_WinUI.exe`。原发行版继续保留。

Completed and independently reviewed on 2026-11-29. All five findings implemented; 169 backend tests and 53 Core tests passed, repeated production-path benchmarks confirmed improvement, and the normal Release client completed a real local MP4 download with matching SHA-256 and successful full decode. Reviewed changes were hash-guarded back into this working directory; pre-existing user changes and the running distribution were preserved.

See [measured results and final acceptance](001-windows-performance-results.md). Implementation commit: `3c6192aa34eadd6a6dfd21de9e7b823726a948eb` on `codex/windows-performance-20261129-173633` in the isolated worktree; the original branch was not staged or committed. Final executable: `windows/build/perf-release/OmniDownloader_WinUI.exe`. LLMPET entry: **OmniDownloader 性能优化验收版**, using a fresh isolated profile and the updated source core.

All five reviewed findings are authorized for implementation. Deliver only after production-path measurements show improvement, correctness regression checks pass, and the native client actually launches. No publishing or remote push requested.

Execution order: capture isolated baseline → reproducible probes → image cleanup and event coalescing → task reconciliation → background persistence and bounded broadcasting → identical before/after measurements → review and launch check.

Considered and rejected: disabling Mica/animations globally, claiming ItemsRepeater virtualization is broken, forcing garbage collection or trimming working sets. No evidence supports these changes.
