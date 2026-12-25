# OmniCore V2 兼容性验证与升级迁移说明

---

## 1. 客户端与核心版本双向兼容矩阵

| 场景 | 兼容机制 | 验证结论 |
|---|---|---|
| **新版 WinUI 3 GUI → 旧版核心服务** | `OmniApiClient.TryGetV2CapabilitiesAsync()` 探测 `GET /api/v2/capabilities`，遇到 404 或旧版响应自动标记 `SupportsV2 = false` 并无缝回落到 `/api/core/info`、`/api/plugins`、`/api/tasks/stream` | 已由 `OmniCoreV2ApiCompatTests.cs` 实测通过 |
| **旧版 Windows GUI / Web / CLI → 新版 V2 核心** | `/api/analyze`、`/api/download`、`/api/media/*`、`/api/tasks/*`、`/api/plugins/*`、`/api/core/*` 路径、请求体与响应结构保持完全向后兼容，新增字段对旧客户端可安全忽略 | 已由 Windows 528 项既有 pytest 与 Agent Edition CLI 29 项测试实测通过 |
| **V1 插件（`omni-plugin/v1`）→ V2 运行时** | 四端模型（Python / Kotlin / Swift / C#）自动补齐 `apiVersion=1`、`minCoreVersion="1.0.0"`、`targets`、`permissions` 默认值与 `resourceProfile="standard"`，导入/导出无损 | 已由 `test_omnicore_v2_contracts.py`、Android `OmniCoreV2ContractTest.kt`、WinUI `OmniCoreV2ContractTests.cs` 实测通过 |
| **旧版用户配置与历史任务保留** | 保持 `%LOCALAPPDATA%\OmniDownloader\` 既有配置、DPAPI 加密 Cookie 仓库与 `OMNI3:` 加密任务历史格式不变；不重建、不清空旧数据库 | 本机实装替换后实测任务、设置与会话完整保留 |
| **官方组件仓库（`OmniDownloader-Components`）** | `normalize_registry_feed` 与 WinUI `ComponentRegistryService` 直接兼容官方 V1 `registry.json`，同时增加默认兼容性拦截、SHA-256 校验、5 版本回滚与崩溃恢复 | 已由 `test_omnicore_v2_extension_center.py` 与 `OmniCoreV2ExtensionTxTests.cs` 实测通过 |
| **Agent Edition / CLI 兼容性** | `agent-harness/cli_anything/omnidownloader/` 全部核心接口与工作流无破坏 | `cli_anything/omnidownloader/tests/test_core.py` **29/29 通过** |

---

## 2. 跨平台能力差异与降级策略

| 平台 | 运行时 | 不兼容扩展处理策略 |
|---|---|---|
| **Windows** | FastAPI + 按需 Windows Job Object Python Worker 池 + Node/QuickJS + 原生直连/yt-dlp/FFmpeg | 全部 5 类 `kind` 均支持；未启用插件时 Worker 数为 0 |
| **Android** | Kotlin/Compose + 内置 QuickJS (`libqjs.so`) + 共享 OkHttp `PluginHttpBroker` + 现有 yt-dlp/FFmpeg | 无常驻 Python HTTP 服务；低内存/高温/后台时由 `RuntimeLifecycle` 自动下调并发预算；插件 `.m3u8` 不走盲目拉流而返回明确 `[UNSUPPORTED_FORMAT]` |
| **iOS** | Swift/SwiftUI + 原生解析/WKWebView + 受限 JavaScriptCore | `python` / `ytdlp` 插件明确提示“仅 Windows/Android 支持”并保留配置不执行；`unverified_local` JS 插件因 JSC 无法强杀死循环默认拒绝执行（`[ACCESS_DENIED]`） |

---

## 3. 版本号冻结声明

严格遵循仓库协作规范（`AGENTS.md`），本次 OmniCore V2 架构升级**未修改任何平台软件版本号**：
- Windows：`1.0.0`（本机正式安装入口保持 `windows/dist/1.7.65/OmniDownloader/OmniDownloader_WinUI.exe`）
- Android：`1.0`
- iOS：`1.0`
