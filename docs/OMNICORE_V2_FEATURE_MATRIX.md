# OmniCore V2 功能完整矩阵（升级前后对比与最终验收态）

> 基线提交：`fdcd540445f643686bf3a19ef1c01dbd175a97d2`  
> 图例：`✅ 完整保留并通过回归` / `🚀 V2 新增或补齐闭环` / `⚠️ 平台策略受限（已明确声明）` / `❌ 该平台未实现（基线即无）`

| 功能域 | Windows (Core + WinUI 3) | Android (Kotlin + Python) | iOS (Swift + FFmpegKit) | Agent Harness / CLI | V2 最终验收状态 |
|---|---|---|---|---|---|
| **视频解析与下载** | ✅ B站/国内/TikTok/yt-dlp + 🚀 插件全链路 | ✅ Kotlin直连/SharedPython/yt-dlp + 🚀 插件全链路 | ✅ 原生/WKWebView + 🚀 插件全链路 | ✅ `/api/analyze` + `/api/download` | 真实公开 B 站视频下载并经 `media_verifier` 校验通过 |
| **音频提取与转码** | ✅ MP3/M4A/FLAC/OPUS + 🚀 `extractAudio` 接入 | ✅ MP3/M4A/FLAC/OPUS + 🚀 `extractAudio` 接入 | ✅ 原生音频 + 🚀 `extractAudio` 接入 | ✅ `--type AUDIO_ONLY` | 音轨完整，三端声明式/JS 均支持 |
| **14 平台图文与图集 ZIP** | ✅ `media_resolver` + `ImageEngine` + 🚀 插件回退 | ✅ `SharedPython` + 🚀 插件图文/SSRF 过滤 | ✅ 原生图文 + 🚀 插件图文 | ✅ 后端完整保留 | 魔数/尺寸/ZIP 清单完整保留 |
| **合集、多 P 与主页采集** | ✅ B站/yt-dlp 合集 + X/Pixiv 主页 + 🚀 `extractProfile` | ✅ X/Pixiv/B站动态主页 + 🚀 `extractProfile` | ✅ B站多P/合集 + 🚀 `extractProfile` | ✅ | 分集与分页游标完整保留 |
| **批量下载** | ✅ `BatchManager` | ✅ `BatchDownloads`（🚀 修复 R-08，已接入插件图文与主页） | ✅ `BatchDownloads.swift` | ❌ | 去重、限额、串行策略无回归 |
| **小窗 / 快速下载** | ✅ `/api/quick-download` + `MiniWindow` | ❌ | ❌ | ❌ | 完整保留 |
| **画质选择与体积探测** | ✅ 修复 R-04 字段映射 + 🚀 `transformFormats`（防 URL 注入/去重） | ✅ 4K/HDR 标识 + 🚀 `transformFormats` | ✅ `MediaQuality` + 🚀 `transformFormats` | ✅ | 严禁 URL 作为 `formatId`，分辨率/音轨准确 |
| **Cookie 会话与禁用门控** | ✅ DPAPI + 自定义 Cookie + 🚀 Host Broker 逐跳域/路径隔离 | ✅ Keystore + 🚀 `PluginHttpBroker` 逐跳域/路径隔离 | ✅ Keychain + 🚀 逐跳域隔离 | ❌ | 禁用 Cookie 后内置与插件通道同步彻底阻断 |
| **内置登录与抓包浏览器** | ✅ Edge 登录窗 + `BrowserAssistWindow` + B站扫码 | ✅ WebView/Custom Tabs/抖音抓包 | ✅ `PlatformBrowser`/`YouTubeBrowser` | ❌ | 保留人工验证与会话隔离 |
| **网络代理与连通性测速** | ✅ HTTP/HTTPS/SOCKS5 | ✅ `NetworkProxy` + 🚀 代理感知 DNS | ✅ iOS 17+ `ProxyConfiguration` | ❌ | 插件 Broker 遵守代理上下文 |
| **下载规则与下载规划** | ✅ `windows/core/rules/` + 🚀 `planDownload`（白名单/防 CRLF） | ✅ `DownloadRules.kt` | ✅ `DownloadRules.swift` | ❌ | `.omnirule.json` 100% 兼容 |
| **任务生命周期与持久化** | ✅ `TaskManager` + 🚀 `OperationRecord` 8 态终态不可逆 + `postProcess` 隔离 | ✅ `DownloadService` + 🚀 异步活跃计数同步 | ✅ `DownloadManager` | ✅ `/api/tasks/*` | 取消后零脏写回，旧任务历史完整保留 |
| **字幕 / 封面 / GIF / 混流 / 校验** | ✅ FFmpeg/GPU + 🚀 `PluginDownloader` 真实混流与严格产物校验 | ✅ FFmpegExecutor/GIF/MediaVerifier | ✅ AVMuxer/NativeFFmpeg | ✅ COVER | 假媒体/HTML 拦截验证通过 |
| **统一扩展中心与回滚** | 🚀 事务安装/签名持久化/防提权/不可变快照/原子回滚/崩溃恢复/组件仓库归一化 | 🚀 事务安装/不可变快照/原子回滚/崩溃恢复/封禁解封/快照锁定 | 🚀 事务安装/原子回滚/崩溃恢复/权限摘要/按需诊断 | ❌ | 全部三端通过并发、篡改、崩溃恢复测试 |
| **移动端资源与生命周期管理** | 🚀 Job Object 按需 Worker（空闲 0 进程） | 🚀 动态资源预算 + 防死锁优先级调度 + CAS HTTP 合并 + 零初始化 | ⚠️ JSC 不可强制终止，默认拒绝未验证本地 JS | ❌ | 空闲扩展层内存/线程零冗余 |
| **桌面特色交互** | ✅ 托盘、小窗、内置 MPV 播放器、四套材质 | ✅ 预测性返回、Shared Axis X、Edge-to-Edge | ✅ Liquid Glass、SwiftUI 动效 | ✅ REPL & JSON | 零画质与动效缩水 |
