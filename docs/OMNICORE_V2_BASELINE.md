# OmniCore V2 架构、测试与性能基线报告

> 审查日期：2026-12-24  
> 仓库基线提交：`fdcd540445f643686bf3a19ef1c01dbd175a97d2`（分支 `fix/android-youtube-mp4-error-codes`，与 `origin/main` 完全一致，工作区干净）  
> 伴生仓库基线：
> - `baishu136/OmniDownloader-Components`：`45dec966f090266333f3b67b7a00896ad4102f12`（`registry.json` `schemaVersion: 1`，含 4 条官方二进制/Python 组件记录）
> - `baishu136/OmniDownloader-Agent-Edition`：`55100b610c770005f38dfc402ba2b47e92fd4a45`（`agent-edition/omni_agent/` + 独立 MCP/Bot 封装）

---

## 1. 当前三端与共享层源码分布

| 区域 | 实际路径 | 当前职责与共享事实 |
|---|---|---|
| **共享核心真源** | `shared/omni_core/` | `specs/`（5 个 JSON）、`scripts/omni_bridge_bootstrap.js`、`builtin_plugins/`（2 个默认禁用示例）、`python/omni_shared_core/`（13 个纯 Python 模块，合并了 Win/Android 14 平台图文与直链解析） |
| **共享资源同步** | `tools/sync_shared_core.py`<br>`tools/package_python_extras.py` | 将 `specs/`、`scripts/`、`builtin_plugins/` 复制至 `app/src/main/assets/omni_core/` 与 `OmniDownloader-iOS/OmniDownloader/Resources/OmniCore/`；将 `omni_shared_core/` + 纯 Python 依赖打包入 `python-extras.zip`（配 `.sha256`） |
| **Windows 后端与 WinUI 3** | `windows/omni_core.py`、`windows/omni_server.py`、`windows/core/`、`windows/engine/`、`windows/winui3/` | WinUI 3 通过 `BackendProcessManager.cs`（Job Object + `--parent-pid`）拉起 `OmniDownloader_Core.exe`（`127.0.0.1:58100`），通过 `OmniApiClient.cs` 走 REST/SSE；核心服务通过 `windows/core/core_service.py` 接入 `omni_shared_core` |
| **Android 工程** | `app/src/main/java/com/omni/downloader/core/`、`engine/`、`service/`、`ui/`、`app/src/main/python/` | Kotlin 原生提取器 + `youtubedl-android`（`libpython.so` + `libqjs.so` + `libffmpeg.so` + `yt-dlp` zipapp）；`OmniCoreService.kt` 管理规格、声明式与 QuickJS 插件、yt-dlp 插件目录同步 |
| **iOS 工程** | `OmniDownloader-iOS/OmniDownloader/Core/`、`Engines/`、`Media/`、`Services/`、`Views/` | 纯 Swift + `JavaScriptCore` + `WKWebView` + 进程内 `FFmpegKit` + `URLSession.background`；`OmniCoreService.swift` 管理规格、声明式与 JSC 插件 |
| **Agent Harness / CLI** | `agent-harness/cli_anything/omnidownloader/` | 通过 HTTP REST（`/api/system/client-status`、`/api/analyze`、`/api/download`、`/api/tasks`）控制本地 Windows 服务 |

---

## 2. 现有插件真实调用链核验（源码实查）

### 2.1 解析阶段调用链
- **Windows**：`POST /api/analyze` → `windows/engine/parser_router.py:route()` → 当 `resolvers is None` 时调用 `core_svc.run_plugins_for(capability="beforeAnalyze")` 与 `extractVideo`，命中后调用 `windows/engine/plugin_adapter.py:plugin_video_to_metadata()`；图文经 `POST /api/images/analyze` → `windows/engine/images.py:ImageEngine.extract()` 优先调用 `extractImages`。
- **Android**：`DownloadEngine.kt:fetchVideoMetadata()` 先调用 `OmniCoreService.applyBeforeAnalyze()` 与 `tryPluginVideo()`；图文在 `MainViewModel.kt:324` 先调用 `tryPluginImages()`，但 **`BatchDownloads.kt:219` 尚未接入图文插件钩子**。
- **iOS**：`MediaSources.swift:MediaResolver.analyze()` 先调用 `applyBeforeAnalyze` / `tryPluginVideo` / `tryPluginImages`；`ImagePostEngine.swift:analyze()` 先调用 `tryPluginImages`。

