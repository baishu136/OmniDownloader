<div align="center">

# OmniDownloader

<p>
  <a href="README.md">English</a> •
  <a href="README_ZH.md">简体中文</a> •
  <a href="README_ZH_TW.md">繁體中文</a> •
  <a href="README_JA.md">日本語</a>
</p>

[![Release](https://img.shields.io/github/v/release/baishu136/OmniDownloader?color=blue&label=Release)](https://github.com/baishu136/OmniDownloader/releases)
[![Android](https://img.shields.io/badge/Android-Jetpack%20Compose-green.svg)](app)
[![iOS](https://img.shields.io/badge/iOS-SwiftUI%20Native-orange.svg)](OmniDownloader-iOS)
[![Windows](https://img.shields.io/badge/Windows-WinUI%203%20%2B%20Web-blue.svg)](windows)
[![License](https://img.shields.io/badge/License-MIT-orange.svg)](LICENSE)

<p align="center">
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader main window" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows download rules" />
</p>

**A cross-platform, fully local multimedia downloader for personal offline archiving and media asset organization.**  
Available as a **Windows native desktop app (with a local web service)**, an **Android native app** and an **iOS native app**. Parsing, muxing and transcoding all run on your own machine — no third-party cloud parser is involved.

</div>

---

## Positioning

OmniDownloader is not a thin command-line wrapper. It is a personal media archiving tool built around **direct local extraction, real specification verification and native experience on every platform**:

- **Native extractors plus a universal fallback**: hand-written adapters for popular Chinese and international video/image platforms, with bundled `yt-dlp` (1,600+ sites) on Windows and Android, plus built-in browser capture for dynamically loaded pages.
- **Strict content verification**: the requested work ID is always checked (no silently substituting a recommendation feed), and every export is probed for actual resolution, audio tracks and file integrity before it is finalized. Quality or codec requirements you set are never quietly downgraded, and verified caches are kept so a failed export can be retried without re-downloading.
- **Data and credentials stay local**: per-platform browser sessions and cookies are isolated and stored with OS-level encryption (Windows DPAPI / iOS Keychain / Android local storage); APIs never return plaintext credentials.

---

## Platforms & Support Matrix

| Platform | Runtime | Core stack | Highlights & availability |
| :--- | :--- | :--- | :--- |
| **Windows Desktop (bundle)** | Windows 10 / 11 (x64) | .NET 8 WinUI 3 + Python FastAPI + bundled FFmpeg / Deno | Portable, unzip and run. Built-in download rules engine, mini window, audio/video & image viewers, WebView2 assisted capture, optional local Web UI · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) · [Windows guide](windows/README.md) |
| **Windows Web (standalone)** | Any browser on the same PC | Lightweight Win32 tray process + FastAPI web service + bundled FFmpeg | Listens on `127.0.0.1:58000` by default, shares configuration, queue and encrypted credentials with the desktop client, and exposes a local API for the [CLI tool](agent-harness/OMNIDOWNLOADER.md) · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) |
| **Android** | Android 8.0+ | Kotlin + Jetpack Compose + bundled Python / yt-dlp / FFmpeg | Native foreground download service, multi-threaded segmented downloads, built-in WebView capture and relay-server assistance · [Download latest APK](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk) |
| **iOS** | iPhone / iPad (iOS 15.0+) | Swift 5.9 + SwiftUI + FFmpegKit (`libavformat`) | Native support for Bilibili, Douyin, X, Pixiv, Weibo, WebKit extraction and Photos export; ships without the Python/yt-dlp runtime and requires self-signing · [Build & sideload guide](OmniDownloader-iOS/README_IOS.md) |

---

## Core Features

### 1. Multi-platform video, audio and image extraction
- **Chinese platforms**:
  - **Bilibili**: single videos, multi-part episodes and collections, 4K / 1080P60 DASH split streams with AVC/HEVC/AV1 codec selection, WBI signing and an isolated sign-in state.
  - **Douyin / Kuaishou / Xiaohongshu / Weibo / Heybox**: short-link and share-text normalization, watermark-free videos and original image posts; when Douyin's API is restricted, a local browser can fill in higher-quality sources.
- **International platforms**:
  - **YouTube / TikTok**: up to 4K streams, Shorts and image posts.
  - **X (Twitter) / Instagram / Facebook / Pixiv / Reddit / Pinterest**: multiple videos, batch preview and archiving of original images; Pixiv Ugoira source frames (`ZIP` / `MP4` / `GIF`) and bulk image grabbing from X / Pixiv creator pages.
- **Generic sites and assisted capture**: bundled `yt-dlp` as a fallback on Windows and Android; pages that depend on heavy interaction or sign-in verification can be captured through the built-in browser media sniffer or a custom relay server.

### 2. Export modes and local transcoding
- **Video export**: muxed video + audio (`MP4` stream copy, lossless), video only (audio stripped for editing), HDR stream tagging.
- **Audio extraction**: direct extraction or transcoding to `MP3`, `M4A`, `FLAC`, `OPUS`.
- **Animated images and galleries**: FFmpeg-based bidirectional `GIF` ↔ `MP4` palette conversion with format validation; original-image filtering, lightbox preview and ZIP packaging; HD covers saved standalone or alongside the media.
- **Hardware acceleration**: optional GPU hardware encoding on Windows.

### 3. Batch queue and automated download rules
- **Batch processing**: automatic extraction from multiple links or mixed text, TXT import, deduplication and grouped progress cards for collections.
- **Download rules engine (Windows)**: match by platform, domain, URL pattern (contains / wildcard / regex), media type, title/author keywords and duration, then automatically apply *download / parse only / confirm / ignore*, and control quality fallback, name conflicts (rename / skip / overwrite) and separate video, image (including GIF) and audio target folders.

### 4. Session isolation, network proxy and interface experience
- **Accounts and proxy**: per-platform isolated browser sign-in and Netscape `cookies.txt` import; custom HTTP / HTTPS / SOCKS5 proxies with connectivity testing.
- **Desktop experience and localization**: Windows offers a custom accent color and multiple Fluent window materials (Default / Solid / Frosted Glass / Liquid Glass / Monochrome Halftone) that also apply to the companion Web UI; every platform ships **English, 简体中文, 繁體中文 and 日本語** interfaces.

---

## Download & Documentation

- **Latest Android build**: [`OmniDownloader_LATEST.apk`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **Windows desktop bundle / standalone Web build**: get the portable archives and `SHA256SUMS.txt` from [GitHub Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest)
- **Per-platform documentation**: [Windows guide](windows/README.md) · [WinUI 3 project docs](windows/winui3/README.md) · [iOS build & sideload guide](OmniDownloader-iOS/README_IOS.md) · [Local CLI reference](agent-harness/OMNIDOWNLOADER.md)
- **Complete source archive**: [`OmniDownloader_Source_LATEST.zip`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

---

## Boundaries & Limitations

- The maximum available quality depends on the media streams actually reachable in the current session; it is not necessarily the platform's original master upload.
- This project does not bypass any platform's paid membership, tipping/paywall entitlement, regional restrictions or DRM protection.
- Pages guarded by risk-control CAPTCHAs or interactive sign-in still require you to complete verification manually in the built-in browser or an isolated sign-in window.

---

## ☕ Sponsorship & Support

If you find this project helpful, feel free to buy the author a coffee! Your support is the greatest motivation to maintain and improve this project.

- **Afdian**: [https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **Tip QR codes** (scan to support):

<p align="center">
  <img src="docs/images/sponsor_wechat.jpg" width="240" alt="WeChat Pay" />
  <img src="docs/images/sponsor_alipay.jpg" width="240" alt="Alipay" />
</p>

---

## 📄 License & Disclaimer

Released under the [MIT License](LICENSE). The project is intended for programming study and personal offline archiving only. Copyright of parsed and downloaded content belongs to the original platforms and creators; please respect their terms of service and your local laws.
