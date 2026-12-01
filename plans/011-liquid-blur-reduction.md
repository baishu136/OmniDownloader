# Liquid Glass blur reduction — 2026-12-01

Reduce the added window Gaussian parameter from 2 to 0.2 and card parameter from 3 to 0.3, preserving the 1.5 ratio. Additionally attenuate only the sampled blur background layers to 10% with a GPU OpacityEffect, allowing the unblurred desktop/content to show through. Text, controls and overall window opacity are unchanged. This also reduces the contribution of the fixed native HostBackdrop blur, which cannot be adjusted directly.

User requested a quick update without tests in this iteration. No visual or performance claim is made about a measured 90% reduction. Ordinary Release build and safe local client replacement only; no desktop capture for Liquid Glass. Private build, backup and delivery records: `.local/windows011`.
