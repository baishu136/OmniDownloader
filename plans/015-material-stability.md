# Windows material stability and visual refinement

Baseline: local main and origin/main both `13c85802a8e1b9c4fdccc54b89e986e6fd208500`; worktree was clean before diagnostic instrumentation. Do not revert historical valid work. Scope: Windows client, its tests/tools and this report. No version bump, tag or Release. Final tested ordinary Release must replace the actual local client after a safe backup.

## Phases

- [x] Check remote/worktree and preserve a separate baseline source/build.
- [x] Reproduce failure paths in the actual isolated WinUI client before fixes.
- [x] Stabilize window-local backdrop lifecycle and pass the original reproduction.
- [x] Identify and fix abnormal white frames, including half-tone edge-band removal.
- [x] Improve Aero readability and theme-aware low-contrast halftone.
- [x] Refine interruptible material transition and shared-element splash.
- [x] Run real UI/functional regression, visual evidence and comparable resource workloads.
- [x] Publish a normal Release, verify shader/dependencies/probe exclusion, back up and replace local installation.
- [x] Review source/security scope and commit logical units; final remote synchronization result is recorded in the delivery reply.

## Reproduction before fixes

The existing implementation passed 110 settled material switches and a deterministic 160-request dual-window random workload. This does **not** reproduce a spontaneous failure on every cycle.

Real WinUI fault fixtures then reproduced all three recovery failures without changing implementation code:

1. Clear the attached controller target's actual `SystemBackdrop` brush, then reapply the same selected material. The fixture confirms the target is empty. The applied-state cache returns early based only on material/theme keys; the actual target remains empty.
2. Disable the actual HWND's native Aero policy, then reapply Aero. The same cache hit prevents native-state repair.
3. Report one transient initialization exception, select Solid, then reselect Aero. `GlassEnvironment.Failed` sets a process-wide `_failure`, and `FallbackReason` treats it as permanent capability failure. The window remains Solid until restart.

Evidence: private `windows015/baseline-stability.json` and its run log. The probe is compiled only with `PERFORMANCE_PROBE`; normal Release contains no fault injection. Additional visual-border root causes remain to be measured, not assumed from the historical margin comments.

## Environment limits

Available host is Windows 10 22H2 / build 19045. Windows 11, physical multi-monitor and other unavailable environments must be reported as unverified. The skill helper bootstrap is absent; investigation uses repository tools and actual client evidence rather than relying on skill telemetry.

The same live reproduction now passes all seven controller/native-policy checks. A second real fixture temporarily removed the isolated shader bytecode, restored it and reselected the material: the baseline remained permanently faulted, while the fix recovered an opaque frame and removed the failed host on exit. Four half-tone recovery checks pass, including a simulated device notification that rebuilds shared resource ownership. This notification is not a physical GPU-reset test. The 76 existing unit tests pass, and a normal non-probe Release builds.

## White-frame investigation and fix

On the real Windows 10 client, half-tone/light to Aero/dark followed by opening the mini window reproducibly left a roughly ten-physical-pixel white frame. The frame also appeared without the observer's WGC session, so it was not the system capture indicator. Zero/full/one-pixel DWM margins, NC rendering policy, Presenter flags, native style removal, transparent black instead of transparent white, and alternate Accent flags did not remove the existing frame. A diagnostic-only clear of the HWND client GDI backing alpha removed it immediately, without changing geometry, the target brush, DWM policy or native blur.

The production anti-flicker guard now restores that legacy client backing alpha after default Win10 NC paint/activation handling, only for HWNDs already using transparent composition. This repairs the opaque native backing rather than covering or clipping the window. The Aero policy remains state 3, flags/tint/animation 0; shadow and original native blur remain visible. Normal material rendering is unchanged. The real active/inactive, dual-window, maximized/restored matrix completed for Aero/half-tone in both themes (20 controlled-scene photographs). Aero photographs show no wide white outline.

Removed the half-tone process ring, its second input sample, corner/edge-distance and stage mixing parameters. Window decoration is a neutral single physical pixel on Win10, removed when maximized and reduced when inactive; Win11 retains its native border. Optical card/divider outlines and their composition gradient resources were removed. Full theme-aware half-tone visual acceptance follows in the next phase.

## Material visuals and window-local resources

Aero retains the zero-tint native Ghost policy and a zero-alpha root, with neutral local surfaces: navigation/main/title 70% dark or 65% light, cards 48%, inputs approximately 82%, elevated menus/dialogs 98%. The navigation/main masks exceed the proposed starting range because the actual white/black-background text checks require stronger local protection. Real paired glyph/background photographs measured a normal-text minimum of 5.4:1 in dark mode and 5.1:1 in light mode across tasks, recycled rows, home, batch, rules, settings and black/white backgrounds. Disabled native ink is separately excluded by the existing measurement method; these figures are not a blanket claim covering every state and popup.

