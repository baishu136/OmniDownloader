# Windows material stability and visual refinement

Baseline: local main and origin/main both `13c85802a8e1b9c4fdccc54b89e986e6fd208500`; worktree was clean before diagnostic instrumentation. Do not revert historical valid work. Scope: Windows client, its tests/tools and this report. No version bump, tag or Release. Final tested ordinary Release must replace the actual local client after a safe backup.

## Phases

- [x] Check remote/worktree and preserve a separate baseline source/build.
- [x] Reproduce failure paths in the actual isolated WinUI client before fixes.
- [x] Stabilize window-local backdrop lifecycle and pass the original reproduction.
- [ ] Identify and fix abnormal white frames, including half-tone edge-band removal.
- [ ] Improve Aero readability and theme-aware low-contrast halftone.
- [ ] Refine interruptible material transition and shared-element splash.
- [ ] Run real UI/functional regression, visual evidence and comparable resource workloads.
- [ ] Publish a normal Release, verify shader/dependencies/probe exclusion, back up and replace local installation.
- [ ] Review source/security scope, commit logical units and push safely to the current development branch.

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
