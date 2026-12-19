using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// WinUI 3 安全系统背景基类：
/// 1. 在连接期间稳定持有 <see cref="ICompositionSupportsSystemBackdrop"/> 受管引用，避免 GC 回收代理后引发 WinRT 内部弱引用空指针；
/// 2. 统一兜底处理 <see cref="OnDefaultSystemBackdropConfigurationChanged"/> 中 WinUI 底层偶发传入 null target 或抛出 ArgumentException("target") 的框架缺陷，确保深浅色切换不崩溃且配置始终同步。
/// </summary>
public abstract class SafeSystemBackdropBase : SystemBackdrop
{
    private ISystemBackdropControllerWithTargets? _controller;
    private SystemBackdropConfiguration? _configuration;
    private ICompositionSupportsSystemBackdrop? _connectedTarget;
    private IntPtr _connectedHwnd;
    private bool _isDisposing;
    private bool _targetSuspended;
    private bool _targetSuspendedForGlass;
    private bool _glassDetachedController;
    private Windows.UI.Composition.CompositionBrush? _savedControllerBrush;
    private Windows.UI.Composition.Compositor? _glassCompositor;
    private Windows.UI.Composition.CompositionBrush? _glassBrush;
    private XamlRoot? _connectedRoot;
    private bool _targetAttached;
    private bool _hasConnected;
    private bool _configurationQueued;
    private ConfigurationSnapshot? _appliedConfiguration;
    internal Exception? ConnectionFailure { get; private set; }
    internal ICompositionSupportsSystemBackdrop? ConnectedTarget => _connectedTarget;
    /// <summary>背景目标是否处于挂起状态（由外部原生通道临时接管）。</summary>
    internal bool IsTargetSuspended => _targetSuspended;

    internal void SuspendTarget()
    {
        if (_targetSuspended) return;
        _targetSuspended = true;
        if (_controller is not null && _connectedTarget is not null)
            _targetAttached = !_controller.RemoveSystemBackdropTarget(_connectedTarget);
    }

    /// <summary>
    /// 磨砂 → 磨砂（玻璃）：控制器保持连接，只把目标画刷换成透明画刷，由原生玻璃通道接管绘制。
    /// 不拆卸/重装控制器目标，避免 WinUI 在空画刷期间呈现无背景的中间帧。
    /// </summary>
    internal void SuspendTargetForNativeGlass()
    {
        if (_targetSuspended) return;
        CancelGlassResumeCleanup();
        _targetSuspendedForGlass = true;
        _targetSuspended = true;
        _glassDetachedController = false;
        _savedControllerBrush = null;
        try
        {
            var brush = _targetAttached ? _connectedTarget?.SystemBackdrop : null;
            if (brush is not null && _connectedTarget is not null)
            {
                _savedControllerBrush = brush;
                _connectedTarget.SystemBackdrop = EnsureGlassBrush();
            }
            else
            {
                // 控制器尚未产出画刷（切换发生在首帧绑定完成前）：退回移除目标并换透明画刷。
                if (_controller is not null && _connectedTarget is not null)
                    _targetAttached = !_controller.RemoveSystemBackdropTarget(_connectedTarget);
                _glassDetachedController = true;
                if (_connectedTarget is not null) _connectedTarget.SystemBackdrop = EnsureGlassBrush();
            }
        }
        catch (Exception error)
        {
            ConnectionFailure = error;
        }
    }

    private Windows.UI.Composition.CompositionBrush EnsureGlassBrush()
    {
        _glassCompositor ??= new Windows.UI.Composition.Compositor();
        _glassBrush ??= _glassCompositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
        return _glassBrush;
    }

    private static bool SameCompositionBrush(Windows.UI.Composition.CompositionBrush? left, Windows.UI.Composition.CompositionBrush? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (ReferenceEquals(left, right)) return true;
        if (left is not WinRT.IWinRTObject leftObject || right is not WinRT.IWinRTObject rightObject) return false;
        var iid = new Guid("00000000-0000-0000-C000-000000000046");
        IntPtr a = IntPtr.Zero, b = IntPtr.Zero;
        try
        {
            if (Marshal.QueryInterface(leftObject.NativeObject.ThisPtr, ref iid, out a) != 0) return false;
            if (Marshal.QueryInterface(rightObject.NativeObject.ThisPtr, ref iid, out b) != 0) return false;
            return a == b;
        }
        finally
        {
            if (a != IntPtr.Zero) Marshal.Release(a);
            if (b != IntPtr.Zero) Marshal.Release(b);
        }
    }

