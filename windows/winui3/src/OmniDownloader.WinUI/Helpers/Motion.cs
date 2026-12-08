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
public static partial class Motion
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
    private static readonly List<WeakReference<ILivingMotionParticipant>> LivingParticipants = new();
    private static int _livingAddsSincePrune;

    internal static event Action? PreferencesChanged;

    /// <summary>当前生效的交互动效等级（Full / Light / Off；系统关闭动画时自动退化为 Off）</summary>
    public static MotionQualityLevel QualityLevel
    {
        get
        {
            _ = Enabled;
            return Coordinator.EffectiveQuality;
        }
    }

    public static bool IsFullMotion => Enabled && QualityLevel == MotionQualityLevel.Full;
    public static bool IsLightMotion => Enabled && QualityLevel == MotionQualityLevel.Light;

    /// <summary>更新用户偏好的动效等级（完整 / 轻量 / 关闭），立即结算被停用的活跃动画并刷新控件反馈</summary>
    public static void SetUserQualityLevel(MotionQualityLevel level)
    {
        var (changed, effectiveChanged, effective, _) = Coordinator.SetUserQualityLevel(level);
        if (changed || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("quality-level", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, effective, $"level={level}");
            if (!effective || level == MotionQualityLevel.Light)
            {
                SettleActive();
            }
            DispatchUiRefresh(invokePreferencesChanged: true);
        }
    }

    internal static void RegisterLivingParticipant(ILivingMotionParticipant participant)
    {
        lock (Gate)
        {
            if (++_livingAddsSincePrune >= 16)
            {
                _livingAddsSincePrune = 0;
                LivingParticipants.RemoveAll(w => !w.TryGetTarget(out var p) || !p.IsAnimating || ReferenceEquals(p, participant));
            }
            LivingParticipants.Add(new(participant));
        }
    }

    internal static void TriggerLocalArrivalPulse(FrameworkElement target)
    {
        if (!Enabled || QualityLevel == MotionQualityLevel.Off || !target.IsLoaded) return;
        try
        {
            if (target is TextBox box)
            {
                LivingInputBehavior.PulseExternalArrival(box);
                return;
            }
            var aux = PageAuxTargets.GetValue(target, static el => new AuxTarget(el, v =>
            {
                v.StopAnimation("Opacity");
                v.Opacity = 1f;
            }));
            aux.Start(MotionProfile.InputFocusBorderDuration, (v, compositor) =>
            {
                v.Opacity = 0.88f;
                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0.88f);
                op.InsertKeyFrame(1f, 1f, Ease(compositor));
                op.Duration = TimeSpan.FromMilliseconds(MotionProfile.InputHoverDuration);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);
            }, semantic: true);
        }
        catch { }
    }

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
                PruneLivingParticipantsLocked();
                return Active.Count(w => w.TryGetTarget(out var t) && t.IsAnimating)
                     + ActiveAuxTargets.Count(w => w.TryGetTarget(out var a) && a.IsAnimating)
                     + LivingParticipants.Count(w => w.TryGetTarget(out var p) && p.IsAnimating);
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

    /// <summary>标记控件由专属结构语义动效接管（禁用通用机械整键缩放，避免两套动画相互干扰）。</summary>
    public static readonly DependencyProperty SemanticControlProperty = DependencyProperty.RegisterAttached(
        "SemanticControl", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is UIElement el && e.NewValue is true) ResetPressScaleImmediate(el);
        }));

    public static bool GetSemanticControl(DependencyObject element) => (bool)element.GetValue(SemanticControlProperty);
    public static void SetSemanticControl(DependencyObject element, bool value) => element.SetValue(SemanticControlProperty, value);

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
        if (sender is DependencyObject d && GetSemanticControl(d)) return;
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
            anim.Duration = TimeSpan.FromMilliseconds(pressed ? MotionProfile.Feedback : MotionProfile.PressRelease);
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

    internal static void SettleTransientVisuals()
    {
        LinkedMotionCoordinator.SettleAll();
        SettleActive();
    }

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
        ILivingMotionParticipant[] participants;
        lock (Gate)
        {
            participants = LivingParticipants.Select(w => w.TryGetTarget(out var p) ? p : null).OfType<ILivingMotionParticipant>().ToArray();
            LivingParticipants.Clear();
        }
        foreach (var participant in participants)
        {
            try { participant.SettleImmediate(); }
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

    private static void PruneLivingParticipantsLocked() =>
        LivingParticipants.RemoveAll(w => !w.TryGetTarget(out var p) || !p.IsAnimating);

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

    /// <summary>保留给缓存页的兼容查询；导航不再重挂页面或创建离场截图。</summary>
    public static bool IsTransitionGhost(UIElement? element) => false;

    /// <summary>切换页面前清理上一轮离场宿主，确保被复用的缓存页无父级引用冲突。</summary>
    public static void ReleaseOutgoingTransitionHost(ContentPresenter? outgoingHost)
    {
        if (outgoingHost is null) return;
        try
        {
            outgoingHost.Content = null;
            outgoingHost.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    /// <summary>兼容旧调用方：立即结算旧页动画，不截图、不重挂缓存页，也不遍历页面寻找滚动位置。</summary>
    public static bool PrepareOutgoingCapture(
        UIElement? outgoingPage,
        ContentPresenter? outgoingHost,
        out double savedScrollOffsetY)
    {
        savedScrollOffsetY = 0;
        ReleaseOutgoingTransitionHost(outgoingHost);
        if (outgoingPage is null) return false;

        if (PageAuxTargets.TryGetValue(outgoingPage, out var outgoingAux)) outgoingAux.Settle();
        SettleSubtree(outgoingPage);
        return false;
    }

    /// <summary>新页立即可见并短距离落位；每次请求替换当前动画，不等待旧页 Unloaded 或创建离场宿主。</summary>
    public static void PlayPageTransition(
        UIElement? incomingPage,
        UIElement? outgoingPage,
        ContentPresenter? outgoingHost,
        double savedScrollOffsetY = 0,
        FrameworkElement? layoutContainer = null)
    {
        ReleaseOutgoingTransitionHost(outgoingHost);
        PlayPageEntrance(incomingPage, outgoingPage);
    }

    /// <summary>为页面切换提供可中断的合成入场过渡，切页前立即落地旧页与子树动画，避免快速连点时标题或文本停滞。</summary>
    public static void PlayPageEntrance(UIElement? incomingPage, UIElement? outgoingPage = null)
    {
        if (outgoingPage is not null && !ReferenceEquals(outgoingPage, incomingPage))
        {
            if (PageAuxTargets.TryGetValue(outgoingPage, out var outgoingAux)) outgoingAux.Settle();
            SettleSubtree(outgoingPage);
        }

        if (incomingPage is null) return;
        var aux = PageAuxTargets.GetValue(incomingPage, static el => new AuxTarget(el, static v =>
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = 1f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
        }));
        var retarget = aux.IsAnimating;
        if (!retarget) SettleSubtree(incomingPage);
        if (!Enabled || QualityLevel == MotionQualityLevel.Off || IsAnyWindowDragging)
        {
            aux.Settle();
            return;
        }
        var isFull = QualityLevel == MotionQualityLevel.Full;
        var enterMs = isFull ? 170 : 105;
        var distance = isFull ? 7f : 4f;
        var startOpacity = isFull ? 0.90f : 0.94f;

        // 严格保持首帧可读（禁用 0 透明度起手），在 160-180ms 内平滑完成微位移与轻透明度过渡并支持快速重入接续
        aux.Start(enterMs, (v, compositor) =>
        {
            var ease = Ease(compositor);
            var duration = TimeSpan.FromMilliseconds(enterMs);

            v.Scale = Vector3.One;
            v.RotationAngleInDegrees = 0f;
            if (!retarget)
            {
                v.StopAnimation("Opacity");
                v.Opacity = startOpacity;
                v.StopAnimation("Translation");
                v.Properties.InsertVector3("Translation", new Vector3(0f, distance, 0f));
            }

            using var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
            opacity.InsertKeyFrame(0.85f, 1f, ease);
            opacity.InsertKeyFrame(1f, 1f);
            opacity.Duration = duration;
            opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", opacity);

            using var translation = compositor.CreateVector3KeyFrameAnimation();
            translation.InsertExpressionKeyFrame(0f, "this.StartingValue");
            translation.InsertKeyFrame(1f, Vector3.Zero, ease);
            translation.Duration = duration;
            translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Translation", translation);
        }, semantic: true);
    }

    /// <summary>侧边栏指示条切换：取消跨行位移，由旧行从中心收短、新行同时从中心展开，最终仅保留唯一完整指示条。</summary>
    public static void MovePill(UIElement pill, Vector3 destination, bool animate)
        => MovePillTracked(pill, destination, animate);

    private static WeakReference<UIElement>? _activeNavPill;

    internal static string MovePillTracked(UIElement pill, Vector3 destination, bool animate)
    {
        if (pill is null) return "noop";
        _activeNavPill = new WeakReference<UIElement>(pill);
        var state = PillMotionStates.GetValue(pill, static el => new PillMotionState(el));
        return state.Move(destination, animate);
    }

    internal static void PulseActiveNavPillPress()
    {
        if (_activeNavPill is not null &&
            _activeNavPill.TryGetTarget(out var pill) &&
            PillMotionStates.TryGetValue(pill, out var state))
        {
            state.PulsePress();
        }
    }

    /// <summary>隐藏侧边栏指示条并立即回收所有退场残影（例如窄窗抽屉收起时）。</summary>
    public static void HidePill(UIElement? pill)
    {
        if (pill is null) return;
        if (PillMotionStates.TryGetValue(pill, out var state))
        {
            state.Hide();
        }
        else if (pill is UIElement el)
        {
            el.Opacity = 0;
        }
    }

    private static void SettleSubtree(DependencyObject root)
    {
        Target[] targets;
        AuxTarget[] auxTargets;
        lock (Gate)
        {
            PruneActiveLocked();
            PruneActiveAuxLocked();
            targets = Active.Select(w => w.TryGetTarget(out var t) ? t : null).OfType<Target>().ToArray();
            auxTargets = ActiveAuxTargets.Select(w => w.TryGetTarget(out var a) ? a : null).OfType<AuxTarget>().ToArray();
        }
        foreach (var target in targets)
        {
            try
            {
                if (IsDescendantOrSelf(target.Element, root)) target.Settle();
            }
            catch { }
        }
        foreach (var aux in auxTargets)
        {
            try
            {
                if (IsDescendantOrSelf(aux.Element, root)) aux.Settle();
            }
            catch { }
        }
    }

    private static bool IsDescendantOrSelf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            DependencyObject? parent = null;
            try { parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node); } catch { }
            parent ??= (node as FrameworkElement)?.Parent;
            node = parent;
        }
        return false;
    }

    /// <summary>立即切换元素可见性并重置 Composition 不透明度与位移，防止无动画分支触发后残留在 Opacity=0 陷阱中。</summary>
    public static void SetImmediateVisibility(UIElement? element, bool visible)
    {
        if (element is null) return;
        if (ExpandStates.TryGetValue(element, out var expandState))
        {
            expandState.SetImmediate(visible);
            return;
        }
        if (Targets.TryGetValue(element, out var target))
        {
            target.SetImmediateVisibility(visible);
            return;
        }
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = visible ? 1f : 0f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }
    }

    private static void ApplyUnloadedVisibility(UIElement element, FrameworkElement fe, bool visible)
        => SetImmediateVisibility(element, visible);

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

    internal static CompositionEasingFunction CreateBezierEase(Compositor compositor, MotionBezier curve) =>
        compositor.CreateCubicBezierEasingFunction(new(curve.X1, curve.Y1), new(curve.X2, curve.Y2));

    internal static CompositionEasingFunction Ease(Compositor compositor) =>
        CreateBezierEase(compositor, MotionProfile.EnterCurve);

    internal static CompositionEasingFunction NaturalExitEase(Compositor compositor) =>
        CreateBezierEase(compositor, MotionProfile.NaturalExitCurve);

    internal static CompositionEasingFunction PageExitEase(Compositor compositor) =>
        CreateBezierEase(compositor, MotionProfile.PageExitCurve);

    // 切页专用由快到慢落位曲线：起步轻快迅捷，末段减速平滑沉稳落位
    internal static CompositionEasingFunction PageSettleEase(Compositor compositor) =>
        CreateBezierEase(compositor, MotionProfile.EnterCurve);

    internal static CompositionEasingFunction RevealEase(Compositor compositor) =>
        CreateBezierEase(compositor, MotionProfile.MenuCloseCurve);

    internal static CompositionEasingFunction DropdownOvershootEase(Compositor compositor) =>
        CreateBezierEase(compositor, MotionProfile.MenuOpenCurve);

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

        public void Set(Color color, bool animate, int duration)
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
                KeySpline = new KeySpline { ControlPoint1 = new(MotionProfile.EnterCurve.X1, MotionProfile.EnterCurve.Y1), ControlPoint2 = new(MotionProfile.EnterCurve.X2, MotionProfile.EnterCurve.Y2) }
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
            var visible = (bool)e.NewValue;
            if (element is FrameworkElement { XamlRoot: null } fe)
            {
                ApplyUnloadedVisibility(element, fe, visible);
                return;
            }
            AnimateExpandedContainer(element, visible);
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
                ApplyUnloadedVisibility(element, fe, visible);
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
                ApplyUnloadedVisibility(element, fe, visible);
                return;
            }
            SetVisible(element, visible, MotionProfile.Transient, 4);
        }));
    public static bool GetHideWhen(DependencyObject element) => (bool)element.GetValue(HideWhenProperty);
    public static void SetHideWhen(DependencyObject element, bool value) => element.SetValue(HideWhenProperty, value);

    private static readonly ConditionalWeakTable<UIElement, AuxTarget> PageAuxTargets = new();
    private static readonly ConditionalWeakTable<UIElement, PillMotionState> PillMotionStates = new();

    private sealed class PillMotionState
    {
        private sealed class RetiringPillSlot
        {
            public readonly Border Border;
            public readonly Visual Visual;
            public readonly AuxTarget Aux;
            public float TargetY;
            public float FromScaleY;
            public float FromOpacity;
            public long AnimStartMs;
            public int AnimDurMs;
            public bool Disposed;

            public RetiringPillSlot(Border border, Action<RetiringPillSlot> onFinished)
            {
                Border = border;
                ElementCompositionPreview.SetIsTranslationEnabled(border, true);
                Visual = ElementCompositionPreview.GetElementVisual(border);
                Aux = new AuxTarget(border, _ =>
                {
                    if (!Disposed) onFinished(this);
                });
            }

            public (float ScaleY, float Opacity) EstimateCurrent()
            {
                if (Disposed || !Aux.IsAnimating || AnimDurMs <= 0) return (0.04f, 0f);
                var t = Math.Clamp((Environment.TickCount64 - AnimStartMs) / (double)AnimDurMs, 0.0, 1.0);
                var p = (float)MotionProfile.EvaluateCubicBezier(MotionProfile.NaturalExitCurve, t);
                return (
                    Math.Clamp(FromScaleY + (0.04f - FromScaleY) * p, 0.04f, 1.0f),
                    Math.Clamp(FromOpacity * (1f - p), 0f, 1f));
            }
        }

        private readonly UIElement _pill;
        private readonly AuxTarget _aux;
        private readonly List<RetiringPillSlot> _retiring = new();
        private bool _hasTarget;
        private bool _isHidden;
        private Vector3 _destination;
        private long _animStartMs;
        private int _animDurMs;
        private float _fromScaleY = 1f;
        private float _fromOpacity = 1f;

        public PillMotionState(UIElement pill)
        {
            _pill = pill;
            _aux = new AuxTarget(pill, v =>
            {
                v.StopAnimation("Translation");
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");
                _animDurMs = 0;
                _fromScaleY = 1f;
                _fromOpacity = 1f;
                v.Properties.InsertVector3("Translation", _destination);
                v.Scale = Vector3.One;
                v.Opacity = _isHidden ? 0f : 1f;
                ClearRetiringSlots();
            });
        }

        public string Move(Vector3 destination, bool animate)
        {
            var previousDest = _destination;
            var hadTarget = _hasTarget;
            var wasHidden = _isHidden;
            var rowChanged = hadTarget && MathF.Abs(previousDest.Y - destination.Y) >= 1f;
            var isAnimatingOrRetiring = _aux.IsAnimating || _retiring.Count > 0;
            var motionEnabled = Enabled && QualityLevel != MotionQualityLevel.Off;

            if (hadTarget && !wasHidden && !rowChanged && Vector3.DistanceSquared(_destination, destination) < 0.01f && !isAnimatingOrRetiring)
            {
                _aux.Settle();
                ClearRetiringSlots();
                _pill.Opacity = 1;
                return "noop";
            }

            var (w, h) = ResolvePillSize();
            var center = new Vector3(w * 0.5f, h * 0.5f, 0f);
            _aux.Visual.CenterPoint = center;

            var disposition = PillMotionPolicy.DecideMove(
                hadTarget,
                wasHidden,
                rowChanged,
                animate,
                motionEnabled,
                IsAnyWindowDragging,
                isAnimatingOrRetiring);

            if (disposition == PillMoveDisposition.AlignInFlight)
            {
                // 同行位置微调（例如展开/收起侧栏 X 变化或 DPI 校准）：保留进行中的中心展开与退场动画，不触发强行结算闪烁
                _destination = destination;
                _aux.Visual.Properties.InsertVector3("Translation", destination);
                return "align";
            }

            if (disposition == PillMoveDisposition.SettleImmediate)
            {
                _isHidden = false;
                _hasTarget = true;
                _destination = destination;
                _aux.Settle();
                ClearRetiringSlots();
                _pill.Opacity = 1;
                return "settle";
            }

            _isHidden = false;

            var (prevCurScaleY, prevCurOpacity) = EstimatePrimaryCurrent();
            RetiringPillSlot? reclaimed = null;
            for (var i = _retiring.Count - 1; i >= 0; i--)
            {
                if (MathF.Abs(_retiring[i].TargetY - destination.Y) < 2.0f)
                {
                    reclaimed = _retiring[i];
                    break;
                }
            }

            var startScaleY = 0.14f;
            var startOpacity = 0.25f;
            if (reclaimed is not null)
            {
                (startScaleY, startOpacity) = reclaimed.EstimateCurrent();
                startScaleY = Math.Clamp(startScaleY, 0.14f, 0.98f);
                startOpacity = Math.Clamp(startOpacity, 0.25f, 1.0f);
                RemoveRetiringSlot(reclaimed);
            }

            _hasTarget = true;
            _destination = destination;

            if (prevCurScaleY > 0.06f && prevCurOpacity > 0.05f)
            {
                SpawnRetiringSlot(previousDest, w, h, prevCurScaleY, prevCurOpacity);
            }

            var expandMs = QualityLevel == MotionQualityLevel.Light
                ? Math.Min(115, MotionProfile.NavigationIndicatorExpandDuration)
                : MotionProfile.NavigationIndicatorExpandDuration;
            _animStartMs = Environment.TickCount64;
            _animDurMs = expandMs;
            _fromScaleY = startScaleY;
            _fromOpacity = startOpacity;
            var fullScale = QualityLevel == MotionQualityLevel.Full;

            _aux.Start(expandMs, (v, compositor) =>
            {
                var ease = Ease(compositor);
                var dur = TimeSpan.FromMilliseconds(expandMs);

                v.StopAnimation("Translation");
                v.Properties.InsertVector3("Translation", destination);
                v.CenterPoint = center;

                using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                if (fullScale)
                {
                    scaleAnim.InsertKeyFrame(0f, new Vector3(MotionProfile.NavigationIndicatorStartScaleX, startScaleY, 1f));
                    scaleAnim.InsertKeyFrame(0.54f, new Vector3(MotionProfile.NavigationIndicatorPeakScaleX, MotionProfile.NavigationIndicatorPeakScaleY, 1f), ease);
                    scaleAnim.InsertKeyFrame(1f, Vector3.One, NaturalExitEase(compositor));
                }
                else
                {
                    scaleAnim.InsertKeyFrame(0f, new Vector3(0.68f, Math.Max(0.28f, startScaleY), 1f));
                    scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
                }
                scaleAnim.Duration = dur;
                scaleAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", scaleAnim);

                using var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertKeyFrame(0f, startOpacity);
                opAnim.InsertKeyFrame(0.45f, 1f, ease);
                opAnim.InsertKeyFrame(1f, 1f);
                opAnim.Duration = dur;
                opAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", opAnim);
            }, semantic: true);
            return "animate";
        }

        public void PulsePress()
        {
            if (_isHidden || !_hasTarget || !Enabled || QualityLevel == MotionQualityLevel.Off || _aux.IsAnimating)
            {
                return;
            }
            if (_pill is FrameworkElement fe && !fe.IsLoaded) return;

            var (w, h) = ResolvePillSize();
            var center = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var durMs = QualityLevel == MotionQualityLevel.Light
                ? Math.Min(110, MotionProfile.NavigationIndicatorPressPulseDuration)
                : MotionProfile.NavigationIndicatorPressPulseDuration;

            _aux.Start(durMs, (v, compositor) =>
            {
                var dur = TimeSpan.FromMilliseconds(durMs);
                v.CenterPoint = center;
                using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertKeyFrame(0f, Vector3.One);
                scaleAnim.InsertKeyFrame(0.38f, new Vector3(MotionProfile.NavigationIndicatorPressScaleX, MotionProfile.NavigationIndicatorPressScaleY, 1f), Ease(compositor));
                scaleAnim.InsertKeyFrame(1f, Vector3.One, NaturalExitEase(compositor));
                scaleAnim.Duration = dur;
                scaleAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", scaleAnim);
            }, semantic: true);
        }

        public void Hide()
        {
            _isHidden = true;
            ClearRetiringSlots();
            _aux.Cancel();
            _animDurMs = 0;
            try
            {
                _aux.Visual.StopAnimation("Scale");
                _aux.Visual.StopAnimation("Opacity");
                _aux.Visual.Scale = Vector3.One;
                _aux.Visual.Opacity = 0f;
            }
            catch { }
            _pill.Opacity = 0;
        }

        private (float Width, float Height) ResolvePillSize()
        {
            if (_pill is FrameworkElement fe)
            {
                var w = fe.ActualWidth > 0 ? (float)fe.ActualWidth : (fe.Width > 0 ? (float)fe.Width : MotionProfile.NavigationIndicatorWidthDip);
                var h = fe.ActualHeight > 0 ? (float)fe.ActualHeight : (fe.Height > 0 ? (float)fe.Height : MotionProfile.NavigationIndicatorHeightDip);
                return (w, h);
            }
            return (MotionProfile.NavigationIndicatorWidthDip, MotionProfile.NavigationIndicatorHeightDip);
        }

        private (float ScaleY, float Opacity) EstimatePrimaryCurrent()
        {
            if (!_hasTarget) return (1f, 1f);
            if (!_aux.IsAnimating || _animDurMs <= 0) return (1f, 1f);
            var t = Math.Clamp((Environment.TickCount64 - _animStartMs) / (double)_animDurMs, 0.0, 1.0);
            var p = (float)MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, t);
            return (
                Math.Clamp(_fromScaleY + (1f - _fromScaleY) * p, 0.04f, 1f),
                Math.Clamp(_fromOpacity + (1f - _fromOpacity) * p, 0f, 1f));
        }

        private void SpawnRetiringSlot(Vector3 oldPos, float w, float h, float fromScaleY, float fromOpacity)
        {
            if ((_pill as FrameworkElement)?.Parent is not Canvas canvas) return;

            for (var i = _retiring.Count - 1; i >= 0; i--)
            {
                if (MathF.Abs(_retiring[i].TargetY - oldPos.Y) < 2.0f)
                {
                    RemoveRetiringSlot(_retiring[i]);
                }
            }
            while (_retiring.Count >= MotionProfile.NavigationIndicatorMaxRetiringCount)
            {
                RemoveRetiringSlot(_retiring[0]);
            }

            var radius = MotionProfile.NavigationIndicatorCornerRadiusDip;
            var ghostBorder = new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(radius),
                Background = (_pill as Border)?.Background,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5)
            };
            Canvas.SetLeft(ghostBorder, 0);
            Canvas.SetTop(ghostBorder, 0);
            canvas.Children.Add(ghostBorder);

            var shrinkMs = QualityLevel == MotionQualityLevel.Light
                ? Math.Min(65, MotionProfile.NavigationIndicatorShrinkDuration)
                : MotionProfile.NavigationIndicatorShrinkDuration;
            var slot = new RetiringPillSlot(ghostBorder, RemoveRetiringSlot)
            {
                TargetY = oldPos.Y,
                FromScaleY = fromScaleY,
                FromOpacity = fromOpacity,
                AnimStartMs = Environment.TickCount64,
                AnimDurMs = shrinkMs
            };
            _retiring.Add(slot);

            var center = new Vector3(w * 0.5f, h * 0.5f, 0f);
            slot.Aux.Start(shrinkMs, (v, compositor) =>
            {
                var ease = NaturalExitEase(compositor);
                var dur = TimeSpan.FromMilliseconds(shrinkMs);

                v.Properties.InsertVector3("Translation", oldPos);
                v.CenterPoint = center;

                using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertKeyFrame(0f, new Vector3(1f, fromScaleY, 1f));
                scaleAnim.InsertKeyFrame(1f, new Vector3(MotionProfile.NavigationIndicatorRetireEndScaleX, 0.04f, 1f), ease);
                scaleAnim.Duration = dur;
                scaleAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", scaleAnim);

                using var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertKeyFrame(0f, fromOpacity);
                opAnim.InsertKeyFrame(1f, 0f, ease);
                opAnim.Duration = dur;
                opAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", opAnim);
            }, semantic: true);
        }

        private void RemoveRetiringSlot(RetiringPillSlot slot)
        {
            if (slot.Disposed) return;
            slot.Disposed = true;
            _retiring.Remove(slot);
            slot.Aux.Cancel();
            try
            {
                slot.Visual.StopAnimation("Scale");
                slot.Visual.StopAnimation("Opacity");
                slot.Visual.Opacity = 0f;
            }
            catch { }
            if (slot.Border.Parent is Canvas c)
            {
                c.Children.Remove(slot.Border);
            }
        }

        private void ClearRetiringSlots()
        {
            if (_retiring.Count == 0) return;
            foreach (var slot in _retiring.ToArray())
            {
                RemoveRetiringSlot(slot);
            }
        }
    }
    private static readonly ConditionalWeakTable<ComboBox, ComboBoxMotionState> ComboBoxStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, PopupSurfaceMotionState> PopupSurfaceStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, ToolTipMotionState> ToolTipStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, AuxTarget> ChevronAuxTargets = new();
    private static readonly ConditionalWeakTable<ProgressBar, SmoothProgressState> SmoothProgressStates = new();
    private static readonly ConditionalWeakTable<InfoBar, InfoBarMotionState> InfoBarStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, AuxTarget> IconAuxTargets = new();
    private static readonly ConditionalWeakTable<ItemsRepeater, RepeaterMotionState> RepeaterStates = new();
    private static readonly ConditionalWeakTable<Control, NavHoverSpreadState> NavHoverSpreadStates = new();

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

    /// <summary>输入框获焦下划线强调模式：由 LivingInputBehavior 统一协调六层光感与焦点边框。</summary>
    public static readonly DependencyProperty FocusUnderlineProperty = DependencyProperty.RegisterAttached(
        "FocusUnderline", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is TextBox box) LivingInputBehavior.SetUseUnderlineEmphasis(box, e?.NewValue is true);
        }));
    public static bool GetFocusUnderline(DependencyObject element) => (bool)element.GetValue(FocusUnderlineProperty);
    public static void SetFocusUnderline(DependencyObject element, bool value) => element.SetValue(FocusUnderlineProperty, value);

    /// <summary>侧边栏按键悬停背景扩散动画：光标落入按键时由落点向外柔和扩散高亮层。</summary>
    public static readonly DependencyProperty NavHoverSpreadProperty = DependencyProperty.RegisterAttached(
        "NavHoverSpread", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not Control ctrl) return;
            if (e?.NewValue is true) NavHoverSpreadStates.GetValue(ctrl, c => new NavHoverSpreadState(c)).Attach();
            else if (NavHoverSpreadStates.TryGetValue(ctrl, out var state)) state?.Detach();
        }));
    public static bool GetNavHoverSpread(DependencyObject element) => (bool)element.GetValue(NavHoverSpreadProperty);
    public static void SetNavHoverSpread(DependencyObject element, bool value) => element.SetValue(NavHoverSpreadProperty, value);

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

    private readonly record struct DropdownOrigin(bool FromRight, bool FromBottom, bool SizeChanged = false);
    private sealed class PopupLayoutLimits(FrameworkElement surface, Microsoft.UI.Xaml.Controls.Primitives.Popup popup, FrameworkElement? trigger)
    {
        internal readonly double MaxWidth = surface.MaxWidth;
        internal readonly double MaxHeight = surface.MaxHeight;
        internal readonly Microsoft.UI.Xaml.Controls.Primitives.Popup Popup = popup;
        internal readonly double HorizontalOffset = popup.HorizontalOffset;
        internal readonly double VerticalOffset = popup.VerticalOffset;
        internal readonly ComboBox? Combo = trigger as ComboBox;
        internal readonly double MaxDropDownHeight = (trigger as ComboBox)?.MaxDropDownHeight ?? double.PositiveInfinity;
    }
    private static readonly ConditionalWeakTable<FrameworkElement, PopupLayoutLimits> PopupLimits = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct PopupScreenPoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr window, ref PopupScreenPoint point);

    private static Microsoft.UI.Xaml.Controls.Primitives.Popup? FindOwningPopup(FrameworkElement surface)
    {
        if (surface.Parent is Microsoft.UI.Xaml.Controls.Primitives.Popup direct) return direct;
        if (surface.XamlRoot is not { } root) return null;
        return VisualTreeHelper.GetOpenPopupsForXamlRoot(root).FirstOrDefault(p =>
            p.Child is { } child && IsDescendantOrSelf(surface, child));
    }

    private static FrameworkElement? FindOpenFlyoutTarget(DependencyObject root)
    {
        if (root is FrameworkElement element)
        {
            if (element.ContextFlyout is { IsOpen: true, Target: FrameworkElement contextTarget }) return contextTarget;
            if (element is Button { Flyout: { IsOpen: true, Target: FrameworkElement buttonTarget } }) return buttonTarget;
            if (element is DropDownButton { Flyout: { IsOpen: true, Target: FrameworkElement dropDownTarget } }) return dropDownTarget;
            if (element is AppBarButton { Flyout: { IsOpen: true, Target: FrameworkElement appBarTarget } }) return appBarTarget;
        }
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            if (FindOpenFlyoutTarget(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private static Rect PopupViewport(XamlRoot root)
    {
        var bounds = new Rect(0, 0, root.Size.Width, root.Size.Height);
        try
        {
            var id = root.ContentIslandEnvironment.AppWindowId;
            var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
            var origin = new PopupScreenPoint();
            if (ClientToScreen(Microsoft.UI.Win32Interop.GetWindowFromWindowId(id), ref origin))
            {
                var scale = Math.Max(0.1, root.RasterizationScale);
                var left = Math.Max(0, (work.X - origin.X) / scale);
                var top = Math.Max(0, (work.Y - origin.Y) / scale);
                var right = Math.Min(root.Size.Width, (work.X + work.Width - origin.X) / scale);
                var bottom = Math.Min(root.Size.Height, (work.Y + work.Height - origin.Y) / scale);
                if (right > left && bottom > top) bounds = new Rect(left, top, right - left, bottom - top);
            }
        }
        catch { }
        var margin = Math.Min(MotionProfile.MenuEdgeMargin, Math.Min(bounds.Width, bounds.Height) * 0.1);
        return new Rect(bounds.X + margin, bounds.Y + margin,
            Math.Max(1, bounds.Width - margin * 2), Math.Max(1, bounds.Height - margin * 2));
    }

    private static void RestorePopupLimits(FrameworkElement? surface)
    {
        if (surface is null || !PopupLimits.TryGetValue(surface, out var limits)) return;
        PopupLimits.Remove(surface);
        if (limits.Combo is { } combo) combo.MaxDropDownHeight = limits.MaxDropDownHeight;
        surface.MaxWidth = limits.MaxWidth;
        surface.MaxHeight = limits.MaxHeight;
        limits.Popup.HorizontalOffset = limits.HorizontalOffset;
        limits.Popup.VerticalOffset = limits.VerticalOffset;
    }

    private static DropdownOrigin PlacePopupOutsideAnchor(FrameworkElement surface, FrameworkElement? trigger)
    {
        if (trigger?.IsLoaded != true || surface.XamlRoot is not { Content: { } rootVisual } root) return default;
        var popup = FindOwningPopup(surface);
        if (popup is null) return default;
        try
        {
            var anchor = trigger.TransformToVisual(rootVisual).TransformBounds(new Rect(0, 0, trigger.ActualWidth, trigger.ActualHeight));
            var current = surface.TransformToVisual(rootVisual).TransformPoint(new Point(0, 0));
            var viewport = PopupViewport(root);
            var fullWidth = Math.Max(1, surface.ActualWidth);
            var fullHeight = Math.Max(1, surface.ActualHeight);
            var gap = MotionProfile.MenuTriggerGap;
            var candidates = new List<Rect>(8);
            void AddVertical(bool above, bool rightAligned)
            {
                var available = above ? anchor.Top - gap - viewport.Top : viewport.Bottom - anchor.Bottom - gap;
                if (available < 1) return;
                var width = Math.Min(fullWidth, viewport.Width);
                var height = Math.Min(fullHeight, available);
                var left = Math.Clamp(rightAligned ? anchor.Right - width : anchor.Left, viewport.Left, viewport.Right - width);
                candidates.Add(new Rect(left, above ? anchor.Top - gap - height : anchor.Bottom + gap, width, height));
            }
            void AddHorizontal(bool leftSide, bool bottomAligned)
            {
                var available = leftSide ? anchor.Left - gap - viewport.Left : viewport.Right - anchor.Right - gap;
                if (available < 1) return;
                var width = Math.Min(fullWidth, available);
                var height = Math.Min(fullHeight, viewport.Height);
                var top = Math.Clamp(bottomAligned ? anchor.Bottom - height : anchor.Top, viewport.Top, viewport.Bottom - height);
                candidates.Add(new Rect(leftSide ? anchor.Left - gap - width : anchor.Right + gap, top, width, height));
            }
            AddVertical(false, false); AddVertical(false, true);
            AddVertical(true, false); AddVertical(true, true);
            AddHorizontal(false, false); AddHorizontal(false, true);
            AddHorizontal(true, false); AddHorizontal(true, true);
            if (candidates.Count == 0) return default;
            // Keep the largest readable panel, then choose the nearest viable corner.
            // Each candidate is entirely outside the trigger and inside the viewport/work area.
            var best = candidates.OrderByDescending(r => Math.Round(r.Width * r.Height, 2))
                .ThenBy(r => Math.Abs(r.Left - current.X) + Math.Abs(r.Top - current.Y)).First();
            var limits = PopupLimits.GetValue(surface, s => new PopupLayoutLimits(s, popup, trigger));
            var nextMaxWidth = fullWidth > best.Width + 0.5 ? Math.Min(limits.MaxWidth, best.Width) : surface.MaxWidth;
            var nextMaxHeight = fullHeight > best.Height + 0.5 ? Math.Min(limits.MaxHeight, best.Height) : surface.MaxHeight;
            var sizeChanged = surface.MaxWidth != nextMaxWidth || surface.MaxHeight != nextMaxHeight;
            surface.MaxWidth = nextMaxWidth;
            surface.MaxHeight = nextMaxHeight;
            // The native ComboBox also owns PopupBorder.MaxHeight. Restrict its
            // source value while open so another native arrange cannot enlarge
            // a panel that we have just fitted to one side of the trigger.
            if (limits.Combo is { } combo && fullHeight > best.Height + 0.5)
                combo.MaxDropDownHeight = Math.Min(limits.MaxDropDownHeight, best.Height);
            popup.HorizontalOffset += best.Left - current.X;
            popup.VerticalOffset += best.Top - current.Y;
            var fromRight = anchor.Left + anchor.Width * 0.5 >= best.Left + best.Width * 0.5;
            var fromBottom = anchor.Top + anchor.Height * 0.5 >= best.Top + best.Height * 0.5;
            return new DropdownOrigin(fromRight, fromBottom, sizeChanged);
        }
        catch { return default; }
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

        public void Start(int durationMs, Action<Visual, Compositor> configure, bool semantic = false)
        {
            Cancel();
            var gen = _gen;
            var batch = Visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            _startedMs = Environment.TickCount64;
            _budgetMs = semantic ? MotionProfile.SemanticBounded(durationMs) : MotionProfile.Bounded(durationMs);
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

        private static readonly ConditionalWeakTable<FrameworkElement, CompositionPropertySet> DropdownRevealProps = new();

        private static void ResetDropdownSurface(FrameworkElement? surface, Visual containerVisual, FrameworkElement? contentElement)
        {
            if (surface is not null && DropdownRevealProps.TryGetValue(surface, out var oldPs))
            {
                DropdownRevealProps.Remove(surface);
                try { oldPs.StopAnimation("P"); oldPs.Dispose(); } catch { }
            }
            containerVisual.StopAnimation("Opacity");
            containerVisual.StopAnimation("Translation");
            containerVisual.StopAnimation("Scale");
            containerVisual.Clip = null;
            containerVisual.Opacity = 1f;
            containerVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            containerVisual.Scale = Vector3.One;
            if (contentElement is null) return;
            try
            {
                var contentVisual = ElementCompositionPreview.GetElementVisual(contentElement);
                contentVisual.StopAnimation("Opacity");
                contentVisual.StopAnimation("Translation");
                contentVisual.StopAnimation("Scale");
                contentVisual.Opacity = 1f;
                contentVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                contentVisual.Scale = Vector3.One;
            }
            catch { }
        }

        /// <summary>
        /// 正式桌面下拉与上下文菜单的克制入场动效：约 145ms 单调减速（零过冲），
        /// 沿触发边缘微幅 4 DIP 纵移与轻度纵向展开，避免跨平台 350ms 过冲对高频表单造成的滞后感。
        /// </summary>
        private static void StartComboDropdownReveal(
            AuxTarget containerAux,
            FrameworkElement surface,
            FrameworkElement? content,
            DropdownOrigin origin)
        {
            if (!Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                ResetDropdownSurface(surface, containerAux.Visual, content);
                return;
            }

            var opensUp = origin.FromBottom;
            var width = Math.Max(1f, (float)surface.ActualWidth);
            var height = Math.Max(1f, (float)surface.ActualHeight);
            var durMs = QualityLevel == MotionQualityLevel.Light ? MotionProfile.DropdownClose : MotionProfile.DropdownOpen;
            var startOpacity = PopupBlurPolicy.RevealStartOpacity;

            containerAux.Start(durMs, (v, compositor) =>
            {
                var ease = Ease(compositor);
                var dur = TimeSpan.FromMilliseconds(durMs);
                v.Clip = null;
                v.CenterPoint = new Vector3(width * 0.5f, opensUp ? height : 0f, 0f);
                v.Opacity = startOpacity;
                v.Scale = new Vector3(1f, 0.96f, 1f);
                var startOffset = new Vector3(0f, opensUp ? 4f : -4f, 0f);
                v.Properties.InsertVector3("Translation", startOffset);

                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, startOpacity);
                op.InsertKeyFrame(0.75f, 1f, ease);
                op.InsertKeyFrame(1f, 1f);
                op.Duration = dur;
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0f, startOffset);
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = dur;
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(0f, new Vector3(1f, 0.96f, 1f));
                sc.InsertKeyFrame(1f, Vector3.One, ease);
                sc.Duration = dur;
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                if (contentElementOrNull(content) is { } innerContent)
                {
                    var cv = ElementCompositionPreview.GetElementVisual(innerContent);
                    cv.StopAnimation("Opacity");
                    cv.StopAnimation("Translation");
                    cv.Opacity = startOpacity;
                    cv.Properties.InsertVector3("Translation", new Vector3(0f, opensUp ? 3f : -3f, 0f));

                    using var cop = compositor.CreateScalarKeyFrameAnimation();
                    cop.InsertKeyFrame(0f, startOpacity);
                    cop.InsertKeyFrame(1f, 1f, ease);
                    cop.Duration = dur;
                    cop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    cv.StartAnimation("Opacity", cop);

                    using var ctr = compositor.CreateVector3KeyFrameAnimation();
                    ctr.InsertKeyFrame(0f, new Vector3(0f, opensUp ? 3f : -3f, 0f));
                    ctr.InsertKeyFrame(1f, Vector3.Zero, ease);
                    ctr.Duration = dur;
                    ctr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    cv.StartAnimation("Translation", ctr);
                }
            }, semantic: true);

            static FrameworkElement? contentElementOrNull(FrameworkElement? el) => el is { IsLoaded: true } ? el : null;
        }

        private static void StartDropdownReveal(
            AuxTarget containerAux,
            FrameworkElement surface,
            FrameworkElement? content,
            DropdownOrigin origin,
            bool isMenuFlyout)
        {
            var opensUp = origin.FromBottom;
            if (!Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                ResetDropdownSurface(surface, containerAux.Visual, content);
                return;
            }

            var width = Math.Max(1f, (float)surface.ActualWidth);
            var height = Math.Max(1f, (float)surface.ActualHeight);

            if (QualityLevel == MotionQualityLevel.Light)
            {
                containerAux.Start(165, (v, compositor) =>
                {
                    var ease = Ease(compositor);
                    var dur = TimeSpan.FromMilliseconds(165);
                    v.Clip = null;
                    v.Scale = Vector3.One;
                    v.Opacity = 0f;
                    var offset = new Vector3(origin.FromRight ? -6f : 6f, opensUp ? 6f : -6f, 0f);
                    v.Properties.InsertVector3("Translation", offset);

                    using var op = compositor.CreateScalarKeyFrameAnimation();
                    op.InsertKeyFrame(0f, 0f);
                    op.InsertKeyFrame(1f, 1f, ease);
                    op.Duration = dur;
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Opacity", op);

                    using var tr = compositor.CreateVector3KeyFrameAnimation();
                    tr.InsertKeyFrame(0f, offset);
                    tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                    tr.Duration = dur;
                    tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Translation", tr);
                }, semantic: true);
                return;
            }

            var durMs = MotionProfile.MenuOpenDuration;
            var seed = MathF.Min(MotionProfile.MenuInitialRevealSize, MathF.Min(width, height));
            var targetR = surface is Border border && border.CornerRadius.TopLeft > 0
                ? (float)border.CornerRadius.TopLeft
                : MotionProfile.MenuContainerCornerRadius;
            var slideX = origin.FromRight ? -MotionProfile.MenuContentTravel : MotionProfile.MenuContentTravel;
            var minScale = MotionProfile.MenuContentInitialScale;

            containerAux.Start(durMs, (v, compositor) =>
            {
                var overshootEase = DropdownOvershootEase(compositor);
                var duration = TimeSpan.FromMilliseconds(durMs);

                if (DropdownRevealProps.TryGetValue(surface, out var stale))
                {
                    DropdownRevealProps.Remove(surface);
                    try { stale.StopAnimation("P"); stale.Dispose(); } catch { }
                }

                // 严格移植 Android OmniOptionMenu：32 DIP 动态圆角裁切展开 + 350ms CubicBezier(0.34,1.25,0.64,1)
                // + 容器 Opacity=clamp(4p,0,1) + 内容 Opacity=p / TranslationX=40*(1-p) / Scale=0.97+0.03p
                var ps = compositor.CreatePropertySet();
                ps.InsertScalar("P", 0f);
                ps.InsertScalar("W", width);
                ps.InsertScalar("H", height);
                ps.InsertScalar("Seed", seed);
                ps.InsertScalar("R", targetR);
                ps.InsertScalar("Above", opensUp ? 1f : 0f);
                ps.InsertScalar("Right", origin.FromRight ? 1f : 0f);
                DropdownRevealProps.AddOrUpdate(surface, ps);

                v.Properties.InsertVector3("Translation", Vector3.Zero);
                v.Scale = Vector3.One;

                var geo = compositor.CreateRoundedRectangleGeometry();
                v.Clip = compositor.CreateGeometricClip(geo);

                using var sizeExpr = compositor.CreateExpressionAnimation(
                    "Vector2(Clamp(ep.Seed + (ep.W - ep.Seed) * ep.P, ep.Seed, ep.W), Clamp(ep.Seed + (ep.H - ep.Seed) * ep.P, ep.Seed, ep.H))");
                sizeExpr.SetReferenceParameter("ep", ps);
                geo.StartAnimation("Size", sizeExpr);

                using var offExpr = compositor.CreateExpressionAnimation(
                    "Vector2(ep.Right > 0.5 ? (ep.W - Clamp(ep.Seed + (ep.W - ep.Seed) * ep.P, ep.Seed, ep.W)) : 0.0, ep.Above > 0.5 ? (ep.H - Clamp(ep.Seed + (ep.H - ep.Seed) * ep.P, ep.Seed, ep.H)) : 0.0)");
                offExpr.SetReferenceParameter("ep", ps);
                geo.StartAnimation("Offset", offExpr);

                using var radExpr = compositor.CreateExpressionAnimation(
                    "Vector2(Min(ep.R, Min(Clamp(ep.Seed + (ep.W - ep.Seed) * ep.P, ep.Seed, ep.W), Clamp(ep.Seed + (ep.H - ep.Seed) * ep.P, ep.Seed, ep.H)) * 0.5), Min(ep.R, Min(Clamp(ep.Seed + (ep.W - ep.Seed) * ep.P, ep.Seed, ep.W), Clamp(ep.Seed + (ep.H - ep.Seed) * ep.P, ep.Seed, ep.H)) * 0.5))");
                radExpr.SetReferenceParameter("ep", ps);
                geo.StartAnimation("CornerRadius", radExpr);

                using var contOpExpr = compositor.CreateExpressionAnimation("Clamp(ep.P * 4.0, 0.0, 1.0)");
                contOpExpr.SetReferenceParameter("ep", ps);
                v.StartAnimation("Opacity", contOpExpr);

                if (content is not null)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(content, true);
                    var cv = ElementCompositionPreview.GetElementVisual(content);
                    var contentW = content.ActualWidth > 0 ? (float)content.ActualWidth : width;
                    var contentH = content.ActualHeight > 0 ? (float)content.ActualHeight : height;
                    cv.CenterPoint = new Vector3(origin.FromRight ? contentW : 0f, opensUp ? contentH : 0f, 0f);

                    using var copExpr = compositor.CreateExpressionAnimation("Clamp(ep.P, 0.0, 1.0)");
                    copExpr.SetReferenceParameter("ep", ps);
                    cv.StartAnimation("Opacity", copExpr);

                    using var ctrExpr = compositor.CreateExpressionAnimation($"Vector3({slideX:0.##} * (1.0 - ep.P), 0.0, 0.0)");
                    ctrExpr.SetReferenceParameter("ep", ps);
                    cv.StartAnimation("Translation", ctrExpr);

                    using var cscExpr = compositor.CreateExpressionAnimation(
                        $"Vector3({minScale:0.##} + {1.0 - minScale:0.##} * ep.P, {minScale:0.##} + {1.0 - minScale:0.##} * ep.P, 1.0)");
                    cscExpr.SetReferenceParameter("ep", ps);
                    cv.StartAnimation("Scale", cscExpr);
                }

                using var pAnim = compositor.CreateScalarKeyFrameAnimation();
                pAnim.InsertKeyFrame(0f, 0f);
                pAnim.InsertKeyFrame(1f, 1f, overshootEase);
                pAnim.Duration = duration;
                pAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                ps.StartAnimation("P", pAnim);
            }, semantic: true);
        }

        private sealed class ComboBoxMotionState(ComboBox combo)
        {
            private bool _attached;
            private int _openGen;
            private FrameworkElement? _popupBorder;
            private FrameworkElement? _popupContent;
            private AuxTarget? _popupAux;
            private FrameworkElement? _glyph;
            private AuxTarget? _glyphAux;
            private bool _waitingSize;
            private int _queuedOpenGen = -1;
            private int _layoutRetries;
            private Microsoft.UI.Dispatching.DispatcherQueueTimer? _visibilityWatchdog;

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
                _queuedOpenGen = -1;
                _layoutRetries = 0;
                StopWatchdog();
                combo.DropDownOpened -= OnDropDownOpened;
                combo.DropDownClosed -= OnDropDownClosed;
                combo.Unloaded -= OnUnloaded;
                DetachPopupSizeWait();
                _popupAux?.Settle();
                _glyphAux?.Settle();
                RestorePopupLimits(_popupBorder);
            }

            private void OnUnloaded(object sender, RoutedEventArgs e)
            {
                _openGen++;
                _queuedOpenGen = -1;
                _layoutRetries = 0;
                StopWatchdog();
                DetachPopupSizeWait();
                _popupAux?.Settle();
                _glyphAux?.Settle();
                RestorePopupLimits(_popupBorder);
            }

            private void ArmVisibilityWatchdog(int gen, int timeoutMs)
            {
                var dq = combo.DispatcherQueue;
                if (dq is null) return;
                _visibilityWatchdog ??= dq.CreateTimer();
                _visibilityWatchdog.Stop();
                _visibilityWatchdog.Interval = TimeSpan.FromMilliseconds(Math.Max(40, timeoutMs));
                _visibilityWatchdog.IsRepeating = false;
                _visibilityWatchdog.Tick -= OnWatchdogTick;
                _visibilityWatchdog.Tick += OnWatchdogTick;
                _visibilityWatchdog.Start();

                void OnWatchdogTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
                {
                    sender.Tick -= OnWatchdogTick;
                    if (!_attached || gen != _openGen || _popupBorder is null || _popupAux is null) return;
                    if (!combo.IsDropDownOpen)
                    {
                        _popupAux.Settle();
                        return;
                    }
                    DetachPopupSizeWait();
                    _queuedOpenGen = -1;
                    try
                    {
                        if (_popupBorder.ActualHeight >= 1 && _popupBorder.ActualWidth >= 1)
                        {
                            WindowMaterialPalette.ApplyPopupSurface(_popupBorder, combo);
                            PlacePopupOutsideAnchor(_popupBorder, combo);
                        }
                    }
                    catch { }
                    _popupAux.Settle();
                }
            }

            private void StopWatchdog()
            {
                try { _visibilityWatchdog?.Stop(); } catch { }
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
                if (_popupBorder is not null)
                {
                    _popupContent ??= (_popupBorder as Border)?.Child as FrameworkElement
                                     ?? FindDescendantByName(_popupBorder, "ScrollViewer");
                    _popupAux ??= new AuxTarget(_popupBorder, v => ResetDropdownSurface(_popupBorder, v, _popupContent));
                }
            }

            private void OnDropDownOpened(object? sender, object e)
            {
                if (!combo.IsDropDownOpen) return;
                var gen = ++_openGen;
                _layoutRetries = 0;
                StopWatchdog();
                DetachPopupSizeWait();
                EnsureParts();
                AnimateGlyph(open: true);

                if (_popupBorder is null || _popupAux is null) return;
                WindowMaterialPalette.ApplyPopupSurface(_popupBorder, combo);
                // 禁止在等待布局阶段将弹窗置于 Opacity=0；任何情况下都保持可读可见。
                ResetDropdownSurface(_popupBorder, _popupAux.Visual, _popupContent);

                if (!Enabled || QualityLevel == MotionQualityLevel.Off)
                {
                    if (_popupBorder.ActualHeight >= 1 && _popupBorder.ActualWidth >= 1)
                    {
                        PlacePopupOutsideAnchor(_popupBorder, combo);
                    }
                    else
                    {
                        _waitingSize = true;
                        _popupBorder.SizeChanged += OnPopupBorderSizeChanged;
                        QueuePopupOpen(gen);
                        ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
                    }
                    return;
                }

                if (_popupBorder.ActualHeight < 1 || _popupBorder.ActualWidth < 1)
                {
                    _waitingSize = true;
                    _popupBorder.SizeChanged += OnPopupBorderSizeChanged;
                }
                QueuePopupOpen(gen);
                ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
            }

            private void OnPopupBorderSizeChanged(object sender, SizeChangedEventArgs e)
            {
                if (!_waitingSize || !combo.IsDropDownOpen) return;
                if (e.NewSize.Height < 1 || e.NewSize.Width < 1) return;
                DetachPopupSizeWait();
                QueuePopupOpen(_openGen);
            }

            private void QueuePopupOpen(int gen)
            {
                if (_queuedOpenGen == gen) return;
                _queuedOpenGen = gen;
                if (combo.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_queuedOpenGen != gen) return;
                    _queuedOpenGen = -1;
                    if (!_attached || gen != _openGen || !combo.IsDropDownOpen) return;
                    DetachPopupSizeWait();
                    PlayPopupOpen(gen);
                }) != true)
                {
                    _queuedOpenGen = -1;
                    _popupAux?.Settle();
                }
            }

            private void PlayPopupOpen(int gen)
            {
                if (gen != _openGen || _popupBorder is null || _popupAux is null) return;
                if (!combo.IsDropDownOpen) { StopWatchdog(); _popupAux.Settle(); return; }
                WindowMaterialPalette.ApplyPopupSurface(_popupBorder, combo);
                var origin = PlacePopupOutsideAnchor(_popupBorder, combo);
                if (origin.SizeChanged && PopupBlurPolicy.CanDeferPopupLayout(_layoutRetries))
                {
                    _layoutRetries++;
                    _waitingSize = true;
                    _popupBorder.SizeChanged += OnPopupBorderSizeChanged;
                    QueuePopupOpen(gen);
                    ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
                    return;
                }
                StartComboDropdownReveal(_popupAux, _popupBorder, _popupContent, origin);
                ArmVisibilityWatchdog(gen, MotionProfile.DropdownOpen + PopupBlurPolicy.VisibilityWatchdogMs);
            }

            private void OnDropDownClosed(object? sender, object e)
            {
                _openGen++;
                _queuedOpenGen = -1;
                _layoutRetries = 0;
                StopWatchdog();
                DetachPopupSizeWait();
                EnsureParts();
                _popupAux?.Settle();
                RestorePopupLimits(_popupBorder);
                AnimateGlyph(open: false);
            }

            private void AnimateGlyph(bool open)
            {
                if (_glyph is null || _glyphAux is null) return;
                var targetAngle = open ? 180f : 0f;
                var duration = open ? MotionProfile.DropdownOpen : MotionProfile.DropdownClose;
                try
                {
                    if (!Enabled || QualityLevel == MotionQualityLevel.Off || !_glyph.IsLoaded || _glyph.ActualWidth < 1 || _glyph.ActualHeight < 1)
                    {
                        _glyphAux.Cancel();
                        ApplyCenterOrigin(_glyph, _glyphAux.Visual, 0.5f, 0.5f);
                        _glyphAux.Visual.StopAnimation("RotationAngleInDegrees");
                        _glyphAux.Visual.RotationAngleInDegrees = targetAngle;
                        return;
                    }
                    ApplyCenterOrigin(_glyph, _glyphAux.Visual, 0.5f, 0.5f);
                    _glyphAux.Start(duration, (v, compositor) =>
                    {
                        using var anim = compositor.CreateScalarKeyFrameAnimation();
                        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                        anim.InsertKeyFrame(1f, targetAngle, open ? Ease(compositor) : RevealEase(compositor));
                        anim.Duration = TimeSpan.FromMilliseconds(duration);
                        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                        v.StartAnimation("RotationAngleInDegrees", anim);
                    }, semantic: true);
                }
                catch { }
            }
        }

        private sealed class PopupSurfaceMotionState
        {
            private readonly FrameworkElement _surface;
            private readonly FrameworkElement? _content;
            private readonly AuxTarget _aux;
            private bool _attached;
            private bool _waitingSize;
            private int _openGen;
            private int _layoutRetries;
            private Microsoft.UI.Dispatching.DispatcherQueueTimer? _visibilityWatchdog;

            public PopupSurfaceMotionState(FrameworkElement surface)
            {
                _surface = surface;
                _content = (surface as Border)?.Child as FrameworkElement;
                _aux = new AuxTarget(surface, v => ResetDropdownSurface(surface, v, _content));
            }

            public void Attach()
            {
                if (_attached) return;
                _attached = true;
                _surface.Loaded += OnLoaded;
                _surface.Unloaded += OnUnloaded;
                if (_surface.IsLoaded) PlayOrDefer();
            }

            public void Detach()
            {
                if (!_attached) return;
                _attached = false;
                _layoutRetries = 0;
                StopWatchdog();
                _surface.Loaded -= OnLoaded;
                _surface.Unloaded -= OnUnloaded;
                StopSizeWait();
                _aux.Settle();
                RestorePopupLimits(_surface);
            }

            private void OnLoaded(object sender, RoutedEventArgs e) => PlayOrDefer();

            private void OnUnloaded(object sender, RoutedEventArgs e)
            {
                _openGen++;
                _layoutRetries = 0;
                StopWatchdog();
                StopSizeWait();
                _aux.Settle();
                RestorePopupLimits(_surface);
            }

            private void ArmVisibilityWatchdog(int gen, int timeoutMs)
            {
                var dq = _surface.DispatcherQueue;
                if (dq is null) return;
                _visibilityWatchdog ??= dq.CreateTimer();
                _visibilityWatchdog.Stop();
                _visibilityWatchdog.Interval = TimeSpan.FromMilliseconds(Math.Max(40, timeoutMs));
                _visibilityWatchdog.IsRepeating = false;
                _visibilityWatchdog.Tick -= OnWatchdogTick;
                _visibilityWatchdog.Tick += OnWatchdogTick;
                _visibilityWatchdog.Start();

                void OnWatchdogTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
                {
                    sender.Tick -= OnWatchdogTick;
                    if (!_attached || gen != _openGen) return;
                    StopSizeWait();
                    if (_surface.IsLoaded && _surface.ActualHeight >= 1 && _surface.ActualWidth >= 1)
                    {
                        var trigger = ResolveTrigger();
                        WindowMaterialPalette.ApplyPopupSurface(_surface, trigger);
                        PlacePopupOutsideAnchor(_surface, trigger);
                    }
                    _aux.Settle();
                }
            }

            private void StopWatchdog()
            {
                try { _visibilityWatchdog?.Stop(); } catch { }
            }

            private void StopSizeWait()
            {
                if (_waitingSize)
                {
                    _surface.SizeChanged -= OnSizeChanged;
                    _waitingSize = false;
                }
            }

            private void PlayOrDefer()
            {
                var gen = ++_openGen;
                _layoutRetries = 0;
                StopWatchdog();
                StopSizeWait();
                WindowMaterialPalette.ApplyPopupSurface(_surface, ResolveTrigger());
                // 禁止等待期间隐形（Opacity = 0），始终以可读态完成排版兜底。
                ResetDropdownSurface(_surface, _aux.Visual, _content);
                if (_surface.ActualHeight < 1 || _surface.ActualWidth < 1)
                {
                    _waitingSize = true;
                    _surface.SizeChanged += OnSizeChanged;
                    ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
                    _surface.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (_waitingSize && gen == _openGen)
                        {
                            StopSizeWait();
                            if (_surface.ActualHeight >= 1 && _surface.ActualWidth >= 1) PlayOpen(gen);
                            else _aux.Settle();
                        }
                    });
                    return;
                }
                PlayOpen(gen);
            }

            private void OnSizeChanged(object sender, SizeChangedEventArgs e)
            {
                if (!_waitingSize || !_surface.IsLoaded) return;
                if (e.NewSize.Height < 1 || e.NewSize.Width < 1) return;
                StopSizeWait();
                PlayOpen(_openGen);
            }

            private void PlayOpen(int gen)
            {
                if (gen != _openGen || !_surface.IsLoaded) { StopWatchdog(); _aux.Settle(); return; }
                var trigger = ResolveTrigger();
                WindowMaterialPalette.ApplyPopupSurface(_surface, trigger);
                var origin = PlacePopupOutsideAnchor(_surface, trigger);
                if (origin.SizeChanged && PopupBlurPolicy.CanDeferPopupLayout(_layoutRetries))
                {
                    _layoutRetries++;
                    _waitingSize = true;
                    _surface.SizeChanged += OnSizeChanged;
                    ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
                    _surface.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (!_waitingSize || gen != _openGen) return;
                        StopSizeWait();
                        PlayOpen(gen);
                    });
                    return;
                }
                StartComboDropdownReveal(_aux, _surface, _content, origin);
                ArmVisibilityWatchdog(gen, MotionProfile.DropdownOpen + PopupBlurPolicy.VisibilityWatchdogMs);
            }

            private FrameworkElement? ResolveTrigger() =>
                FindOwningPopup(_surface)?.PlacementTarget as FrameworkElement ??
                (_surface.XamlRoot?.Content is { } root ? FindOpenFlyoutTarget(root) : null);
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

