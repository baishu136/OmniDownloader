# Windows 界面与动效改造记录（2026-12-07）

本轮起点是干净的 `main@03dd2ef0892ac0479d631d32a8daf9f12cde42ba`，参考主线 `3ceaf64`，工作分支 `codex/ui-refinement-20261207`。先读取根 `AGENTS.md` 和实际工作树，再做静态清点、Windows 基线和修改。根约定要求普通构建通过实际验收后安全替换正式客户端；不推送、不打标签、不上传 Release。

本轮只修改 WinUI 呈现、交互状态交接和条件编译诊断。首页布局及功能顺序、两种布局模式的名称、所有配置含义、FormatId/提交逻辑、解析及下载协议不变。没有替换 ItemsRepeater，没有新增渲染设备或动效引擎。

## 实际问题、参数和处理

|文件 / 符号|原值与来源 / 实际问题|处理和最终值|证据 / 验证|
|---|---|---|---|
|`Helpers/NativeShellHelper.WindowSurfaces.cs` / `SyncNavigationContentGridGeometry`；`WindowSurfaceSpec.ResolveWorkspaceGeometry`|规范已是左上 8 DIP、左/上边线 1 DIP。SDK 实际树有 7 个同名 ContentGrid；旧的先序递归命中 169.7 DIP 导航项，908 DIP 工作区的实际圆角/边线仍为 0|从 `nav.Content` 沿实际祖先找到自己的模板 ContentGrid；沿用现有同步入口和属性变更观察。没有增加绘制层、补色、回写轮次或扩大半径|`baseline/qa.json` 和 `verified/qa.json` 实际树；同条件深浅局部截图；8 组 Expanded/Minimal、分区/融合、深浅主题几何断言|
|`MainWindow.xaml(.cs)` / `ContentStageGrid`|现有矩形裁剪限制内容范围；未证实它遮挡弧线|保留裁剪。修正模板查找后，原有背景层已正确绘制圆弧|局部截图 `seam-comparison.png`；普通版窄宽、最大化/还原录像|
|`Controls/FormatSelectorPanel.xaml(.cs)` / `BuildFormatTile`、`UpdateFormatTileSelectionVisuals`|普通边线 1 + Padding 11/9；选中边线 2 + Padding 10/8。基线 24 次连选模板身份和焦点保持，未证实样式切换导致布局移动|保留样式与补偿；没有重做已有效的模板。布局槽移动量为 0；视觉变换边界单独记录，不与布局位移混淆|`format-layout-stable`、`format-template-stable`、最终选中 FormatId 提交断言|
|同上 / 高规格信息头|原水平 StackPanel 间隔 4 DIP；8K/HDR/120FPS 三标签挤压分辨率，出现 `7680×…`|复用 WrapPanel 在剩余宽度换行；根据文字自然宽度保留分辨率槽，统一同组头部高度。标签字号 **10**、圆角 **4 DIP**、字重不变；间隔 4/4 DIP。标签没有按钮/hover 行为；卡片无障碍名称补充缺失规格|受控多规格元数据的真实控件截图和连续选中；HC 字典静态检查。未将 HC 资源检查写成系统 HC 实测|
|同上 / `FormatGridMeasureWidth`、`ApplyResponsiveLayout`|175% DPI 下实际宽 828.57 DIP，而测量约束 827.43 DIP；按 ActualWidth 计算卡宽使 Measure 换成两行、Arrange 又排一行，空行推低提交按钮|卡宽计算同时尊重有限的测量宽度；没有修改全局 WrapPanel。该样本网格高度 209.14 → 100.57 DIP，提交区回到 654–690 DIP|`format-grid-no-empty-measure-row`；普通版实际解析和提交；其他 DPI 未实测|
|同上 / `UpdateDownloadTypeUi`|直接改 Visibility，旧 Motion.Target 的语义目标仍可为 visible；旧入场回调或缓存页 Unloaded 收尾会重新打开旧类型区|统一由现有 Motion 设置即时语义可见性，再只让当前类型区轻入场：140 ms、4 DIP、初始 opacity .72。业务状态不等动画|音视频/纯音频/GIF 连续打断、离页再回、二次元数据替换断言；普通版实际音视频类型切换后完成下载|
|`Helpers/LivingMotion/LinkedMotionCoordinator.cs` / `RevealLinkedResult`|原直接写 Composition Opacity/Translation：280 ms、18 DIP、opacity 0；缺少共享 Target 的卸载与中断收尾|复用现有 Motion.Arrive：Full 190 ms、8 DIP，Light 140 ms、4 DIP，初始 opacity .72；结果可用时立即可交互|实际 HomePage 结果入口、第二次结果替换；普通版解析 → 选择 → 提交录像|
|`MainWindow.xaml.cs` / `MainNavView_SelectionChanged`、`QueueSidebarNavigation`|同一 UI 回调内先写指示反馈再同步 Navigate，并不能保证冷页构造前已提交视觉|选择值即时更新；先提交现有合成器反馈，等待上限 40 ms；版本号只执行最新目标。程序化导航保持即时路径并使旧队列失效；不重复启动指示动画|普通版原生鼠标 10 次、UIA 20/50 次连切；记录首个可见反馈。未宣称 A/B 证明所有操作更快|
|`Helpers/SplashTransition.cs` / `Start`、`Finish`|现有单 HWND 开屏已取消 Logo 飞入；ShellContent 的命中测试一直关闭到整段入场结束|首个有效 UI 表面交接后恢复原命中测试；首个指针或键盘输入结束自身开屏变换。保留原生单窗口轮廓及窗口/组件入场，不等待后端或截图|诊断采样中 443.6 ms 命中已恢复、971.7 ms 入场结束（计时始于构造后，不是冷启动耗时）；托盘恢复未重播启动|
|`Helpers/LivingMotion/LivingStatefulControlBehavior.cs` / `ToggleSwitchMotionAdapter.OnToggled`|连续两次对同一 Scale 启动动画，后一段带延时仍会替换前段|单个动画从 StartingValue 接当前画面 → (1.18,.94) → 休止值；总时长仍 240 ms、拐点仍 95 ms。hover 不更改 IsOn；关闭动效走即时归位|真实已 Loaded 的设置开关，确认相同适配器/Knob 和动画控制器已启动；hover 值不变、减少动效归位。Scale 基值读取不代表动画像素峰值|
|`Controls/OmniOptionMenu.cs` / `BeginClose`、`ShowAt`|业务动作同步 ShowAt 新菜单，旧关闭逻辑会继续关闭新表面；排队焦点也可能过期|在动作和排队焦点边界校验生命周期版本；新表面不接旧关闭回调|诊断中实际菜单重入/快速开关重开断言。此类当前没有生产调用点，不冒充生产通用 ComboBox 的替换|
|同上 / `BuildVisualTree`|强制 alpha=255 背景、1 DIP 描边、Auto 滚动条，与现有通用弹层路径不同|复用所属窗口 WindowMaterialPalette 画刷；普通模式边线 0、滚动条 Hidden（保留滚动），HC 保留系统边线/滚动条。缓存透明画刷并处理 capture lost / canceled|实际诊断弹层截图、代码资源路径审查；生产通用 ComboBox 四角位置、Esc/重开另行实测|

