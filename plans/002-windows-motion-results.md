# Windows 客户端动画与渲染优化验收

日期：2026-11-29。基准为本轮开始时的完整工作区，包含上一轮已完成的性能优化和用户已有改动。原版发行程序及用户数据保持原状。

## 实现

- 新增轻量 `Motion` 与 `MotionProfile`，统一自定义动效的语义时长：反馈 100ms、状态 120ms、提示 160ms、面板 210ms、页内切换 220ms。采用由快到慢的曲线和 4–6px 小幅位移。现有 WinUI 页面导航、菜单、弹窗和按钮模板继续复用原生机制。
- 自定义透明度和位移动画从当前合成值重新定向；替换前解除旧完成回调，避免旧动画错误关闭新面板。重复目标不重复启动；隐藏立即释放命中测试；卸载、隐藏窗口或关闭动画时直接收敛至最终状态。
- 侧栏指示器合并排队的几何更新，按最新目标移动，移除 1.42 倍拉伸。下载合集展开、媒体信息、设置子页、播放提示及通知使用同一入口，最终尺寸、颜色、材质和布局保持原有定义。
- 设置页重新显示时不再强制将 6 个下拉框的选择清空后恢复；语言变化后仍执行必要的显示文本刷新。已加载本地化元素直接注册所属窗口根，避免每次导航逐个遍历祖先。
- 监听 Windows 动画设置；自定义合成动画及两种现有卡片模板的原生反馈同步更新。没有引入动画框架、常驻渲染回调、额外刷新定时器或全组件独立合成层。

## 测量方法

机器：Windows 10 19045、i5-12600K（10 核 / 16 线程），安装 RTX 4060 Ti / UHD 770 及虚拟显示适配器。DWM 报告刷新率为 **240Hz**；这不是分别切换物理 60/120/144Hz 显示器的认证。

在两个独立源代码副本上构建相同的 Release 诊断工作负载，每次使用全新隔离状态及独占核心服务。300 条历史任务，20 个高频更新任务；每轮 1400 个真实 UI SSE 处理入口事件。覆盖导航、侧栏、调整尺寸、滚动、并发更新、快速反向显示、按钮与菜单。每项先预热一次，再取 5 次测试的中位数；最后两版分别运行 60 秒连续导航及 2 秒完全空闲观察。

外部 Windows Graphics Capture 仅观察测试程序自己的窗口，通过合成时间戳和像素哈希区分静态重复捕获与实际画面变化。**捕获回调频率不作为应用 FPS。** UI 调度延迟来自后台投递至真实 UI 队列的回调；它不是鼠标输入到屏幕呈现的端到端延迟。CPU 为目标进程所有线程的累计 CPU 时间，GPU 为目标进程引擎计数器之和，不包含共享 DWM 和观察器开销。两版均承担相同观察条件。

## 最终对照结果

| 场景 | UI 调度延迟 P95，ms（前 → 后） | CPU 时间，ms（前 → 后） | 变化帧间隔 P95，ms（前 → 后） |
| --- | ---: | ---: | ---: |
| 10 次快速导航 | 70.219 → 59.062 | 1203.125 → 1140.625 | 4.216 → 8.255 |
| 8 次侧栏开合 | 4.310 → 2.959 | 468.750 → 468.750 | 4.211 → 4.187 |
| 8 次窗口尺寸变化 | 4.199 → 7.326 | 343.750 → 359.375 | 不作为连续动画帧率 |
| 10 次快速滚动 | 10.687 → 9.081 | 703.125 → 734.375 | 4.197 → 4.187 |
| 高频任务更新 + 导航 | 34.343 → 39.229 | 1156.250 → 1015.625 | 4.202 → 4.190 |
| 反向显示 + 按钮 / 菜单 | 0.738 → 1.106 | 484.375 → 562.500 | 4.221 → 4.217 |
| 60 秒连续导航 | 111.027 → 52.437 | 72921.875 → 58437.500 | 4.219 → 4.197 |

连续操作的调度延迟 P95 降低 **52.8%**，CPU 时间降低 **19.9%**；最大调度延迟从 249.447ms 降至 127.774ms。快速导航 P95 降低 15.9%；同一固定导航批次的本地化根注册耗时从 18.900ms 降至 0.968ms（降低 94.9%）。60 秒测试是固定时间、循环导航的压力观察，不是数小时稳定性或相同完成操作数量的单次操作成本证明。

全部固定场景的 CPU 时间中位数合计为 4359.375 → 4281.250ms（降低 1.8%）。收益并非每个指标均有改善：反向反馈场景 CPU 增加 78.125ms，滚动增加 31.250ms，尺寸变化增加 15.625ms；并发场景的 UI P95 增加 4.886ms。快速导航变化帧间隔 P95 增大，但 P99 约为 8.36ms，未体现同幅度的尾部变化。保留这些波动，不宣称所有场景和所有分位数都更快。

连续操作 GPU 引擎利用率中位数为 1.871% → 1.836%，P95 为 2.425% → 2.233%。固定导航阶段私有内存为 239.465 → 237.570MiB；压力结束为 251.672 → 257.516MiB（增加 5.844MiB，2.3%）。没有显著的整体 CPU/GPU 增长，但不据此声称内存下降或不存在长期泄漏。

