# OmniCore V2 统一功能共享与扩展架构设计文档

> 架构代号：**OmniCore V2 — Unified Extension & Execution Architecture**
> 基准提交：`fdcd540445f643686bf3a19ef1c01dbd175a97d2`
> 适用范围：Windows（WinUI 3 + FastAPI/Python）、Android（Kotlin/Compose + QuickJS/Chaquopy）、iOS（SwiftUI + JavaScriptCore）、Agent Edition / CLI

---

## 1. 架构目标与原则

OmniCore V2 在既有 `shared/omni_core/` 单一规范真源之上进行渐进式升级，未推倒重写或平行建立第二套核心框架，确保：

1. **功能不缩水**：完整保留三端既有视频、音频、图文、主页采集、批量任务、下载规则、Cookie 会话、FFmpeg 混流/转码/GIF、托盘与小窗播放器等全部能力。
2. **交互不卡顿**：耗时解析、扩展执行、磁盘 I/O 与网络请求全面与 UI 线程解耦；高频进度事件合并节流，终态事件零丢失。
3. **移动端不臃肿**：Android 不引入常驻 Python HTTP 服务，未启用扩展时零初始化（`OmniCoreService.getInstanceIfInitialized()`）；iOS 保持 Swift 原生运行环境，默认禁止不可强制终止的 `unverified_local` JS 任意脚本。
4. **Windows 接口稳定兼容**：完整保留 V1 REST/SSE（`/api/analyze`、`/api/download`、`/api/media/*`、`/api/tasks/*`、`/api/plugins/*`、`/api/core/*`），增量提供 `/api/v2/*` 能力协商、操作追踪与事务扩展治理接口。
5. **插件真正跨端共享**：统一的 `.omniplugin.json`（兼容 V1 与 V2 Schema）在 Python、Kotlin、Swift、C# 四套模型间无损往返序列化与执行。

---

## 2. 六层统一架构

```mermaid
flowchart TD
    UI["Windows (WinUI 3) / Android (Compose) / iOS (SwiftUI) / Agent CLI"]
    PA["Platform Adapter (WinUI OmniApiClient / Android MediaAnalysisRouter & DownloadEngine / iOS MediaResolver)"]
    API["OmniCore Service API (14 项标准能力接口 + V1/V2 协议兼容层)"]
    SUP["Extension Supervisor (操作状态机 / 取消令牌 / 期限预算 / 熔断 / 版本快照锁定 / 事务管理器)"]
    RT["Platform Runtime (Windows: FastAPI + Job Object Worker Pool | Android: ExtensionScheduler + QuickJS + PluginHttpBroker | iOS: Swift + 受限 JSC)"]
    REG["Extension Registry & Single Source of Truth (shared/omni_core/{specs,contracts,extension_specs,scripts,builtin_plugins,conformance})"]

    UI --> PA --> API --> SUP --> RT --> REG
```

### 各层职责边界

| 分层 | 核心组件 | 职责 |
|---|---|---|
| **Platform Adapter** | `windows/engine/parser_router.py`、`windows/engine/plugin_adapter.py`、`windows/engine/plugin_downloader.py`、`windows/winui3/.../OmniApiClient.cs`、`app/.../DownloadEngine.kt`、`OmniDownloader-iOS/.../MediaSources.swift` | 平台原生 UI 与系统能力对接、旧版本模型与接口映射、内置引擎与扩展路由协同 |
| **OmniCore Service API** | `shared/omni_core/python/omni_shared_core/service.py`、`app/.../core/OmniCoreService.kt`、`OmniDownloader-iOS/.../Core/OmniCoreService.swift` | 对外暴露 14 项标准能力（`normalizeUrl`、`detectPlatform`、`extractVideo`、`extractAudio`、`extractImages`、`extractProfile`、`transformFormats`、`planDownload`、`executeDownload`、`processMedia`、`verifyOutput`、`postProcess`、`cancelOperation`、`getCapabilities`） |
| **Extension Supervisor** | `shared/omni_core/python/omni_shared_core/supervisor.py`、`operations.py`、`extension_tx.py`、`app/.../core/scheduler/ExtensionScheduler.kt`、`app/.../core/lifecycle/RuntimeLifecycle.kt` | 8 态操作生命周期、全局资源预算与优先级调度、超时与取消传播、故障熔断、运行中版本快照锁定、事务性安装/更新/回滚/崩溃恢复 |
| **Platform Runtime** | Windows `windows/core/worker_pool.py`（Job Object 按需 Python Worker 池）；Android `PluginHttpBroker.kt` + QuickJS；iOS `OmniPluginRuntime.swift`（受限 JavaScriptCore） | 各平台以原生最优形态运行声明式 / JS / Python / yt-dlp 扩展 |
| **Extension Registry** | `shared/omni_core/python/omni_shared_core/plugin_store.py`、`ComponentRegistryService.cs`、`OmniPluginStore.kt`、`OmniPluginStore.swift` | 统一管理功能插件、核心引擎、组件仓库归一化（兼容 `OmniDownloader-Components` V1 `registry.json`）、信任等级与权限治理 |

---

## 3. 统一数据模型与真源同步

- **单一真源目录** `shared/omni_core/`：
  - `specs/`：`core_manifest.json`、`platforms.json`、`error_catalog.json`、`policies.json`
  - `contracts/`：`media.schema.json`、`task.schema.json`、`operation.schema.json`、`event.schema.json`、`capabilities.schema.json`
  - `extension_specs/`：`permissions.json`、`runtime_profiles.json`、`dependencies.json`
  - `conformance/`：`fixtures/`、`expected/`、`regression/`
  - `scripts/`：`omni_bridge_bootstrap.js`
  - `builtin_plugins/`：`omni-direct-media/`、`omni-og-media-sample/`
- **自动化同步与防漂移校验**：
  - `tools/package_python_extras.py` 将共享资产与 `omni_shared_core` 同步至 Android `app/src/main/assets/omni_core`、`python-extras.zip`（含 SHA-256 校验文件）与 iOS `OmniDownloader-iOS/OmniDownloader/Resources/OmniCore`。
  - `tools/check_shared_core_sync.py` 与 CI 校验三端资源、Schema、内嵌插件和 `python-extras.zip` 与真源字节级一致。

### 统一媒体来源模型（`SourceRefStore`）

- 彻底消除以原始媒体直链作为 `formatId` 的历史缺陷（R-04）。
- 所有插件解析出的真实媒体 URL、请求头、音轨地址与刷新配方由宿主内存级 `SourceRefStore` 托管，仅向 UI 与任务模型暴露非敏感 `sourceRef` / `audioSourceRef` 句柄；遇到 401/403/410 签名过期时按刷新配方重新调用对应插件刷新直链，不泄露敏感签名至普通日志或持久化文件。

### 统一 8 态操作生命周期（`OperationRecord`）

```text
QUEUED → PREPARING → RUNNING → PROCESSING → WAITING_FOR_AUTH → COMPLETED / FAILED / CANCELLED
```

- 终态（`COMPLETED` / `FAILED` / `CANCELLED`）不可逆：一旦进入 `CANCELLED`，任何晚到的异步回调或 Worker 结果均被拒绝覆写。
- 与既有 V1 `TaskStatus`（`PENDING`/`DOWNLOADING`/`PROCESSING`/`WAITING_FOR_AUTH`/`COMPLETED`/`FAILED`/`CANCELLED`）双向无损映射。
