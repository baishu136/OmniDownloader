# OmniCore V2 现有功能完整矩阵（修改前源码实查）

> 基线提交：`fdcd540445f643686bf3a19ef1c01dbd175a97d2`  
> 图例：`✅ 已实现` / `⚠️ 部分实现或存在缺陷` / `❌ 当前平台未实现`

| 功能域 | Windows (Core + WinUI 3) | Android (Kotlin + Python) | iOS (Swift + FFmpegKit) | Agent Harness / CLI | V2 回归保护要求 |
|---|---|---|---|---|---|
| **视频解析与下载** | ✅ `Bilibili` / `PlatformEngine` / `TikTok` / `yt-dlp`（1800+站） | ✅ Kotlin 直连 + `SharedPython` + `yt-dlp` | ✅ 原生提取器 + `WKWebView` + `YouTubeBrowser` | ✅ `/api/analyze` + `/api/download` | 严禁缩减平台与回退链 |
| **音频提取与转码** | ✅ MP3/M4A/FLAC/OPUS (`FFmpegHelper`) | ✅ MP3/M4A/FLAC/OPUS (`FFmpegExecutor`) | ✅ MP3/M4A/FLAC/WAV/AAC/OPUS (`NativeFFmpeg`) | ✅ `--type AUDIO_ONLY` | 保留全部音轨与封装校验 |
| **14 平台图文与图集 ZIP** | ✅ `omni_shared_core.media_resolver` + `ImageEngine` | ✅ `SharedPython` → `omni_shared_core.media_resolver` | ⚠️ 原生支持 Pixiv/B站/微博/X + `PlatformBrowser` 多站 | ⚠️ 后端支持，CLI 主推视频 | 保留魔数/完整性校验与 ZIP 清单 |
| **合集与多 P 分集** | ✅ B站/yt-dlp 合集与按集规则筛选 | ✅ B站/yt-dlp 多媒体列表 | ✅ B站多 P/合集与批量队列 | ✅ | 保留分集映射与独立任务 |
| **主页批量采集** | ✅ X / Pixiv (`ProfileService` 持久化断点续传) | ✅ X / Pixiv / B站空间动态（内存续页） | ❌ 暂未实现 | ❌ | 保留现有分页、游标与 RequestGuard |
| **批量下载** | ✅ `BatchManager`（100 链接 / 500 任务 / 4 并发） | ✅ `BatchDownloads`（需补齐插件图文钩子） | ✅ `BatchDownloads.swift` | ❌ | 保留去重、分平台串行与限额 |
| **小窗 / 快速下载** | ✅ `/api/quick-download` + `MiniWindow` | ❌ | ❌ | ❌ | 保留规则联动与智能选流 |
| **画质选择与体积探测** | ✅ `/api/media/probe-size` + `QualitySelection` | ✅ `QualitySelector` + 4K/HDR 徽标 | ✅ `MediaQuality` + `FormatSpecBadges` + `NativeMP4Probe` | ✅ | 修复插件字段映射，严禁静默降画质 |
| **Cookie 会话与禁用门控** | ✅ DPAPI 会话库 + 自定义 Cookie + 禁用同步阻断 | ✅ Keystore 会话库 + 自定义 Cookie + 禁用同步阻断 | ✅ Keychain 会话库 + `CustomCookieStore` | ❌ | V2 必须补齐插件级域名/路径隔离 |
| **内置登录与抓包浏览器** | ✅ Edge 登录窗 + `BrowserAssistWindow` + B站扫码 | ✅ WebView + Custom Tabs + 透明抖音抓包 + 中转嗅探 | ✅ `PlatformBrowser` + `YouTubeBrowser` + `RelayBrowserSheet` | ❌ | 保留人工验证与会话隔离 |
| **网络代理与连通性测速** | ✅ HTTP/HTTPS/SOCKS5 + `/api/network/proxy-test` | ✅ `NetworkProxy` + `HttpsProxyBridge` + 测速 | ✅ iOS 17+ `ProxyConfiguration` | ❌ | 插件 Broker 必须统一遵守代理配置 |
| **下载规则系统** | ✅ `windows/core/rules/`（CRUD/Dry-Run/审批/去重/审计） | ✅ `DownloadRules.kt`（导入 JSON + 启停与选定规则） | ✅ `DownloadRules.swift`（导入 JSON + 4 级选流） | ❌ | 保持 `.omnirule.json` v1 100% 兼容 |
| **任务生命周期与持久化** | ✅ `TaskManager`（代次隔离/动态并发/DPAPI 加密落盘/取消删盘） | ✅ `DownloadService`（前台服务/串行队列/SAF&MediaStore 导出） | ✅ `DownloadManager` + `BackgroundTransfer` + `NativeMediaPipeline` | ✅ `/api/tasks/*` | 禁止新增竞争队列；取消后零脏写回 |
| **字幕 / 封面 / GIF / 混流 / 成品校验** | ✅ FFmpeg + GPU (NVENC/QSV/AMF) + `media_verifier` + 本地视频转 GIF | ✅ `FFmpegExecutor` + `LocalGifConverter` + `MediaVerifier` + `UgoiraProcessor` | ✅ `AVMuxer` + `NativeFFmpeg` + `NativeProbe.c` + 本地视频转 GIF | ✅ COVER | 保留硬编自动软回退与尺寸校验 |
| **引擎更新与回滚** | ✅ `engine_updater` 双槽位热更新 + 冒烟 + 黑名单回滚 | ✅ `YoutubeDL.updateYoutubeDL` + `ejsPresent` 校验 | ✅ `AppUpdates` 版本检测 | ❌ | 保留双槽位与活动任务保护 |
| **插件体系（V1 现状）** | ⚠️ 解析接入 `beforeAnalyze`/`extractVideo`/`extractImages`；**下载链路未打通、存在字段丢弃与 Cookie 越权** | ⚠️ 视频/单帖图文接入；**`BatchDownloads` 未接、OkHttp 泄漏、无全局预算** | ⚠️ 解析接入；**JSC 无执行终止保护、缺少不可信脚本默认封控** | ❌ | V2 全链路修复并向后兼容 V1 |
| **组件仓库管理** | ✅ `ComponentRegistryService.cs`（对接 `OmniDownloader-Components`） | ❌ | ❌ | ❌ | V2 整合为统一扩展中心协议 |
| **桌面特色交互** | ✅ 托盘 (`TrayIconManager`)、小窗 (`MiniWindow`)、内置 MPV 播放器 (`PlaybackView`)、四套材质 | ✅ 预测性返回、Shared Axis X 转场、Edge-to-Edge | ✅ Liquid Glass 主题、SwiftUI 动效 | ✅ REPL & JSON 输出 | 不削弱现有材质、动画与播放器能力 |