两版最终空闲观察均为：**0 次画面变化、0 次布局更新、0ms 进程 CPU 增量、目标 GPU 计数为 0**。优化版未留下运行中的自定义动画。

在 30 次显示反向请求中，请求后 25ms 内的绿色测试面板逆向亮度下降 P95 从 96 降至 25（8 位通道差值，减少 74.0%）。这是通过实际生产动画入口进行的合成输出对照，包含提交延迟，不等同于闪烁次数或全界面视觉质量评分。

滚动、侧栏、并发更新和压力场景的变化帧间隔 P95 约 4.2ms，导航 P95 约 8.3ms。它们支持本机高刷新合成的表现；不能据此保证任意硬件、所有操作、全天运行均稳定 60/120/144 FPS。窗口每 125ms 离散调整一次尺寸，间隔中的静止画面不能算掉帧。

## 已完成回归

- 53 项 Core 测试、169 项后端测试通过；后端 8 条现有弃用警告不影响通过。
- 20 项原生 UI 检查通过：反向显示、隐藏命中测试、卸载旧回调、系统禁用动画立即收敛与显示、原生反馈时长归零与恢复、通知替换和关闭、媒体信息面板、原生弹窗、真实合集明细展开与折叠、语言切换、缓存设置页不重置选择、任务文本保持、隐藏窗口不启动动画，以及无遗留自定义动画。优化版测试状态目录没有 UI 异常日志。
- 上一轮原生性能回归通过：60/60 前台与恢复后最新 SSE 值、隐藏时 0 次属性通知、删除后不复活、96 个取消图像请求无已完成任务滞留、16MiB 缓存上限、24 个同键订阅仅 1 次请求、真实任务页正常渲染。

- 正常 Release 发布成功，445 个文件复制回工作目录并逐一校验；程序集不包含 MotionProbe、PerformanceProbe、动画偏好注入接口或对应环境开关。原生主窗口标题正确、具有有效 HWND、正常响应；通过正常关闭窗口退出，监护启动器随后停止并清理自身核心服务，状态目录无 UI 异常日志。
- 正常 Release 连接源码核心服务，真实 localhost MP4 下载完成，收到 PENDING / DOWNLOADING / PROCESSING / COMPLETED SSE 状态；12,309 字节输出与源文件 SHA-256 均为 `5cea119044634939f2d966f8e2ff94cb2bd39b95d40a049e3d2109fe8eef7c04`，FFmpeg 完整解码通过。原始证据为 `local-download-smoke.json`、`release-window-check.json`。
- 原有发行版及其核心进程继续运行；按本轮快照逐文件检查，所有不相关既有源码保持原字节。源码、独立构建副本及发布程序集哈希记录见 `final-source-integrity.json`；Git 空白检查通过。

关闭动画检查通过诊断注入偏好，执行生产收敛与反馈更新路径；未改动 Windows 全局设置。真实系统事件订阅采用 UISettings 的版本支持检查。

交付：`F:/AGENT/Gemini/下载器/windows/build/motion-release/OmniDownloader_WinUI.exe`。推荐运行 `F:/AGENT/Gemini/下载器/tools/performance/launch_motion.cmd`，自动启动专用源码核心服务并使用新的隔离验收配置。已通过 [register-generated-program 技能](C:/Users/GUDGA/.agents/skills/register-generated-program/SKILL.md) 注册为 LLMPET 的 **OmniDownloader 动画优化验收版**。该入口不替换现有发行版和用户配置。

## 复现与原始数据

原始目录：`F:/AGENT/Gemini/下载器/.local/motion`。最终文件为 `final-baseline.json`、`final-optimized.json`、两组 `*-capture-frames.csv` / `*-capture-resources.csv`、`final-comparison.json`、`hardware.json`、`performance-regression.json` 及构建 / 测试日志。调试和尝试过的方案另有文件名，未替代最终结果。

```powershell
$motionPython = 'F:\AGENT\Gemini\下载器\.venv\Scripts\python.exe'
& $motionPython tools/performance/motion_probe.py --root 'F:\AGENT\Gemini\downloader-motion-baseline-20261129' --label baseline --output .local/motion/final-baseline --prepare-baseline --build --soak-seconds 60
& $motionPython tools/performance/motion_probe.py --root 'F:\AGENT\Gemini\downloader-motion-work-20261129' --label optimized --output .local/motion/final-optimized --build --soak-seconds 60
& $motionPython tools/performance/analyze_motion.py --baseline .local/motion/final-baseline --optimized .local/motion/final-optimized --output .local/motion/final-comparison.json
```

避免在这两次采集中同时构建或运行其他压力测试。优化版运行器会检查 UI 正确性及异常日志；正常 Release 不编译这些诊断驱动和动画偏好注入接口。

实现参考微软的[原生页面过渡](https://learn.microsoft.com/windows/apps/design/motion/page-transitions)与[XAML 动画机制](https://learn.microsoft.com/windows/apps/design/motion/xaml-animation)文档；实际性能结论来自上述本地测试。
