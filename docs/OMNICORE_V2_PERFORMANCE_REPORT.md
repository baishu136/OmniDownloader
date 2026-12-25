# OmniCore V2 性能基线与升级后对比报告

> 测试环境：同一台 Windows 10 x64 本机（`Windows-10-10.0.19045-SP0`），相同正式目录 `windows/dist/1.7.65/OmniDownloader/`，相同 Release x64 非探针构建（`-p:PerformanceProbe=false`），相同用户数据目录 `%LOCALAPPDATA%\OmniDownloader`。

---

## 1. Windows 实装进程与接口对比（阶段 0 基线 vs 阶段 7 升级后）

| 观测维度 | 阶段 0 基线（`fdcd5404`） | 阶段 7 正式实装（V2） | 差值 | 验收目标（Section 16.1） | 判定 |
|---|---:|---:|---:|---|---|
| `OmniDownloader_Core.exe` 物理内存 (WS) | `85.98 MB` | **`78.92 MB`** | **`-7.06 MB`** | 增量 ≤ 15 MB | **达标（优于基线）** |
| `OmniDownloader_Core.exe` 私有内存 (PM) | `71.95 MB` | **`66.73 MB`** | **`-5.22 MB`** | 增量 ≤ 15 MB | **达标（优于基线）** |
| `OmniDownloader_Core.exe` 句柄数 | `277` | **`277`** | `0` | 无句柄泄漏 | **达标** |
| `OmniDownloader_Core.exe` 线程数 | `3` | `10` | `+7`（含 asyncio/uvicorn 线程池） | 稳定有界 | **达标** |
| `OmniDownloader_WinUI.exe` 物理内存 (WS) | `213.21 MB` | **`200.86 MB`** | **`-12.35 MB`** | 不显著退化 | **达标（优于基线）** |
| `OmniDownloader_WinUI.exe` 私有内存 (PM) | `190.88 MB` | **`188.33 MB`** | **`-2.55 MB`** | 不显著退化 | **达标（优于基线）** |
| `OmniDownloader_WinUI.exe` 句柄数 | `1544` | **`1276`** | **`-268`** | 无句柄泄漏 | **达标（优于基线）** |
| `OmniDownloader_WinUI.exe` 窗口响应 | `Responding = True` | **`Responding = True`** | 正常 | 界面响应流畅 | **达标** |
| `/api/core/info` 本地延迟 | `126 ms` | **`52–112 ms`（中位 `68 ms`）** | `-58 ms` | 不退化 | **达标** |
| `/api/plugins` 本地延迟 | `58 ms` | **`56–73 ms`（中位 `59 ms`）** | `+1 ms` | 不退化 | **达标** |
| `/api/v2/capabilities` 本地延迟 | N/A | **`53–78 ms`（中位 `62 ms`）** | 新增 | 轻量响应 | **达标** |
| 未启用代码插件时常驻 Worker 进程数 | N/A | **`0`** | `0` | 禁止默认启动空闲 Worker | **达标** |
| `winui_crash.log` 行数（总/非空） | `514 / 443` | **`514 / 443`** | **`+0`** | 零新增崩溃日志 | **达标** |

---

## 2. 连续压力测试资源趋势（`test_omnicore_v2_stress_and_faults.py`）

- **测试负荷**：连续 100 次插件解析（含媒体模型规范化与 `SourceRef` 注册）+ 连续 100 次插件启停切换 + 连续 20 次取消与晚到回调竞态。
- **实测结果**：
  - 耗时：`5.54s`（含全套 20 项故障注入）
  - 进程 RSS 增量 `< 40 MB` 且处于平稳有界区间；
  - 活跃线程增量 `<= 4`（零线程泄漏）；
  - 结束时 `activeWorkers == 0`（零孤儿 Worker 进程）；
  - 20/20 次取消竞态均保持 `CANCELLED` 终态不可覆写。

---

## 3. Android 性能与包体指标

| 观测维度 | 阶段 0 基线 | 阶段 7 最终结果 | 变化 | 验收判定 |
|---|---|---|---|---|
| `app-debug.apk` 体积 | `81,304,515 B` (77.54 MB) | **`81,518,702 B`** (77.74 MB) | **`+214,187 B` (+0.26%)** | **达标**（零新增大型运行时或重复依赖） |
| 未启用插件初始化开销 | 启动即加载 | **零初始化**（`getInstanceIfInitialized()` 为空） | 消除冗余初始化 | **达标** |
| HTTP 客户端复用与合并 | 每次调用新建 OkHttpClient | 共享连接池 + 有界 8 线程调度器 + CAS 请求合并 + 4MB 流式中断 | 消除连接/FD 泄漏 | **达标** |
| 动态预算与防死锁调度 | 无全局预算 | 节能/均衡/高性能 3 档动态评估 + 6 级优先级老化 + 跨线程重入防死锁 | 通过 `OmniCoreV2AndroidSchedulerTest.kt` | **达标** |
| **真机滑动帧率 / 高刷 P95/P99 实测** | — | **受限于本机无 Android 真机/模拟器，未执行真机帧率采样** | 诚实披露 | 需在真机 QA 环节补充 `dumpsys gfxinfo` |

---

## 4. iOS 性能与环境限制说明

- 代码级已确保：扩展未启用时不初始化 JS 上下文；`PluginsSettingsView` 诊断快照为按需刷新（无后台定时器/轮询）；未验证本地 JS 脚本默认拒绝执行，规避 JSC 死循环阻塞线程风险。
- **环境限制诚实声明**：本机为 Windows 10，无 macOS/Xcode 环境，未执行 `xcodebuild` 真机/模拟器启动耗时与 Instruments 内存采样，该项需在 `macos-15` CI 或 macOS 开发机补测。