### 呈现所有者与保留项

- 工作区圆角/边线仍由 WindowSurfaceSpec → NativeShellHelper 的原有同步链管理；SDK 模板的视觉状态回写沿用现有观察机制。Expanded 分区 `(8,1,1)`、Minimal 分区 `(0,0,1)`、融合 `(0,0,0)`，未改变标准。
- 格式类型区可见性、结果入场属性由现有 Motion.Target 管理；没有额外计时器与第二套动画引擎。Toggle 的自有 Scale 归专用适配器，原生开关值/滑块位置仍归 SDK。
- PageTransitionCoordinator、外壳/接缝和背景不增加退场位移，不重挂活页。已有滚动内容独立边缘消隐、纯色无模糊路径及背景参数未改。
- 输入框固定内高亮、白色描边及原生光标/选择逻辑保留；本轮没有改输入/IME 协议。图标继续使用现有语义图标和视觉尺寸补偿，没有无依据地统一线宽、重画图标或放大全部命中区。
- 通用 10/8/6/4 DIP 基准保留；没有覆盖系统窗口圆角、托盘原生菜单或标题栏拖拽/原生命中区域。

## 其余入口的工作树审查与功能保留

静态库存 `static-inventory.json` 覆盖 22 个 XAML 及相关动态 C# 控件、样式/主题和动效写入方法；逐项检查表在本地 `改造与验收计划.md`。以下“保留”不表示每项业务均已执行。

