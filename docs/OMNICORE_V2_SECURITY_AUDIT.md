# OmniCore V2 安全审计与风险修复报告

> 审计基准：阶段 0 风险登记（`docs/OMNICORE_V2_RISK_REGISTER.md`）+ 阶段 1–6 独立监督 Agent 逐阶段审计结果

---

## 1. 安全边界与诚实声明

1. **进程隔离 ≠ 内核安全沙盒**（Section 9.2 & 20.9）：
   - Windows `IsolatedPythonWorkerPool` 提供操作系统进程级隔离（`-I` 隔离启动、精简环境变量剥离凭据变量、独立临时目录、Windows Job Object `KILL_ON_JOB_CLOSE` 与 256MB 内存上限、严格超时强杀与崩溃自动恢复），避免单插件崩溃或死循环拖垮主服务，并阻止直接访问主进程内存与 DPAPI 会话对象；
   - 该机制并非 AppContainer/内核级沙盒，因此 `python` 与 `ytdlp` 扩展在三端均明确标注为高权限扩展（`isHighPrivilege = true`），外部导入默认禁用，必须经用户显式授权方可启用。
2. **iOS JavaScriptCore 执行限制**（Section 11）：
   - JavaScriptCore 无法在 iOS 上对死循环脚本实施可靠的强制中止，因此 `OmniPluginRuntime.swift` 默认禁止运行 `unverified_local` JS 脚本（仅放行内置可信或官方签名扩展），严禁把不可强制终止的后台线程包装为“超时沙盒”。

---

## 2. 关键安全风险修复台账

| 风险 ID | 原始风险描述 | 修复落地位置 | 验证结果 |
|---|---|---|---|
| **S-01** | 插件 Cookie 按原始输入平台全量注入所有后续请求，导致跨站/跨域凭据泄露或绕过用户 Cookie 禁用开关 | `http_broker.py`、`plugin_adapter.py`、`PluginHttpBroker.kt`、`OmniPluginRuntime.swift` | 全部请求强制走三端 Host HTTP Broker；逐跳校验 `session.request` 权限、平台禁用总开关、同平台域名白名单、RFC 6265 路径、Secure/HTTPS 与有效期；剥离响应 `Set-Cookie` |
| **S-02** | 自动重定向与 DNS 解析缺少 SSRF 防护（可能跳转至 `127.0.0.1`、私网、IPv6 映射地址、CGNAT `100.64.0.0/10`、云元数据 `169.254.169.254`） | `http_broker.py`、`PluginHttpBroker.kt`、`DownloadEngine.kt`、`OmniPluginRuntime.swift` | 禁用自动重定向，改为手工逐跳（≤5 跳）校验；覆盖 IPv4、`inet_aton` 非常规写法、IPv6 映射地址、CGNAT 与直连 `PUBLIC_ONLY_DNS` |
| **S-03** | `normalizeUrl` / `beforeAnalyze` 可将公网链接改写为内网/回环地址实施二次 SSRF | `service.py`、`OmniCoreService.kt`、`OmniCoreService.swift` | 三端采纳改写 URL 前均强制通过 `assert_public_http_url` / `assertPublicHttpUrl` 校验，非法改写直接拒绝并保留原 URL |
| **S-04** | `planDownload` / `beforeDownload` 存在敏感 Header 注入与 CRLF 走私风险 | `service.py` | 仅合入白名单字段；剥离 `Cookie`/`Authorization`/`Proxy-Authorization`/`Host`；强制键名正则 `^[A-Za-z0-9-]+$` 并拦截 `\r`/`\n`/`\x00` |
| **S-05** | 声明式正则存在 ReDoS 拒绝服务风险，超大响应可能导致 OOM | `security.py`、`OmniPluginModels.kt`、`OmniPluginModels.swift`、`http_broker.py`、`PluginHttpBroker.kt` | 正则长度上限 256 字符、静态拒绝嵌套量词与量词内反向引用、扫描窗口上限 512 KB；HTTP 响应流式读取并在超过 4 MB 时立即中断连接 |
| **S-06** | 信任等级可通过普通接口提权，或磁盘脚本被篡改后仍沿用已验证等级 | `plugin_store.py`、`extension_tx.py`、`OmniPluginStore.kt`、`OmniPluginStore.swift`、`omni_server.py` | `patch_plugin`/`set_trust_and_revoke`/`setTrustLevel` 禁止提权（HTTP 403 `[ACCESS_DENIED]`）；`verifiedTrustLevel` 绑定 `verifiedSha256`，`reload()` 时重算载荷哈希，磁盘篡改立即降级为 `unverified_local` |
| **S-07** | 历史快照被篡改或路径穿越可能污染回滚结果；`SWITCHING` 崩溃遗留 `.swap` 可能导致幽灵插件加载 | `extension_tx.py`、`OmniPluginStore.kt`、`OmniPluginStore.swift`、`ComponentRegistryService.cs` | `reload()` 跳过 `.` 隐藏目录；启动恢复优先从 `.bak`/`.rbbak`/`.replace-*` 还原缺失目录再清理临时目录；回滚前强制校验文件存在、路径包含与 SHA-256 一致性，保留 `blocked` 状态 |
| **S-08** | 敏感媒体直链、Cookie、授权头暴露于普通日志或 `formatId` | `source_refs.py`、`errors.py`、`plugin_adapter.py`、`OmniSourceRefStore.kt` | 直链与请求头由 `SourceRefStore` 内部托管，`transformFormats` 拦截 URL 作为 `formatId`，日志统一经 `sanitize` / `LogSanitizer` 脱敏 |
| **S-09** | 取消请求错误触发插件熔断或被晚到回调覆写为成功 | `service.py`、`supervisor.py`、`OmniCoreService.kt`、`task_manager.py` | `CANCELLED` 永不计入熔断器故障；终态不可逆；`postProcess` 使用 `except BaseException:` 彻底隔离 |

---

## 3. 安全回归验证结论

- 阶段 1 安全套件（`test_omnicore_v2_security.py`、`OmniCoreV2SecurityTest.kt`）、阶段 5 扩展中心安全套件（`test_omnicore_v2_extension_center.py`、`OmniCoreV2ExtensionCenterTest.kt`、`OmniCoreV2ExtensionTxTests.cs`）、阶段 6 能力边界套件（`test_omnicore_v2_capabilities.py`、`OmniCoreV2CapabilitiesTest.kt`）与阶段 7 20 项故障注入套件（`test_omnicore_v2_stress_and_faults.py`）**100% 通过**。
- 无已知发布阻断级安全漏洞。