    internal void ResumeTarget()
    {
        var wasGlassSuspend = _targetSuspendedForGlass;
        _targetSuspendedForGlass = false;
        if (!_targetSuspended) return;
        _targetSuspended = false;
        if (wasGlassSuspend && !_glassDetachedController && _savedControllerBrush is not null && !_isDisposing && _connectedTarget is not null)
        {
            // 磨砂（玻璃）→ 磨砂：把控制器画刷放回目标，同一合成提交内完成换场，没有空画刷间隙。
            try
            {
                _connectedTarget.SystemBackdrop = _savedControllerBrush;
                _savedControllerBrush = null;
                if (_controller is not null)
                {
                    _configuration = ResolveSafeConfiguration(_connectedTarget, _connectedRoot, _configuration);
                    _controller.SetSystemBackdropConfiguration(_configuration);
                    MarkConfigurationApplied(_configuration);
                }
                // 等控制器画刷真正渲染后再撤销挂起期间的原生玻璃 accent/透明通道。
                // （该画刷重新挂回目标后需要 1–3 帧才出图，期间仍保留原生 accent 维持玻璃背景。）
                _pendingGlassResumeCleanup = true;
                ScheduleGlassResumeCleanup();
            }
            catch (Exception error)
            {
                ConnectionFailure = error;
            }
            return;
        }
        _savedControllerBrush = null;
        _glassDetachedController = false;
        if (!_isDisposing && _controller is not null && _connectedTarget is not null)
        {
            // 首帧遮罩或目标已被移除的情形：清空目标画刷后重新添加控制器目标。
            try { if (_connectedTarget.SystemBackdrop is not null) _connectedTarget.SystemBackdrop = null; } catch { }
            _configuration = ResolveSafeConfiguration(_connectedTarget, _connectedRoot, _configuration);
            _controller.SetSystemBackdropConfiguration(_configuration);
            MarkConfigurationApplied(_configuration);
            _targetAttached = _controller.AddSystemBackdropTarget(_connectedTarget);
            if (_targetAttached && wasGlassSuspend)
            {
                _pendingGlassResumeCleanup = true;
                ScheduleGlassResumeCleanup();
            }
#if PERFORMANCE_PROBE
            var path = Environment.GetEnvironmentVariable("OMNI_STARTUP_TRACE");
            if (!string.IsNullOrWhiteSpace(path)) File.AppendAllText(path, System.Text.Json.JsonSerializer.Serialize(new { stage="backdrop-resumed", theme=_configuration.Theme.ToString(), inputActive=_configuration.IsInputActive, attached=_targetAttached, targetType=_connectedTarget.GetType().FullName, targetBrush=_connectedTarget.SystemBackdrop?.GetType().FullName })+Environment.NewLine);
#endif
        }
    }

    private bool _pendingGlassResumeCleanup;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _glassResumeTimer;

    private void ScheduleGlassResumeCleanup()
    {
        // 等待控制器画刷完成提交后再撤销挂起期间的原生玻璃 accent/透明合成。
        var dispatcher = _connectedRoot?.Content?.DispatcherQueue;
        if (dispatcher is null)
        {
            CompleteGlassResumeCleanup();
            return;
        }
        if (_glassResumeTimer is null)
        {
            _glassResumeTimer = dispatcher.CreateTimer();
            _glassResumeTimer.Interval = TimeSpan.FromMilliseconds(45);
            _glassResumeTimer.IsRepeating = false;
            _glassResumeTimer.Tick += (_, _) => CompleteGlassResumeCleanup();
        }
        _glassResumeTimer.Stop();
        _glassResumeTimer.Start();
    }

