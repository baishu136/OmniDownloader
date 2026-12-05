# Windows 标题栏专项优化与验收（2026-12-05）

## 范围与基线

本轮只修改主窗口标题栏、专用主题资源、图标反馈及 Windows 11 标题栏按钮透传。
开始时 HEAD 为 `0e92a97`，工作区已有其他 Windows 修改；工作期间已有动效改动被提交为 `2379033`，本轮以该提交继续集成，没有回退这些修改。
开始前保存了工作区差异和文件副本；原有下载、剪贴板、页面及后端修改未纳入本轮提交。

## 最终实现

- 主标题栏 40 DIP；应用图标 20 DIP，品牌、按钮垂直居中。
- 应用按钮保持主题、置顶、小窗顺序，统一 32×32 DIP、16 DIP 系统线性图标、6 DIP 圆角、3 DIP 间距。
- 应用组使用极弱主题填充；组间短分隔线为 1×16 DIP，左右各 5 DIP 留白，总分隔宽度 11 DIP。
- Windows 10 保留已有 46×38 DIP 窗口控制按钮、关闭红色反馈及所有原有控制处理函数；Windows 11 保留原生 Standard 按钮区域，按真实 `RightInset / RasterizationScale` 预留空间。
- 所有新增尺寸、时长、主题画刷集中在 `TitleBarResources.xaml`。没有新增材质、模糊或采样层，也没有更改材质颜色参数。
- 应用按钮悬停 120ms、按压 90ms，仅图标缩放至 0.95。按钮命中区和焦点框不缩放。主题图标以两段 60ms 淡换，支持取消和最新目标优先。
- 置顶改用 ToggleButton，提供可访问的开关状态、强调色和 3 DIP 状态点；三枚应用按钮均提供本地化 Tooltip、无障碍名称和系统键盘焦点视觉。
- 复用现有 Motion 系统动画偏好。卸载时解除订阅、取消批次并恢复图标状态；没有轮询或持续动画循环。
- Windows 10 复用已有拖拽、缩放和透传逻辑。Windows 11 补充三枚应用按钮的 Passthrough，不覆盖系统 Caption 或窗口控制区域；尺寸、DPI、布局变化后合并低优先级刷新，窗口关闭时清理。

## 主要文件

1. `windows/winui3/src/OmniDownloader.WinUI/MainWindow.xaml`
2. `windows/winui3/src/OmniDownloader.WinUI/MainWindow.xaml.cs`
3. `windows/winui3/src/OmniDownloader.WinUI/Resources/TitleBarResources.xaml`
4. `windows/winui3/src/OmniDownloader.WinUI/Helpers/TitleBarInteraction.cs`
5. `windows/winui3/src/OmniDownloader.WinUI/Helpers/TitleBarNativeRegions.cs`

## 构建与自动测试

- 普通 self-contained Release 发布成功，显式 `PerformanceProbe=false`。
- 离线检查发布程序集：`OmniDownloader.WinUI.Diagnostics` 类型数为 0。
- 当前工作区构建的现有 Core 测试：114 通过，0 失败，0 跳过。
- 另外使用 `2379033` 加本轮五个标题栏文件建立独立源码副本：Release 构建 0 错误、0 警告，现有测试 114 通过。证明提交不依赖其余未提交修改。
- 本轮没有新增仅检查实现常量或调用次数的测试；交互由普通客户端真实输入验收。
- `git diff --check` 通过；提交只包含上述标题栏文件和本报告。

## 实机结果

环境：本机 Windows 10，单屏 2560×1600，DPI 168（175%），普通 Release 客户端，独立配置和冻结正式核心。