### 2.2 下载阶段与任务模型断层（源码确认的关键缺陷）
1. **Windows 字段语义静默丢失**（`windows/engine/plugin_adapter.py:46-74` vs `windows/core/models.py:42-90`）：
   - `plugin_adapter.py` 传入 `FormatOption(filesize_bytes=..., has_audio=...)` 与 `VideoMetadata(duration=...)`，但 `models.py` 实际字段为 `size_bytes`、`is_video_only`、`duration_text` / `expected_duration_ms`，Pydantic 默认忽略未知字段导致**文件大小、无声标记和时长全部静默丢失**。
   - `plugin_adapter.py:42` 直接将 `stream_url` 填入 `format_id`，把原始媒体地址暴露到普通格式 ID。
2. **Windows 插件解析结果无法走完真实下载**：
   - `windows/core/task_manager.py:_process_task()` 仍按站点硬编码 `if/elif` 分发，既不识别 `sourceRef` 也不携带插件返回的自定义 `httpHeaders`；对非内置直链站点提交插件解析结果后会被转发给 `YtDlpEngine.download(working_task.url)`，若原链接不被 yt-dlp 支持则**解析成功但下载失败**。
3. **Android / iOS 同样缺少统一 `SourceRef` 宿主托管与刷新机制**：直接把签名媒体 URL 放进 `FormatOption.sourceUrl` 暴露给 UI/快照。
4. **声明式 / JS 插件能力仅接通 `beforeAnalyze` / `extractVideo` / `extractImages`**：清单中声明的 `extractProfile`、`transformFormats`、`beforeDownload` 在三端均未接通真实调用链。

---

## 3. 安全与资源生命周期现状缺陷（源码实查）

1. **跨域名 Cookie 泄露与未鉴权凭据注入风险**：
   - Python (`shared/omni_core/python/omni_shared_core/service.py:235` → `declarative_runner.py:162-163` / `js_runtime.py:267-268`) 与 Android (`OmniCoreService.kt:31-38, 54, 75, 97` → `OmniPluginRuntime.kt:162-164, 422-424`) 仅根据原始输入 URL 的 `platform` 预先取出整条 `cookie_header`，并注入插件发起的**任意后续 HTTP 请求**，未按实际目标域名/路径/安全属性重新鉴权，也未校验插件权限声明。
   - iOS `OmniPluginRuntime.swift:396, 413` 通过 `OmniNetwork.request` 自动附带会话 Cookie，未检查插件是否声明 `session.request` 权限。
2. **重定向 SSRF、DNS/IPv6 绕过与凭据转发漏洞**：
   - `declarative_runner.py:174` 与 `js_runtime.py:274-281` 调用 `requests.Session.request()` 时默认 `allow_redirects=True`，未在重定向每一跳重新执行公网 IP/SSRF 检查与跨域剥离 Cookie。
   - Android `OmniPluginRuntime.kt:469-497` 与 iOS `OmniPluginRuntime.swift:390-430` 同样未在重定向环节重检 SSRF。
   - iOS `OmniPluginRuntime.swift:74-96` 的 `assertPublicHttpURL` 仅做主机名字符串前缀检查，既无 DNS 解析校验，也未拦截 IPv6 映射地址（如 `[::ffff:127.0.0.1]`），首跳即可绕过 SSRF 防护。
3. **Android / iOS 网络资源浪费、任务泄漏与大响应体 OOM 风险**：
   - Android `OmniPluginRuntime.kt:477, 492-494` 每次插件 HTTP 请求都新建 `OkHttpClient.Builder().build()`，产生连接池泄漏风险；且先 `resp.body?.bytes()` 全量读入堆内存后再检查 `4MB` 上限，超大响应可直接触发 OOM。
   - iOS `OmniPluginRuntime.swift:390-430` 每次调用新建 `URLSession`，全量读入内存后再校验 `4MB`，且 `fetchTextSync:429` 在信号量超时后未 `cancel()` 挂起的 `URLSessionDataTask`。
4. **iOS `JavaScriptCore` 不可终止死循环 & 子进程 `stderr` 管道阻塞风险**：
   - iOS `OmniPluginRuntime.swift:251-255` 仅将 `JSContext` 放入后台队列执行，未设置脚本终止或不可信代码执行门禁，不可信 JS 死循环会永久占用线程与内存。
   - Python `js_runtime.py:165-225` 与 Android `OmniPluginRuntime.kt:356-395` 均未并发消费并限流 `stderr`，子进程连续输出大量错误日志时可能填满管道缓冲区引发死锁。