    private void CompleteGlassResumeCleanup()
    {
        if (!_pendingGlassResumeCleanup) return;
        _pendingGlassResumeCleanup = false;
        _glassResumeTimer?.Stop();
        if (_connectedHwnd != IntPtr.Zero)
            NativeShellHelper.FinishSuspendedGlassResume(_connectedHwnd);
    }

    private void CancelGlassResumeCleanup()
    {
        _pendingGlassResumeCleanup = false;
        _glassResumeTimer?.Stop();
    }

    public bool IsConnected => _controller is not null && _connectedTarget is not null && _targetAttached && !_isDisposing;

    internal bool EnsureCurrentBinding()
    {
        if (!_hasConnected) return ConnectionFailure is null; // WinUI connection may still be pending.
        if (_isDisposing || _controller is null || _connectedTarget is null) return false;
        if (_targetSuspended)
        {
            // 由原生玻璃接管时，若目标画刷不是挂起时写入的透明画刷（被清空或被控制器重置），立即补回；
            // 首帧遮罩持有的挂起目标不归这里管理。
            if (_targetSuspendedForGlass)
            {
                try
                {
                    if (!SameCompositionBrush(_connectedTarget.SystemBackdrop, _glassBrush))
                        _connectedTarget.SystemBackdrop = EnsureGlassBrush();
                }
                catch { }
            }
            return true;
        }
        try
        {
            if (_targetAttached && _connectedTarget.SystemBackdrop is not null) return true;
            _controller.RemoveSystemBackdropTarget(_connectedTarget);
            _targetAttached = false;
            _configuration = ResolveSafeConfiguration(_connectedTarget, _connectedRoot, _configuration);
            _controller.SetSystemBackdropConfiguration(_configuration);
            MarkConfigurationApplied(_configuration);
            _targetAttached = _controller.AddSystemBackdropTarget(_connectedTarget);
            WindowMaterialTrace.Mark(_connectedHwnd, "backdrop-rebind-target", $"{GetType().Name}:attached={_targetAttached}:state={_controller.State}:hasBrush={_connectedTarget.SystemBackdrop is not null}");
            return _targetAttached && _connectedTarget.SystemBackdrop is not null;
        }
        catch (Exception error)
        {
            ConnectionFailure = error;
            DetachCurrentController(_connectedTarget);
            return false;
        }
    }

    protected abstract ISystemBackdropControllerWithTargets CreateController();

    protected virtual void OnControllerAttached(ISystemBackdropControllerWithTargets controller)
    {
    }

    protected ISystemBackdropControllerWithTargets? ActiveController => _controller;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        DetachCurrentController(_connectedTarget);
        _isDisposing = false;
        _hasConnected = true;
        ConnectionFailure = null;
        _connectedTarget = connectedTarget;
        _connectedRoot = xamlRoot;
        try { _connectedHwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(xamlRoot.ContentIslandEnvironment.AppWindowId); }
        catch { _connectedHwnd = IntPtr.Zero; }

        try
        {
            _configuration = ResolveSafeConfiguration(connectedTarget, xamlRoot, existing: null);
            var controller = CreateController();
            _controller = controller;
            controller.StateChanged += OnControllerStateChanged;
            OnControllerAttached(controller);
            controller.SetSystemBackdropConfiguration(_configuration);
            MarkConfigurationApplied(_configuration);
            if (!_targetSuspended) _targetAttached = controller.AddSystemBackdropTarget(connectedTarget);
            else if (_targetSuspendedForGlass) connectedTarget.SystemBackdrop = EnsureGlassBrush();
            WindowMaterialTrace.Mark(_connectedHwnd, "backdrop-controller-connected", $"{GetType().Name}:state={controller.State}:attached={_targetAttached}:suspended={_targetSuspended}");
        }
        catch (Exception error)
        {
            ConnectionFailure = error;
            DetachCurrentController(connectedTarget);
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        _isDisposing = true;
        if (_targetSuspendedForGlass)
        {
            // 目标正由本对象的透明画刷接管：先清空目标画刷，再让控制器移除目标，避免带着非空画刷移除。
            try { if (disconnectedTarget.SystemBackdrop is not null) disconnectedTarget.SystemBackdrop = null; } catch { }
        }
        _connectedTarget = null;
        _connectedRoot = null;
        DetachCurrentController(disconnectedTarget);
        _configuration = null;
        _appliedConfiguration = null;
        CancelGlassResumeCleanup();
        _targetSuspended = false;
        _targetSuspendedForGlass = false;
        _glassDetachedController = false;
        _savedControllerBrush = null;
        ReleaseGlassBrush();
        try
        {
            base.OnTargetDisconnected(disconnectedTarget);
        }
        catch
        {
        }
    }