#if PERFORMANCE_PROBE
    internal static bool ProbeSimulateNavHover(Control ctrl, bool entered)
    {
        if (!NavHoverSpreadStates.TryGetValue(ctrl, out var state)) return false;
        return state.ProbeSetHovered(entered);
    }
#endif

    private sealed class NavHoverSpreadState(Control control)
    {
        private bool _attached;
        private bool _hovered;
        private bool _pressed;
        private float _targetScale;
        private float _targetOpacity;
        private bool _wasSelected;
        private bool _templateQueuePending;
        private long _selectedToken;
        private Grid? _hostGrid;
        private Grid? _spreadClipHost;
        private Border? _spreadSurface;
        private AuxTarget? _surfaceAux;
        private CompositionRoundedRectangleGeometry? _clipGeo;
        private SolidColorBrush? _fallbackLightBrush;
        private SolidColorBrush? _fallbackDarkBrush;

        private bool IsControlSelected => control is NavigationViewItem { IsSelected: true };

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _wasSelected = IsControlSelected;
            control.Loaded += OnLoaded;
            control.Unloaded += OnUnloaded;
            control.AddHandler(UIElement.PointerEnteredEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerEntered, true);
            control.AddHandler(UIElement.PointerExitedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerExited, true);
            control.AddHandler(UIElement.PointerPressedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerPressed, true);
            control.AddHandler(UIElement.PointerReleasedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerReleased, true);
            control.AddHandler(UIElement.PointerCaptureLostEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerCaptureLost, true);
            control.AddHandler(UIElement.PointerCanceledEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerCanceled, true);
            control.ActualThemeChanged += OnActualThemeChanged;
            control.IsEnabledChanged += OnIsEnabledChanged;
            if (control is NavigationViewItem navItem)
            {
                _selectedToken = navItem.RegisterPropertyChangedCallback(NavigationViewItemBase.IsSelectedProperty, (_, _) => OnSelectionChanged());
            }
            if (control.IsLoaded) EnsureParts();
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            control.Loaded -= OnLoaded;
            control.Unloaded -= OnUnloaded;
            control.RemoveHandler(UIElement.PointerEnteredEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerEntered);
            control.RemoveHandler(UIElement.PointerExitedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerExited);
            control.RemoveHandler(UIElement.PointerPressedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerPressed);
            control.RemoveHandler(UIElement.PointerReleasedEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerReleased);
            control.RemoveHandler(UIElement.PointerCaptureLostEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerCaptureLost);
            control.RemoveHandler(UIElement.PointerCanceledEvent, (Microsoft.UI.Xaml.Input.PointerEventHandler)OnPointerCanceled);
            control.ActualThemeChanged -= OnActualThemeChanged;
            control.IsEnabledChanged -= OnIsEnabledChanged;
            if (control is NavigationViewItem navItem && _selectedToken != 0)
            {
                try { navItem.UnregisterPropertyChangedCallback(NavigationViewItemBase.IsSelectedProperty, _selectedToken); }
                catch { }
                _selectedToken = 0;
            }
            TeardownVisuals();
        }

        private void TeardownVisuals()
        {
            if (_spreadClipHost is not null)
            {
                _spreadClipHost.SizeChanged -= OnClipHostSizeChanged;
                try { ElementCompositionPreview.GetElementVisual(_spreadClipHost).Clip = null; } catch { }
            }
            _surfaceAux?.Settle();
            _clipGeo?.Dispose();
            _clipGeo = null;
            if (_hostGrid is not null && _spreadClipHost is not null)
            {
                try { _hostGrid.Children.Remove(_spreadClipHost); } catch { }
            }
            _hostGrid = null;
            _spreadClipHost = null;
            _spreadSurface = null;
            _surfaceAux = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            EnsureParts();
            if (_spreadSurface is null && !_templateQueuePending && control.DispatcherQueue is { } dq)
            {
                _templateQueuePending = true;
                dq.TryEnqueue(() =>
                {
                    _templateQueuePending = false;
                    if (_attached && control.IsLoaded) EnsureParts();
                });
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _hovered = false;
            _pressed = false;
            SettleImmediate();
        }

        private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false)
            {
                _hovered = false;
                _pressed = false;
                SettleImmediate();
            }
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args) => SyncBrushAndRestingOpacity();

        private void OnClipHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdateClip();

        private void EnsureParts()
        {
            if (_spreadSurface is not null && _spreadClipHost is not null)
            {
                // Do not commit the new hover state here: doing so makes the entry
                // animation start at its destination and only the exit appears to move.
                _spreadSurface.Background = ResolveHoverBrush();
                return;
            }
            try { control.ApplyTemplate(); } catch { }

            var hostGrid = ResolveHostPillGrid();
            if (hostGrid is null) return;
            _hostGrid = hostGrid;

            var radius = ResolvePillCornerRadius(hostGrid);
            var clipHost = new Grid
            {
                Name = "OmniNavHoverClipHost",
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            if (hostGrid.RowDefinitions.Count > 1) Grid.SetRowSpan(clipHost, hostGrid.RowDefinitions.Count);
            if (hostGrid.ColumnDefinitions.Count > 1) Grid.SetColumnSpan(clipHost, hostGrid.ColumnDefinitions.Count);

            var surface = new Border
            {
                Name = "OmniNavHoverSpreadSurface",
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                CornerRadius = radius,
                Background = ResolveHoverBrush()
            };
            clipHost.Children.Add(surface);
            hostGrid.Children.Insert(0, clipHost);

            _spreadClipHost = clipHost;
            _spreadSurface = surface;
            _spreadClipHost.SizeChanged += OnClipHostSizeChanged;

            _surfaceAux = new AuxTarget(surface, v =>
            {
                v.StopAnimation("Opacity");
                v.StopAnimation("Scale");
                v.StopAnimation("Scale.X");
                v.StopAnimation("Scale.Y");
                v.Opacity = _targetOpacity;
                v.Scale = new Vector3(_targetScale, _targetScale, 1f);
            });
            _wasSelected = IsControlSelected;
            SettleImmediate();
            UpdateClip();
        }

        private Grid? ResolveHostPillGrid()
        {
            if (control is NavigationViewItem)
            {
                if (FindDescendantByName(control, "NavigationViewItemPresenter") is { } presenter)
                {
                    if (FindDescendantByName(presenter, "LayoutRoot") is Grid layoutGrid) return layoutGrid;
                    if (FindFirstDescendantGrid(presenter) is { } fallbackGrid) return fallbackGrid;
                }
            }
            return FindDescendantByName(control, "LayoutRoot") as Grid ?? FindFirstDescendantGrid(control);
        }

        private static Grid? FindFirstDescendantGrid(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Grid g) return g;
                if (FindFirstDescendantGrid(child) is { } nested) return nested;
            }
            return null;
        }

        private static CornerRadius ResolvePillCornerRadius(Grid hostGrid)
        {
            if (hostGrid.CornerRadius.TopLeft > 0) return hostGrid.CornerRadius;
            if (Application.Current?.Resources.TryGetValue("ControlCornerRadius", out var obj) == true && obj is CornerRadius cr && cr.TopLeft > 0)
            {
                return cr;
            }
            return new CornerRadius(4);
        }

        private Brush ResolveHoverBrush()
        {
            var isDark = control.ActualTheme == ElementTheme.Dark;
            var themeKey = isDark ? "Default" : "Light";
            DependencyObject? node = control;
            while (node is not null)
            {
                if (node is FrameworkElement fe)
                {
                    if (fe.Resources.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
                        tdObj is ResourceDictionary td &&
                        td.TryGetValue("SubtleFillColorSecondaryBrush", out var brushObj) &&
                        brushObj is SolidColorBrush themedBrush)
                    {
                        return themedBrush;
                    }
                    if (fe.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var directObj) &&
                        directObj is SolidColorBrush directBrush)
                    {
                        return directBrush;
                    }
                }
                try { node = VisualTreeHelper.GetParent(node); }
                catch { break; }
            }

            if (Application.Current?.Resources.ThemeDictionaries.TryGetValue(themeKey, out var appTdObj) == true &&
                appTdObj is ResourceDictionary appTd &&
                appTd.TryGetValue("SubtleFillColorSecondaryBrush", out var appBrushObj) &&
                appBrushObj is SolidColorBrush appBrush)
            {
                return appBrush;
            }

            return isDark
                ? (_fallbackDarkBrush ??= new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)))
                : (_fallbackLightBrush ??= new SolidColorBrush(Color.FromArgb(12, 0, 0, 0)));
        }

        private void SyncBrushAndRestingOpacity()
        {
            if (_spreadSurface is null) return;
            _spreadSurface.Background = ResolveHoverBrush();
            if (_surfaceAux is { IsAnimating: false })
            {
                _targetScale = IsControlSelected || _pressed
                    ? MotionProfile.NavigationSelectedScale
                    : (_hovered ? MotionProfile.NavigationHoverScale : 0f);
                _targetOpacity = IsControlSelected || _pressed || _hovered ? 1f : 0f;
                _surfaceAux.Visual.Scale = new Vector3(_targetScale, _targetScale, 1f);
                _surfaceAux.Visual.Opacity = _targetOpacity;
            }
        }

        private void OnSelectionChanged()
        {
            var isSelected = IsControlSelected;
            var wasSelected = _wasSelected;
            _wasSelected = isSelected;
            if (_spreadSurface is null || _surfaceAux is null)
            {
                EnsureParts();
                return;
            }
            _spreadSurface.Background = ResolveHoverBrush();
            if (isSelected == wasSelected)
            {
                SyncBrushAndRestingOpacity();
                return;
            }

            if (isSelected)
            {
                // 新行选中底色立即落位，避免切页时新旧两行底色短时间双亮或滞后于指示条
                _hovered = false;
                _pressed = false;
                _targetScale = MotionProfile.NavigationSelectedScale;
                _targetOpacity = 1f;
                _surfaceAux.Settle();
            }
            else
            {
                // 旧行取消选中时底色同步立即切换清理，不留跨行拖影
                _hovered = false;
                _pressed = false;
                _targetScale = 0f;
                _targetOpacity = 0f;
                _surfaceAux.Settle();
            }
        }

        private void UpdateClip()
        {
            if (_spreadClipHost is null || _hostGrid is null || _spreadClipHost.ActualWidth < 1 || _spreadClipHost.ActualHeight < 1) return;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(_spreadClipHost);
                var radius = ResolvePillCornerRadius(_hostGrid);
                if (_spreadSurface is not null && _spreadSurface.CornerRadius != radius)
                {
                    _spreadSurface.CornerRadius = radius;
                }
                if (_clipGeo is null)
                {
                    _clipGeo = visual.Compositor.CreateRoundedRectangleGeometry();
                    visual.Clip = visual.Compositor.CreateGeometricClip(_clipGeo);
                }
                _clipGeo.Size = new Vector2((float)_spreadClipHost.ActualWidth, (float)_spreadClipHost.ActualHeight);
                _clipGeo.CornerRadius = new Vector2((float)radius.TopLeft, (float)radius.TopRight);
            }
            catch { }
        }

        private void SettleImmediate()
        {
            if (_surfaceAux is null) return;
            _targetScale = IsControlSelected || _pressed
                ? MotionProfile.NavigationSelectedScale
                : (_hovered ? MotionProfile.NavigationHoverScale : 0f);
            _targetOpacity = IsControlSelected || _pressed || _hovered ? 1f : 0f;
            _surfaceAux.Settle();
        }

        private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!control.IsEnabled) return;
            EnsureParts();
            if (_spreadSurface is null || _spreadClipHost is null || _surfaceAux is null) return;
            StartEnterAnimation();
        }

        private void StartEnterAnimation()
        {
            EnsureParts();
            if (_spreadSurface is null || _spreadClipHost is null || _surfaceAux is null) return;
            _hovered = true;
            UpdateClip();

            if (IsControlSelected)
            {
                // 已选中项保持完整 100% 背景。
                TransitionSurfaceTo(
                    targetScale: MotionProfile.NavigationSelectedScale,
                    targetOpacity: 1f,
                    durationMs: MotionProfile.NavigationSelectDuration,
                    isEnterCurve: true);
                return;
            }

            // Only the injected background expands from the center; content and hit testing stay fixed.
            TransitionSurfaceTo(
                targetScale: MotionProfile.NavigationHoverScale,
                targetOpacity: 1f,
                durationMs: MotionProfile.NavigationHoverDuration,
                isEnterCurve: true);
        }

