# OmniCore V2 自动化测试、故障注入与真实网络验收报告

> 严格遵循 Section 18 与 Section 20.18：离线可重复固定样本测试与真实外网端到端验收分开记录；所有结果均为真实命令输出，零虚构。

---

## 1. 离线自动化测试总览

| 套件 / 模块 | 执行命令 | 实测结果 | 备注 |
|---|---|---|---|
| **共享核心真源同步校验** | `.venv\Scripts\python.exe tools\check_shared_core_sync.py` | **PASS**（退出码 0） | `SHARED_CORE_SYNC_OK`（497 文件、`python-extras.zip` 字节级一致） |
| **OmniCore V2 专项测试（Python）** | `pytest windows/tests/test_omnicore_v2_{security,contracts,windows,extension_center,capabilities,stress_and_faults}.py` | **26/26 PASSED** | 覆盖安全、契约、Windows Worker/下载器、扩展中心事务、14 项能力、100x 压测与 20 项故障注入 |
| **Windows B 站与 WBI 历史测试** | `pytest windows/tests/test_bilibili_analyze_routing.py windows/tests/test_update.py` | **44/44 PASSED** | 修复阶段 0 基线遗留的全部 9 项失败（未改动任何既有测试断言） |
| **Windows 后端全量回归** | `pytest windows/tests --ignore=test_browser_login.py --ignore=test_localization_catalog.py` | **528/528 PASSED** | 另 2 项既有基线外围问题见下方“已知遗留限制” |
| **Agent Edition / CLI 测试** | `PYTHONPATH=agent-harness pytest agent-harness/cli_anything/omnidownloader/tests/test_core.py` | **29/29 PASSED** | 验证 Agent CLI 与 V2 核心 100% 兼容 |
| **WinUI 3 .NET 单元测试** | `dotnet test windows/winui3/tests/OmniDownloader.WinUI.Tests/OmniDownloader.WinUI.Tests.csproj` | **430/430 PASSED** | 含 V2 能力协商、兼容降级、组件事务/回滚/崩溃恢复测试 |
| **WinUI 3 Release x64 正式发布** | `dotnet publish ... -c Release -r win-x64 -p:Platform=x64 -p:PerformanceProbe=false --self-contained true` | **BUILD SUCCEEDED**（0 警告、0 错误） | 已替换至本机正式目录并真实启动验收 |
| **Windows Core PyInstaller 打包** | `.venv\Scripts\python.exe windows\build_release.py --mode core` | **BUILT OK** | 隔离端口启动并验证 V1/V2/诊断接口全部 200 OK |
| **Android JVM 全量单元测试** | `subst X: "<repo>"` 后于 `X:\` 运行 `.\gradlew.bat :app:testDebugUnitTest --rerun --no-daemon`（或在中文路径下附加 `"-Dorg.gradle.jvmargs=-Xmx3072m"` 避免 Windows GBK/UTF-8 `@argfile` 编码冲突） | **387/387 PASSED** | 含安全、契约、调度器/性能、扩展中心、能力边界测试 |
| **Android Debug APK 构建** | `.\gradlew.bat :app:assembleDebug --no-daemon` | **BUILD SUCCESSFUL** | 产物体积 `81,518,702 B`（+0.26%） |

---

## 2. Section 17 故障注入 20 场景验收明细（离线受控环境）

全部 20 项故障注入场景已固化于 `windows/tests/test_omnicore_v2_stress_and_faults.py` 与各阶段 V2 套件并实跑通过：

1. **JS 无限循环**（超时中断，检测本机 JS 引擎自动执行）— **通过**
2. **Python 无限循环**（Job Object Worker 超时强杀，`activeWorkers == 0`）— **通过**
3. **插件运行时崩溃**（异常隔离，主服务不受影响）— **通过**
4. **Worker 硬崩溃 `os._exit(77)`**（自动回收，后续调用正常恢复）— **通过**
5. **HTTP 超时**（受控慢速本地服务触发 `PluginTimeoutError`）— **通过**
6. **网络中断 / 连接重置**（立刻释放连接并上报错误）— **通过**
7. **超大响应 (>4MB)**（流式读取中途触发 4MB 上限中止，不完整缓存在内存）— **通过**
8. **无效 JSON 响应**（声明式 `http_json` 报错隔离，不崩溃）— **通过**
9. **非法插件输出**（URL 注入 `formatId` / 空列表均被拦截并回退保留原格式）— **通过**
10. **文件写入失败**（目标异常不产生伪造成功状态）— **通过**
11. **磁盘空间不足 `ENOSPC`**（导出异常后 `.part` 清理干净，无损坏成品）— **通过**
12. **扩展依赖缺失 / 版本冲突**（`[DEPENDENCY_CONFLICT]` 拒绝安装）— **通过**
13. **扩展版本 / 平台不兼容**（`[INCOMPATIBLE_EXTENSION]` 拒绝安装）— **通过**
14. **更新中途 `SWITCHING` 崩溃重启恢复**（从 `.bak`/`.replace-*` 还原活动目录并清理 `.swap`/`staging`）— **通过**
15. **更新 SHA-256 / HMAC 校验失败**（`[INTEGRITY_FAILED]` 拒绝，活动版本零损毁）— **通过**
16. **取消与晚到完成回调竞态**（20 轮压测 `CANCELLED` 终态 100% 不可覆写）— **通过**
17. **未授权凭据访问**（无 `session.request` 权限收到空 Cookie，`planDownload` 剥离凭据头与 CRLF）— **通过**
18. **不安全网络重定向 / SSRF**（302 跳转与 `normalizeUrl` 改写至 `127.0.0.1` / `169.254.169.254` 均被拦截）— **通过**
19. **SSE 断线重连回放**（`_V2EventStreamBuffer` 优先保终态，按序号去重补发）— **通过**
20. **核心服务优雅重启恢复**（`shutdown` 后重启 0 残留 Worker，已安装扩展完好加载）— **通过**

---

## 3. 真实公网媒体端到端验收（与离线测试严格分离）

- **测试样本**：公开可访问 B 站视频 `https://www.bilibili.com/video/BV1GJ411x7h7`
- **执行链路**：`parser_router.route()`（完整经过 OmniCore V2 `normalizeUrl` → 插件链 → `BilibiliDirectExtractor` → `transformFormats`）→ `BilibiliDirectExtractor.download()`（DASH 音视频分离流下载 + FFmpeg 混流）→ 文件魔数与 `media_verifier.probe()` 校验
- **客观实测结果**：
  - 解析耗时：`906.0 ms`，命中 `resolver=bilibili`，识别 6 个视频格式、3 个音频格式
  - 下载并混流耗时：`3047.0 ms`
  - 成品文件：`【官方 MV】Never Gonna Give You Up - Rick Astley.mp4`
  - 实际大小：`14,767,125 bytes`（`14.08 MB`）
  - 容器魔数：`b'ftyp'`（合法 MP4）
  - `media_verifier.probe`：`width=640, height=360, audio=True, duration=212.31s`

---

## 4. 已知遗留限制与未覆盖环境项（诚实声明）

1. **既有非 V2 外围测试（修改前基线已存在，未删改测试）**：
   - `windows/tests/test_browser_login.py::test_pinterest_is_excluded_from_cookie_and_browser_login_services`：基线源码 `session_store.py` 已正式支持 Pinterest 登录，与早期排除测试冲突；遵循“不删功能、不弱化测试”原则未擅自修改。
   - `windows/tests/test_localization_catalog.py`：基线已有约 1900 条 iOS 1.0 界面多语词条待补齐翻译（非本次 V2 架构引入缺陷）。
2. **缺少平台 SDK / 硬件的环境限制**：
   - **macOS / Xcode**：当前为 Windows 10 主机，无法运行 `xcodebuild test`，iOS 端已通过跨端规范同步检查与独立监督逐行静态审查，需在 `macos-15` CI 补充实际编译与 `OmniCoreUnifiedTests`。
   - **Android 真机 / 模拟器**：当前无外接 Android 设备，已完成全部 387 项 JVM 单元测试与 `:app:assembleDebug` 打包，真机滑动帧率与温控降载需在实体机补充验证。
