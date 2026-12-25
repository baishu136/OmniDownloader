# OmniCore V2 实施总览与文件变更清单

本文档记录 OmniCore V2 阶段 0 至阶段 7 的分阶段实施路径、独立 Git 提交链与核心源码模块。所有阶段均经任务 Agent 实现并由独立监督 Agent（`omnicore-supervisor`）逐项审计通过后提交。

---

## 1. 分阶段提交记录

| 阶段 | 提交哈希 | 主题与核心交付 | 监督审核 |
|---|---|---|---|
| 阶段 0 | `9d1a30f` | 建立源码审查、功能矩阵、迁移计划、风险登记与性能基线 | `PASS` |
| 阶段 1 | `523e588` | 三端 Host HTTP Broker（逐跳重定向 SSRF 防护、域隔离 Cookie、4MB 流式熔断）、ReDoS 防护、取消与期限、未验证代码插件默认禁用 | `PASS` |
| 阶段 2 | `38d9361` | 共享契约 Schema、`SourceRefStore`、`OperationRecord`、Windows `plugin_adapter.py` 字段语义修复（R-04）、四端 V1/V2 清单无损往返与一致性测试 | `PASS` |
| 阶段 3 | `fe03976` | Windows `ExtensionSupervisor`、Job Object 按需 Python Worker 池、`PluginDownloader`（真实 FFmpeg 混流与严格校验）、`/api/v2/*` REST/SSE 兼容层、WinUI 能力协商与切页取消 | `PASS` |
| 阶段 4 | `83cff21` | Android `ExtensionScheduler`（防死锁优先级+老化）、`ResourceBudget`、`RuntimeLifecycle`（零初始化与内存/温控降载）、`PluginHttpBroker`（连接复用与 CAS 请求合并）、安全插件下载通道 | `PASS` |
| 阶段 5 | `8d4bb90` | 跨端统一事务扩展中心（兼容检查、依赖冲突、HMAC 签名持久化与防提权、不可变多版本快照、内容寻址防同版本覆写、原子切换与 `SWITCHING` 崩溃恢复、运行中快照锁定与按需诊断） | `PASS` |
| 阶段 6 | `fd4abe8` | 三端 14 项标准业务能力真实调用链闭环（`normalizeUrl` SSRF 防护、`detectPlatform`、`extractAudio`、`extractProfile`、`transformFormats`、`planDownload` CRLF 防护、`postProcess` 异常隔离）、Worker UTF-8 修复、B 站/WBI 9 项历史回归修复、Agent Edition CLI 验证 | `PASS` |
| 阶段 7 | 本提交 | 连续压测与 20 项故障注入测试套件、公开媒体真实下载 `media_verifier` 校验、Windows 普通正式构建与本机客户端替换验收、10 份最终交付文档与最终十维监督审核 | `CONDITIONAL PASS`（无阻断项，附 macOS/Android 真机补测条件） |

---

## 2. 核心新增与修改模块索引

### 共享核心（`shared/omni_core/`）
- `contracts/{media,task,operation,event,capabilities}.schema.json`：V2 协议单一规范真源
- `extension_specs/{permissions,runtime_profiles,dependencies}.json`：权限矩阵、移动端档位预算与依赖规范
- `conformance/`：三端一致性测试样本与回归基线
- `python/omni_shared_core/security.py`：权限模型、信任等级、`CancelToken`、`ExecutionDeadline`、ReDoS 静态防护
- `python/omni_shared_core/http_broker.py`：逐跳重定向 SSRF + 域隔离 Cookie + 4MB 流式上限 Broker
- `python/omni_shared_core/source_refs.py`：托管媒体直链/请求头/刷新配方的内存级 `SourceRefStore`
- `python/omni_shared_core/operations.py`：8 态终态不可逆 `OperationRecord` 与事件模型
- `python/omni_shared_core/supervisor.py`：有界事件环、幂等操作追踪、快照锁定与资源租约
- `python/omni_shared_core/extension_tx.py`：事务安装、签名/完整性校验、多版本快照、崩溃恢复与官方组件仓库归一化
- `python/omni_shared_core/service.py`：14 项标准能力统一门面
- `tools/check_shared_core_sync.py`：单一规范真源同步与漂移检查脚本