|入口 / 文件|现有结构与参数 / 处理|旧入口 → 本轮入口 / 键盘路径|本轮回归范围|
|---|---|---|---|
|`MainWindow`、`HomePage`|侧栏＋标题栏/工作区、背景融合两模式保留；首页大布局和顺序不变|原侧栏/主页链接框/解析/参数/提交 → 相同入口；Enter 解析原逻辑保留|真实本地 HLS 解析、类型切换、点选提交并下载完成；IME、Shift/Ctrl 多行路径未重新实操|
|`TasksPage`、`TasksViewModel`|现有 ItemsRepeater、嵌套剧集、标题 28/22、留白 24/14 DIP保留|原任务侧栏、过滤器、剧集展开、播放/查看 → 相同入口；原 Tab 路径保留|受控 420 项/24 剧集快速滚动 18 轮，展开模型保持，顶层只实现约 11 项；普通版任务页/播放器/查看器入口。未做全部任务状态业务测试|
|`BatchPage`|录入、草稿/配置、执行/历史及 ItemsRepeater 保留|原批量侧栏和录入 → 相同入口；原快捷键/Tab 保留|普通版页面进入/截图/快速导航；本轮未完整执行批量解析与队列历史流程|
|`RulesPage`|列表、编辑器、待确认入口及 ItemsRepeater 保留；窄窗既有 448–476 DIP 迟滞不变|原规则侧栏/编辑/待确认 → 相同入口；原键盘入口保留|普通版宽窄页进入；未完成规则编辑/待确认业务及宽窗并排原型。当前 960 DIP 内容约束下并排可用性尚未证实，本轮不宣称已完成布局改造|
|`SettingsPage`、`OmniSettingsCard`|现有分组/延迟加载、10/8 DIP 卡片和开关语义保留|原设置分组、外观及两种布局 → 相同入口；Tab/Space 原语义保留|普通版深浅、布局、材质、Full/Light/Off 可达；真实 Toggle 适配器诊断。未逐一切换所有业务设置|
|`MiniWindow`、`MiniModePanel`|独立窗口、原生拖拽/几何保存，不套主窗布局|原小窗按钮/回主窗 → 相同入口|实际小窗拖拽/拉伸及 8 次最小化恢复，主窗 20 次焦点/最小化恢复；长期运行未测|
|`TrayIconManager`|原生 TrackPopupMenuEx 保留，不套 WinUI 菜单样式|原关闭到托盘/恢复/退出 → 相同入口|隔离窗口实际 WM_CLOSE 隐藏 → 实际 RestoreFromTrayOrActivate 方法恢复、启动播放次数不变；未物理点击托盘图标及原生托盘菜单|
|`Motion` 通用 ComboBox；`OmniOptionMenu`|生产通用下拉和独立菜单两条既有入口保留，未合并重写|原下拉、键盘选择/Esc/点外关闭 → 相同入口|普通版通用下拉快速开关、Esc、重开、四角不遮按钮；独立菜单重入另有诊断。独立菜单外窗失焦/物理 Esc 未执行|
|`ContentDialog`、平台目录、Onboarding、Login、BrowserAssist|原主题/取消/焦点逻辑保留|原弹窗/登录/辅助浏览器 → 相同入口；Esc 保留|普通版平台目录弹窗打开/Esc；登录、引导、浏览器辅助业务未执行|
|`NativeVideoPlayerWindow`|原生媒体、进度和按键保留|原任务“播放” → 相同入口；界面仍有 Space/方向键/F/Esc 提示|普通版本地有效 MP4 播放截图、关闭后文件可独占读写；未逐个执行全部播放器按键|
|`NativeImageViewerWindow`、`ImageViewerDialog`|原缩放、翻页、文件入口保留|原任务“查看” → 相同入口；方向键/滚轮/Esc 原逻辑保留|普通版本地 600×400 图片查看器打开/关闭；远程多图及全部缩放手势未执行|

## 验证分层

### 静态与自动化

- 22 个 XAML 解析成功；Git diff 空白检查通过；所有产品变更局限于 WinUI，后端/解析/协议无改动。
- C# Core 测试 **143 通过，0 失败，0 跳过**。这不是 Windows 像素验收。
- PERFORMANCE_PROBE 真实 WinUI 诊断 **24/24**：8 组接缝几何、布局/模板/最终提交、网格测量、类型与缓存/新结果状态、菜单重入、真实 Toggle、长列表展开、托盘恢复和无新增异常日志。诊断数据明确标记 controlled metadata，不冒充真实解析结果。
- 普通 Release/self-contained/win-x64 构建成功。诊断入口和 UiRefinementProbe 类在 `#if PERFORMANCE_PROBE` 内，普通二进制另做标记排除检查；最终可运行产物与替换记录在本地完整验收记录中。