5. **Windows 事件循环同步阻塞 & 进程内直接执行不可信 Python 插件**：
   - `windows/omni_server.py:2875-3053` 中多个 `async def` 路由（`/api/core/specs` 保存/重置、`/api/plugins` CRUD、`DELETE :3001`、`export :3016`、`reload :3043`；仅 `test :3030` 使用了 `asyncio.to_thread`）直接执行同步磁盘读写与 `ytdlp_bridge.sync()`。
   - `ytdlp_plugin_bridge.py:95-120`（`exec_module` 位于 `:116`）直接在 FastAPI 核心进程内执行用户 Python 插件，无独立隔离 Worker，崩溃或死循环将直接影响主服务。
6. **组件与插件管理割裂**：
   - WinUI 3 `ComponentRegistryService.cs`（管理 `OmniDownloader-Components`）与 `OmniPluginStore` 各自独立，缺乏统一元数据、信任等级、权限授权、原子安装事务与运行中任务版本快照保护。

---

## 4. 实测性能与测试基线（2026-12-24 实机采样）

### 4.1 Windows 本机实测运行基线（正式客户端 `windows/dist/1.7.65/OmniDownloader/`）
| 进程 / 指标 | 基线实测值 | 采样条件 |
|---|---|---|
| `OmniDownloader_Core.exe` (PID 2128) | WS `85.98 MB` / Private `71.95 MB` / 线程 `3` / 句柄 `277` / Responding `True` | 空闲（无活动下载，保留 45 条历史任务，内置示例插件关闭） |
| `OmniDownloader_WinUI.exe` (PID 47728) | WS `213.21 MB` / Private `190.88 MB` / 线程 `66` / 句柄 `1544` / Responding `True` | 空闲常驻主窗口 |
| `GET /api/core/info` 响应延迟 | `126 ms`（单次冷探） | 回环 `127.0.0.1:58100` |
| `GET /api/plugins` 响应延迟 | `58 ms` | 回环 `127.0.0.1:58100` |
| `winui_crash.log` 基线统计 | 共 `514` 行（非空 `443` 行，最后修改 `2026-12-18 23:30:25`） | 路径 `%LOCALAPPDATA%\OmniDownloader\winui_crash.log`，本轮前后增量须为 `0` |

### 4.2 自动化测试基线
| 套件 | 命令 | 基线结果 | 备注 |
|---|---|---|---|
| Windows 统一核心与插件 | `.venv/Scripts/python.exe -m pytest windows/tests/test_unified_core_and_plugins.py` | **6 / 6 通过** | 含真实 Node.js JS 插件 RPC |
| Windows 后端回归抽样（10 文件） | `.venv/Scripts/python.exe -m pytest windows/tests/test_auth_policy.py windows/tests/test_bilibili_analyze_routing.py windows/tests/test_custom_cookies.py windows/tests/test_image_posts.py windows/tests/test_media_pipeline.py windows/tests/test_omni_rules_system.py windows/tests/test_p0_lifecycle_and_safety.py windows/tests/test_session_policy_and_platforms.py windows/tests/test_thumb_proxy.py windows/tests/test_unified_core_and_plugins.py` | **113 通过 / 7 失败** | 7 项失败全部集中在 `test_bilibili_analyze_routing.py`（`25 passed / 7 failed`），系既有提交 `a6973f6` 引入线程局部 Session 后旧测试仍 monkeypatch 类属性 `BilibiliDirectExtractor.session` 所致 |
| Windows WinUI Core 单测 | `dotnet test windows/winui3/tests/OmniDownloader.WinUI.Tests/OmniDownloader.WinUI.Tests.csproj -c Release` | **424 / 424 通过** | 耗时 `682 ms` |
| Android Python 运行时测试 | `.venv/Scripts/python.exe -m unittest app/src/test/python/test_x_guard.py` | **6 / 6 通过** | 直接加载 `python-extras.zip` |
| Android JVM 单测 + Debug APK | `gradlew :app:testDebugUnitTest :app:assembleDebug` | **366 / 366 通过（65 suites / 0 failed）** | 最新 Debug APK `app/build/outputs/apk/debug/app-debug.apk` 大小 `81,304,515 B`（`2026-12-24 08:25:52`）；本机无真机/模拟器 |
| iOS 工程完整性 | `project.pbxproj` 校验 | **104 路径有效** | 本机为 Windows，无 macOS / Xcode 编译环境 |
