# Windows motion and rendering optimization

Status: DONE. Requested and verified 2026-11-29. Layout, styling, commands, download behavior and all existing unrelated source changes preserved. See [measured results and acceptance](002-windows-motion-results.md).

Baseline: byte-verified copy of 975 current source files in `F:/AGENT/Gemini/downloader-motion-baseline-20261129`; hashes in `.local/motion/snapshot.json`. Previous performance optimizations remain in scope as the starting point, not as new results.

Sequence:
1. Inspect production animation, material, layout and dispatcher paths; build identical diagnostic-only instrumentation for baseline and optimized versions.
2. Capture actual target-window compositor frame timestamps through Windows Graphics Capture, separately from UI handler latency, layout events, CPU/private memory and GPU engine counters. No permanent Rendering listener or artificial continuous render loop. Capture only the owned benchmark window.
3. Centralize semantic timings and decelerating curves; preserve native control templates and their built-in accessible motion. Make custom fade/translation reversal retain current presentation, coalesce nav geometry requests, and honor system animation changes/hidden-window state.
4. Use composition opacity/translation for result panels, collection expansion and transient overlays; preserve native Frame page transitions, final geometry, hit testing and commands. Avoid independent layers on all controls or layout-property animations.
5. Repeat startup/navigation/pane/resize/scroll/overlay/list-state cases with a fixed concurrent-task workload. Test interruptions, unload, reduced motion, no idle render work and final state correctness.
6. Run Core tests, real native regression probes, normal Release publish, unchanged media/backend smoke, and before/after comparisons. Report refresh rate, frame-capture limitations and unverified hardware rates honestly. Preserve the existing running distribution; publish a separate motion build.

Evidence-driven findings so far: PlayFadeIn resets opacity/translation on every trigger; nav pill changes XAML base position before restarting its composition animation and stretches up to 1.42x; nav geometry callbacks are not coalesced; custom animation helpers do not consult UISettings.AnimationsEnabled. Existing native menu/dialog/button templates already provide motion and should be retained.

Completed: measured production-path comparison, 60-second stress per version, 20 native motion checks, 53 Core tests, 169 backend tests, previous native performance regression gates, normal Release publish/start/close and real MP4 download/SSE/SHA-256/full decode. No global Windows setting, existing distribution, running user process or user profile was changed. Isolated launcher registered as OmniDownloader 动画优化验收版.