    private void ReleaseGlassBrush()
    {
        var brush = _glassBrush;
        var compositor = _glassCompositor;
        _glassBrush = null;
        _glassCompositor = null;
        try { brush?.Dispose(); } catch { }
        try { compositor?.Dispose(); } catch { }
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        if (_isDisposing || _controller is null || _connectedTarget is null)
        {
            return;
        }

        // 不再转发 base：WinUI 每次获得/失去焦点都会回调这里，转发会让其内部默认配置短暂切到
        // IsInputActive = false 并排入一次冗余下发（录屏期间表现为 2–9 ms 配置下发 + 约 650 ms 的 32 FPS 掉帧）。
        // 目标配置统一由 ResolveSafeConfiguration 计算，只有 4 个字段真正变化时才下发给控制器。
        if(_configurationQueued)return;
        _configurationQueued=true;
        if(_connectedRoot?.Content?.DispatcherQueue is not {} dispatcher||!dispatcher.TryEnqueue(()=>
        {
            _configurationQueued=false;
            if(_isDisposing||_controller is null||_connectedTarget is null)return;
            if (_targetSuspendedForGlass)
            {
                // 原生玻璃接管期间不向控制器下发配置，保持目标的透明画刷。
                try
                {
                    if (!SameCompositionBrush(_connectedTarget.SystemBackdrop, _glassBrush))
                        _connectedTarget.SystemBackdrop = EnsureGlassBrush();
                }
                catch { }
                return;
            }

            var next=ResolveSafeConfiguration(_connectedTarget,_connectedRoot,_configuration);
            if (MatchesAppliedConfiguration(next))
            {
                // 焦点切换、以及 WinUI 重复抛出的同值主题回调：不重推、不重建材质、不产生 slow-op。
                WindowMaterialTrace.Mark(_connectedHwnd, "backdrop-config-unchanged", $"{GetType().Name}:state={_controller.State}:theme={next.Theme}:input={next.IsInputActive}");
                return;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                _configuration=next;
                _controller.SetSystemBackdropConfiguration(next);
                MarkConfigurationApplied(next);
                ConnectionFailure=null;
                WindowMaterialTrace.Mark(_connectedHwnd, "backdrop-config-applied", $"{GetType().Name}:state={_controller.State}:theme={next.Theme}:input={next.IsInputActive}");
                WindowMaterialTrace.RecordSlowOperation(_connectedHwnd, "backdrop-config-apply", sw.Elapsed.TotalMilliseconds);
            }
            catch(Exception error)
            {
                ConnectionFailure=error;
                WindowMaterialTrace.Mark(_connectedHwnd, "backdrop-config-error", $"{GetType().Name}:{error.Message}");
            }
        }))_configurationQueued=false;
    }

    /// <summary>最近一次真正下发给控制器的 4 字段快照（主题 / 输入激活 / 高对比度 / 高对比度背景色）。</summary>
    private readonly record struct ConfigurationSnapshot(
        SystemBackdropTheme Theme,
        bool IsInputActive,
        bool IsHighContrast,
        Color? HighContrastBackgroundColor);

    private void MarkConfigurationApplied(SystemBackdropConfiguration configuration) =>
        _appliedConfiguration = new ConfigurationSnapshot(
            configuration.Theme,
            configuration.IsInputActive,
            configuration.IsHighContrast,
            configuration.HighContrastBackgroundColor);

