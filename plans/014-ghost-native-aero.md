# Ghost native Aero profile — 2026-12-01

User explicitly requested the complete Ghost Aero parameters, superseding the previous transparent-only fallback and custom weak-blur settings. Reference: Ghost-Downloader-3 commit `060ec53b2ecf158de46c9bd7ed718c06d345c339`, its pinned `pysidesix-frameless-window==0.8.2`, and Fluent Widgets tag `v1.11.3.6`.

Native configuration:

| Setting | Value |
| --- | --- |
| Window composition attribute | `WCA_ACCENT_POLICY = 19` |
| Accent state | `ACCENT_ENABLE_BLURBEHIND = 3` |
| Fresh policy flags | `0` |
| Gradient color | `0x00000000` |
| Animation ID | `0` |
| DWM frame margins | left/right/top/bottom `-1` |
| Root/title/sidebar background | transparent |
| Light content surface | white, opacity `0.5` (`128/255`) |
| Dark content surface | white, opacity `0.0314` (`8/255`) |
| Light content boundary | black, opacity `0.068` (`17/255`) |
| Dark content boundary | black, opacity `0.18` (`46/255`) |
| Windows 11 native border | Windows default; system accent on activation only when enabled by Windows |

Set fresh zeroed policy fields rather than inheriting Acrylic's cached tint/flags when switching modes. The reference's Aero method only changes AccentState; deterministically initializing its fresh-policy defaults avoids transition-history-dependent results.

WinUI retains its transparent SystemBackdrop target and uses native HWND blur-behind for the actual background. No HostBackdrop brush, custom Gaussian pass, blur-strength opacity mix, window-wide opacity reduction, capture source or CPU image readback is added. Remove the superseded per-card Gaussian brush; the reference has no independent card blur-radius multiplier. Existing layout and functional controls remain WinUI components.

Track the policy by HWND, disable it when leaving Aero/closing, and reapply on DWM composition resets. Keep system transparency, high contrast, pure-black and exception fallback gates. Main and MiniWindow reuse their existing window-scoped backdrop lifecycle.

The Windows native blur radius is system-controlled. Matching parameters does not establish identical pixels across Qt/WinUI or different operating-system versions. Continue the user's no-tests/quick-package instruction: ordinary Release build and local backup/replacement only, with no visual/performance claims.

Reference sources:

- https://github.com/XiaoYouChR/Ghost-Downloader-3/blob/060ec53b2ecf158de46c9bd7ed718c06d345c339/app/view/windows/main_window.py
- https://github.com/XiaoYouChR/Ghost-Downloader-3/blob/060ec53b2ecf158de46c9bd7ed718c06d345c339/uv.lock
- https://github.com/XiaoYouChR/PyQt-Fluent-Widgets/blob/v1.11.3.6/qfluentwidgets/_rc/qss/dark/fluent_window.qss
- https://github.com/XiaoYouChR/PyQt-Fluent-Widgets/blob/v1.11.3.6/qfluentwidgets/_rc/qss/light/fluent_window.qss

Build and delivery records: `.local/windows014`. Ordinary Release output: `F:\AGENT\Gemini\downloader-window007-work\windows\build\ghost-native-aero-release014`. No GitHub push, tag or Release was requested.
