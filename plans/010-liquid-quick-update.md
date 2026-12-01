# Liquid Glass quick package — 2026-12-01

User explicitly requested a quick modification and ordinary Release package without tests. No unit, visual, functional, performance, or animation tests were run for this change.

- Extend DWM alpha composition through the entire Windows 10 frame rather than using zero margins. Suppress the native Windows 11 Aero border color (`DWMWA_COLOR_NONE`). Remove the 3 DIP decorative outer ring and reduce the remaining neutral highlight.
- Use an untinted native HostBackdrop with an additional Gaussian blur parameter of 2. Unsupported effect creation falls back to the existing transparent brush. Liquid Glass does not use desktop capture.
- Share one in-app Composition backdrop blur brush per window across styled cards, with an additional Gaussian parameter of 3 (`2 × 1.5`). Preserve explicit local card background overrides. Clear overrides and dispose brushes when leaving Liquid Glass or closing a window.
- Important limitation: HostBackdrop includes a fixed system blur. The 2/3 ratio describes the added shader parameters, not the total perceived background blur. This build does not establish that the requested low overall blur or visual 1.5 ratio is achieved.
- Update the material description to disclose this system constraint. Preserve the previous uncommitted monochrome halftone work and the other materials.

Build: `dotnet publish -c Release -r win-x64 -p:Platform=x64 -p:PerformanceProbe=false --self-contained true -p:WindowsAppSDKSelfContained=true` succeeded. Output: `F:\AGENT\Gemini\downloader-window007-work\windows\build\liquid-quick-release010`.

Delivery uses the existing formal installation under `windows/dist/1.7.65/OmniDownloader`. Replacement metadata, backup location, build log and startup/data-preservation observations are recorded privately under `.local/windows010`. No GitHub Release or tag was created; no source push was requested in this round.