Card/control/menu palette dictionaries are now owned by each window. Lookups can return inherited native resources: only keys actually owned by the dictionary may be mutated. Restoring borrowed resources caused a real WinUI exception during development and was corrected before acceptance. Custom palette fallback slots both describe the owning window's current theme, preventing native template fallback from taking dark controls on a light window. Default, Solid and Frosted retain their prior surface/controller parameters. Full cross-material/default equivalence and popup regression remain part of final acceptance.

Half-tone geometry is centralized in `HalftoneRenderProfile`: pitch 16.5 DIP, maximum diameter 11.5 DIP (69.7% of pitch), minimum zero, source-luma darkness exponent .75, AA .8 physical pixel inside the radius. Light paper/dots: F5 / B8..E5 with 15% white mixing; dark: 20 / 29..50 with 25% dark-paper mixing. Content/cards use 85% theme plates. Output is always equal-channel RGB with alpha 1; pending/fault/permission-denied cases keep the opaque theme root. No forced-light theme or color-size inversion remains.

Actual GPU grayscale/color-gradient acceptance passed 38 checks. At 175% DPI the measured maximum dot width was 20 px, pitch 29 px and minimum gap 9 px; light/dark binary geometry mismatch was below 0.1%. Pure white retired dots; black retained gaps instead of full coverage. Measured final paper levels were 246 (light, after GPU mask rounding) and 32 (dark). Both real full-window images show distinct themes, subtle separated dots and no conversion band. Both Aero cases had zero desktop capture streams. The 78 unit tests pass. After the visual integration, the 110-switch/160-request dual-window workload and the seven original recovery/cleanup assertions pass again.

## Startup and transition lifecycle

The existing interruptible 320 ms backdrop bridge is retained, including current-presentation animation replacement, version-guarded callbacks and compositor-commit handover. No native blur-radius interpolation or additional capture is introduced.

Startup now uses the same HWND with background-only native first-frame covers, a 160 ms .8-to-1 icon entry and a 300 ms shared-element flight to the actual 20-DIP title icon. The optional hold is skipped because layout is ready beneath the cover. Background/content reveal takes 240 ms, shell scale .97-to-1, navigation offset 6 DIP and body offset 12 DIP with 25 ms region staggering. Only major regions are animated, using the existing fast-to-slow Motion easing. The prior smoothstep exit helper/250 ms hold is no longer used.

Actual ordinary `App.OnLaunched` activation was recorded, without the benchmark's activation delay, for all five materials in both themes. These are trace-enabled Release recordings, not yet the final probe-free artifact. All ten initial-theme, one-entry, real-title-target, target-ready and no-crash checks pass. Observed icon-entry-to-finish time is 518–540 ms, including compositor completion scheduling; this is animation elapsed time, not application startup latency or render FPS. Frame timestamps and recording encoding FPS are never treated as real UI frame rate.

An initial recording exposed a parent-scale coordinate error; target calculation now resolves the title icon relative to the shell and translates from its invariant center. The last pre-handoff and post-handoff photographed icon boxes differ by about 1–2 physical pixels, including the remaining natural motion. No second logo or native logo-to-entry jump remains.

Real HWND move, resize, minimize/restore and close interruptions pass with no new crash log and no replay on restore. A real temporary Windows client-area-animation disable was tested; no splash starts, and the exact previous setting was restored and read back. The test uses the documented [SystemParametersInfo API](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-systemparametersinfoa), without persisting the temporary setting. Resize/DPI changes, hiding, close and motion preference changes cancel the temporary visuals and subscriptions.

The 78 unit tests pass after the animation changes. A tray-menu click missed during one recording teardown; the client remained responsive and closed normally after cancelling the native menu. The isolated recording fixture now uses its explicit exit-on-close preference and owned HWND close message, rather than a foreground-sensitive tray click. No client deadlock was inferred from that test-tool failure. Full ordinary-build regression and resource comparisons remain below.

## Acceptance follow-up: closed-scene fault status

A further real missing-shader fixture kept the main half-tone effect healthy while only the newly opened mini failed. The healthy main retained its frame, but the closed mini's failure remained in the aggregate settings description until GC. The same stale status survived leaving a failed scene for Solid. Both assertions failed before the follow-up fix. Scene disable/close now clears its own failure before detaching and notifies the existing status event; no retry, controller recreation or render loop was added. All eight recovery checks now pass, including the healthy main surviving the mini fault. This was a stale fault-status bug, not a newly reproduced loss of the healthy main material.

## Immediate opaque half-tone handover

The real switch trace exposed an 80 ms legacy native-bridge interval after a half-tone request while the prior Aero root was still transparent. Half-tone requests now cancel the superseded bridge and synchronously apply the final opaque theme root; only processed dots reveal over that safe root. Other material transitions retain the interruptible bridge. The real 110-cycle / 160 dual-request suite passes eight checks, including immediate opacity, target/native recovery and temporary-layer release. The corrected two-window functional suite passes 49 checks. GPU grayscale and genuinely colored-gradient analysis passes 46 checks: all exported processed pixels are gray and opaque, maximum scanline diameter 20 physical pixels versus 29 px pitch, minimum gap 9 px at 175% DPI.
