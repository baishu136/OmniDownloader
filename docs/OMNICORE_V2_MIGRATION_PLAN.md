# OmniCore V2 渐进式迁移实施计划

> 原则：在现有 `shared/omni_core/` 与三端宿主上渐进演进，**禁止推倒重写、禁止平行建设第二套核心、不私自修改软件版本号**。每个阶段独立实现、测试、由独立监督 Agent 审核并独立提交，可逐阶段回滚。

---

## 阶段 0：基线建立（当前阶段）
- **目标**：拉取并锁定最新源码基线（`fdcd540445f643686bf3a19ef1c01dbd175a97d2`），审阅伴生仓库（`OmniDownloader-Components`、`OmniDownloader-Agent-Edition`）与全部三端源码，采集性能与测试基线。
- **产物**：`docs/OMNICORE_V2_{BASELINE,FEATURE_MATRIX,MIGRATION_PLAN,RISK_REGISTER}.md`。
- **退出门禁**：监督 Agent 核实基线数据与源码一致，签发 `PASS`。

## 阶段 1：核心安全修复
- **目标**：先堵住所有安全与资源泄漏硬伤，建立发布级安全底线。
- **关键改动**：
  1. **统一 Host HTTP Broker（三端）**：每次请求与每次重定向均校验：插件 ID、权限（`network` / `network.domain` / `session.request`）、目标域名/协议、DNS 解析公网 IP（防 SSRF & DNS Rebinding 重定向）、按实际目标域名与路径动态匹配 Cookie（彻底禁止把源站 Cookie 注入插件访问的第三方域名）、尊重用户平台 Cookie 禁用门控、强制流式字节上限（严禁先读全量响应再判大小）。
  2. **信任等级与最小权限体系**：引入 `trustLevel`（`trusted_builtin` / `verified_official` / `verified_third_party` / `unverified_local` / `blocked`）与 8 项最小权限；未验证本地代码插件默认不启用（或必须显式授权）；声明式插件增加正则长度与回溯保护。
  3. **统一超时与取消传播**：引入 `ExecutionDeadline` + `CancelToken`，所有网络请求、子进程与 RPC 继承剩余时间；增加单次解析总插件耗时上限；取消操作绝不计入熔断器故障。
  4. **三端定点安全加固**：
     - Windows：将 `omni_server.py:2875-3053` 中所有插件/规范同步磁盘操作移出 asyncio 事件循环（`asyncio.to_thread`）；统一日志与错误脱敏；`js_runtime.py` 增加并发有界 `stderr` 排空防管道死锁。
     - Android：消除 `OmniPluginRuntime.kt:469-497` 每次请求新建 `OkHttpClient`，改为共享连接池 + 逐跳重定向 SSRF/Cookie 校验 + 流式字节上限 + 可取消 `Call`；QuickJS 子进程增加并发有界 `stderr` 排空。
     - iOS：`OmniPluginRuntime.swift` 补齐 `getaddrinfo` DNS 解析与 IPv6 映射地址（`::ffff:`）SSRF 校验、逐跳重定向代理、共享 `URLSession` + 流式上限、`fetchTextSync` 超时强制 `task.cancel()`、`session.request` 权限门禁；默认拒绝执行 `unverified_local` 的任意 JS 代码，并引入受控执行期限保护。
- **验证与门禁**：新增安全与故障注入自动化测试（跨域 Cookie 泄露、302 跳转回环 SSRF、超大流式响应、超时/取消不触发熔断、权限拒绝），监督 Agent 独立审计复现 → 提交。

## 阶段 2：共享协议统一
- **目标**：建立 V2 媒体源、任务、操作、事件与能力统一契约，保持 V1 `.omniplugin.json` 100% 向后兼容。
- **关键改动**：
  1. 新增 `shared/omni_core/contracts/`（`media.schema.json`、`task.schema.json`、`operation.schema.json`、`event.schema.json`、`capabilities.schema.json`）、`shared/omni_core/extension_specs/`（`permissions.json`、`runtime_profiles.json`、`dependencies.json`）与 `shared/omni_core/conformance/`（跨端固定夹具与预期输出）。
  2. **修复媒体与格式模型字段语义 + 宿主托管 `SourceRefStore`**：停止把原始 URL 作为 `formatId`；三端统一 `schemaVersion: 2` 媒体模型与 `SourceRefStore`（内部托管真实 URL、Headers、凭据引用、有效期与刷新配方，UI/日志/持久化不泄露敏感直链），修复 Windows `plugin_adapter.py` 丢失 `size_bytes` / `is_video_only` / `duration_text` 问题。
  3. **V1/V2 插件清单无损往返**：Python、Kotlin、Swift、C# 四端同步支持 `apiVersion`、`minCoreVersion`、`architectures`、`permissions`、`dependencies`、`resourceProfile`、`trustLevel`、`artifacts`、`sha256`、`signature`，导入导出零字段丢失。
  4. 新增 `tools/check_shared_core_sync.py` 校验三端共享资源零漂移，并纳入跨端一致性测试。
- **验证与门禁**：四端模型序列化/反序列化往返测试 + 共享同步校验 + 监督 Agent 审核 → 提交。

