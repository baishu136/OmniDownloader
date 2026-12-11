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
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader 主界面截图" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows 下载规则界面" />
</p>

**面向个人离线归档与素材整理的跨平台本地多媒体下载工具。**  
覆盖 **Windows 原生桌面端（含本地 Web 服务）**、**Android 原生端** 与 **iOS 原生端**，全部解析、混流与转码均在本机完成，不依赖第三方云端解析服务器。

</div>

---

## 软件定位

OmniDownloader 并非简单的命令行套壳，而是围绕**本地直连、真实规格校验与多端原生体验**构建的个人影音归档工具：

- **原生提取 + 通用兜底**：对常见国内外视频与图文平台编写原生解析适配器，Windows 与 Android 同时内置 `yt-dlp` 覆盖 1,600+ 站点，并辅以内置浏览器抓取应对动态加载页面。
- **严格内容校验**：核对目标作品 ID（拒绝抓取推荐流替代原内容），在导出前通过媒体探测校验实际分辨率、音轨与文件完整性；不静默降低用户指定的画质或编码要求，导出失败时保留已验证缓存以便免重下重试。
- **数据与凭据本地化**：各平台浏览器会话与 Cookie 独立隔离并采用系统级加密存储（Windows DPAPI / iOS 钥匙串 / Android 本地存储），接口不回传明文凭据。

---

## 平台形态与支持范围

| 平台 | 运行环境 | 核心技术栈 | 特点与获取方式 |
| :--- | :--- | :--- | :--- |
| **Windows 桌面整合版** | Windows 10 / 11 (x64) | .NET 8 WinUI 3 + Python FastAPI + 内置 FFmpeg / Deno | 便携解压即用，内置下载规则引擎、迷你窗口、音视频/图片查看器及 WebView2 辅助捕获；可选开启本地 Web UI · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) · [Windows 说明](windows/README.md) |
| **Windows 独立 Web 版** | Windows 本机浏览器 | 轻量 Win32 托盘进程 + FastAPI Web 服务 + 内置 FFmpeg | 默认监听 `127.0.0.1:58000`，与桌面客户端共用配置、队列与加密凭据，支持通过 [CLI 工具](agent-harness/OMNIDOWNLOADER.md) 调用本地 API · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) |
| **Android 原生版** | Android 8.0+ | Kotlin + Jetpack Compose + 内置 Python / yt-dlp / FFmpeg | 原生前台下载服务、多线程分段下载、内置 WebView 抓取与中转站辅助 · [下载最新 APK](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk) |
| **iOS 原生版** | iPhone / iPad (iOS 15.0+) | Swift 5.9 + SwiftUI + FFmpegKit (`libavformat`) | 原生支持 B 站、抖音、X、Pixiv、微博及 WebKit 提取与相册导出；不含 Python/yt-dlp 运行时，需自行签名安装 · [编译与侧载指南](OmniDownloader-iOS/README_IOS.md) |

---

## 核心功能

### 1. 多平台音视频与图文解析
- **国内平台**：
  - **哔哩哔哩**：单视频、多 P 分集与合集识别，支持 4K / 1080P60 DASH 音画分离流及 AVC/HEVC/AV1 编码筛选，支持 WBI 签名与独立登录态。
  - **抖音 / 快手 / 小红书 / 微博 / 小黑盒**：支持短链与分享口令规范化、无水印视频与原图笔记提取；抖音在接口受限时支持本机浏览器自动补全更高画质源。
- **国际平台**：
  - **YouTube / TikTok**：支持最高 4K 流、Shorts 与图文帖子提取。
  - **X (Twitter) / Instagram / Facebook / Pixiv / Reddit / Pinterest**：支持多视频、高清原图批量预览与打包；支持 Pixiv Ugoira 原始帧（`ZIP` / `MP4` / `GIF`）及 X / Pixiv 创作者主页批量抓图。
- **通用站点与辅助抓取**：Windows 与 Android 内置 `yt-dlp` 兜底；面对强交互或登录验证页面，可通过内置浏览器媒体嗅探或自定义中转站完成捕获。

### 2. 导出模式与本地转码
- **视频导出**：音画合流（`MP4` 流复制无损混流）、仅纯视频画面（剥离音轨便于剪辑）、HDR 流标识。
- **音频提取**：直接提取或转码为 `MP3`、`M4A`、`FLAC`、`OPUS`。
- **动图与图文**：基于 FFmpeg 的 `GIF` ↔ `MP4` 双向调色板转换与格式校验；图文原图筛选、灯箱预览与 ZIP 打包；支持单独或伴随保存高清封面。
- **硬件加速**：Windows 端支持可选 GPU 硬件编码加速。

### 3. 批量队列与自动化下载规则
- **批量处理**：支持多链接/混合文本自动提取、TXT 文件导入、自动去重与合集分组进度卡。
- **下载规则引擎（Windows）**：支持按平台、域名、URL 模式（包含 / 通配符 / 正则）、媒体类型、标题/作者关键词及时长条件匹配，自动触发「直接下载 / 仅解析 / 确认 / 忽略」，并按规则控制画质回退、重名处理（重命名 / 跳过 / 覆盖）以及视频、图片（含 GIF）、音频的分类保存目录。

### 4. 会话隔离、网络代理与界面体验
- **账号与代理**：支持按平台隔离的内置浏览器登录及 Netscape `cookies.txt` 导入；支持自定义 HTTP / HTTPS / SOCKS5 代理与连通性测试。
- **桌面体验与本地化**：Windows 端支持自定义主题强调色与多种 Fluent 窗口材质（Default / Solid / Frosted Glass / Liquid Glass / Monochrome Halftone），并同步至配套 Web UI；全端内置 **简体中文、繁體中文、English、日本語** 四语界面。

---

## 快速获取与文档

- **Android 最新安装包**：[`OmniDownloader_LATEST.apk`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **Windows 桌面整合版 / 独立 Web 版**：前往 [GitHub Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) 下载便携包与 `SHA256SUMS.txt`
- **各端详细文档**：[Windows 端说明](windows/README.md) · [WinUI 3 工程文档](windows/winui3/README.md) · [iOS 编译与侧载指南](OmniDownloader-iOS/README_IOS.md) · [本地 CLI 说明](agent-harness/OMNIDOWNLOADER.md)
- **完整源码归档**：[`OmniDownloader_Source_LATEST.zip`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

---

## 边界与限制

- 最高可下载画质取决于目标作品当前会话实际可访问的媒体流，不等同于平台原始上传母片。
- 本项目不绕过任何平台的会员、付费/充电权益、地区限制或 DRM 保护。
- 涉及风控验证码或强交互登录的页面，仍需用户在内置浏览器或隔离登录窗口中手动完成验证。

---

## ☕ 赞助与支持

如果您觉得本项目对您有所帮助，欢迎赞助支持作者！您的支持是持续维护与迭代的最大动力。

- **爱发电**：[https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **赞赏码**（扫码赞赏）：

<p align="center">
  <img src="docs/images/sponsor_wechat.jpg" width="240" alt="微信赞赏码" />
  <img src="docs/images/sponsor_alipay.jpg" width="240" alt="支付宝赞赏码" />
</p>

---

## 📄 开源协议与免责声明

本项目遵循 [MIT License](LICENSE) 开源协议，仅供编程学习与个人影音离线归档使用。所解析与下载内容的著作权归原平台及原作者所有，请遵守相关平台服务条款与当地法律法规。