    private bool MatchesAppliedConfiguration(SystemBackdropConfiguration configuration) =>
        _appliedConfiguration is { } applied
        && applied.Theme == configuration.Theme
        && applied.IsInputActive == configuration.IsInputActive
        && applied.IsHighContrast == configuration.IsHighContrast
        && applied.HighContrastBackgroundColor == configuration.HighContrastBackgroundColor;

    private SystemBackdropConfiguration ResolveSafeConfiguration(
        ICompositionSupportsSystemBackdrop? target,
        XamlRoot? xamlRoot,
        SystemBackdropConfiguration? existing)
    {
        SystemBackdropConfiguration? defaults = null;
        if (target is not null && xamlRoot is not null)
        {
            try
            {
                defaults = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
            }
            catch
            {
                defaults = null;
            }
        }

        // WinUI owns and mutates the default configuration on deactivation.
        // Passing that object to the controller immediately turns Acrylic/Mica
        // into their inactive fallback, even though the window remains visible.
        // Own one configuration per connected target instead. This controls only
        // the backdrop's presentation policy; HWND focus and input stay untouched.
        var cfg = existing ?? new SystemBackdropConfiguration();
        cfg.IsInputActive = true;
        if (defaults is not null)
        {
            cfg.IsHighContrast = defaults.IsHighContrast;
            cfg.HighContrastBackgroundColor = defaults.HighContrastBackgroundColor;
            cfg.Theme = defaults.Theme;
        }
        if (xamlRoot?.Content is FrameworkElement fe)
        {
            var theme = fe.RequestedTheme != ElementTheme.Default ? fe.RequestedTheme : fe.ActualTheme;
            var expected = ResolveBackdropTheme(theme);
            if (cfg.Theme != expected)
            {
                cfg.Theme = expected;
            }
        }
        if (xamlRoot is not null && !MatchesAppliedConfiguration(cfg))
            WindowMaterialTrace.Mark(Microsoft.UI.Win32Interop.GetWindowFromWindowId(xamlRoot.ContentIslandEnvironment.AppWindowId),
                "system-configuration", $"{GetType().Name}:input={cfg.IsInputActive}:defaultInput={defaults?.IsInputActive}:owned={!ReferenceEquals(cfg, defaults)}:highContrast={cfg.IsHighContrast}:attached={_targetAttached}:brush={target?.SystemBackdrop is not null}");
        return cfg;
    }

    private static SystemBackdropTheme ResolveBackdropTheme(ElementTheme actualTheme) => actualTheme switch
    {
        ElementTheme.Dark => SystemBackdropTheme.Dark,
        ElementTheme.Light => SystemBackdropTheme.Light,
        _ => SystemBackdropTheme.Default
    };

    private void OnControllerStateChanged(ISystemBackdropControllerWithTargets sender, object args)
    {
        if (_isDisposing || !ReferenceEquals(sender, _controller)) return;
        WindowMaterialTrace.Mark(
            _connectedHwnd,
            "backdrop-controller-state",
            $"{GetType().Name}:state={sender.State}:attached={_targetAttached}:suspended={_targetSuspended}:input={_configuration?.IsInputActive}");
        if (_targetSuspendedForGlass && _connectedTarget is not null)
        {
            // 控制器状态变化时可能重设目标画刷：原生玻璃接管期间保持透明画刷。
            try
            {
                if (!SameCompositionBrush(_connectedTarget.SystemBackdrop, _glassBrush))
                    _connectedTarget.SystemBackdrop = EnsureGlassBrush();
            }
            catch { }
        }
    }

    private void DetachCurrentController(ICompositionSupportsSystemBackdrop? target)
    {
        var controller = _controller;
        _controller = null;
        _targetAttached = false;
        _appliedConfiguration = null;
        if (controller is null) return;
        try { controller.StateChanged -= OnControllerStateChanged; } catch { }
        if (target is not null)
        {
            try { controller.RemoveSystemBackdropTarget(target); } catch { }
        }
        try { controller.Dispose(); } catch { }
    }
}

/// <summary>
/// 安全云母系统背景控制器（替代内置密封 MicaBackdrop，避免主题切换触发 WinRT target 参数异常）。
/// </summary>
public sealed class SafeMicaBackdrop : SafeSystemBackdropBase
{
    private readonly MicaKind _kind;