## 阶段 3：Windows 专项
- **目标**：落地 `ExtensionSupervisor`、按需隔离 Worker 池、插件全链路下载打通与 V2 接口兼容层，保证流畅度不退化。
- **关键改动**：
  1. **`ExtensionSupervisor`**：统一编排扩展调度、全局并发预算、权限校验、期限/取消、熔断与任务版本快照（不取代 `TaskManager`，而是为其提供扩展执行治理）。
  2. **按需隔离 Worker (`worker_pool.py`)**：将不可信 Python 插件移出主 FastAPI 进程，在独立子进程中执行；绑定 Windows Job Object (`KILL_ON_JOB_CLOSE`)、超时强杀进程树、空闲自动回收（无任务零常驻 Worker），并如实声明操作系统级进程隔离边界而非伪装完整内核沙盒。
  3. **打通插件媒体真实下载链路**：`TaskManager._process_task()` 支持解析并下载托管于 `SourceRefStore` 的插件媒体（携带声明请求头、支持 `sourceRef` 失效自动刷新、走 `FFmpegHelper` 封装与 `media_verifier` 校验、支持取消清理临时文件）。
  4. **V2 兼容 API**：在保留全部 V1 接口基础上按需新增 `/api/v2/capabilities`、`/api/v2/extensions`、`/api/v2/operations`（含查询与取消）、`/api/v2/runtime/status`、`/api/v2/events`（含断线恢复与终态优先），WinUI `OmniApiClient` 与 `SettingsViewModel` 接入页面切换取消保护防旧请求覆盖。
- **验证与门禁**：Windows pytest + WinUI tests + API 新旧兼容测试 + 监督 Agent 审核 → 提交。

## 阶段 4：Android 专项
- **目标**：建立 Android 轻量全局资源调度器、共享网络代理、QuickJS 生命周期优化与内存压力响应，保证移动端低占用高流畅。
- **关键改动**：
  1. 新增 `core/scheduler/`（`ExtensionScheduler.kt`、`ResourceBudget.kt`、`ExecutionLease.kt`）、`core/network/PluginHttpBroker.kt`、`core/lifecycle/RuntimeLifecycle.kt`。
  2. 接入 `OmniApp.onTrimMemory()`，根据设备内存等级、前后台状态、内存压力动态收敛插件并发与缓存，不干扰用户合法下载并发，避免嵌套申请死锁。
  3. 优化 QuickJS 路径：内存缓存已校验桥接脚本、限制子进程并发数、并行消费并截断 stdout/stderr 防止管道阻塞、超时/取消立即回收进程树；无启用插件时零运行时初始化。
  4. 补齐 `DownloadEngine.kt` 对 V2 `SourceRef` 媒体下载与 `BatchDownloads.kt` 图文插件钩子的完整打通；清理 `PluginsSettingsPage.kt` 退出时的临时状态。
- **验证与门禁**：Android JVM 单元测试 + `:app:assembleDebug` + 监督 Agent 审核 → 提交。

## 阶段 5：统一扩展中心
- **目标**：将 `PluginStore` 与 `ComponentRegistryService`（对接 `OmniDownloader-Components`）统一到同一扩展协议，建立安全安装事务与回滚能力。
- **关键改动**：
  1. 统一扩展目录与兼容适配器：支持 `OmniDownloader-Components` `registry.json` 与 `.omniplugin.json` 统一展示、兼容性检测（`minCoreVersion` / `targets` / `architectures`）、依赖检查与 SHA-256 / 签名校验。
  2. 事务式更新与回滚：暂存目录下载 → 校验哈希/签名 → 健康检查 → 原子切换活动版本 → 运行任务持有旧版本快照 → 失败自动回滚与启动中断恢复。
  3. 三端设置页整合（保持现有原生视觉语言，不重做全局 UI）：按功能扩展 / 核心引擎 / 运行环境 / 信任与权限 / 按需诊断呈现，页面退出停止采样。
- **验证与门禁**：更新中断恢复/哈希篡改拒绝/版本回滚/运行任务快照保护自动化测试 + 监督 Agent 审核 → 提交。

## 阶段 6：业务扩展接入与历史测试修复
- **目标**：将核心能力接口（`normalizeUrl`、`detectPlatform`、`extractVideo`、`extractAudio`、`extractImages`、`extractProfile`、`transformFormats`、`planDownload`、`executeDownload`、`processMedia`、`verifyOutput`、`postProcess`、`cancelOperation`、`getCapabilities`）逐步通过适配器接通到真实业务链路（含 `transformFormats` 与 `beforeDownload` 实际执行），同时修复 7 项 `test_bilibili_analyze_routing.py` 旧测试桩问题确保回归套件全绿。
- **验证与门禁**：全量 Windows/WinUI/Android/iOS(静态+同步) 回归通过 + 监督 Agent 审核 → 提交。

## 阶段 7：最终验收、本机替换与全套交付文档
- **目标**：执行连续压测（100x 解析、100x 启停、取消重试竞态）、20 项故障注入测试、跨端一致性验收、公开真实媒体端到端下载校验；构建无 `PERFORMANCE_PROBE` 正式 Windows 客户端，备份并替换本机 `windows/dist/1.7.65/OmniDownloader/`，真实启动与性能对比验收；交付全部 10 份最终技术文档：
  - `docs/OMNICORE_V2_ARCHITECTURE.md`
  - `docs/OMNICORE_V2_IMPLEMENTATION.md`
  - `docs/OMNICORE_V2_API.md`
  - `docs/OMNICORE_V2_PLUGIN_SDK.md`
  - `docs/OMNICORE_V2_FEATURE_MATRIX.md`
  - `docs/OMNICORE_V2_COMPATIBILITY.md`
  - `docs/OMNICORE_V2_SECURITY_AUDIT.md`
  - `docs/OMNICORE_V2_PERFORMANCE_REPORT.md`
  - `docs/OMNICORE_V2_TEST_REPORT.md`
  - `docs/OMNICORE_V2_RELEASE_CHECKLIST.md`
  并由独立监督 Agent 执行最终 10 维审核，签发正式结论。
