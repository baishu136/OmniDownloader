using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 按需合成器过渡动画管理器：无常驻渲染循环与定时器；
/// 通过 WinRT UISettings 与 Win32 SPI_GETCLIENTAREAANIMATION 双向校核，结合多窗口可见性协调器与过期批次自愈机制，
/// 彻底防止休眠/跨页缓存/托盘恢复或异常处理缺口导致的全局动画永久丢失。
/// </summary>
public static class Motion
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, [MarshalAs(UnmanagedType.Bool)] out bool pvParam, uint fWinIni);

    private static readonly ConditionalWeakTable<UIElement, Target> Targets = new();
    private static readonly List<WeakReference<Target>> Active = new();
    private static readonly object Gate = new();
    private static readonly object SettingsSync = new();
    private static readonly MotionCoordinator Coordinator = new();

    private static UISettings? _settings;
    private static bool _settingsBoundToUiThread;
    private static long _lastOsSyncTickMs;
    private static long _lastLoadedSyncTickMs;
    private static Microsoft.UI.Dispatching.DispatcherQueue? _resourceDispatcher;

    private static readonly ConditionalWeakTable<FrameworkElement, object> FeedbackTargets = new();
    private static readonly List<WeakReference<FrameworkElement>> FeedbackSurfaces = new();
    private static int _feedbackAddsSincePrune;
    private static bool _everAppliedDisabledFeedback;
    private static int _targetAddsSincePrune;
    private static int _auxAddsSincePrune;
    private static readonly ConditionalWeakTable<UIElement, object> PressScaleTargets = new();
    private static readonly Microsoft.UI.Xaml.Input.PointerEventHandler PressPressedHandler = OnInteractivePointerPressed;
    private static readonly Microsoft.UI.Xaml.Input.PointerEventHandler PressReleasedHandler = OnInteractivePointerReleased;
    private static readonly RoutedEventHandler PressUnloadedHandler = OnInteractiveUnloaded;
    private static readonly DependencyPropertyChangedEventHandler PressEnabledChangedHandler = OnInteractiveIsEnabledChanged;
    private static readonly ConditionalWeakTable<SolidColorBrush, ColorTarget> ColorTargets = new();
    private static readonly List<WeakReference<ColorTarget>> ActiveColors = new();
    private static readonly List<WeakReference<AuxTarget>> ActiveAuxTargets = new();

    internal static event Action? PreferencesChanged;

#if PERFORMANCE_PROBE
    internal static bool? TestAnimationsEnabled = null;
    internal static void SetDiagnosticPreference(bool? value)
    {
        TestAnimationsEnabled = value;
        var (_, effective) = Coordinator.SetDiagnosticPreference(value);
        if (!effective) SettleActive();
        UpdateFeedback();
        PreferencesChanged?.Invoke();
    }
    internal static int ActiveAnimationCount
    {
        get
        {
            lock (Gate)
            {
                PruneActiveLocked();
                PruneActiveAuxLocked();
                return Active.Count(w => w.TryGetTarget(out var t) && t.IsAnimating)
                     + ActiveAuxTargets.Count(w => w.TryGetTarget(out var a) && a.IsAnimating);
            }
        }
    }
    internal static int ActiveColorAnimationCount { get { lock (Gate) { PruneActiveColorsLocked(); return ActiveColors.Count(w => w.TryGetTarget(out var t) && t.IsAnimating); } } }