    public SafeMicaBackdrop(MicaKind kind = MicaKind.Base)
    {
        _kind = kind;
    }

    public bool MatchesKind(MicaKind kind) => _kind == kind;

    protected override ISystemBackdropControllerWithTargets CreateController() => new MicaController { Kind = _kind };
}

/// <summary>
/// 可调参数亚克力/Aero 系统背景控制器（直接驱动 DesktopAcrylicController）：
/// 支持系统原生默认参数（Win10 经典外观）及按风格/深浅色动态调整 TintOpacity、LuminosityOpacity 与 Thin/Default 材质，原地刷新不闪烁。
/// </summary>
public sealed class ConfigurableAcrylicBackdrop : SafeSystemBackdropBase
{
    private DesktopAcrylicKind _kind;
    private readonly bool _isNativeDefault;
    private Color _tintColor;
    private Color _fallbackColor;
    private float _tintOpacity;
    private float _luminosityOpacity;

    private ConfigurableAcrylicBackdrop(
        DesktopAcrylicKind kind,
        bool isNativeDefault,
        Color tintColor,
        float tintOpacity,
        float luminosityOpacity,
        Color fallbackColor)
    {
        _kind = kind;
        _isNativeDefault = isNativeDefault;
        _tintColor = tintColor;
        _tintOpacity = Math.Clamp(tintOpacity, 0f, 1f);
        _luminosityOpacity = Math.Clamp(luminosityOpacity, 0f, 1f);
        _fallbackColor = fallbackColor;
    }

    public ConfigurableAcrylicBackdrop(
        DesktopAcrylicKind kind,
        Color tintColor,
        float tintOpacity,
        float luminosityOpacity,
        Color fallbackColor)
        : this(kind, isNativeDefault: false, tintColor, tintOpacity, luminosityOpacity, fallbackColor)
    {
    }

    public static ConfigurableAcrylicBackdrop CreateNativeDefault() =>
        new(DesktopAcrylicKind.Default, isNativeDefault: true, default, 0f, 0f, default);

    public bool MatchesKind(DesktopAcrylicKind kind) => _kind == kind && !_isNativeDefault;

    public bool MatchesConfiguration(DesktopAcrylicKind kind, bool isNativeDefault) =>
        _kind == kind && _isNativeDefault == isNativeDefault;

    public bool TryUpdateCustomConfiguration(DesktopAcrylicKind kind, Color tintColor, float tintOpacity, float luminosityOpacity, Color fallbackColor)
    {
        if (_isNativeDefault) return false; // Native defaults must never receive custom tint values.
        try
        {
            if (ActiveController is DesktopAcrylicController controller && _kind != kind) controller.Kind = kind;
            _kind = kind;
            UpdateParameters(tintColor, tintOpacity, luminosityOpacity, fallbackColor);
            return true;
        }
        catch { return false; }
    }

    public void UpdateParameters(
        Color tintColor,
        float tintOpacity,
        float luminosityOpacity,
        Color fallbackColor)
    {
        if (_isNativeDefault) return;
        _tintColor = tintColor;
        _tintOpacity = Math.Clamp(tintOpacity, 0f, 1f);
        _luminosityOpacity = Math.Clamp(luminosityOpacity, 0f, 1f);
        _fallbackColor = fallbackColor;
        if (ActiveController is DesktopAcrylicController acrylic)
        {
            ApplyToController(acrylic);
        }
    }

    protected override ISystemBackdropControllerWithTargets CreateController() => new DesktopAcrylicController { Kind = _kind };

    protected override void OnControllerAttached(ISystemBackdropControllerWithTargets controller)
    {
        if (!_isNativeDefault && controller is DesktopAcrylicController acrylic)
        {
            ApplyToController(acrylic);
        }
    }

    private void ApplyToController(DesktopAcrylicController controller)
    {
        try
        {
            controller.TintColor = _tintColor;
            controller.TintOpacity = _tintOpacity;
            controller.LuminosityOpacity = _luminosityOpacity;
            controller.FallbackColor = _fallbackColor;
        }
        catch
        {
        }
    }
}

