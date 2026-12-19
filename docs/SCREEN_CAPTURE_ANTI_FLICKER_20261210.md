# Windows 录屏防闪烁双层修复（2026-12-10）

## 背景与实证依据

2026-12-10 的运行时取证（`.local/obs-flicker-probe/logs/obs_flicker_trace.log`，见 `docs` 外临时目录）显示：

- 每次 `WM_ACTIVATE` 都会触发 `OnDefaultSystemBackdropConfigurationChanged`，随后**无条件**执行一次
  `_controller.SetSystemBackdropConfiguration(...)` 并记录 `backdrop-config-applied`，即使 `Theme`、
  `IsHighContrast`、`IsInputActive`、`HighContrastBackgroundColor` 四个字段完全没变。
- 该冗余下发耗时约 2–9 ms，并与聚焦切换后约 650 ms 的帧间隔抖动同时出现。
- 磨砂（`ConfigurableAcrylicBackdrop` / `DesktopAcrylicController`）与玻璃（`TransparentGlassBackdrop`）
  都依赖窗口背后像素的实时采样，与 OBS 的 WGC/DXGI 桌面复制同时运行时存在合成竞争。

## 方案 1：消除 `SafeSystemBackdropBase` 的冗余配置重推

`windows/winui3/src/OmniDownloader.WinUI/Helpers/OmniSystemBackdrops.cs`

1. 新增 `ConfigurationSnapshot`（`Theme` / `IsInputActive` / `IsHighContrast` / `HighContrastBackgroundColor?`）
   记录**最近一次真正下发**给控制器的配置。
2. 在 `OnTargetConnected`、`ResumeTarget`、`EnsureCurrentBinding` 下发成功后同步快照；
   `DetachCurrentController`、`OnTargetDisconnected` 失效快照。
3. `OnDefaultSystemBackdropConfigurationChanged` 不再转发 `base`（避免 WinUI 内部默认配置短暂切到
   `IsInputActive = false`），改为仅由 `ResolveSafeConfiguration` 计算目标配置；
   4 字段完全一致时直接返回并只记录 `backdrop-config-unchanged`，**不再下发、不再记录 `backdrop-config-applied`**。

主题、高对比度、窗口恢复等真实变化仍会在比对失败后立即下发。

## 方案 2：零 GC 录屏检测 + 运行时材质降级

### 2.1 设置项

`Core/Services/LocalStateService.cs`：`LocalClientState.ScreenCaptureAntiFlicker`（默认 `true`）。
旧配置文件缺少该字段时按默认值 `true` 反序列化（有单测覆盖）。

### 2.2 材质解析（纯逻辑，可单测）

`Core/Models/ComponentManagementModels.cs`：

- `ResolveEffectiveKind(..., bool screenCaptureActive = false)`：录屏中且材质为
  `Acrylic` / `Aero` 时降级为 `MicaAlt`（原生 Mica 可用）或 `WallpaperMica`（Win10 回退）。
- `ResolveScreenCaptureFallback(kind, micaSupported)`：降级映射，`auto` / `solid` / `halftone` 不变。
- `RequiresScreenCaptureGuard(string? styleKey)`：仅 `acrylic` / `aero` 返回 `true`。
- **只改变运行时生效的 `EffectiveBackdropKind`，不写回 `LocalState.BackdropStyle`。**

### 2.3 进程监视器

`OmniDownloader.WinUI/Helpers/ScreenCaptureMonitor.cs`

- Toolhelp32 快照（`CreateToolhelp32Snapshot` + `Process32FirstW/NextW`）扫描进程名，
  非托管缓冲复用 + `MemoryMarshal.Cast` 直接比对 UTF-16 名称，**不创建 `Process` 对象、不分配字符串**。
- 默认识别：OBS（`obs64/obs32/obs`）、Streamlabs OBS/Desktop、Bandicam（`bdcam`）、XSplit、
  Action、Camtasia Recorder、ScreenToGif、ShareX、oCam、EV 录屏 / EVCapture。
- `PeriodicTimer` 3.5 s 轮询 + 350 ms 单次防抖确认；仅在状态翻转时触发 `StateChanged`。
- 按需启停：只有「开关开启 + 至少一个可见（非最小化/非托盘）窗口需要守卫」时才运行；
  条件消失立即停止并发布 `active=false`。窗口关闭、最小化、恢复、设置变化都会重新评估。