### 本机 Windows 实测

同一台机器、同一显示器/刷新率/数据集：RTX 4060 Ti、2560×1600、240 Hz，实际 XamlRoot DPI 比例 **1.75**。

- 普通版前/后分别真实解析本地有效 HLS 主播放列表，执行实际格式/类型选择、提交和下载到 COMPLETED；当前核心将该样本识别为一个 direct 源，未伪称解析出四个高清规格。多规格卡检查独立使用受控元数据。
- 两种背景布局 × 实际可选的 Default/solid/acrylic/aero × 深浅主题，共 **16 状态**；主窗宽窄、最大化/还原、实际拖窗、下拉四角、快速导航/菜单和小窗恢复。
- 已录制前/后各三段：倒 L 接缝、真实解析到点选提交、侧栏与下拉连续打断。60 fps 导出仅是录像编码率，不是应用帧率测量。
- 普通版播放器、图片查看器、小窗实际入口已检查；正式客户端替换后还需核对核心连接、原任务/设置及崩溃日志，记录在 `replacement.json` / `formal-ui.json`。

### 性能样本与限制

普通版、相同空任务数据集，关闭截图与构建后的短样本。CPU 是进程占整台 16 逻辑处理器容量的百分比；GPU 是该进程 PDH Engine 占用；WM_NULL 是 UI 响应探测，**不是帧时间**。

|短样本|基线 → 修改后|解释|
|---|---|---|
|空闲 6 秒 CPU 均值|0.0161% → 0.0000%|短采样精度下的结果，不表示绝对零开销|
|拖窗 7 秒 CPU 均值|0.3299% → 0.1929%|一组 5 次往返；不能推广到所有材质/数据量|
|空闲 / 拖窗 App GPU P95|均为 0.0% → 0.0%|采样粒度内未见可归属负载；不能据此宣称 GPU 帧时间提升|
|空闲 private bytes|209.36 → 207.34 MiB|短样本，非长期泄漏结论|
|拖窗 private bytes|203.48 → 201.60 MiB|同上|
|空闲 / 拖窗 WM_NULL P95|0.172 → 0.243 ms / 0.304 → 0.435 ms|均可响应，不能冒充渲染 P95|
|原生鼠标到首个可见侧栏变化（10/10 可观测）|中位 59.40 → 74.48 ms，P95 77.90 → 79.44 ms，最慢 88.47 → 80.86 ms|25 ms hover 预备后按压，WGC 无光标；含输入驱动与捕获开销。中位数没有改善，不宣称整体提速|

UIA 录像样本有未观测到的短反馈（基线 5/20、修改后 14/20），仅作诊断，不能用于可靠的总体延迟百分比。真实 GPU 呈现 P95/最慢帧未取得。首屏命中开放采样始于 MainWindow 构造之后，也不作为冷启动 A/B。

**未验证**：100%/125%/150%/200% 真 DPI、混合 DPI、系统高对比度、OS 级减少动效开关、Snap（自动化因前台归属保护中止，不能写通过）、设备丢失恢复、全材质 CPU/GPU 矩阵、长期泄漏/卡死浸泡、IME、真实账号登录及完整批量/规则业务。应用自身 Full/Light/Off 已操作，不替代 OS 减少动效验证。

## 产物与追溯

本地证据根目录：`.local/ui-refinement-20261207/`。主要文件：`baseline-worktree.json`、`static-inventory.json`、`改造与验收计划.md`、`baseline/qa.json`、`verified/qa.json`、`core-tests.log`、`ordinary-ui-results.json`、`production-ordinary-flow.json`、`production-ordinary-aux.json`、`native-feedback-samples.json`、各 `*-resources.json`、`seam-comparison.png` 和 `videos/` 六段前后录像。

正式普通包、无探针检查、程序备份、替换前后任务/配置/核心/日志核对以该目录的最终 `验收记录.md` 为准。所有本地状态测试都使用隔离目录；不会把隔离配置、任务或登录资料覆盖到用户正式资料。Git 只创建本地提交，不推送、打标签或发布。