/// <summary>
/// 桌面壁纸主色调轻量采样器：在 Windows 10 不支持原生 MicaController 时，
/// 通过低分辨率 WIC 采样（16×16，零常驻大图）提取壁纸环境色并合成 Mica / Mica Alt 哑光底色。
/// </summary>
public static class DesktopWallpaperTintHelper
{
    private const uint SpiGetDesktopWallpaper = 0x0073;
    private static readonly object CacheLock = new();
    private static string _cachedKey = string.Empty;
    private static Color? _cachedDominant;
    private static Task _refreshTask = Task.CompletedTask;
    public static event EventHandler? TintChanged;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    /// <summary>
    /// 计算适配 Windows 10 的 Mica / Mica Alt 柔和背景基色（混合桌面壁纸平均色，无壁纸时回退中性冷调）。
    /// </summary>
    public static Color ResolveMicaSurfaceColor(bool isDark, bool isAlt)
    {
        var baseColor = isDark
            ? (isAlt ? Color.FromArgb(255, 19, 21, 28) : Color.FromArgb(255, 30, 32, 40))
            : (isAlt ? Color.FromArgb(255, 228, 233, 243) : Color.FromArgb(255, 243, 245, 250));

        var dominant = TryGetCachedWallpaperTint() ?? Color.FromArgb(255, 76, 98, 138);
        if (isDark)
        {
            // 深色云母避免亮壁纸均值拉高整体明度，先将壁纸高光抑制到暗调色域再做柔和混色
            dominant = Color.FromArgb(255, (byte)(dominant.R / 2), (byte)(dominant.G / 2), (byte)(dominant.B / 2));
        }
        var weight = isDark
            ? (isAlt ? 0.18 : 0.30)
            : (isAlt ? 0.16 : 0.11);

        return Blend(baseColor, dominant, weight);
    }

    private static Color? TryGetCachedWallpaperTint()
    {
        _ = PrefetchAsync();
        lock (CacheLock) return _cachedDominant;
    }

    // Path discovery, metadata access and WIC decoding all stay off the UI thread.
    // At most one refresh is outstanding. No timer or resident wallpaper image.
    public static Task PrefetchAsync()
    {
        lock (CacheLock)
        {
            if (!_refreshTask.IsCompleted) return _refreshTask;
            return _refreshTask = Task.Run(ReadWallpaperAsync);
        }
    }

    private static async Task ReadWallpaperAsync()
    {
        try
        {
            var sb = new StringBuilder(512);
            var path = SystemParametersInfo(SpiGetDesktopWallpaper, (uint)sb.Capacity, sb, 0) ? sb.ToString().Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { Publish(string.Empty, null); return; }
            var cacheKey = $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}";
            lock (CacheLock) { if (_cachedKey == cacheKey) return; }
            using var stream = File.OpenRead(path);
            using var ras = stream.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras);
            var transform = new BitmapTransform { ScaledWidth = 16, ScaledHeight = 16, InterpolationMode = BitmapInterpolationMode.Linear };
            var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var bytes = provider.DetachPixelData();
            if (bytes.Length < 4) return;
            long sumR = 0, sumG = 0, sumB = 0;
            var count = bytes.Length / 4;
            for (var i = 0; i <= bytes.Length - 4; i += 4) { sumB += bytes[i]; sumG += bytes[i + 1]; sumR += bytes[i + 2]; }
            Publish(cacheKey, Color.FromArgb(255, (byte)(sumR / count), (byte)(sumG / count), (byte)(sumB / count)));
        }
        catch { /* Keep the last successful sample or the existing neutral fallback. */ }
    }

    private static void Publish(string key, Color? color)
    {
        bool changed;
        lock (CacheLock) { changed = _cachedDominant != color; _cachedKey = key; _cachedDominant = color; }
        if (changed) TintChanged?.Invoke(null, EventArgs.Empty);
    }

    private static Color Blend(Color a, Color b, double weight)
    {
        var r = (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * weight), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * weight), 0, 255);
        var bl = (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * weight), 0, 255);
        return Color.FromArgb(255, r, g, bl);
    }
}