#if PERFORMANCE_PROBE
        internal bool ProbeSetHovered(bool entered)
        {
            EnsureParts();
            if (_spreadSurface is null || _surfaceAux is null) return false;
            if (entered) StartEnterAnimation();
            else StartExitAnimation();
            return true;
        }
#endif

        private void OnPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => StartExitAnimation();

        private void OnPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!control.IsEnabled) return;
            EnsureParts();
            _pressed = true;
            TransitionSurfaceTo(MotionProfile.NavigationSelectedScale, 1f, MotionProfile.NavigationSelectDuration, true);
            if (IsControlSelected)
            {
                PulseActiveNavPillPress();
            }
        }

        private void OnPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!_pressed) return;
            _pressed = false;
            if (IsControlSelected) return;
            TransitionSurfaceTo(_hovered ? MotionProfile.NavigationHoverScale : 0f, _hovered ? 1f : 0f,
                _hovered ? MotionProfile.NavigationSelectDuration : 90, _hovered);
        }

        private void OnPointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => StartExitAnimation();

        private void OnPointerCanceled(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            => StartExitAnimation();

        private void StartExitAnimation()
        {
            _hovered = false;
            _pressed = false;
            if (_surfaceAux is null || _spreadSurface is null) return;
            if (IsControlSelected)
            {
                // 06.3：选中后即使鼠标离开，背景仍保持 100%
                TransitionSurfaceTo(
                    targetScale: MotionProfile.NavigationSelectedScale,
                    targetOpacity: 1f,
                    durationMs: MotionProfile.NavigationSelectDuration,
                    isEnterCurve: true);
                return;
            }

            // The hover background is gone within the 100ms interaction budget.
            TransitionSurfaceTo(
                targetScale: 0f,
                targetOpacity: 0f,
                durationMs: Math.Min(90, MotionProfile.NavigationHoverExitDuration),
                isEnterCurve: false);
        }

        private void TransitionSurfaceTo(float targetScale, float targetOpacity, int durationMs, bool isEnterCurve)
        {
            if (_surfaceAux is null || _spreadSurface is null) return;
            _targetScale = targetScale;
            _targetOpacity = targetOpacity;
            UpdateClip();
            var w = (float)_spreadSurface.ActualWidth;
            var h = (float)_spreadSurface.ActualHeight;
            if (!Enabled || QualityLevel == MotionQualityLevel.Off || !control.IsLoaded || w < 1f || h < 1f)
            {
                _surfaceAux.Settle();
                return;
            }

            var effDurMs = QualityLevel == MotionQualityLevel.Light ? Math.Min(durationMs, 150) : durationMs;
            var duration = TimeSpan.FromMilliseconds(effDurMs);
            _surfaceAux.Start(effDurMs, (v, compositor) =>
            {
                var ease = isEnterCurve ? Ease(compositor) : NaturalExitEase(compositor);
                v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sc.InsertKeyFrame(1f, new Vector3(targetScale, targetScale, 1f), ease);
                sc.Duration = duration;
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, targetOpacity, ease);
                op.Duration = duration;
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);
            }, semantic: true);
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

        public void SetImmediateVisibility(bool visible)
        {
            _visible = visible;
            Settle();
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
