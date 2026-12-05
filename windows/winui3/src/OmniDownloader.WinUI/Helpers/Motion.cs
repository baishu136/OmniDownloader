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

    private static readonly ConditionalWeakTable<Border, object> FeedbackTargets = new();
    private static readonly List<WeakReference<Border>> FeedbackSurfaces = new();
    private static readonly ConditionalWeakTable<UIElement, object> PressScaleTargets = new();
    private static readonly Microsoft.UI.Xaml.Input.PointerEventHandler PressPressedHandler = OnInteractivePointerPressed;
    private static readonly Microsoft.UI.Xaml.Input.PointerEventHandler PressReleasedHandler = OnInteractivePointerReleased;
    private static readonly ConditionalWeakTable<SolidColorBrush, ColorTarget> ColorTargets = new();
    private static readonly List<WeakReference<ColorTarget>> ActiveColors = new();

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
    internal static int ActiveAnimationCount { get { lock (Gate) { PruneActiveLocked(); return Active.Count(w => w.TryGetTarget(out var t) && t.IsAnimating); } } }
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

    private static void ApplyFeedback(Border border)
    {
        var enabled = Enabled;
        try
        {
            border.BackgroundTransition ??= new BrushTransition();
            var targetBgDuration = TimeSpan.FromMilliseconds(enabled ? MotionProfile.State : 0);
            if (border.BackgroundTransition.Duration != targetBgDuration)
            {
                border.BackgroundTransition.Duration = targetBgDuration;
            }
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("feedback-bg-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, enabled, ex.Message);
        }

        try
        {
            var groups = VisualStateManager.GetVisualStateGroups(border);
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

    private static void BindFeedback(Border border)
    {
        if (!FeedbackTargets.TryGetValue(border, out _))
        {
            FeedbackTargets.Add(border, new object());
            FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out _));
            FeedbackSurfaces.Add(new(border));
        }
        ApplyFeedback(border);
    }

    private static void UpdateFeedback()
    {
        FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in FeedbackSurfaces.ToArray())
        {
            if (weak.TryGetTarget(out var border))
            {
                try { if (GetFeedback(border)) ApplyFeedback(border); }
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
            if (d is not Border border) return;
            border.Loaded -= FeedbackLoaded;
            if ((bool)e.NewValue)
            {
                border.Loaded += FeedbackLoaded;
                if (border.IsLoaded) BindFeedback(border);
            }
        }));

    private static void FeedbackLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Border border) return;
        var now = Environment.TickCount64;
        if (!Coordinator.OsAnimationsEnabled && unchecked(now - Volatile.Read(ref _lastLoadedSyncTickMs)) >= 250)
        {
            Volatile.Write(ref _lastLoadedSyncTickMs, now);
            RefreshSystemPreference("feedback-loaded");
        }
        BindFeedback(border);
    }

    public static bool GetFeedback(DependencyObject element) => (bool)element.GetValue(FeedbackProperty);
    public static void SetFeedback(DependencyObject element, bool value) => element.SetValue(FeedbackProperty, value);

    /// <summary>
    /// 控件交互微缩放反馈（纯合成层 Scale 动画，零布局重算，响应快速打断并在关闭动效时自动跳过）。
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
    }

    private static void DetachPressFeedback(UIElement element)
    {
        if (!PressScaleTargets.Remove(element)) return;
        element.RemoveHandler(UIElement.PointerPressedEvent, PressPressedHandler);
        element.RemoveHandler(UIElement.PointerReleasedEvent, PressReleasedHandler);
        element.RemoveHandler(UIElement.PointerCanceledEvent, PressReleasedHandler);
        element.RemoveHandler(UIElement.PointerCaptureLostEvent, PressReleasedHandler);
        element.RemoveHandler(UIElement.PointerExitedEvent, PressReleasedHandler);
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
        while (animate && Enabled && window.AppWindow.IsVisible)
        {
            cancel.ThrowIfCancellationRequested();
            var progress = Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds / 240);
            var eased = 1 - Math.Pow(1 - progress, 3);
            var height = (int)Math.Round(from + (to - from) * eased);
            if (height != last) { window.AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height)); last = height; }
            if (progress >= 1) return;
            await Task.Delay(16, cancel);
        }
        cancel.ThrowIfCancellationRequested();
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(width, to));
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
                KeySpline = new KeySpline { ControlPoint1 = new(EaseOutX1, 1), ControlPoint2 = new(EaseOutX2, 1) }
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
        { if (d is UIElement element) SetVisible(element, (bool)e.NewValue, MotionProfile.Panel, 4); }));
    public static bool GetExpanded(DependencyObject element) => (bool)element.GetValue(ExpandedProperty);
    public static void SetExpanded(DependencyObject element, bool value) => element.SetValue(ExpandedProperty, value);

    private sealed class Target
    {
        public readonly UIElement Element;
        private readonly Visual _visual;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private bool _visible;
        private bool _position;
        private bool _hitTest;
        private Vector3 _destination;
        private bool _prepared;
        private Action? _settled;
        private long _batchStartedMs;
        private int _batchBudgetMs;

        public bool IsAnimating => (_batch is not null && !IsBatchTimedOut()) || _prepared;

        private bool IsBatchTimedOut()
        {
            if (_batch is null) return false;
            return unchecked(Environment.TickCount64 - _batchStartedMs) > Math.Max(600L, _batchBudgetMs * 3L + 400L);
        }

        public Target(UIElement element)
        {
            Element = element;
            _visible = element.Visibility == Visibility.Visible;
            _hitTest = element.IsHitTestVisible;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            _visual = ElementCompositionPreview.GetElementVisual(element);
            if (element is FrameworkElement fe) fe.Unloaded += (_, _) => Settle();
        }

        private void CancelCompletion()
        {
            _settled = null;
            if (_batch is null) return;
            var batch = _batch; var completion = _completion; _batch = null; _completion = null;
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

        private void Begin(int budgetMs, Action start)
        {
            var batch = _visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            _batchStartedMs = Environment.TickCount64;
            _batchBudgetMs = MotionProfile.Bounded(budgetMs);
            _completion = (_, _) => { if (ReferenceEquals(_batch, batch)) Settle(); };
            batch.Completed += _completion;
            lock (Gate)
            {
                Active.RemoveAll(w => !w.TryGetTarget(out var t) || !t.IsAnimating || ReferenceEquals(t, this));
                Active.Add(new(this));
            }
            try
            {
                start();
                batch.End();
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("target-begin-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                CancelCompletion();
                Settle();
            }
        }

        public void Fade(bool visible, int duration, Vector3 offset, bool arrival, float initialOpacity = 0, int delay = 0, Action? completed = null)
        {
            if (IsBatchTimedOut()) CancelCompletion();
            if (_batch is not null && !_position && _visible == visible)
            {
                if (completed is not null)
                {
                    var previous = _settled;
                    _settled = previous is null ? completed : () => { previous(); completed(); };
                }
                if (!Enabled) Settle();
                return;
            }
            var running = _batch is not null;
            _prepared = false;
            if (!running && !arrival && _visible == visible && (Element.Visibility == Visibility.Visible) == visible && (!visible || _visual.Opacity >= .99f)) { completed?.Invoke(); return; }
            CancelCompletion(); _settled = completed; _position = false; _visible = visible; _destination = Vector3.Zero;
            if (!running) _hitTest = Element.IsHitTestVisible;
            Element.IsHitTestVisible = visible && _hitTest;
            if (!Enabled) { Settle(); return; }
            if (visible)
            {
                if (!running) { _visual.Opacity = Math.Clamp(initialOpacity, 0, 1); _visual.Properties.InsertVector3("Translation", offset); }
                Element.Visibility = Visibility.Visible;
            }
            else if (Element.Visibility != Visibility.Visible) { Settle(); return; }
            Begin(duration + delay, () =>
            {
                using var opacity = Scalar(visible ? 1 : 0, duration);
                opacity.DelayTime = TimeSpan.FromMilliseconds(delay);
                _visual.StartAnimation("Opacity", opacity);
                if (offset != Vector3.Zero || running)
                {
                    using var translation = Vector(Vector3.Zero, duration);
                    translation.DelayTime = TimeSpan.FromMilliseconds(delay);
                    _visual.StartAnimation("Translation", translation);
                }
            });
        }

        public void Move(Vector3 destination, bool animate)
        {
            if (IsBatchTimedOut()) CancelCompletion();
            if (_position && _destination == destination && (animate && Enabled || _batch is null)) return;
            CancelCompletion(); _position = true; _visible = true; _destination = destination;
            if (!animate || !Enabled) { Settle(); return; }
            Begin(MotionProfile.Page, () => _visual.StartAnimation("Translation", Vector(destination, MotionProfile.Page)));
        }

        public void Settle()
        {
            var settled = _settled; _settled = null;
            _prepared = false;
            try
            {
                CancelCompletion();
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.Properties.InsertVector3("Translation", _destination);
                if (!_position) _visual.Opacity = _visible ? 1 : 0;
            }
            catch { }
            if (!_position) { Element.Visibility = _visible ? Visibility.Visible : Visibility.Collapsed; Element.IsHitTestVisible = _hitTest; }
            settled?.Invoke();
        }

        public void Prepare(float opacity, Vector3 offset)
        {
            CancelCompletion(); _prepared = true; _position = false; _visible = true; _destination = Vector3.Zero;
            _visual.Opacity = opacity; _visual.Properties.InsertVector3("Translation", offset);
            lock (Gate)
            {
                Active.RemoveAll(w => !w.TryGetTarget(out var t) || !t.IsAnimating || ReferenceEquals(t, this));
                Active.Add(new(this));
            }
        }
    }
}
