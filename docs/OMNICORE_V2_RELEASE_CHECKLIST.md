# OmniCore V2 发布与交付核对清单

---

## 1. 核心架构与功能完整性核对

- [x] 基于既有 `shared/omni_core/` 渐进式升级，未推倒重写、未建第二套平行核心
- [x] 未修改任何平台软件版本号（Windows `1.0.0` / `1.7.65` 正式路径、Android `1.0`、iOS `1.0`）
- [x] 14 项标准能力接口全部完成契约定义与真实业务调用链接入（无“空声明未接入”现象）
- [x] 统一媒体来源模型（`SourceRefStore`）与 8 态终态不可逆操作模型（`OperationRecord`）三端落地
- [x] 全部既有下载、图文、合集、主页、批量、下载规则、Cookie 会话、FFmpeg/GIF、桌面托盘与播放器功能完整保留

## 2. 安全硬门槛核对

- [x] 三端 Host HTTP Broker 逐跳重定向 SSRF 防护（≤5 跳、DNS/IPv4/IPv6 映射/CGNAT/元数据）+ 4MB 流式熔断
- [x] 逐跳 `session.request` + 同平台域/路径/Secure Cookie 隔离 + 禁用总开关彻底阻断
- [x] 三端 `normalizeUrl` 禁止内网/回环 SSRF 改写；`planDownload` 拦截敏感头与 CRLF 注入
- [x] 签名信任等级（`verified_official`/`verified_third_party`）持久化绑定载荷 SHA-256，磁盘篡改自动降级，普通接口禁止提权（HTTP 403）
- [x] 未验证代码插件外部导入默认禁用；iOS 默认禁止不可强制终止的 `unverified_local` JS 脚本
- [x] 诚实声明 Windows Job Object Worker 为进程隔离而非内核安全沙盒

## 3. 性能、稳定性与 Windows 本机实装收尾核对

- [x] 100x 连续解析 + 100x 连续启停 + 20x 取消竞态 + 20 项故障注入测试全部实跑通过
- [x] 真实公开 B 站视频端到端解析、下载、FFmpeg 混流与 `media_verifier.probe()` 校验通过
- [x] Windows 普通正式构建（不含 `PERFORMANCE_PROBE`）：`OmniDownloader_Core.exe` + `OmniDownloader_WinUI.exe`（Release x64）0 警告 0 错误
- [x] 本机客户端替换前确认活动下载为 `0`，安全退出旧进程并释放句柄
- [x] 已保留完整可恢复备份：`C:\Users\GUDGA\.gemini\antigravity\brain\2641342b-70d0-4dd8-b455-9622fb97c686\scratch\backup_win_client_1.7.65_20261225`
- [x] 未触碰 `%LOCALAPPDATA%\OmniDownloader` 用户配置、Cookie 与任务数据
- [x] 已从正式路径 `windows/dist/1.7.65/OmniDownloader/OmniDownloader_WinUI.exe` 真实启动运行
- [x] 实装验收确认：界面正常响应（`Responding=True`）、本地 Core V2 连接成功（`arch=v2`、`activeWorkers=0`）、Core/WinUI 内存均优于阶段 0 基线、`winui_crash.log` 增量 `0`

## 4. 最终 10 份交付文档齐全性核对

- [x] `docs/OMNICORE_V2_ARCHITECTURE.md`
- [x] `docs/OMNICORE_V2_IMPLEMENTATION.md`
- [x] `docs/OMNICORE_V2_API.md`
- [x] `docs/OMNICORE_V2_PLUGIN_SDK.md`
- [x] `docs/OMNICORE_V2_FEATURE_MATRIX.md`
- [x] `docs/OMNICORE_V2_COMPATIBILITY.md`
- [x] `docs/OMNICORE_V2_SECURITY_AUDIT.md`
- [x] `docs/OMNICORE_V2_PERFORMANCE_REPORT.md`
- [x] `docs/OMNICORE_V2_TEST_REPORT.md`
- [x] `docs/OMNICORE_V2_RELEASE_CHECKLIST.md`

## 5. 环境限制与待在对应平台补测项

- [ ] **macOS / Xcode**：在 `macos-15` CI 或 macOS 主机执行 `xcodebuild test` 运行 `OmniCoreUnifiedTests`
- [ ] **Android 真机**：在实体 Android 设备（含高刷屏）补充滑动帧率 `dumpsys gfxinfo` 与温控/低内存实测

## 6. 仓库发布策略

- 遵循 `AGENTS.md` 与 Section 20.17：仅执行分阶段本地 Git 提交；**不创建标签、不发布 Release、不未经授权覆盖生产组件仓库或强制推送远程**。