### Windows 后端与 WinUI 3（`windows/`）
- `windows/core/core_service.py`、`windows/core/worker_pool.py`：单例 V2 服务与按需 Windows Job Object 隔离 Python Worker 池（含 UTF-8 stdio 重配置与 `--plugin-worker` 早分流）
- `windows/engine/plugin_adapter.py`、`windows/engine/plugin_downloader.py`、`windows/engine/parser_router.py`、`windows/engine/images.py`、`windows/core/task_manager.py`：真实业务调用链、FFmpeg 混流/提取与严格产物校验
- `windows/engine/bilibili_extractor.py`：保留线程局部 Keep-Alive 连接池，兼容显式 session 替换，修复全部 9 项 B 站/WBI 历史测试
- `windows/omni_server.py`：保留全部 V1 接口，新增 `/api/v2/{capabilities,extensions,operations,runtime/status,events}` 与扩展中心治理路由
- `windows/winui3/.../ComponentRegistryService.cs`、`OmniApiClient.cs`、`PluginModels.cs`、`ComponentMarketplaceDialog.xaml(.cs)`、`SettingsPage.Plugins.cs`：V2 能力协商、组件事务/回滚/崩溃恢复与按需诊断 UI

### Android（`app/`）
- `core/scheduler/{ResourceBudget,ExecutionLease,ExtensionScheduler}.kt`：动态档位预算与防死锁优先级调度器
- `core/lifecycle/RuntimeLifecycle.kt`：前后台/内存/温控/活跃下载感知生命周期管理
- `core/network/PluginHttpBroker.kt`：共享 OkHttpClient 连接池、有界调度线程池、CAS 请求合并与代理感知 DNS
- `core/{OmniCoreService,OmniPluginStore,OmniPluginRuntime,OmniPluginModels,OmniSourceRefStore}.kt`：事务安装/回滚/崩溃恢复、运行中快照锁定与全能力接入
- `engine/{DownloadEngine,MediaAnalysisRouter,BatchDownloads,DownloadService}.kt`、`ui/screens/PluginsSettingsPage.kt`：安全插件下载通道、图文回退、异步 UI 治理

### iOS（`OmniDownloader-iOS/`）
- `Core/{OmniCoreService,OmniPluginStore,OmniPluginRuntime,OmniPluginModels}.swift`：V2 模型往返、受限 JavaScriptCore、事务安装/原子回滚/崩溃恢复、全能力对齐与 SSRF 边界
- `Engines/MediaSources.swift`、`Views/Settings/PluginsSettingsView.swift`：业务能力调用链与权限/封禁/按需诊断界面

---

## 3. 功能迁移对照表（V1 → V2）

| 能力域 | V1 实现 | V2 统一接入方式 | 向后兼容性 |
|---|---|---|---|
| URL 预处理 | 仅 `beforeAnalyze` 钩子 | `normalizeUrl` 兼容 `beforeAnalyze` + 三端 SSRF 拦截 + `exclude_ids` 去重 | 100% 兼容 V1 插件 |
| 平台识别 | 各端硬编码嗅探 | 共享 `platforms.json` + `detectPlatform` 未知站点补充插件 | 不覆盖任何内置平台 |
| 视频/音频/图文/主页解析 | 分散在路由与直连引擎 | `extractVideo` / `extractAudio` / `extractImages` / `extractProfile` 统一走 `SourceRefStore` | 全部内置解析器与回退保留 |
| 格式列表与下载规划 | 无法由扩展介入 | `transformFormats`（防 URL 注入与去重）+ `planDownload`/`beforeDownload`（白名单+防 CRLF） | 无插件时零开销直通 |
| 插件下载执行与校验 | 未闭环（直链塞入 `formatId`） | Windows `PluginDownloader` + Android `executePluginSourceDownload` + 401/403/410 自动刷新 + 严格校验 | 修复 R-04/R-05 |
| 插件与组件管理 | 独立 `PluginStore` + `ComponentRegistryService` | 事务安装/签名校验/不可变快照/原子回滚/崩溃恢复 + `normalize_registry_feed` | 保留 `.omniplugin.json` V1 格式 |
| 本地 HTTP API | `/api/*` | 保留全部 `/api/*` + 新增 `/api/v2/*` 能力协商与操作管理 | 新旧客户端双向兼容降级 |
