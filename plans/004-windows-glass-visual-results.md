# Windows 玻璃材质与首次入场二次优化验收

日期：2026-11-30。比较基线为 `dd4aef0427528649f633765871dd78e63fb1519d`，保留此前线程、列表更新、壁纸采样及动画管理优化。本轮未改变布局、业务逻辑或依赖版本。

## 实际视觉结果

在真实 WinUI 客户端后方放置测试程序拥有的彩色纹理窗口，包含蓝/红/绿大色块、细纹、窗框、太阳、书本、杯子和植物。窗口位置、尺寸及 DPI 相同，采集原始 PNG，不以参数或模拟效果图代替运行画面。

- 四个选项仍为 Solid、Default、Acrylic、Aero。Solid 不透明；Default 保持原有内容底板及卡片；Acrylic 的环境色和柔和磨砂可见；Aero 使用较薄的内容及卡片表面和高光边缘，底层色块、物体轮廓更明显。
- 深浅色四材质、首页/任务/批量/规则/设置，以及白色和黑色极端背景，共 **58 组画面（含滚动复用后的列表项）**。在成对的真实窗口文字/无文字 PNG 上核算 **1,620 段可见文字**，最低 **4.6568:1**，已测范围内没有低于 4.5:1 的文字。排除图标、原生禁用内容及不可见元素；不把有限样本外推为所有未来内容和背景的绝对保证。
- Default 深浅色的控制器参数、RootGrid、NavigationView、卡片及边框与基线一致；切换其他材质再返回后也一致。Default 浅色仅出现用户允许的小号强调色标签文字修正，例如“视频”由 `#FFFFBDE6` 调整为同色相的深色文字；Default 深色既有正文颜色不变。
- **22 项实际前台/输入活动/控制器 Active/原生下拉选择检查通过**。另以真实鼠标操作原生材质下拉框确认关闭菜单后控制器为 Active。生产代码不强制系统背景保持 Active。

本地证据：`.local/glass-v2/ink-visual*.png`、`accepted-visual-analysis.json`、`accepted-visual-analysis.jpg`、`accepted-visual-summary.json`、`native-menu-verified.json`。

## 最终参数与实现

| 参数 | Acrylic 深 / 浅 | Aero 深 / 浅 |
| --- | --- | --- |
| 原生 Kind | Base / Base | Thin / Thin |
| TintOpacity | 0.28 / 0.28 | 0.035 / 0.045 |
| LuminosityOpacity | 0.67 / 0.52 | 0.65 / 0.60 |
| 根遮罩 alpha | 0 / 0 | 5/255 / 3/255 |
| 内容底板 alpha | 31/255 / 31/255 | 6/255 / 5/255 |
| 卡片 alpha | 102/255 / 102/255 | 46/255 / 46/255 |
| 卡片边缘 alpha | 40/255 / 34/255 | 64/255 / 105/255 |

这些是实拍迭代后的值，并非直接套用建议范围。Aero 的原生 luminosity 混合与 XAML 全局遮罩不是同一层：较低 luminosity 在白色/黑色背景会让文字失去对比度，因此保留必要的原生亮度控制，同时显著减少根背景、内容底板和卡片的重复遮蔽。Acrylic 的 Tint 从 0.62/0.68 降至 0.28，Aero 根背景从 160/128 降至 5/3，卡片从 168/186 降至 46。