- 状态翻转记录 `WindowMaterialTrace.Mark(hwnd, "screen-capture-guard", "active=…:target=mica|native")`。

### 2.4 接入 `NativeShellHelper`

- 新增 `NativeShellHelper.IsScreenCaptureGuardActive`（开关 && 检测结果）。
- `ApplyThemeAndTitleBarColors`、`ApplyWindowBackdrop`、`DialogMaterialBinding`、`FlyoutMaterialBinding`、
  `WindowSurfaces` 统一把该标志传入 `ResolveEffectiveKind`。
- `captureGuard` 纳入 `ApplyThemeAndTitleBarColors` 的 `visualKey`，切换走既有防抖/遮罩过渡管线，
  退出录屏后自动恢复原 `acrylic` / `aero`。
- 窗口在 `ApplyThemeAndTitleBarColors` 中登记需求，`Closed` 注销，`AppWindow.Changed`（可见性/最小化）
  与设置切换时调用 `ReevaluateScheduling()`；应用退出调用 `ScreenCaptureMonitor.Shutdown()`。

### 2.5 设置页与本地化

- `Views/SettingsPage.xaml`：外观区域「窗口背景风格」卡片下方新增「录屏时自动防闪烁」开关（含说明文案）。
- `ViewModels/SettingsViewModel.cs`：切换即持久化、刷新调度并立即重算窗口材质；
  录屏检测生效时在「窗口背景风格」描述末尾追加「（检测到录屏软件，已临时切换为云母防闪烁）」。
- `Core/Assets/strings.json` 补齐 3 条文案 × 4 语言（zh-CN / zh-TW / en / ja）。
  `python tools/audit_localization.py` → `errors: []`。

## 验证记录（2026-12-10）

| 项目 | 结果 |
| --- | --- |
| `dotnet test`（Release） | 213 通过 / 0 失败（新增 20 条：降级分支 8、守卫判断 11、默认值与序列化 1） |
| `dotnet build` WinUI x64 Release | 0 警告 / 0 错误（XAML 编译通过） |
| 焦点切换（acrylic，无 OBS） | 每次激活/失活只出现 `backdrop-config-unchanged`，无 `backdrop-config-applied`、无配置 slow-op |
| 启动 `obs64.exe` | 3.4–3.7 s 内 `screen-capture-guard active=True` → `material-committed …:WallpaperMica`（Win10 回退） |
| 关闭 `obs64.exe` | 约 4.5 s 内 `screen-capture-guard active=False` → 恢复 `:Acrylic`；恢复后窗口像素与降级前一致（LumaAvg 125.22 / SatAvg 0.020 完全相同） |
| `BackdropStyle=solid` + OBS | 0 条 `screen-capture-guard`、无材质重算（轮询未启动） |
| `ScreenCaptureAntiFlicker=false` + acrylic + OBS | 0 条 `screen-capture-guard`、无材质重算 |
| 本机客户端替换 | `windows/dist/1.7.65/OmniDownloader` 已更新，启动后核心 58100 正常、无新增崩溃日志；备份见 `.local/client-replacement-20261210-194758-capture-guard` |
| 正式客户端端到端 | OBS 运行中：窗口背景风格描述追加「（检测到录屏软件，已临时切换为云母防闪烁）」且背景转为 `WallpaperMica`；关闭 OBS 后提示消失、背景恢复磨砂（截图 `.local/capture-guard-verify/prod-1/2/3-*.png`） |

## 已知行为与限制

- Windows 10 无原生 Mica，录屏期间降级为 `WallpaperMica`（壁纸主色调哑光底色，较磨砂更暗、更不透明），
  这是规避实时采样竞争的显式代价；Windows 11 走 `MicaAlt`。
- 录屏检测为**进程名**匹配，不解析采集方式；仅识别上表进程，其他录屏工具需扩充名单。
- 激活后约 650 ms 的帧监控窗口（`ArmFrameBurst`）内仍可测得约 30 ms 的合成帧间隔；
  该现象在**完全不发生配置下发**的同一路径上同样存在，与本次修复的冗余下发无因果关系，
  且低于应用自身 36 ms 的慢帧阈值，未产生 `slow-frame` 记录。
- 未覆盖：最大化状态、OBS 全屏投影/工作室模式、推流场景的实机复测。
- 测试期间为控制 OBS 进程曾强制结束实例，OBS 因此留下 9 个 `%APPDATA%\obs-studio\.sentinel` 崩溃标记（均已清理，OBS 场景/配置本身未改动）。
