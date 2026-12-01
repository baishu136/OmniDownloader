# Preserve Liquid Glass transparency — 2026-12-01

The user clarified that the original clear appearance and window mask must remain unchanged; blur must not be obtained by changing opacity or introducing a system material.

Restore the transparent SystemBackdrop color brush and retain zero-color root/card surfaces. Remove the active HostBackdrop blur path introduced in round 010 and attenuated in round 011. Native HostBackdrop includes a system material/blur baseline and cannot preserve the original raw desktop appearance while exposing an adjustable weak blur. Keep the existing white-frame code changes and neutral edge highlights.

Do not attach the in-app card backdrop blur on the pure transparent fallback: that source does not expose the external desktop and may replace the clear card with a different surface. Retain its existing parameter relationship for a future genuinely supported blur source.

Limitation: this update restores the original transparency but does not deliver adjustable external-desktop blur on the current native path. No Liquid Glass desktop capture is introduced. Do not describe this fallback as a completed weak-blur implementation.

Continue the user's quick-package/no-tests instruction. Ordinary Release output: `F:\AGENT\Gemini\downloader-window007-work\windows\build\liquid-clear-release012`. Backup and installation delivery records: `.local/windows012`. No GitHub push, tag, or Release.