| 检查项 | 结果 |
| --- | --- |
| 修改前后深浅色截图 | 已取得，同位置、同尺寸，截图仅包含受控窗口及合成测试背景 |
| 应用按钮尺寸 | 原 56×49 物理像素（32×28 DIP）；现 56×56（32×32 DIP） |
| 系统按钮尺寸 | 保留约 81×67 物理像素（46×38 DIP，含像素取整） |
| 默认、磨砂、液态玻璃的深浅色界面 | 六组实拍，按钮、分隔线及材质衔接未见新增白边或厚重底板 |
| 深浅色两轮真实主题按钮点击 | 每轮 20 次，窗口位置尺寸不变，无卡死或新增崩溃日志 |
| 置顶真实鼠标开关 | UIA ToggleState 和状态名称正确，主窗尺寸位置不变 |
| 小窗真实打开及正常关闭 | 独立窗口数量为 1，主窗尺寸位置不变 |
| 原生最大化/还原 | 系统按钮真实点击、空白标题栏真实双击均通过 |
| 拖动 | 真实鼠标拖动进入原生移动流程，窗口按输入移动 |
| 系统菜单 | 修改前后真实右击标题栏均能打开原生菜单 |
| 失焦与恢复 | 通过自有测试窗口切换焦点，回到主窗后仍响应 |
| 最小化与恢复 | 两轮均通过，恢复后响应正常 |
| 键盘与无障碍 | 三按钮有名称、可聚焦；置顶提供 TogglePattern；未使用强制保持焦点或置顶规避问题 |

Alt+Space 被本机 PowerToys Run 的全局快捷键拦截。修改前后行为一致；另用真实右键验证原生系统菜单，未修改 PowerToys 配置。

### 未通过或未实测的项目

- 半调启动验收期间发生进程退出，普通候选版、修改前构建及替换前正式客户端均可复现；未授权的安全回退启动也出现相同现象。没有取得该材质的有效截图，不能记为视觉通过。本轮未修改 Shader、背景采集或半调生命周期，也未将其根因归因于标题栏。
- Windows 11 原生按钮透传、Snap Layouts、实体多屏及其他 DPI 比例未实测。本机只验证了真实 175% DPI，未把尺寸换算或代码审查当成其他 DPI 实测。
- 系统高对比度与运行中关闭系统动画的分支经过代码审查，未改动用户系统设置进行实测。
- 未进行完整业务下载或 Cookie 会话测试；本轮未改业务代码。正式核心连接、历史任务与设置保留已复验。
- 未采集真实 Present 帧时间、GPU 或 CPU 对照数据，不宣称 FPS 或性能提升；窗口响应检查只用于判断是否挂起。按钮动画仅在交互时运行。

## 本地证据

私人证据位于 `.local/titlebar-20261205/`，不提交 Git：

- `cases/before-{light,dark}-auto/`：修改前截图及 UIA 数据。
- `cases/final-{light,dark}-{auto,acrylic,aero}/`：修改后六组截图及数据；两组 auto 还含真实输入回归结果。
- `titlebar-comparison-light.png`、`titlebar-comparison-dark.png`：上述真实截图的标题栏裁剪对照，不是模拟界面。
- `menu-probe/`：Alt+Space 与原生菜单基线对照。
- `normal-build-check.json`、`installation.json`、`formal-verification.json`：普通构建检查、替换和正式入口复验结果。
- 初次自动验收把被全局快捷键截获的 Alt+Space 误判为失败；原始失败报告保留，后续通过基线对照与真实右键验证纠正，没有删除失败证据。

## 正式交付

- 发布构建位于本地 ASCII 构建副本 `omni-titlebar-20261205/after/`，454 个发布文件校验完成。
- 复核正式入口为 `windows/dist/1.7.65/OmniDownloader/OmniDownloader_WinUI.exe`。
- 替换前核心返回 36 条终态任务（33 完成、3 失败），0 活动下载；正常关闭正式客户端，确认所属进程退出后替换。
- 备份为 `.local/client-replacement-20261205-173545-titlebar/`，共 5,237,847 字节，包含七个旧前端构建文件及 15 份必要用户资料，并附恢复说明。没有重复备份媒体缓存或下载目录。
- 只更新七个前端构建文件，后端未改，保持正式启动入口。
- 替换后从正式入口真实启动：UI 响应、核心连接、36 条任务均正常；深色/磨砂/非置顶/非小窗偏好保留，15 份受保护资料哈希全部一致。
- 正式崩溃日志仍为 16,844 字节，没有新增条目。
- 本轮独立本地 Git 提交；未创建 Release、Tag、版本号或发布工作流变更，未推送此前其他本地提交。