#endif

    public static bool Enabled
    {
        get
        {
            EnsureSettings();
            SyncOsPreferenceThrottled();
#if PERFORMANCE_PROBE
            if (TestAnimationsEnabled is { } enabled) return enabled && !Coordinator.IsSuppressed;
#endif
            return Coordinator.EffectiveEnabled;
        }
    }

    internal static bool IsSystemAnimationsEnabled
    {
        get
        {
            EnsureSettings();
            SyncOsPreferenceThrottled();
#if PERFORMANCE_PROBE
            if (TestAnimationsEnabled is { } enabled) return enabled;
#endif
            return Coordinator.OsAnimationsEnabled;
        }
    }

    internal static void Initialize(Microsoft.UI.Dispatching.DispatcherQueue? dispatcher = null)
    {
        var currentDispatcher = dispatcher ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        lock (SettingsSync)
        {
            if (currentDispatcher is not null) _resourceDispatcher = currentDispatcher;
            EnsureSettingsLocked();
        }
        RefreshSystemPreference("initialize");
    }

    private static void EnsureSettings()
    {
        if (_settings is not null && (_settingsBoundToUiThread || _resourceDispatcher?.HasThreadAccess != true))
        {
            return;
        }
        lock (SettingsSync)
        {
            if (_resourceDispatcher is null)
            {
                _resourceDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            }
            EnsureSettingsLocked();
        }
    }

    private static void EnsureSettingsLocked()
    {
        var onUiThread = _resourceDispatcher is not null && _resourceDispatcher.HasThreadAccess;
        if (_settings is not null)
        {
            // 若早先在非 UI 线程绑定，补绑至 UI 线程以确保 WinRT 事件可靠送达
            if (_settingsBoundToUiThread || !onUiThread) return;
            try
            {
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                    _settings.AnimationsEnabledChanged -= SettingsChanged;
            }
            catch { }
        }

        _settings = new UISettings();
        _settingsBoundToUiThread = onUiThread;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            _settings.AnimationsEnabledChanged += SettingsChanged;
        }
        var osEnabled = ReadOsAnimationsEnabledLocked();
        Coordinator.UpdateOsPreference(osEnabled);
        Volatile.Write(ref _lastOsSyncTickMs, Environment.TickCount64);
        WindowMaterialTrace.MarkMotion("settings-bound", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, osEnabled, $"uiThread={onUiThread}");
    }

    private static bool ReadOsAnimationsEnabledLocked()
    {
        var winrtEnabled = true;
        var spiEnabled = true;
        try { if (_settings is not null) winrtEnabled = _settings.AnimationsEnabled; }
        catch { }
        try
        {
            if (SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var pv, 0))
            {
                spiEnabled = pv;
            }
        }
        catch { }
        // 若系统 SPI 与 WinRT 任一方短暂失步：当 SPI 已恢复且 WinRT 也返回 true 时立即生效；
        // 为保持与控制面板关闭动效（SPI_SETCLIENTAREAANIMATION）一致，两者均开启时才视作开启。
        return winrtEnabled && spiEnabled;
    }

    private static void SyncOsPreferenceThrottled()
    {
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _lastOsSyncTickMs);
        // 正常已启用时以 1200ms 周期低频自愈检测；若缓存为关闭则提高到 350ms 以便第一时间自愈恢复
        var intervalMs = Coordinator.OsAnimationsEnabled ? 1200 : 350;
        if (unchecked(now - last) < intervalMs) return;
        RefreshSystemPreference("self-heal");
    }

    /// <summary>从窗口消息回调中非阻塞排队重同步系统动画首选项</summary>
    internal static void RequestSystemPreferenceRefresh(string reason)
    {
        var dispatcher = _resourceDispatcher ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (dispatcher is null) return;
        dispatcher.TryEnqueue(() => RefreshSystemPreference(reason));
    }

    /// <summary>主动向系统重同步客户端区域动画开关，处理 WM_SETTINGCHANGE / 窗口激活 / 托盘恢复与锁屏恢复场景</summary>
    internal static void RefreshSystemPreference(string reason, bool forceFeedbackRefresh = false)
    {
        bool osEnabled;
        lock (SettingsSync)
        {
            EnsureSettingsLocked();
            Volatile.Write(ref _lastOsSyncTickMs, Environment.TickCount64);
            osEnabled = ReadOsAnimationsEnabledLocked();
        }
        var (sysChanged, effectiveChanged, effective) = Coordinator.UpdateOsPreference(osEnabled);
        if (sysChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion(reason, Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, osEnabled, $"sysChanged={sysChanged}:effChanged={effectiveChanged}");
            NotifyPreferenceTransition(effective);
        }
        else if (forceFeedbackRefresh && effective)
        {
            DispatchUiRefresh(invokePreferencesChanged: false);
        }
    }

    private static void SettingsChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args)
    {
        bool osEnabled;
        lock (SettingsSync)
        {
            bool spi = true;
            try { if (SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var pv, 0)) spi = pv; } catch { }
            osEnabled = sender.AnimationsEnabled && spi;
            Volatile.Write(ref _lastOsSyncTickMs, Environment.TickCount64);
        }
        var (_, effectiveChanged, effective) = Coordinator.UpdateOsPreference(osEnabled);
        WindowMaterialTrace.MarkMotion("uisettings-event", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, osEnabled, $"effChanged={effectiveChanged}");
        if (effectiveChanged) NotifyPreferenceTransition(effective);
    }

    private static void NotifyPreferenceTransition(bool effective)
    {
        if (!effective) SettleActive();
        DispatchUiRefresh(invokePreferencesChanged: true);
    }

    private static void DispatchUiRefresh(bool invokePreferencesChanged)
    {
        void Run()
        {
            UpdateFeedback();
            if (invokePreferencesChanged)
            {
                try { PreferencesChanged?.Invoke(); }
                catch (Exception ex) { WindowMaterialTrace.MarkMotion("pref-event-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message); }
            }
        }

        var dispatcher = _resourceDispatcher ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (dispatcher is null)
        {
            Run();
            return;
        }
        if (dispatcher.HasThreadAccess) Run();
        else dispatcher.TryEnqueue(Run);
    }

    private static void SetBrushTransitionDuration(FrameworkElement surface, TimeSpan duration)
    {
        if (surface is Border border)
        {
            border.BackgroundTransition ??= new BrushTransition();
            if (border.BackgroundTransition.Duration != duration)
                border.BackgroundTransition.Duration = duration;
        }
        else if (surface is Panel panel)
        {
            panel.BackgroundTransition ??= new BrushTransition();
            if (panel.BackgroundTransition.Duration != duration)
                panel.BackgroundTransition.Duration = duration;
        }
        else if (surface is ContentPresenter presenter)
        {
            presenter.BackgroundTransition ??= new BrushTransition();
            if (presenter.BackgroundTransition.Duration != duration)
                presenter.BackgroundTransition.Duration = duration;
        }
    }

    private static void ClearBrushTransition(FrameworkElement surface)
    {
        try
        {
            if (surface is Border border) border.BackgroundTransition = null;
            else if (surface is Panel panel) panel.BackgroundTransition = null;
            else if (surface is ContentPresenter presenter) presenter.BackgroundTransition = null;
        }
        catch { }
    }

    private static void ApplyFeedback(FrameworkElement surface)
    {
        var enabled = Enabled;
        if (!enabled) _everAppliedDisabledFeedback = true;
        try
        {
            SetBrushTransitionDuration(surface, TimeSpan.FromMilliseconds(enabled ? MotionProfile.State : 0));
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("feedback-bg-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, enabled, ex.Message);
        }

        if (enabled && !_everAppliedDisabledFeedback) return;

        try
        {
            var groups = VisualStateManager.GetVisualStateGroups(surface);
            var targetDuration = new Duration(TimeSpan.FromMilliseconds(enabled ? MotionProfile.State : 0));
            foreach (var group in groups)
            {
                foreach (var state in group.States)
                {
                    if (state.Storyboard is not { } storyboard) continue;
                    foreach (var animation in storyboard.Children.OfType<DoubleAnimation>())
                    {
                        if (animation.Duration != targetDuration)
                        {
                            animation.Duration = targetDuration;
                        }
                        if (animation.EasingFunction is null)
                        {
                            animation.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("feedback-vsm-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, enabled, ex.Message);
        }
    }

    private static void BindFeedback(FrameworkElement surface)
    {
        if (!FeedbackTargets.TryGetValue(surface, out _))
        {
            FeedbackTargets.Add(surface, new object());
            lock (Gate)
            {
                if (++_feedbackAddsSincePrune >= 64)
                {
                    _feedbackAddsSincePrune = 0;
                    FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out _));
                }
                FeedbackSurfaces.Add(new(surface));
            }
        }
        ApplyFeedback(surface);
    }

    private static void UnbindFeedback(FrameworkElement surface)
    {
        FeedbackTargets.Remove(surface);
        lock (Gate)
        {
            FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out var target) || ReferenceEquals(target, surface));
        }
        ClearBrushTransition(surface);
    }

    private static void UpdateFeedback()
    {
        WeakReference<FrameworkElement>[] snapshot;
        lock (Gate)
        {
            FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out _));
            snapshot = FeedbackSurfaces.ToArray();
        }
        foreach (var weak in snapshot)
        {
            if (weak.TryGetTarget(out var surface))
            {
                try { if (GetFeedback(surface)) ApplyFeedback(surface); }
                catch (Exception ex)
                {
                    WindowMaterialTrace.MarkMotion("update-feedback-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, false, ex.Message);
                }
            }
        }
    }

    public static readonly DependencyProperty FeedbackProperty = DependencyProperty.RegisterAttached(
        "Feedback", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not FrameworkElement surface) return;
            surface.Loaded -= FeedbackLoaded;
            if ((bool)e.NewValue)
            {
                surface.Loaded += FeedbackLoaded;
                if (surface.IsLoaded) BindFeedback(surface);
            }
            else
            {
                UnbindFeedback(surface);
            }
        }));

    private static void FeedbackLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement surface) return;
        var now = Environment.TickCount64;
        if (!Coordinator.OsAnimationsEnabled && unchecked(now - Volatile.Read(ref _lastLoadedSyncTickMs)) >= 250)
        {
            Volatile.Write(ref _lastLoadedSyncTickMs, now);
            RefreshSystemPreference("feedback-loaded");
        }
        BindFeedback(surface);
    }

    public static bool GetFeedback(DependencyObject element) => (bool)element.GetValue(FeedbackProperty);
    public static void SetFeedback(DependencyObject element, bool value) => element.SetValue(FeedbackProperty, value);

    /// <summary>
    /// 控件交互微缩放反馈（纯合成层 Scale 动画，零布局重算，响应快速打断并在关闭动效、禁用或卸载时立即复位）。
    /// </summary>
    public static readonly DependencyProperty PressFeedbackProperty = DependencyProperty.RegisterAttached(
        "PressFeedback", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not UIElement element) return;
            if ((bool)e.NewValue) AttachPressFeedback(element);
            else DetachPressFeedback(element);
        }));

    public static bool GetPressFeedback(DependencyObject element) => (bool)element.GetValue(PressFeedbackProperty);
    public static void SetPressFeedback(DependencyObject element, bool value) => element.SetValue(PressFeedbackProperty, value);

    private static void AttachPressFeedback(UIElement element)
    {
        if (PressScaleTargets.TryGetValue(element, out _)) return;
        PressScaleTargets.Add(element, new object());
        element.AddHandler(UIElement.PointerPressedEvent, PressPressedHandler, true);
        element.AddHandler(UIElement.PointerReleasedEvent, PressReleasedHandler, true);
        element.AddHandler(UIElement.PointerCanceledEvent, PressReleasedHandler, true);
        element.AddHandler(UIElement.PointerCaptureLostEvent, PressReleasedHandler, true);
        element.AddHandler(UIElement.PointerExitedEvent, PressReleasedHandler, true);
        if (element is FrameworkElement fe) fe.Unloaded += PressUnloadedHandler;
        if (element is Control ctrl) ctrl.IsEnabledChanged += PressEnabledChangedHandler;
    }

    private static void DetachPressFeedback(UIElement element)
    {
        if (!PressScaleTargets.Remove(element)) return;
        element.RemoveHandler(UIElement.PointerPressedEvent, PressPressedHandler);
        element.RemoveHandler(UIElement.PointerReleasedEvent, PressReleasedHandler);
        element.RemoveHandler(UIElement.PointerCanceledEvent, PressReleasedHandler);
        element.RemoveHandler(UIElement.PointerCaptureLostEvent, PressReleasedHandler);
        element.RemoveHandler(UIElement.PointerExitedEvent, PressReleasedHandler);
        if (element is FrameworkElement fe) fe.Unloaded -= PressUnloadedHandler;
        if (element is Control ctrl) ctrl.IsEnabledChanged -= PressEnabledChangedHandler;
        ResetPressScaleImmediate(element);
    }

    private static void OnInteractiveUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement el) ResetPressScaleImmediate(el);
    }

    private static void OnInteractiveIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UIElement el && e.NewValue is false) ResetPressScaleImmediate(el);
    }

    private static void ResetPressScaleImmediate(UIElement element)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
        }
        catch { }
    }

    private static void OnInteractivePointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Control { IsEnabled: false }) return;
        if (sender is UIElement el) AnimatePressScale(el, pressed: true);
    }

    private static void OnInteractivePointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is UIElement el) AnimatePressScale(el, pressed: false);
    }

    private static void AnimatePressScale(UIElement element, bool pressed)
    {
        try
        {
            if (element is FrameworkElement { IsLoaded: false }) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var targetScale = pressed ? new Vector3(0.976f, 0.976f, 1f) : Vector3.One;
            if (!Enabled)
            {
                visual.StopAnimation("Scale");
                visual.Scale = Vector3.One;
                return;
            }
            if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
            }
            using var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
            anim.InsertExpressionKeyFrame(0, "this.StartingValue");
            anim.InsertKeyFrame(1, targetScale, Ease(visual.Compositor));
            anim.Duration = TimeSpan.FromMilliseconds(pressed ? MotionProfile.Feedback : MotionProfile.State);
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Scale", anim);
        }
        catch { }
    }

    public static void Suppress(bool value)
    {
        var (suppressedChanged, effectiveChanged, effective) = Coordinator.SetExplicitSuppress(value);
        if (suppressedChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("explicit-suppress", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled, $"value={value}");
            NotifyPreferenceTransition(effective);
        }
    }

    internal static void SetWindowVisibility(object window, bool visible)
    {
        var (suppressedChanged, effectiveChanged, effective) = Coordinator.SetWindowVisibility(window, visible);
        if (visible)
        {
            RefreshSystemPreference("window-visible");
        }
        if (suppressedChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("window-visibility", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled, $"visible={visible}:count={Coordinator.VisibleWindowCount}");
            NotifyPreferenceTransition(effective);
        }
    }

    internal static void RemoveWindow(object window)
    {
        var (suppressedChanged, effectiveChanged, effective) = Coordinator.RemoveWindow(window);
        if (suppressedChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("window-removed", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled, $"count={Coordinator.VisibleWindowCount}");
            NotifyPreferenceTransition(effective);
        }
    }

    internal static void SetWindowDragging(object window, bool dragging)
    {
        if (window is null) return;
        Coordinator.SetWindowDragging(window, dragging);
    }

    internal static bool IsWindowDragging(object window) =>
        window is not null && Coordinator.IsWindowDragging(window);

    internal static bool IsAnyWindowDragging => Coordinator.IsAnyWindowDragging;

    private static void SettleActive()
    {
        Target[] targets;
        lock (Gate)
        {
            targets = Active.Select(w => w.TryGetTarget(out var t) ? t : null).OfType<Target>().ToArray();
            Active.Clear();
        }
        foreach (var target in targets)
        {
            try
            {
                if (target.Element.DispatcherQueue.HasThreadAccess) target.Settle();
                else target.Element.DispatcherQueue.TryEnqueue(target.Settle);
            }
            catch { }
        }
        ColorTarget[] colors;
        lock (Gate)
        {
            colors = ActiveColors.Select(w => w.TryGetTarget(out var c) ? c : null).OfType<ColorTarget>().ToArray();
            ActiveColors.Clear();
        }
        foreach (var color in colors)
        {
            try
            {
                if (color.Brush.DispatcherQueue.HasThreadAccess) color.Settle();
                else color.Brush.DispatcherQueue.TryEnqueue(color.Settle);
            }
            catch { }
        }
        AuxTarget[] auxTargets;
        lock (Gate)
        {
            auxTargets = ActiveAuxTargets.Select(w => w.TryGetTarget(out var a) ? a : null).OfType<AuxTarget>().ToArray();
            ActiveAuxTargets.Clear();
        }
        foreach (var aux in auxTargets)
        {
            try
            {
                if (aux.Element.DispatcherQueue.HasThreadAccess) aux.Settle();
                else aux.Element.DispatcherQueue.TryEnqueue(aux.Settle);
            }
            catch { }
        }
    }

    public static void Shutdown()
    {
        WindowMaterialTrace.MarkMotion("shutdown", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled);
        Coordinator.Reset(suppressed: true);
        SettleActive();
        lock (SettingsSync)
        {
            if (_settings is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                try { _settings.AnimationsEnabledChanged -= SettingsChanged; } catch { }
            }
        }
    }

    private static void PruneActiveLocked() =>
        Active.RemoveAll(w => !w.TryGetTarget(out var t) || !t.IsAnimating);

    private static void PruneActiveColorsLocked() =>
        ActiveColors.RemoveAll(w => !w.TryGetTarget(out var c) || !c.IsAnimating);

    private static void PruneActiveAuxLocked() =>
        ActiveAuxTargets.RemoveAll(w => !w.TryGetTarget(out var a) || !a.IsAnimating);

    private static Target Get(UIElement element) => Targets.GetValue(element, e => new Target(e));
    internal static void Settle(UIElement element) { if (Targets.TryGetValue(element, out var target)) target.Settle(); }

    public static void Arrive(UIElement? element, int duration = MotionProfile.Page, float y = MotionProfile.EntryDistance, float x = 0, float initialOpacity = 0, int delay = 0)
    {
        if (element is null || element.Visibility != Visibility.Visible) return;
        try { Get(element).Fade(true, duration, new Vector3(x, y, 0), arrival: true, initialOpacity, delay); }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("arrive-fallback", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
            if (Targets.TryGetValue(element, out var target)) target.Settle();
            element.Opacity = 1;
        }
    }

    public static void SetVisible(UIElement? element, bool visible, int duration = MotionProfile.Transient, float y = 0, Action? completed = null)
    {
        if (element is null) return;
        try { Get(element).Fade(visible, duration, new Vector3(0, y, 0), arrival: false, completed: completed); }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("setvisible-fallback", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
            if (Targets.TryGetValue(element, out var target)) target.Settle();
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            element.Opacity = 1;
            completed?.Invoke();
        }
    }

    public static void Move(UIElement element, Vector3 target, bool animate)
        => Get(element).Move(target, animate);

    internal static async Task ResizeHeightAsync(Window window, int width, int from, int to, bool animate, CancellationToken cancel)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var last = from;
        try
        {
            while (animate && Enabled && window.AppWindow is { IsVisible: true } visibleAppWindow)
            {
                cancel.ThrowIfCancellationRequested();
                var progress = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / 240);
                var eased = 1 - Math.Pow(1 - progress, 3);
                var height = (int)Math.Round(from + (to - from) * eased);
                if (height != last) { visibleAppWindow.Resize(new Windows.Graphics.SizeInt32(width, height)); last = height; }
                if (progress >= 1) return;
                await Task.Delay(16, cancel);
            }
            cancel.ThrowIfCancellationRequested();
            if (window.AppWindow is { } finalAppWindow)
            {
                finalAppWindow.Resize(new Windows.Graphics.SizeInt32(width, to));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 窗口关闭销毁阶段忽略 AppWindow 释放竞态 */ }
    }

    internal static void PrepareArrival(UIElement element, float opacity, float y, float x = 0)
    {
        if (Enabled) Get(element).Prepare(opacity, new Vector3(x, y, 0));
    }

    private const float EaseOutX1 = .16f, EaseOutX2 = .30f;
    internal static CompositionEasingFunction Ease(Compositor compositor) =>
        compositor.CreateCubicBezierEasingFunction(new(EaseOutX1, 1f), new(EaseOutX2, 1f));

    internal static ScalarKeyFrameAnimation ScalarTransition(Visual visual, float to, int duration)
    {
        var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, to, Ease(visual.Compositor));
        animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration));
        animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        return animation;
    }

    public static void AnimateColor(SolidColorBrush brush, Color color, bool animate = true, int duration = MotionProfile.BackdropSurface)
        => ColorTargets.GetValue(brush, b => new ColorTarget(b)).Set(color, animate, duration);

    private const int WorkspaceFusionDuration = 220;
    private static readonly Point WorkspaceFusionControlPoint1 = new(0.2, 0);
    private static readonly Point WorkspaceFusionControlPoint2 = new(0, 1);

    /// <summary>
    /// Changes only a workspace brush, sharing the normal color-animation owner
    /// so a material/theme update can interrupt it without competing timelines.
    /// </summary>
    internal static void AnimateWorkspaceColor(SolidColorBrush brush, Color color, bool animate = true)
        => ColorTargets.GetValue(brush, b => new ColorTarget(b)).Set(
            color, animate, WorkspaceFusionDuration, WorkspaceFusionControlPoint1, WorkspaceFusionControlPoint2);

    private sealed class ColorTarget(SolidColorBrush brush)
    {
        internal bool IsAnimating => _storyboard is not null && !IsTimedOut();
        public SolidColorBrush Brush { get; } = brush;
        private Storyboard? _storyboard;
        private EventHandler<object>? _completion;
        private Color _destination;
        private long _startedTickMs;
        private int _budgetMs;

        private bool IsTimedOut()
        {
            if (_storyboard is null) return false;
            return unchecked(Environment.TickCount64 - _startedTickMs) > (_budgetMs * 3L + 500L);
        }

        public void Set(Color color, bool animate, int duration, Point? controlPoint1 = null, Point? controlPoint2 = null)
        {
            if (IsTimedOut()) Settle();
            if (_storyboard is not null && _destination == color && animate && Enabled)
            {
                return;
            }
            Color current;
            try
            {
                current = Brush.Color;
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("color-read-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                return;
            }
            Stop();
            _destination = color;
            if (!animate || !Enabled || current == color)
            {
                try { Brush.Color = color; }
                catch (Exception ex) { WindowMaterialTrace.MarkMotion("color-sealed-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message); }
                return;
            }
            try { Brush.Color = current; }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("color-sealed-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                return;
            }
            var boundedDuration = MotionProfile.Bounded(duration);
            var animation = new ColorAnimationUsingKeyFrames
            {
                Duration = new Duration(TimeSpan.FromMilliseconds(boundedDuration)),
                EnableDependentAnimation = false
            };
            animation.KeyFrames.Add(new DiscreteColorKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = current });
            animation.KeyFrames.Add(new SplineColorKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(boundedDuration)), Value = color,
                KeySpline = new KeySpline
                {
                    ControlPoint1 = controlPoint1 ?? new Point(EaseOutX1, 1),
                    ControlPoint2 = controlPoint2 ?? new Point(EaseOutX2, 1)
                }
            });
            Storyboard.SetTarget(animation, Brush);
            Storyboard.SetTargetProperty(animation, "Color");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            _completion = (_, _) => { if (ReferenceEquals(_storyboard, storyboard)) Settle(); };
            _storyboard = storyboard;
            _startedTickMs = Environment.TickCount64;
            _budgetMs = boundedDuration;
            storyboard.Completed += _completion;
            lock (Gate)
            {
                ActiveColors.RemoveAll(w => !w.TryGetTarget(out var c) || !c.IsAnimating || ReferenceEquals(c, this));
                ActiveColors.Add(new(this));
            }
            try
            {
                storyboard.Begin();
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("color-begin-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                Stop();
                Brush.Color = color;
            }
        }

        private void Stop()
        {
            var storyboard = _storyboard; var completion = _completion;
            _storyboard = null; _completion = null;
            if (storyboard is null) return;
            if (completion is not null) storyboard.Completed -= completion;
            try { storyboard.Stop(); } catch { }
        }
        public void Settle()
        {
            Stop();
            try { Brush.Color = _destination; }
            catch { }
        }
    }

    public static readonly DependencyProperty ExpandedProperty = DependencyProperty.RegisterAttached(
        "Expanded", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not UIElement element) return;
            if (element is FrameworkElement { XamlRoot: null } fe)
            {
                fe.Visibility = (bool)e.NewValue ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            SetVisible(element, (bool)e.NewValue, MotionProfile.Panel, 4);
        }));
    public static bool GetExpanded(DependencyObject element) => (bool)element.GetValue(ExpandedProperty);
    public static void SetExpanded(DependencyObject element, bool value) => element.SetValue(ExpandedProperty, value);

    /// <summary>声明式显隐过渡绑定（替代生硬 BoolToVis，初始未挂树时直接到位）。</summary>
    public static readonly DependencyProperty RevealProperty = DependencyProperty.RegisterAttached(
        "Reveal", typeof(bool), typeof(Motion), new PropertyMetadata(true, (d, e) =>
        {
            if (d is not UIElement element) return;
            var visible = (bool)e.NewValue;
            if (element is FrameworkElement { XamlRoot: null } fe)
            {
                fe.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            SetVisible(element, visible, MotionProfile.Transient, 4);
        }));
    public static bool GetReveal(DependencyObject element) => (bool)element.GetValue(RevealProperty);
    public static void SetReveal(DependencyObject element, bool value) => element.SetValue(RevealProperty, value);

    /// <summary>反转显隐过渡绑定（true 时柔和收起，false 时柔和显示）。</summary>
    public static readonly DependencyProperty HideWhenProperty = DependencyProperty.RegisterAttached(
        "HideWhen", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not UIElement element) return;
            var visible = !(bool)e.NewValue;
            if (element is FrameworkElement { XamlRoot: null } fe)
            {
                fe.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            SetVisible(element, visible, MotionProfile.Transient, 4);
        }));
    public static bool GetHideWhen(DependencyObject element) => (bool)element.GetValue(HideWhenProperty);
    public static void SetHideWhen(DependencyObject element, bool value) => element.SetValue(HideWhenProperty, value);

    private static readonly ConditionalWeakTable<ComboBox, ComboBoxMotionState> ComboBoxStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, PopupSurfaceMotionState> PopupSurfaceStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, ToolTipMotionState> ToolTipStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, AuxTarget> ChevronAuxTargets = new();
    private static readonly ConditionalWeakTable<ProgressBar, SmoothProgressState> SmoothProgressStates = new();
    private static readonly ConditionalWeakTable<InfoBar, InfoBarMotionState> InfoBarStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, AuxTarget> IconAuxTargets = new();
    private static readonly ConditionalWeakTable<ItemsRepeater, RepeaterMotionState> RepeaterStates = new();

    /// <summary>下拉框展开/收起统一微交互：方向感知弹出动效 + 下拉箭头平滑旋转。</summary>
    public static readonly DependencyProperty ComboBoxMotionProperty = DependencyProperty.RegisterAttached(
        "ComboBoxMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not ComboBox combo) return;
            if (e?.NewValue is true) ComboBoxStates.GetValue(combo, c => new ComboBoxMotionState(c)).Attach();
            else if (ComboBoxStates.TryGetValue(combo, out var state)) state?.Detach();
        }));
    public static bool GetComboBoxMotion(DependencyObject element) => (bool)element.GetValue(ComboBoxMotionProperty);
    public static void SetComboBoxMotion(DependencyObject element, bool value) => element.SetValue(ComboBoxMotionProperty, value);

    /// <summary>MenuFlyoutPresenter / FlyoutPresenter 弹出表面统一方向感知入场。</summary>
    public static readonly DependencyProperty PopupSurfaceMotionProperty = DependencyProperty.RegisterAttached(
        "PopupSurfaceMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not FrameworkElement surface) return;
            if (e?.NewValue is true) PopupSurfaceStates.GetValue(surface, s => new PopupSurfaceMotionState(s)).Attach();
            else if (PopupSurfaceStates.TryGetValue(surface, out var state)) state?.Detach();
        }));
    public static bool GetPopupSurfaceMotion(DependencyObject element) => (bool)element.GetValue(PopupSurfaceMotionProperty);
    public static void SetPopupSurfaceMotion(DependencyObject element, bool value) => element.SetValue(PopupSurfaceMotionProperty, value);

    /// <summary>ToolTip 轻量化渐显与微位移。</summary>
    public static readonly DependencyProperty ToolTipMotionProperty = DependencyProperty.RegisterAttached(
        "ToolTipMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not FrameworkElement root) return;
            if (e?.NewValue is true) ToolTipStates.GetValue(root, r => new ToolTipMotionState(r)).Attach();
            else if (ToolTipStates.TryGetValue(root, out var state)) state?.Detach();
        }));
    public static bool GetToolTipMotion(DependencyObject element) => (bool)element.GetValue(ToolTipMotionProperty);
    public static void SetToolTipMotion(DependencyObject element, bool value) => element.SetValue(ToolTipMotionProperty, value);

    /// <summary>折叠箭头平滑旋转（0° ↔ 180°）。</summary>
    public static readonly DependencyProperty ChevronExpandedProperty = DependencyProperty.RegisterAttached(
        "ChevronExpanded", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is FrameworkElement el) UpdateChevronRotation(el, e?.NewValue is true);
        }));
    public static bool GetChevronExpanded(DependencyObject element) => (bool)element.GetValue(ChevronExpandedProperty);
    public static void SetChevronExpanded(DependencyObject element, bool value) => element.SetValue(ChevronExpandedProperty, value);

    /// <summary>ProgressBar 确定进度前向合成缩放平滑过渡（重置/回退/完成直接到位不拖尾）。</summary>
    public static readonly DependencyProperty SmoothProgressProperty = DependencyProperty.RegisterAttached(
        "SmoothProgress", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not ProgressBar bar) return;
            if (e?.NewValue is true) SmoothProgressStates.GetValue(bar, b => new SmoothProgressState(b)).Attach();
            else if (SmoothProgressStates.TryGetValue(bar, out var state)) state?.Detach();
        }));
    public static bool GetSmoothProgress(DependencyObject element) => (bool)element.GetValue(SmoothProgressProperty);
    public static void SetSmoothProgress(DependencyObject element, bool value) => element.SetValue(SmoothProgressProperty, value);

    /// <summary>局部 InfoBar 打开时补充轻量柔和入场（外部已自管可见性动效的容器会自动跳过）。</summary>
    public static readonly DependencyProperty InfoBarMotionProperty = DependencyProperty.RegisterAttached(
        "InfoBarMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not InfoBar bar) return;
            if (e?.NewValue is true) InfoBarStates.GetValue(bar, b => new InfoBarMotionState(b)).Attach();
            else if (InfoBarStates.TryGetValue(bar, out var state)) state?.Detach();
        }));
    public static bool GetInfoBarMotion(DependencyObject element) => (bool)element.GetValue(InfoBarMotionProperty);
    public static void SetInfoBarMotion(DependencyObject element, bool value) => element.SetValue(InfoBarMotionProperty, value);

    public static readonly DependencyProperty SuppressAutoMotionProperty = DependencyProperty.RegisterAttached(
        "SuppressAutoMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false));
    public static bool GetSuppressAutoMotion(DependencyObject element) => (bool)element.GetValue(SuppressAutoMotionProperty);
    public static void SetSuppressAutoMotion(DependencyObject element, bool value) => element.SetValue(SuppressAutoMotionProperty, value);

    /// <summary>状态图标微切换反馈（仅在已加载且键值实际变化后触发）。</summary>
    public static readonly DependencyProperty IconStateProperty = DependencyProperty.RegisterAttached(
        "IconState", typeof(string), typeof(Motion), new PropertyMetadata(null, (d, e) =>
        {
            if (d is FrameworkElement el) HandleIconStateChanged(el, e?.OldValue as string, e?.NewValue as string);
        }));
    public static string? GetIconState(DependencyObject element) => (string?)element.GetValue(IconStateProperty);
    public static void SetIconState(DependencyObject element, string? value) => element.SetValue(IconStateProperty, value);

    /// <summary>虚拟化 ItemsRepeater 安全条目新增入场（滚动复用与批量重载自动静默，仅真实单/小批新增播一次）。</summary>
    public static readonly DependencyProperty ItemsMotionProperty = DependencyProperty.RegisterAttached(
        "ItemsMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not ItemsRepeater repeater) return;
            if (e?.NewValue is true) RepeaterStates.GetValue(repeater, r => new RepeaterMotionState(r)).Attach();
            else if (RepeaterStates.TryGetValue(repeater, out var state)) state?.Detach();
        }));
    public static bool GetItemsMotion(DependencyObject element) => (bool)element.GetValue(ItemsMotionProperty);
    public static void SetItemsMotion(DependencyObject element, bool value) => element.SetValue(ItemsMotionProperty, value);

    private static void RegisterTargetActive(Target target)
    {
        lock (Gate)
        {
            if (++_targetAddsSincePrune >= 16)
            {
                _targetAddsSincePrune = 0;
                Active.RemoveAll(w => !w.TryGetTarget(out var t) || !t.IsAnimating || ReferenceEquals(t, target));
            }
            Active.Add(new(target));
        }
    }

    private static void RegisterAuxActive(AuxTarget aux)
    {
        lock (Gate)
        {
            if (++_auxAddsSincePrune >= 16)
            {
                _auxAddsSincePrune = 0;
                ActiveAuxTargets.RemoveAll(w => !w.TryGetTarget(out var a) || !a.IsAnimating || ReferenceEquals(a, aux));
            }
            ActiveAuxTargets.Add(new(aux));
        }
    }

    private static void ApplyCenterOrigin(UIElement element, Visual visual, float normalizedX, float normalizedY)
    {
        if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            visual.CenterPoint = new Vector3((float)(fe.ActualWidth * normalizedX), (float)(fe.ActualHeight * normalizedY), 0f);
        }
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
    {
        if (root is FrameworkElement self && string.Equals(self.Name, name, StringComparison.Ordinal)) return self;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindDescendantByName(VisualTreeHelper.GetChild(root, i), name) is { } child) return child;
        }
        if (root is Microsoft.UI.Xaml.Controls.Primitives.Popup { Child: { } popupChild })
        {
            if (FindDescendantByName(popupChild, name) is { } found) return found;
        }
        return null;
    }

    private static bool ComputeOpensAboveTarget(FrameworkElement surface, FrameworkElement? trigger)
    {
        if (trigger is null || !trigger.IsLoaded || !surface.IsLoaded) return false;
        try
        {
            var surfacePt = surface.TransformToVisual(null).TransformPoint(new Point(0, 0));
            var triggerPt = trigger.TransformToVisual(null).TransformPoint(new Point(0, 0));
            return surfacePt.Y < triggerPt.Y + trigger.ActualHeight * 0.25;
        }
        catch
        {
            return false;
        }
    }

    private static void UpdateChevronRotation(FrameworkElement el, bool expanded)
    {
        var aux = ChevronAuxTargets.GetValue(el, element => new AuxTarget(element, v =>
        {
            v.StopAnimation("RotationAngleInDegrees");
            v.RotationAngleInDegrees = GetChevronExpanded(element) ? 180f : 0f;
        }));
        var targetAngle = expanded ? 180f : 0f;
        try
        {
            var visual = aux.Visual;
            if (!el.IsLoaded || el.ActualWidth < 1 || el.ActualHeight < 1 || !Enabled)
            {
                aux.Cancel();
                ApplyCenterOrigin(el, visual, 0.5f, 0.5f);
                visual.StopAnimation("RotationAngleInDegrees");
                visual.RotationAngleInDegrees = targetAngle;
                return;
            }
            ApplyCenterOrigin(el, visual, 0.5f, 0.5f);
            aux.Start(MotionProfile.Micro, (v, compositor) =>
            {
                using var anim = ScalarTransition(v, targetAngle, MotionProfile.Micro);
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("RotationAngleInDegrees", anim);
            });
        }
        catch { }
    }

    private static void HandleIconStateChanged(FrameworkElement el, string? oldKey, string? newKey)
    {
        if (oldKey is null || string.Equals(oldKey, newKey, StringComparison.Ordinal)) return;
        var aux = IconAuxTargets.GetValue(el, element => new AuxTarget(element, v =>
        {
            v.StopAnimation("Scale");
            v.StopAnimation("Opacity");
            v.Scale = Vector3.One;
            v.Opacity = 1f;
        }));
        if (!el.IsLoaded || el.ActualWidth < 1 || el.ActualHeight < 1 || !Enabled)
        {
            aux.Settle();
            return;
        }
        try
        {
            aux.Start(MotionProfile.Micro, (v, compositor) =>
            {
                ApplyCenterOrigin(el, v, 0.5f, 0.5f);
                v.Scale = new Vector3(0.84f, 0.84f, 1f);
                v.Opacity = 0.45f;

                using var scale = compositor.CreateVector3KeyFrameAnimation();
                scale.InsertExpressionKeyFrame(0, "this.StartingValue");
                scale.InsertKeyFrame(1, Vector3.One, Ease(compositor));
                scale.Duration = TimeSpan.FromMilliseconds(MotionProfile.Micro);
                scale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", scale);

                using var opacity = ScalarTransition(v, 1f, MotionProfile.Micro);
                opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", opacity);
            });
        }
        catch { aux.Settle(); }
    }

    private sealed class AuxTarget
    {
        public readonly UIElement Element;
        public readonly Visual Visual;
        private readonly Action<Visual> _onSettle;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private long _startedMs;
        private int _budgetMs;
        private int _gen;

        public bool IsAnimating => _batch is not null && unchecked(Environment.TickCount64 - _startedMs) <= Math.Max(600L, _budgetMs * 3L + 400L);

        public AuxTarget(UIElement element, Action<Visual> onSettle)
        {
            Element = element;
            _onSettle = onSettle;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual = ElementCompositionPreview.GetElementVisual(element);
            if (element is FrameworkElement fe) fe.Unloaded += (_, _) => Settle();
        }

        public void Cancel()
        {
            _gen++;
            var batch = _batch; var completion = _completion;
            _batch = null; _completion = null;
            if (batch is null) return;
            try { if (completion is not null) batch.Completed -= completion; batch.Dispose(); }
            catch { }
        }

        public void Start(int durationMs, Action<Visual, Compositor> configure)
        {
            Cancel();
            var gen = _gen;
            var batch = Visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            _startedMs = Environment.TickCount64;
            _budgetMs = MotionProfile.Bounded(durationMs);
            _completion = (_, _) => { if (gen == _gen && ReferenceEquals(_batch, batch)) Settle(); };
            batch.Completed += _completion;
            RegisterAuxActive(this);
            try
            {
                configure(Visual, Visual.Compositor);
                batch.End();
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("aux-begin-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                Settle();
            }
        }

        public void Settle()
        {
            Cancel();
            try { _onSettle(Visual); }
            catch { }
        }
    }

    private sealed class ComboBoxMotionState(ComboBox combo)
    {
        private bool _attached;
        private int _openGen;
        private FrameworkElement? _popupBorder;
        private AuxTarget? _popupAux;
        private FrameworkElement? _glyph;
        private AuxTarget? _glyphAux;
        private bool _waitingSize;

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            combo.DropDownOpened += OnDropDownOpened;
            combo.DropDownClosed += OnDropDownClosed;
            combo.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            combo.DropDownOpened -= OnDropDownOpened;
            combo.DropDownClosed -= OnDropDownClosed;
            combo.Unloaded -= OnUnloaded;
            DetachPopupSizeWait();
            _popupAux?.Settle();
            _glyphAux?.Settle();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _openGen++;
            DetachPopupSizeWait();
            _popupAux?.Settle();
            _glyphAux?.Settle();
        }

        private void DetachPopupSizeWait()
        {
            if (_waitingSize && _popupBorder is not null)
            {
                _popupBorder.SizeChanged -= OnPopupBorderSizeChanged;
            }
            _waitingSize = false;
        }

        private void EnsureParts()
        {
            _glyph ??= FindDescendantByName(combo, "DropDownGlyph");
            if (_glyph is not null && _glyphAux is null)
            {
                _glyphAux = new AuxTarget(_glyph, v =>
                {
                    v.StopAnimation("RotationAngleInDegrees");
                    v.RotationAngleInDegrees = combo.IsDropDownOpen ? 180f : 0f;
                });
            }
            _popupBorder ??= FindDescendantByName(combo, "PopupBorder");
            if (_popupBorder is not null && _popupAux is null)
            {
                _popupAux = new AuxTarget(_popupBorder, v =>
                {
                    v.StopAnimation("Opacity");
                    v.StopAnimation("Translation");
                    v.StopAnimation("Scale");
                    v.Opacity = 1f;
                    v.Properties.InsertVector3("Translation", Vector3.Zero);
                    v.Scale = Vector3.One;
                });
            }
        }

        private void OnDropDownOpened(object? sender, object e)
        {
            if (!combo.IsDropDownOpen) return;
            var gen = ++_openGen;
            DetachPopupSizeWait();
            EnsureParts();
            AnimateGlyph(open: true);

            if (_popupBorder is null || _popupAux is null) return;
            if (!Enabled) { _popupAux.Settle(); return; }

            if (_popupBorder.ActualHeight < 1 || _popupBorder.ActualWidth < 1)
            {
                _popupAux.Visual.Opacity = 0f;
                _waitingSize = true;
                _popupBorder.SizeChanged += OnPopupBorderSizeChanged;
                return;
            }
            PlayPopupOpen(gen);
        }

        private void OnPopupBorderSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_waitingSize || !combo.IsDropDownOpen) return;
            if (e.NewSize.Height < 1 || e.NewSize.Width < 1) return;
            DetachPopupSizeWait();
            PlayPopupOpen(_openGen);
        }

        private void PlayPopupOpen(int gen)
        {
            if (gen != _openGen || _popupBorder is null || _popupAux is null) return;
            if (!Enabled || !combo.IsDropDownOpen) { _popupAux.Settle(); return; }

            var opensUp = ComputeOpensAboveTarget(_popupBorder, combo);
            var startY = opensUp ? MotionProfile.EntryDistance : -MotionProfile.EntryDistance;
            var anchorY = opensUp ? 1f : 0f;

            _popupAux.Start(MotionProfile.DropdownOpen, (v, compositor) =>
            {
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", new Vector3(0f, startY, 0f));
                ApplyCenterOrigin(_popupBorder, v, 0.5f, anchorY);
                v.Scale = new Vector3(0.985f, 0.96f, 1f);

                using var op = ScalarTransition(v, 1f, MotionProfile.DropdownOpen);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0, "this.StartingValue");
                tr.InsertKeyFrame(1, Vector3.Zero, Ease(compositor));
                tr.Duration = TimeSpan.FromMilliseconds(MotionProfile.DropdownOpen);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0, "this.StartingValue");
                sc.InsertKeyFrame(1, Vector3.One, Ease(compositor));
                sc.Duration = TimeSpan.FromMilliseconds(MotionProfile.DropdownOpen);
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);
            });
        }

        private void OnDropDownClosed(object? sender, object e)
        {
            _openGen++;
            DetachPopupSizeWait();
            EnsureParts();
            _popupAux?.Settle();
            AnimateGlyph(open: false);
        }

        private void AnimateGlyph(bool open)
        {
            if (_glyph is null || _glyphAux is null) return;
            var targetAngle = open ? 180f : 0f;
            var duration = open ? MotionProfile.DropdownOpen : MotionProfile.DropdownClose;
            try
            {
                if (!Enabled || !_glyph.IsLoaded || _glyph.ActualWidth < 1 || _glyph.ActualHeight < 1)
                {
                    _glyphAux.Cancel();
                    ApplyCenterOrigin(_glyph, _glyphAux.Visual, 0.5f, 0.5f);
                    _glyphAux.Visual.StopAnimation("RotationAngleInDegrees");
                    _glyphAux.Visual.RotationAngleInDegrees = targetAngle;
                    return;
                }
                ApplyCenterOrigin(_glyph, _glyphAux.Visual, 0.5f, 0.5f);
                _glyphAux.Start(duration, (v, _) =>
                {
                    using var anim = ScalarTransition(v, targetAngle, duration);
                    anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("RotationAngleInDegrees", anim);
                });
            }
            catch { }
        }
    }

    private sealed class PopupSurfaceMotionState(FrameworkElement surface)
    {
        private bool _attached;
        private bool _waitingSize;
        private int _openGen;
        private readonly AuxTarget _aux = new(surface, v =>
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.StopAnimation("Scale");
            v.Opacity = 1f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            v.Scale = Vector3.One;
        });

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            surface.Loaded += OnLoaded;
            surface.Unloaded += OnUnloaded;
            if (surface.IsLoaded) PlayOrDefer();
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            surface.Loaded -= OnLoaded;
            surface.Unloaded -= OnUnloaded;
            StopSizeWait();
            _aux.Settle();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => PlayOrDefer();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _openGen++;
            StopSizeWait();
            _aux.Settle();
        }

        private void StopSizeWait()
        {
            if (_waitingSize)
            {
                surface.SizeChanged -= OnSizeChanged;
                _waitingSize = false;
            }
        }

        private void PlayOrDefer()
        {
            var gen = ++_openGen;
            StopSizeWait();
            if (!Enabled) { _aux.Settle(); return; }
            if (surface.ActualHeight < 1 || surface.ActualWidth < 1)
            {
                _aux.Visual.Opacity = 0f;
                _waitingSize = true;
                surface.SizeChanged += OnSizeChanged;
                return;
            }
            PlayOpen(gen);
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_waitingSize || !surface.IsLoaded) return;
            if (e.NewSize.Height < 1 || e.NewSize.Width < 1) return;
            StopSizeWait();
            PlayOpen(_openGen);
        }

        private void PlayOpen(int gen)
        {
            if (gen != _openGen || !surface.IsLoaded || !Enabled) { _aux.Settle(); return; }
            var popup = surface.Parent as Microsoft.UI.Xaml.Controls.Primitives.Popup;
            var trigger = popup?.PlacementTarget as FrameworkElement;
            var opensUp = ComputeOpensAboveTarget(surface, trigger);
            var startY = opensUp ? MotionProfile.EntryDistance : -MotionProfile.EntryDistance;
            var anchorY = opensUp ? 1f : 0f;

            _aux.Start(MotionProfile.DropdownOpen, (v, compositor) =>
            {
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", new Vector3(0f, startY, 0f));
                ApplyCenterOrigin(surface, v, 0.5f, anchorY);
                v.Scale = new Vector3(0.985f, 0.965f, 1f);

                using var op = ScalarTransition(v, 1f, MotionProfile.DropdownOpen);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0, "this.StartingValue");
                tr.InsertKeyFrame(1, Vector3.Zero, Ease(compositor));
                tr.Duration = TimeSpan.FromMilliseconds(MotionProfile.DropdownOpen);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0, "this.StartingValue");
                sc.InsertKeyFrame(1, Vector3.One, Ease(compositor));
                sc.Duration = TimeSpan.FromMilliseconds(MotionProfile.DropdownOpen);
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);
            });
        }
    }

    private sealed class ToolTipMotionState(FrameworkElement root)
    {
        private bool _attached;
        private readonly AuxTarget _aux = new(root, v =>
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = 1f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
        });

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            root.Loaded += OnLoaded;
            root.Unloaded += OnUnloaded;
            if (root.IsLoaded) PlayIn();
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            root.Loaded -= OnLoaded;
            root.Unloaded -= OnUnloaded;
            _aux.Settle();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => PlayIn();
        private void OnUnloaded(object sender, RoutedEventArgs e) => _aux.Settle();

        private void PlayIn()
        {
            if (!Enabled || !root.IsLoaded) { _aux.Settle(); return; }
            _aux.Start(MotionProfile.TooltipIn, (v, compositor) =>
            {
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", new Vector3(0f, 3f, 0f));

                using var op = ScalarTransition(v, 1f, MotionProfile.TooltipIn);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0, "this.StartingValue");
                tr.InsertKeyFrame(1, Vector3.Zero, Ease(compositor));
                tr.Duration = TimeSpan.FromMilliseconds(MotionProfile.TooltipIn);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);
            });
        }
    }

    private sealed class SmoothProgressState(ProgressBar bar)
    {
        private bool _attached;
        private double _lastValue = bar.Value;
        private object? _lastDataContext;
        private Visual? _indicatorVisual;
        private long _lastAnimTickMs;

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _lastValue = bar.Value;
            _lastDataContext = bar.DataContext;
            bar.ValueChanged += OnValueChanged;
            bar.DataContextChanged += OnDataContextChanged;
            bar.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            bar.ValueChanged -= OnValueChanged;
            bar.DataContextChanged -= OnDataContextChanged;
            bar.Unloaded -= OnUnloaded;
            ResetImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _lastValue = bar.Value;
            ResetImmediate();
        }

        private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            if (!ReferenceEquals(_lastDataContext, args.NewValue))
            {
                _lastDataContext = args.NewValue;
                _lastValue = bar.Value;
                ResetImmediate();
            }
        }

        private void EnsureIndicator()
        {
            if (_indicatorVisual is not null) return;
            if (FindDescendantByName(bar, "DeterminateProgressBarIndicator") is { } indicator)
            {
                _indicatorVisual = ElementCompositionPreview.GetElementVisual(indicator);
            }
        }

        private void ResetImmediate()
        {
            if (_indicatorVisual is null) return;
            try
            {
                _indicatorVisual.StopAnimation("Scale");
                _indicatorVisual.Scale = Vector3.One;
            }
            catch { }
        }

        private void OnValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            var prev = _lastValue;
            var next = e.NewValue;
            _lastValue = next;

            EnsureIndicator();
            if (_indicatorVisual is null) return;

            var max = bar.Maximum;
            var min = bar.Minimum;
            // 重置、回退、清零、满值完成、异常暂停态、隐藏或未就绪时直接到位不拖尾
            if (!Enabled || !bar.IsLoaded || bar.Visibility != Visibility.Visible || bar.IsIndeterminate || bar.ShowError || bar.ShowPaused
                || next <= min || prev <= min || next <= prev || next >= max - 0.01)
            {
                ResetImmediate();
                return;
            }

            if (next - prev < 0.8) return;
            var now = Environment.TickCount64;
            if (unchecked(now - _lastAnimTickMs) < 65) return;
            _lastAnimTickMs = now;

            var span = next - min;
            if (span <= 0.0001) { ResetImmediate(); return; }
            var ratio = (float)Math.Clamp((prev - min) / span, 0.15, 0.995);

            try
            {
                var v = _indicatorVisual;
                v.StopAnimation("Scale");
                v.CenterPoint = Vector3.Zero;
                v.Scale = new Vector3(ratio, 1f, 1f);
                using var anim = v.Compositor.CreateVector3KeyFrameAnimation();
                anim.InsertExpressionKeyFrame(0, "this.StartingValue");
                anim.InsertKeyFrame(1, Vector3.One, Ease(v.Compositor));
                anim.Duration = TimeSpan.FromMilliseconds(MotionProfile.State);
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", anim);
            }
            catch { ResetImmediate(); }
        }
    }

    private sealed class InfoBarMotionState(InfoBar bar)
    {
        private bool _attached;
        private long _isOpenToken;
        private FrameworkElement? _contentRoot;

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _isOpenToken = bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, OnIsOpenChanged);
            bar.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            bar.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, _isOpenToken);
            bar.Unloaded -= OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_contentRoot is not null) Settle(_contentRoot);
        }

        private void OnIsOpenChanged(DependencyObject sender, DependencyProperty dp)
        {
            if (GetSuppressAutoMotion(bar) || !bar.IsOpen || !bar.IsLoaded || !Enabled) return;
            _contentRoot ??= FindDescendantByName(bar, "ContentRoot");
            if (_contentRoot is not null)
            {
                Arrive(_contentRoot, MotionProfile.Transient, y: 4, initialOpacity: 0.25f);
            }
        }
    }

    private sealed class RepeaterMotionState(ItemsRepeater repeater)
    {
        private bool _attached;
        private long _sourceToken;
        private System.Collections.Specialized.INotifyCollectionChanged? _observable;
        private readonly Dictionary<object, long> _pendingAdded = new(ReferenceEqualityComparer.Instance);

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            repeater.ElementPrepared += OnElementPrepared;
            repeater.ElementClearing += OnElementClearing;
            repeater.Loaded += OnLoaded;
            repeater.Unloaded += OnUnloaded;
            _sourceToken = repeater.RegisterPropertyChangedCallback(ItemsRepeater.ItemsSourceProperty, OnItemsSourceChanged);
            BindSource(repeater.ItemsSource);
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            repeater.ElementPrepared -= OnElementPrepared;
            repeater.ElementClearing -= OnElementClearing;
            repeater.Loaded -= OnLoaded;
            repeater.Unloaded -= OnUnloaded;
            repeater.UnregisterPropertyChangedCallback(ItemsRepeater.ItemsSourceProperty, _sourceToken);
            UnbindSource();
            _pendingAdded.Clear();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => BindSource(repeater.ItemsSource);
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _pendingAdded.Clear();
            UnbindSource();
        }

        private void OnItemsSourceChanged(DependencyObject sender, DependencyProperty dp)
        {
            _pendingAdded.Clear();
            BindSource(repeater.ItemsSource);
        }

        private void BindSource(object? source)
        {
            UnbindSource();
            if (source is System.Collections.Specialized.INotifyCollectionChanged incc)
            {
                _observable = incc;
                incc.CollectionChanged += OnCollectionChanged;
            }
        }

        private void UnbindSource()
        {
            if (_observable is not null)
            {
                _observable.CollectionChanged -= OnCollectionChanged;
                _observable = null;
            }
        }

        private void OnCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (!repeater.IsLoaded || !Enabled) return;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                _pendingAdded.Clear();
                return;
            }
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 and <= 4 })
            {
                var now = Environment.TickCount64;
                if (_pendingAdded.Count > 16) _pendingAdded.Clear();
                foreach (var item in e.NewItems)
                {
                    if (item is not null) _pendingAdded[item] = now;
                }
            }
        }

        private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
        {
            Settle(args.Element);
            if (_pendingAdded.Count == 0 || !sender.IsLoaded || !Enabled) return;
            object? item = null;
            if (sender.ItemsSource is System.Collections.IList list && args.Index >= 0 && args.Index < list.Count)
            {
                item = list[args.Index];
            }
            if (item is null || !_pendingAdded.Remove(item, out var ts)) return;
            if (unchecked(Environment.TickCount64 - ts) <= 500L)
            {
                Arrive(args.Element, MotionProfile.Transient, y: MotionProfile.EntryDistance, initialOpacity: 0.25f);
            }
        }

        private void OnElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
        {
            Settle(args.Element);
        }
    }

    private sealed class Target
    {
        public readonly UIElement Element;
        private readonly Visual _visual;
        private CompositionScopedBatch? _fadeBatch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _fadeCompletion;
        private CompositionScopedBatch? _moveBatch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _moveCompletion;
        private bool _visible;
        private bool _hitTestCaptured;
        private bool _originalHitTest;
        private bool _prepared;
        private bool _hasMoved;
        private Vector3 _moveDestination;
        private Action? _settled;
        private long _fadeStartedMs;
        private int _fadeBudgetMs;
        private long _moveStartedMs;
        private int _moveBudgetMs;
        private int _fadeGen;
        private int _moveGen;

        public bool IsAnimating => IsFadeAnimating || IsMoveAnimating || _prepared;
        private bool IsFadeAnimating => _fadeBatch is not null && unchecked(Environment.TickCount64 - _fadeStartedMs) <= Math.Max(600L, _fadeBudgetMs * 3L + 400L);
        private bool IsMoveAnimating => _moveBatch is not null && unchecked(Environment.TickCount64 - _moveStartedMs) <= Math.Max(600L, _moveBudgetMs * 3L + 400L);

        public Target(UIElement element)
        {
            Element = element;
            _visible = element.Visibility == Visibility.Visible;
            _originalHitTest = element.IsHitTestVisible;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            _visual = ElementCompositionPreview.GetElementVisual(element);
            if (element is FrameworkElement fe) fe.Unloaded += (_, _) => Settle();
        }

        private void CancelFade()
        {
            _fadeGen++;
            _settled = null;
            if (_fadeBatch is null) return;
            var batch = _fadeBatch; var completion = _fadeCompletion; _fadeBatch = null; _fadeCompletion = null;
            try { if (completion is not null) batch.Completed -= completion; batch.Dispose(); }
            catch { }
        }

        private void CancelMove()
        {
            _moveGen++;
            if (_moveBatch is null) return;
            var batch = _moveBatch; var completion = _moveCompletion; _moveBatch = null; _moveCompletion = null;
            try { if (completion is not null) batch.Completed -= completion; batch.Dispose(); }
            catch { }
        }

        private CompositionEasingFunction Ease() => Motion.Ease(_visual.Compositor);
        private ScalarKeyFrameAnimation Scalar(float to, int duration) => ScalarTransition(_visual, to, duration);
        private Vector3KeyFrameAnimation Vector(Vector3 to, int duration)
        {
            var animation = _visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            animation.InsertKeyFrame(1, to, Ease());
            animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration));
            animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            return animation;
        }

        private void BeginFade(int budgetMs, Action start)
        {
            var gen = ++_fadeGen;
            var batch = _visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _fadeBatch = batch;
            _fadeStartedMs = Environment.TickCount64;
            _fadeBudgetMs = MotionProfile.Bounded(budgetMs);
            _fadeCompletion = (_, _) => { if (gen == _fadeGen && ReferenceEquals(_fadeBatch, batch)) SettleFade(); };
            batch.Completed += _fadeCompletion;
            RegisterTargetActive(this);
            try
            {
                start();
                batch.End();
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("target-begin-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                CancelFade();
                SettleFade();
            }
        }

        private void BeginMove(int budgetMs, Action start)
        {
            var gen = ++_moveGen;
            var batch = _visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _moveBatch = batch;
            _moveStartedMs = Environment.TickCount64;
            _moveBudgetMs = MotionProfile.Bounded(budgetMs);
            _moveCompletion = (_, _) => { if (gen == _moveGen && ReferenceEquals(_moveBatch, batch)) SettleMove(); };
            batch.Completed += _moveCompletion;
            RegisterTargetActive(this);
            try
            {
                start();
                batch.End();
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("target-move-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                CancelMove();
                SettleMove();
            }
        }

        public void Fade(bool visible, int duration, Vector3 offset, bool arrival, float initialOpacity = 0, int delay = 0, Action? completed = null)
        {
            if (_fadeBatch is not null && !IsFadeAnimating) CancelFade();
            if (_fadeBatch is not null && _visible == visible)
            {
                if (completed is not null)
                {
                    var previous = _settled;
                    _settled = previous is null ? completed : () => { previous(); completed(); };
                }
                if (!Enabled) SettleFade();
                return;
            }
            var running = _fadeBatch is not null;
            _prepared = false;
            if (!running && !arrival && _visible == visible && (Element.Visibility == Visibility.Visible) == visible && (!visible || _visual.Opacity >= .99f))
            {
                completed?.Invoke();
                return;
            }
            CancelFade();
            _settled = completed;
            _visible = visible;
            if (!_hitTestCaptured)
            {
                _originalHitTest = Element.IsHitTestVisible;
                _hitTestCaptured = true;
            }
            Element.IsHitTestVisible = visible && _originalHitTest;
            if (!Enabled) { SettleFade(); return; }
            if (visible)
            {
                if (!running)
                {
                    _visual.Opacity = Math.Clamp(initialOpacity, 0, 1);
                    if (!_hasMoved) _visual.Properties.InsertVector3("Translation", offset);
                }
                Element.Visibility = Visibility.Visible;
            }
            else if (Element.Visibility != Visibility.Visible)
            {
                SettleFade();
                return;
            }
            var targetTranslation = visible ? (_hasMoved ? _moveDestination : Vector3.Zero) : offset;
            BeginFade(duration + delay, () =>
            {
                using var opacity = Scalar(visible ? 1 : 0, duration);
                opacity.DelayTime = TimeSpan.FromMilliseconds(delay);
                _visual.StartAnimation("Opacity", opacity);
                if (!_hasMoved && (offset != Vector3.Zero || running))
                {
                    using var translation = Vector(visible ? Vector3.Zero : offset, duration);
                    translation.DelayTime = TimeSpan.FromMilliseconds(delay);
                    _visual.StartAnimation("Translation", translation);
                }
            });
        }

        public void Move(Vector3 destination, bool animate)
        {
            if (_moveBatch is not null && !IsMoveAnimating) CancelMove();
            if (_hasMoved && _moveDestination == destination && (animate && Enabled || _moveBatch is null)) return;
            CancelMove();
            _hasMoved = true;
            _moveDestination = destination;
            if (!animate || !Enabled) { SettleMove(); return; }
            BeginMove(MotionProfile.Page, () => _visual.StartAnimation("Translation", Vector(destination, MotionProfile.Page)));
        }

        private void SettleFade()
        {
            var settled = _settled; _settled = null;
            _prepared = false;
            try
            {
                CancelFade();
                _visual.StopAnimation("Opacity");
                _visual.Opacity = _visible ? 1 : 0;
                if (!_hasMoved)
                {
                    _visual.StopAnimation("Translation");
                    _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
            }
            catch { }
            Element.Visibility = _visible ? Visibility.Visible : Visibility.Collapsed;
            if (_hitTestCaptured)
            {
                Element.IsHitTestVisible = _originalHitTest;
                _hitTestCaptured = false;
            }
            settled?.Invoke();
        }

        private void SettleMove()
        {
            try
            {
                CancelMove();
                _visual.StopAnimation("Translation");
                _visual.Properties.InsertVector3("Translation", _moveDestination);
            }
            catch { }
        }

        public void Settle()
        {
            SettleFade();
            if (_hasMoved) SettleMove();
        }

        public void Prepare(float opacity, Vector3 offset)
        {
            CancelFade();
            _prepared = true;
            _visible = true;
            _visual.Opacity = opacity;
            if (!_hasMoved) _visual.Properties.InsertVector3("Translation", offset);
            RegisterTargetActive(this);
        }
    }
}
