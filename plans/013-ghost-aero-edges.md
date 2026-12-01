# Ghost-inspired Aero window borders — 2026-12-01

Reference inspection pinned Ghost-Downloader-3 main to `060ec53b2ecf158de46c9bd7ed718c06d345c339`. Its `app/view/windows/main_window.py` uses a transparent MainWindow stylesheet and delegates Aero to `windowEffect.setAeroEffect`. The pinned dependency `pysidesix-frameless-window==0.8.2` uses native blur-behind for that method, separately extending the DWM frame for its shadow. Its Windows 11 border uses native DWM attributes. The Fluent Widgets dependency tag `v1.11.3.6` uses restrained 1px black content boundaries (18% dark, 6.8% light) rather than a multilayer luminous glass outline.

This change independently adapts the border design to WinUI; it does not port the reference's whole-window blur:

- Replace the nested optical window rings with a single neutral outline. Windows 11 uses its native DWM border; Windows 10 uses one physical pixel, adapting to the window's rasterization scale.
- Suppress the client outer outline when maximized, and reduce its emphasis when inactive. Keep its overlay hit-test transparent.
- Use the reference's neutral content-border opacity for shared card/divider outlines and retain the existing interruptible transition lifecycle.
- Keep current transparent root/card backgrounds, zero tint, window geometry, business logic and no-capture Liquid Glass path unchanged. The adjustable desktop-blur limitation from round 012 remains.

Sources:

- https://github.com/XiaoYouChR/Ghost-Downloader-3/blob/060ec53b2ecf158de46c9bd7ed718c06d345c339/app/view/windows/main_window.py
- https://github.com/XiaoYouChR/PyQt-Fluent-Widgets/blob/v1.11.3.6/qfluentwidgets/_rc/qss/dark/fluent_window.qss
- https://github.com/XiaoYouChR/PyQt-Fluent-Widgets/blob/v1.11.3.6/qfluentwidgets/_rc/qss/light/fluent_window.qss

Continue the user's quick-package/no-tests instruction. Build the ordinary Release with `PerformanceProbe=false`, back up and replace the actual local installation. Private logs and delivery metadata: `.local/windows013`. No visual equivalence or performance improvement is claimed without testing. No GitHub push, tag or Release is included.