复用现有安全原生控制器，不添加软件模糊、截图材质或新动画框架。微软公开的 [DesktopAcrylicController API](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.systembackdrops.desktopacryliccontroller?view=windows-app-sdk-1.8) 未提供模糊半径属性。对其他硬件方案的评估没有发现适合直接替换现有 WinUI 系统背景、同时保持本机兼容和生命周期包装的公开接口：[Microsoft.UI.Composition.Compositor](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.compositor?view=windows-app-sdk-1.8) 的公开成员不含 UWP 的 [CreateHostBackdropBrush](https://learn.microsoft.com/en-us/uwp/api/windows.ui.composition.compositor.createhostbackdropbrush?view=winrt-28000) 同名入口；这是对 API 列表的判断。[DwmEnableBlurBehindWindow](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/nf-dwmapi-dwmenableblurbehindwindow) 自 Windows 8 起也不再提供模糊效果，因此未盲目引入第二套合成框架。

`GlassReadability` 仅在页面加载、主题/材质类型变化、新列表项准备或原生按钮局部布局时更新。复用少量共享文字/标签画刷，浅色小强调字使用透明背景的 [TextHighlighter](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.xaml.documents.texthighlighter?view=windows-app-sdk-2.0) 调整前景，保留原 ThemeResource 绑定。原生共享画刷的代理保留至应用生命周期结束，避免代理被回收后丢失原始颜色而污染返回 Default 的文字；页面与列表项跟踪使用弱引用/ConditionalWeakTable。没有逐帧视觉树遍历机制、额外文字底板或常驻合成层。

## 切换与启动

材质切换为 **320ms**：80ms 薄遮罩衔接，原生控制器提交后 240ms 显露，根背景、内容、卡片和边框协调变色。遮罩峰值从完全覆盖降至 0.24。请求可中断，只保留最新目标；结束、关闭动画或隐藏时释放临时层。相同 Acrylic 控制器复用。

首次入场在窗口可见、首个布局及 Composition 提交后开始：标题 opacity 0.12→1 / 240ms；侧栏 opacity 0.12→1、x -10→0，延迟 30ms / 300ms；主内容 opacity 0.10→1、y 24→0，延迟 50ms / 370ms，总计约 **420ms**。均为快起慢止，阶段重叠，不阻塞输入或后端初始化。没有额外缩放，避免文字模糊及首布局缩放轴跳动。系统禁用动画时立即恢复，托盘启动、窗口恢复和页面切换不重播。

真实 HWND 录制：`.local/glass-v2/accepted-demo.mp4`，包含实际启动、深浅色逐种切换及连续快速切换；首个外部采集帧约在动画开始 71ms 后，后续覆盖完整余下入场。`startup-strip.jpg` 展示其中连续帧。记录器只采集本测试客户端 HWND，视频离线编码，**60fps 容器不作为 60 FPS 性能证明**。性能测量关闭 JPEG/视频写入。

动画实现遵循微软的 [时间动画](https://learn.microsoft.com/en-us/windows/apps/develop/composition/time-animations) 和 [原生延迟行为](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.composition.animationdelaybehavior?view=windows-app-sdk-2.0) 机制。

## 性能与回归

相同实际 WinUI 负载：300 条任务、20 个任务高频更新、列表往返滚动、12 种有向切换，以及每 30ms 连续选择 32 次。每种材质/主题预热一次、记录三次。前台成本测试统一设置输入活动条件，两版相同；真实视觉验收另行检查窗口前台和控制器 Active，不以强制状态代替视觉证据。

最终优化版重新采集；基线复用最近一轮完整矩阵 `.local/glass-v2/perf-final`。基线生产源码已逐文件与 `dd4aef0` 的原始快照核对，测量文件来源及 SHA-256 保存在 `perf-accepted/baseline-provenance.json`。没有混入中间优化版数据。

下表是各主题/材质场景的三次中位数再取中位数。CPU 是客户端所有线程的累计时间；UI 队列 P95 是后台请求进入队列到执行的延迟，不是鼠标到物理屏幕的端到端延迟。

| 场景 / 指标 | 60Hz 基线 → 优化 | 240Hz 基线 → 优化 |
| --- | --- | --- |
| 滚动 CPU（ms） | 296.9 → 335.9 | 734.4 → 765.6 |
| 更新+滚动 CPU（ms） | 390.6 → 289.1 | 851.6 → 851.6 |
| 滚动 UI 队列 P95（ms） | 6.60 → 6.84 | 8.27 → 9.05 |
| 更新+滚动 UI 队列 P95（ms） | 4.99 → 4.84 | 5.40 → 6.30 |
| 滚动像素变化帧间隔 P95（ms） | 16.689 → 16.693 | 8.343 → 8.348 |
| 更新+滚动像素变化帧间隔 P95（ms） | 16.693 → 16.693 | 8.345 → 8.349 |
| 连续切换 CPU（ms） | 156.2 → 109.4 | 328.1 → 296.9 |
| 连续切换 UI 队列 P95（ms） | 1.66 → 1.44 | 2.07 → 1.52 |
| 静止页 GPU P95（%） | 0.0 → 0.0 | 0.0 → 0.0 |
| 静止页像素变化帧数 | 0 → 0 | 0 → 0 |
| 压力后私有内存（MiB） | 236.3 → 239.2 | 238.8 → 238.5 |

各材质活动负载（滚动及更新）的客户端 GPU 引擎 P95 中位数如下。数值是目标进程引擎利用率之和，不是整个 GPU 芯片占用。Aero/Acrylic 开销有重叠，不能仅凭材质名称断言相对成本。

| 材质 | 60Hz 基线 → 优化 | 240Hz 基线 → 优化 |
| --- | --- | --- |
| solid | 1.224% → 1.267% | 2.583% → 2.535% |
| auto | 1.157% → 1.032% | 2.586% → 2.575% |
| acrylic | 1.115% → 1.007% | 2.449% → 2.587% |
| aero | 1.364% → 1.305% | 2.938% → 2.845% |

四材质 × 深浅色 × 三次 × 两版，共 **48 个新进程启动样本**（24 个基线原样复用、24 个最终优化版重新采集）。八个场景中位数再取中位数，到内容 Loaded 的规范化时间 **555.411ms → 552.172ms**。没有清理 OS 文件缓存，不等于存储冷启动、物理屏幕首次呈现或后端启动时间。420ms 入场动画不作为等待初始化结束的步骤。

连续切换像素变化间隔 P95：60Hz **33.35 → 33.35ms**，240Hz **4.31 → 4.21ms**。薄遮罩、最新目标合并及静止段会影响这个指标，不能把它直接换算为应用 FPS 或 GPU 帧耗时。

外部观察器只捕获本测试 HWND，重复静态画面不计作渲染帧；测试时关闭视频/JPEG写入。没有检测到接近整窗纯黑/纯白的闪屏。已尝试采集共享 DWM CPU/GPU，但本机未返回有效值，明确记为不可用，不补零、不把客户端计数冒充系统总成本。WGC 观察器的资源也不归入客户端进程，两版观察条件相同。

最终诊断计数（不编译到正常 Release）：

| 刷新率 / 场景 | 扫描节点 | 标签刷新调用 | 实际重算 |
| --- | --- | --- | --- |
| 60Hz / scroll | 26791 | 1835 | 0 |
| 60Hz / updates | 13213 | 905 | 0 |
| 60Hz / rapid-switch | 0 | 140 | 2 |
| 60Hz / final-idle | 0 | 0 | 0 |
| 240Hz / scroll | 29054 | 1990 | 0 |
| 240Hz / updates | 13724 | 940 | 0 |
| 240Hz / rapid-switch | 0 | 140 | 2 |
| 240Hz / final-idle | 0 | 0 | 0 |

节点扫描主要随原生列表模板准备及局部控件布局变化发生，并未构成持续空闲循环。小标签保存上次主题、源前景色和文本，输入未变时不重复操作原生 TextHighlighter 范围。

**60 项 Core 测试通过**。最终数据中四次原生矩阵各 **39/39 项检查通过**，包括深浅色菜单/弹窗、四选项顺序、纯黑强制不透明、控制器复用、禁用动画收敛、最新目标优先、临时层释放及恢复不重复入场。托盘启动检查通过。本轮未改后端，不将此前后端测试冒充本轮重新执行。

原始对照：`.local/glass-v2/perf-accepted/comparison.json`。未将任何中间候选版的较好数字替换进该对照。

本轮确认连续切换有实际改善：60Hz CPU 时间降低 **30.0%**、UI 队列 P95 降低 **13.2%**；240Hz 分别降低 **9.5% / 26.7%**。滚动和更新的帧间隔基本保持。并非所有指标都改善：滚动 CPU 增加约 39ms / 31ms，滚动调度 P95 增加约 0.25ms / 0.78ms；压力后内存变化约 +2.9MiB / -0.4MiB。启动差异约 3ms，按基本持平解释，不宣称有显著冷启动提速。没有依靠缩短动画或持续渲染换取结果。

## 正常构建与交付

- 使用 `PerformanceProbe=false` 的 self-contained Win-x64 Release 发布到 `windows/build/backdrop-release`。程序集检查确认不含 `BackdropProbe`、`OMNI_BACKDROP_OUTPUT` 或诊断计数器。
- 正常客户端已实际显示，完成真实本地 HTTP MP4 下载；SSE 收到 `PENDING → DOWNLOADING → PROCESSING → COMPLETED`，下载文件与源文件 SHA-256 均为 `5cea119044634939f2d966f8e2ff94cb2bd39b95d40a049e3d2109fe8eef7c04`，FFmpeg 完整解码通过，无 UI 异常日志。
- 下载完成后的正常首页另观察约 **14.9 秒**：客户端累计 CPU 增量 **0ms**，客户端 GPU 中位数 **0%**，像素变化帧 **0**，私有内存 **188.7 → 185.8MiB**。这是短时空闲观测，不外推为数小时或数天的内存稳定性保证。
- 入口仍为 `tools/performance/launch_backdrop.cmd`，使用独立验收配置及源码核心。验收启动器选取与客户端一致的有效端口范围，避免高于 65000 的临时端口被客户端夹取。现有安装目录和用户任务库未替换。
- 已按 [register-generated-program 技能](C:/Users/GUDGA/.agents/skills/register-generated-program/SKILL.md)，在正常版真实启动成功后更新 LLMPET 的 **OmniDownloader 材质与启动优化验收版**；沿用原条目 `7fb1fd02c9aef415`，没有创建重复快捷入口。

主要证据：`.local/glass-v2/accepted-visual-analysis.jpg`（四材质深浅色实拍）、`accepted-demo.mp4`（启动/切换/快速切换）、`startup-strip.jpg`（启动连续帧）、`normal-final.png`（正常版真实下载结果）、`normal-download.json`、`normal-observation.json`、`launcher-registration.json`。最终源码与产物校验记录为 `final-manifest.json`。

## 环境与边界

Windows 10 专业版 19045，i5-12600K（16 逻辑处理器），31.7 GiB 内存，RTX 4060 Ti（驱动 32.0.15.8097）及 UHD 770。2560×1600、175% DPI，显示器仅枚举 **60Hz/240Hz**；120/144Hz 不受本机当前模式支持。Windows 11 实机验证按用户要求取消。

系统透明效果实际开启；此前 CUA 在设置页确认状态后连接中断，未完成系统透明开关关闭后的实拍，未把它记为通过。原生能力判断、关闭透明效果的系统回退、安全控制器及壁纸采样逻辑没有改写。系统动画禁用由原有诊断偏好入口检查；实际 OS 辅助功能开关未完成操作。

用户在验收后明确要求将最新源码提交至 GitHub；本次仅同步源码及验收文档，不创建标签、发布 Release 或替换已安装发行目录。性能矩阵结束后已恢复原 **240Hz** 显示模式。
