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

    private sealed class FeedbackEntry(int baseDurationMs)
    {
        public int BaseDurationMs = baseDurationMs;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, FeedbackEntry> FeedbackTargets = new();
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
    internal static event Action? VisibilitySuppressed;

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

    /// <summary>按当前动效档位缩放动画时长（轻量档约 0.68 倍）。</summary>
    public static int ScaledDuration(int fullMs)
        => IsLightMotion ? MotionProfile.ScaleDuration(fullMs, MotionQualityLevel.Light) : fullMs;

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

    private static readonly ConditionalWeakTable<FrameworkElement, TopHairlineSweepState> TopHairlineStates = new();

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
            TopHairlineStates.GetValue(target, static el => new TopHairlineSweepState(el)).Play();
        }
        catch { }
    }

    internal static void TriggerTopHairlineSweep(FrameworkElement target, int durationMs = 320, bool monochrome = true)
    {
        if (!Enabled || QualityLevel == MotionQualityLevel.Off || !target.IsLoaded) return;
        try
        {
            TopHairlineStates.GetValue(target, static el => new TopHairlineSweepState(el)).Play(durationMs, monochrome);
        }
        catch { }
    }

    internal static void PlayValidationShake(UIElement? target)
    {
        if (target is null || !Enabled || QualityLevel == MotionQualityLevel.Off) return;
        if (target is FrameworkElement { IsLoaded: false }) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(target, true);
            var tv = ElementCompositionPreview.GetElementVisual(target);
            CompositionVectorHelper.AnimateVector3Pulse(
                tv,
                "Translation",
                0,
                new CompositionVectorHelper.Vector3KeyframeStep(new Vector3(-4f, 0f, 0f), ScaledDuration(42), MotionProfile.EnterCurve),
                new CompositionVectorHelper.Vector3KeyframeStep(new Vector3(4f, 0f, 0f), ScaledDuration(52), MotionProfile.EnterCurve),
                new CompositionVectorHelper.Vector3KeyframeStep(new Vector3(-2.5f, 0f, 0f), ScaledDuration(44), MotionProfile.EnterCurve),
                new CompositionVectorHelper.Vector3KeyframeStep(Vector3.Zero, ScaledDuration(42), MotionProfile.NaturalExitCurve));
        }
        catch { }
    }

    private sealed class TopHairlineSweepState : ILivingMotionParticipant
    {
        private readonly FrameworkElement _target;
        private SpriteVisual? _lineVisual;
        private InsetClip? _clip;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completed;
        private long _animUntilMs;
        private int _gen;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        internal TopHairlineSweepState(FrameworkElement target)
        {
            _target = target;
            _target.Unloaded += (_, _) => SettleImmediate();
        }

        internal void Play(int baseDurationMs = 280, bool monochrome = false)
        {
            if (!_target.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                SettleImmediate();
                return;
            }
            var w = (float)_target.ActualWidth;
            if (w < 4f) return;

            var existingChild = ElementCompositionPreview.GetElementChildVisual(_target);
            if (existingChild is not null && !ReferenceEquals(existingChild, _lineVisual)) return;

            CancelBatch();
            var gen = ++_gen;
            try
            {
                var hostVisual = ElementCompositionPreview.GetElementVisual(_target);
                var compositor = hostVisual.Compositor;
                var line = _lineVisual;
                if (line is null)
                {
                    line = compositor.CreateSpriteVisual();
                    _clip = compositor.CreateInsetClip(0f, 0f, w, 0f);
                    line.Clip = _clip;
                    _lineVisual = line;
                }
                var brushKey = monochrome ? "TextFillColorPrimaryBrush" : "AccentFillColorDefaultBrush";
                var color = WindowMaterialPalette.ResolveThemeBrush(_target, brushKey) is SolidColorBrush scb
                    ? scb.Color
                    : (_target.ActualTheme == ElementTheme.Dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 23, 25, 28));
                var oldBrush = line.Brush;
                line.Brush = compositor.CreateColorBrush(Color.FromArgb(204, color.R, color.G, color.B));
                try { oldBrush?.Dispose(); } catch { }
                line.Size = new Vector2(w, 1f);
                line.Offset = Vector3.Zero;
                line.Opacity = 0f;
                ElementCompositionPreview.SetElementChildVisual(_target, line);

                _clip ??= compositor.CreateInsetClip(0f, 0f, w, 0f);
                _clip.StopAnimation("RightInset");
                _clip.RightInset = w;

                var durationMs = ScaledDuration(baseDurationMs);
                Volatile.Write(ref _animUntilMs, Environment.TickCount64 + durationMs + 16L);
                RegisterLivingParticipant(this);

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) =>
                {
                    if (gen != _gen || !ReferenceEquals(_batch, batch)) return;
                    SettleImmediate();
                };
                batch.Completed += _completed;

                using var enterEase = CreateBezierEase(compositor, MotionProfile.EnterCurve);
                using var exitEase = CreateBezierEase(compositor, MotionProfile.FadeOutCurve);
                using var sweep = compositor.CreateScalarKeyFrameAnimation();
                sweep.InsertKeyFrame(0f, w);
                sweep.InsertKeyFrame(1f, 0f, enterEase);
                sweep.Duration = TimeSpan.FromMilliseconds(durationMs);
                sweep.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _clip.StartAnimation("RightInset", sweep);

                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0f);
                op.InsertKeyFrame(0.22f, 0.95f, enterEase);
                op.InsertKeyFrame(1f, 0f, exitEase);
                op.Duration = TimeSpan.FromMilliseconds(durationMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                line.StartAnimation("Opacity", op);

                batch.End();
            }
            catch { SettleImmediate(); }
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var completed = _completed;
            _batch = null;
            _completed = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        public void SettleImmediate()
        {
            _gen++;
            Volatile.Write(ref _animUntilMs, 0);
            CancelBatch();
            if (_clip is not null)
            {
                try { _clip.StopAnimation("RightInset"); } catch { }
            }
            if (_lineVisual is not null)
            {
                try
                {
                    _lineVisual.StopAnimation("Opacity");
                    _lineVisual.Opacity = 0f;
                    if (ReferenceEquals(ElementCompositionPreview.GetElementChildVisual(_target), _lineVisual))
                    {
                        ElementCompositionPreview.SetElementChildVisual(_target, null);
                    }
                }
                catch { }
            }
        }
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

    /// <summary>
    /// 持久动效偏好状态（仅反映系统动画设置、诊断覆盖与用户动效等级，不随窗口最小化或隐藏而翻转）。
    /// </summary>
    internal static bool PreferenceEnabled => IsSystemAnimationsEnabled && Coordinator.UserQualityLevel != MotionQualityLevel.Off;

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

    // WinRT 可能从工作线程通知设置变化。不要在回调内持锁读取系统或操作 XAML。
    private static void SettingsChanged(UISettings sender, object args) =>
        RequestSystemPreferenceRefresh("uisettings-event");

    private static void NotifyPreferenceTransition(bool effective)
    {
        if (!effective) SettleActive();
        DispatchUiRefresh(invokePreferencesChanged: true);
    }

    /// <summary>
    /// 处理仅因窗口显隐或后台抑制触发的状态切换：隐藏或抑制时只结算在途动画与背景渐变，
    /// 不修改 <c>_everAppliedDisabledFeedback</c>、不重写控件视觉反馈，也不触发 <see cref="PreferencesChanged"/>。
    /// </summary>
    private static void NotifyVisibilitySuppressionChange(bool suppressedChanged, bool effectiveChanged, bool suppressed)
    {
        if (MotionCoordinator.ResolveVisibilitySuppressionNotification(suppressedChanged, effectiveChanged, suppressed)
            != MotionNotificationKind.VisibilitySuppressionOnly)
        {
            return;
        }
        var dispatcher = _resourceDispatcher ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        void Run()
        {
            SettleActive();
            try { VisibilitySuppressed?.Invoke(); }
            catch (Exception ex) { WindowMaterialTrace.MarkMotion("suppress-event-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message); }
        }
        if (dispatcher is null || dispatcher.HasThreadAccess)
        {
            Run();
        }
        else
        {
            dispatcher.TryEnqueue(Run);
        }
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
        var enabled = PreferenceEnabled;
        if (!enabled) _everAppliedDisabledFeedback = true;
        var baseDurationMs = FeedbackTargets.TryGetValue(surface, out var entry) ? entry.BaseDurationMs : MotionProfile.State;
        var brushMs = enabled ? MotionProfile.ScaleDuration(baseDurationMs, Coordinator.UserQualityLevel) : 0;
        try
        {
            SetBrushTransitionDuration(surface, TimeSpan.FromMilliseconds(brushMs));
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("feedback-bg-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, enabled, ex.Message);
        }

        if (enabled && !_everAppliedDisabledFeedback && Coordinator.UserQualityLevel == MotionQualityLevel.Full) return;

        try
        {
            var groups = VisualStateManager.GetVisualStateGroups(surface);
            var targetDuration = new Duration(TimeSpan.FromMilliseconds(brushMs));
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

    internal static void RegisterBrushTransition(FrameworkElement surface, int fullDurationMs = MotionProfile.State)
    {
        var clamped = Math.Max(0, fullDurationMs);
        if (FeedbackTargets.TryGetValue(surface, out var existing))
        {
            existing.BaseDurationMs = clamped;
        }
        else
        {
            FeedbackTargets.Add(surface, new FeedbackEntry(clamped));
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
        SetFeedback(surface, true);
        ApplyFeedback(surface);
    }

    internal static void SyncBrushTransition(FrameworkElement surface, int fullDurationMs = MotionProfile.State)
    {
        var brushMs = PreferenceEnabled ? MotionProfile.ScaleDuration(Math.Max(0, fullDurationMs), Coordinator.UserQualityLevel) : 0;
        try { SetBrushTransitionDuration(surface, TimeSpan.FromMilliseconds(brushMs)); } catch { }
    }

    private static void BindFeedback(FrameworkElement surface)
    {
        if (!FeedbackTargets.TryGetValue(surface, out _))
        {
            FeedbackTargets.Add(surface, new FeedbackEntry(MotionProfile.State));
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
                else ApplyFeedback(surface);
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
            var isCompact = element is FrameworkElement cfe && cfe.ActualWidth > 0 && cfe.ActualHeight > 0
                && cfe.ActualWidth <= 240 && cfe.ActualHeight <= 56;
            if (!pressed && isCompact)
            {
                using var spring = visual.Compositor.CreateSpringVector3Animation();
                spring.DampingRatio = 0.78f;
                spring.Period = TimeSpan.FromMilliseconds(42);
                spring.FinalValue = Vector3.One;
                spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Scale", spring);
                return;
            }
            using var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
            using var ease = Ease(visual.Compositor);
            anim.InsertExpressionKeyFrame(0, "this.StartingValue");
            anim.InsertKeyFrame(1, targetScale, ease);
            anim.Duration = TimeSpan.FromMilliseconds(pressed ? MotionProfile.Feedback : MotionProfile.PressRelease);
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Scale", anim);
        }
        catch { }
    }

    public static void Suppress(bool value)
    {
        var (suppressedChanged, effectiveChanged, _) = Coordinator.SetExplicitSuppress(value);
        if (suppressedChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("explicit-suppress", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled, $"value={value}");
            NotifyVisibilitySuppressionChange(suppressedChanged, effectiveChanged, Coordinator.IsSuppressed);
        }
    }

    internal static void SetWindowVisibility(object window, bool visible)
    {
        var (suppressedChanged, effectiveChanged, _) = Coordinator.SetWindowVisibility(window, visible);
        if (suppressedChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("window-visibility", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled, $"visible={visible}:count={Coordinator.VisibleWindowCount}");
            NotifyVisibilitySuppressionChange(suppressedChanged, effectiveChanged, Coordinator.IsSuppressed);
        }
        if (visible)
        {
            RefreshSystemPreference("window-visible");
        }
    }

    internal static void RemoveWindow(object window)
    {
        var (suppressedChanged, effectiveChanged, _) = Coordinator.RemoveWindow(window);
        if (suppressedChanged || effectiveChanged)
        {
            WindowMaterialTrace.MarkMotion("window-removed", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, Coordinator.OsAnimationsEnabled, $"count={Coordinator.VisibleWindowCount}");
            NotifyVisibilitySuppressionChange(suppressedChanged, effectiveChanged, Coordinator.IsSuppressed);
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

    internal static bool IsSuppressed => Coordinator.IsSuppressed;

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

        SettlePageTransition(outgoingPage, visible: null);
        SettleSubtree(outgoingPage);
        return false;
    }

    /// <summary>
    /// 工作区切页「景深压入 × 顺势接管」(Fluent Depth Handover)：
    /// 新页沿侧边栏顺序方向从景深中压入并接管前景，旧页以更短的加速退散压入背景，全程由合成器驱动。
    /// direction = Math.Sign(NavOrder(target) - NavOrder(previous))：向下切为 +1、向上切为 -1、同级或首次切入为 0。
    /// 保持旧签名兼容：direction 缺省为 1，旧调用方无需改动。
    /// </summary>
    public static void PlayPageTransition(
        UIElement? incomingPage,
        UIElement? outgoingPage,
        ContentPresenter? outgoingHost,
        double savedScrollOffsetY = 0,
        FrameworkElement? layoutContainer = null,
        int direction = 1,
        bool isFirstActivation = false)
    {
        ReleaseOutgoingTransitionHost(outgoingHost);
        PlayPageHandover(incomingPage, outgoingPage, layoutContainer, direction, isFirstActivation);
    }

    /// <summary>兼容旧入口：无容器信息时按页面自身所在宿主执行同一套切页接管。</summary>
    public static void PlayPageEntrance(UIElement? incomingPage, UIElement? outgoingPage = null, int direction = 1)
        => PlayPageHandover(incomingPage, outgoingPage, null, direction, isFirstActivation: false);

    private static readonly ConditionalWeakTable<UIElement, PageTransitionState> PageTransitionStates = new();

    private enum PageTransitionPhase
    {
        Idle,
        Entering,
        Exiting
    }

    /// <summary>
    /// 单个常驻页面的切页状态：代次令牌隔离过期回调，阶段标记区分入场/退场，
    /// 每次都新建独立 <see cref="CompositionScopedBatch"/> 以便动画随时被打断而不影响其它页面。
    /// </summary>
    private sealed class PageTransitionState
    {
        public readonly UIElement Element;
        public readonly Visual Visual;
        public PageTransitionPhase Phase = PageTransitionPhase.Idle;
        public long Generation;
        public CompositionScopedBatch? Batch;
        public TypedEventHandler<object, CompositionBatchCompletedEventArgs>? Completion;

        public PageTransitionState(UIElement element)
        {
            Element = element;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual = ElementCompositionPreview.GetElementVisual(element);
            if (element is FrameworkElement fe) fe.Unloaded += (_, _) =>
            {
                // Unloaded can arrive after a cached page has already been reattached.
                // Only the navigation owner may decide which page is visible.
                if (!fe.IsLoaded) SettlePageTransition(fe, visible: null);
            };
        }

        public void CancelBatch()
        {
            var batch = Batch;
            var completion = Completion;
            Batch = null;
            Completion = null;
            if (batch is null) return;
            try
            {
                if (completion is not null) batch.Completed -= completion;
                batch.Dispose();
            }
            catch { }
        }
    }

    /// <summary>当前是否允许播放侧栏切页过渡动画。</summary>
    internal static bool CanAnimatePageTransition => Enabled && QualityLevel != MotionQualityLevel.Off && !IsAnyWindowDragging;

    /// <summary>
    /// 判断首次激活（或尚无有效布局尺寸）的目标页是否应拆分为“先布局、后起动画”两阶段入场，
    /// 避免首帧冷 Measure/Arrange/模板实例化开销吞掉入场动画前段。
    /// </summary>
    internal static bool ShouldDeferFirstPageTransition(UIElement? page, int direction, bool isFirstActivation)
    {
        if (page is null || !CanAnimatePageTransition) return false;
        if (direction == 0 && isFirstActivation) return false;
        return page is FrameworkElement fe && (isFirstActivation || fe.ActualWidth < 1 || fe.ActualHeight < 1);
    }

    /// <summary>
    /// 为“先布局、后起动画”的冷启动页面准备合成层入场起点（全透明 + 方向偏移），
    /// 同时结算除 <paramref name="outgoingPage"/> 与 <paramref name="incomingPage"/> 之外的过期页面，但不隐藏 <paramref name="outgoingPage"/>。
    /// </summary>
    internal static void PreparePageEnterFrame(UIElement? incomingPage, UIElement? outgoingPage, FrameworkElement? layoutContainer, int direction)
    {
        if (incomingPage is null) return;
        layoutContainer ??= PageContainerOf(incomingPage) ?? PageContainerOf(outgoingPage);
        CollapseStalePages(layoutContainer, incomingPage, outgoingPage);

        var state = PageTransitionStates.GetValue(incomingPage, static el => new PageTransitionState(el));
        ++state.Generation;
        state.Phase = PageTransitionPhase.Entering;
        state.CancelBatch();

        var isFull = QualityLevel == MotionQualityLevel.Full;
        var shift = (isFull ? MotionProfile.PageEnterDistance : MotionProfile.PageEnterDistanceLight) * direction;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(incomingPage, true);
            var visual = state.Visual;
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            visual.Opacity = 0f;
            visual.Properties.InsertVector3("Translation", new Vector3(0f, shift, 0f));
        }
        catch { }
    }

    /// <summary>取消等待布局的冷启动入场页：立即结算并折叠隐藏，避免连点切走时遗留隐身节点。</summary>
    internal static void CollapseDeferredColdPage(UIElement? page)
    {
        if (page is not null) SettlePageTransition(page, visible: false);
    }

    private static void PlayPageHandover(
        UIElement? incomingPage,
        UIElement? outgoingPage,
        FrameworkElement? layoutContainer,
        int direction,
        bool isFirstActivation)
    {
        if (incomingPage is null && outgoingPage is null) return;
        if (incomingPage is not null && ReferenceEquals(incomingPage, outgoingPage))
        {
            SettlePageTransition(incomingPage, visible: true);
            return;
        }

        layoutContainer ??= PageContainerOf(incomingPage) ?? PageContainerOf(outgoingPage);
        // 同屏上限 1 个退场页 + 1 个入场页：本次以外的任何可见页（例如 100ms 内连点遗留的最早退场页）立即结算隐藏
        CollapseStalePages(layoutContainer, incomingPage, outgoingPage);

        var animate = CanAnimatePageTransition;
        // direction == 0 且首次启动（页面刚创建、尚无稳定布局）时直接同步落位，不做无意义的景深位移
        var skip = !animate || (direction == 0 && isFirstActivation);

        if (outgoingPage is not null)
        {
            if (skip) SettlePageTransition(outgoingPage, visible: false);
            else StartPageExit(outgoingPage, direction);
        }
        if (incomingPage is null) return;
        if (skip) SettlePageTransition(incomingPage, visible: true);
        else StartPageEnter(incomingPage, direction);
    }

    private static FrameworkElement? PageContainerOf(UIElement? page) =>
        page is FrameworkElement fe ? fe.Parent as FrameworkElement : null;

    /// <summary>立即结算并隐藏除本次切换双方之外的所有页面，杜绝高速连点造成的叠罗汉。</summary>
    private static void CollapseStalePages(FrameworkElement? host, UIElement? keepA, UIElement? keepB)
    {
        if (host is not Panel panel) return;
        UIElement[] children;
        try { children = panel.Children.OfType<UIElement>().ToArray(); }
        catch { return; }
        foreach (var page in children)
        {
            if (ReferenceEquals(page, keepA) || ReferenceEquals(page, keepB)) continue;
            if (page.Visibility != Visibility.Visible) continue;
            SettlePageTransition(page, visible: false);
        }
    }

    /// <summary>
    /// 立即结算页面合成态：动画停止并归位到可读态（Opacity = 1 / Translation = 0 / Scale = 1）。
    /// <paramref name="visible"/> 为 null 时保留可见性，仅清理动画。
    /// </summary>
    private static void SettlePageTransition(UIElement page, bool? visible)
    {
        var state = PageTransitionStates.GetValue(page, static el => new PageTransitionState(el));
        state.Generation++;
        state.Phase = PageTransitionPhase.Idle;
        state.CancelBatch();
        try
        {
            var visual = state.Visual;
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.CenterPoint = Vector3.Zero;
        }
        catch { }
        if (visible is null) return;
        page.IsHitTestVisible = visible.Value;
        page.Visibility = visible.Value ? Visibility.Visible : Visibility.Collapsed;
        if (!visible.Value)
        {
            // 退场完成后统一落地页内子树动画，避免隐藏页继续占用合成器
            try { SettleSubtree(page); } catch { }
        }
    }

    // A compositor batch may never complete after an interrupted layout. The
    // caller checks the navigation generation before reconciling cached pages.
    internal static bool ReconcilePages(Panel host, UIElement active, bool force)
    {
        bool repaired = false;
        foreach (var child in host.Children)
        {
            var selected = ReferenceEquals(child, active);
            if (!force && child.Visibility == (selected ? Visibility.Visible : Visibility.Collapsed)
                && child.IsHitTestVisible == selected
                && (!PageTransitionStates.TryGetValue(child, out var state) || state.Phase == PageTransitionPhase.Idle))
                continue;
            SettlePageTransition(child, selected);
            Canvas.SetZIndex(child, selected ? 1 : 0);
            repaired = true;
        }
        return repaired;
    }

    private static void ApplyPageTransitionCenter(UIElement page, Visual visual)
    {
        if (page is not FrameworkElement fe) return;
        // A new page has no arranged size yet. Use the stable host without forcing a layout pass.
        if ((fe.ActualWidth < 1 || fe.ActualHeight < 1) && fe.Parent is FrameworkElement host)
            fe = host;
        if (fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
        }
    }

    /// <summary>新页入场：静止页从规范起点压入，动画中途接管页以 this.StartingValue 从实时位置平滑归位。</summary>
    private static void StartPageEnter(UIElement page, int direction)
    {
        var state = PageTransitionStates.GetValue(page, static el => new PageTransitionState(el));
        var wasMoving = state.Phase != PageTransitionPhase.Idle;
        var gen = ++state.Generation;
        state.Phase = PageTransitionPhase.Entering;
        state.CancelBatch();

        var isFull = QualityLevel == MotionQualityLevel.Full;
        var durMs = isFull ? MotionProfile.PageEnterDuration : MotionProfile.PageEnterDurationLight;
        var delayMs = isFull ? MotionProfile.PageEnterDelayMs : 0;
        var shift = (isFull ? MotionProfile.PageEnterDistance : MotionProfile.PageEnterDistanceLight) * direction;
        const float revealT = 0.65f;

        try
        {
            var visual = state.Visual;
            var compositor = visual.Compositor;
            if (!wasMoving)
            {
                // Idle / 已完全隐藏：从 direction * 16 DIP 与全透明起手，全程无缩放
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.Scale = Vector3.One;
                visual.Opacity = 0f;
                visual.Properties.InsertVector3("Translation", new Vector3(0f, shift, 0f));
            }
            // 中途接管（例如 A → B → A 折返）：不重置起点，第 0 帧取 this.StartingValue 平滑拉回目标态

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            state.Batch = batch;
            var completion = new TypedEventHandler<object, CompositionBatchCompletedEventArgs>((_, _) =>
            {
                if (gen != state.Generation || state.Phase != PageTransitionPhase.Entering) return;
                state.Phase = PageTransitionPhase.Idle;
                state.CancelBatch();
                try
                {
                    var v = state.Visual;
                    v.Opacity = 1f;
                    v.Properties.InsertVector3("Translation", Vector3.Zero);
                    v.Scale = Vector3.One;
                }
                catch { }
            });
            state.Completion = completion;
            batch.Completed += completion;

            var duration = TimeSpan.FromMilliseconds(durMs);
            using var ease = CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);

            using (var opacity = compositor.CreateScalarKeyFrameAnimation())
            {
                opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opacity.InsertKeyFrame(revealT, 1f, ease);
                if (revealT < 0.999f) opacity.InsertKeyFrame(1f, 1f);
                opacity.Duration = duration;
                if (delayMs > 0)
                {
                    opacity.DelayTime = TimeSpan.FromMilliseconds(delayMs);
                    opacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                }
                opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Opacity", opacity);
            }

            using (var translation = compositor.CreateVector3KeyFrameAnimation())
            {
                translation.InsertExpressionKeyFrame(0f, "this.StartingValue");
                translation.InsertKeyFrame(1f, Vector3.Zero, ease);
                translation.Duration = duration;
                if (delayMs > 0)
                {
                    translation.DelayTime = TimeSpan.FromMilliseconds(delayMs);
                    translation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                }
                translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Translation", translation);
            }

            batch.End();
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("page-enter-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
            SettlePageTransition(page, visible: true);
        }
    }

    /// <summary>旧页退场：从当前实时态（或在途入场态）直接压入背景退散，结束后只有代次校验通过的原始回调才能隐藏该页。</summary>
    private static void StartPageExit(UIElement page, int direction)
    {
        var state = PageTransitionStates.GetValue(page, static el => new PageTransitionState(el));
        var gen = ++state.Generation;
        state.Phase = PageTransitionPhase.Exiting;
        state.CancelBatch();

        var isFull = QualityLevel == MotionQualityLevel.Full;
        var durMs = isFull ? MotionProfile.PageExitDuration : MotionProfile.PageExitDurationLight;
        var shift = -(isFull ? MotionProfile.PageExitDistance : MotionProfile.PageExitDistanceLight) * direction;

        try
        {
            var visual = state.Visual;
            var compositor = visual.Compositor;
            try { visual.Scale = Vector3.One; } catch { }

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            state.Batch = batch;
            var completion = new TypedEventHandler<object, CompositionBatchCompletedEventArgs>((_, _) =>
            {
                // 过期回调必须静默忽略：期间该页可能已被重新切回（Gen 递增且 Phase = Entering）
                if (gen != state.Generation || state.Phase != PageTransitionPhase.Exiting) return;
                SettlePageTransition(page, visible: false);
            });
            state.Completion = completion;
            batch.Completed += completion;

            var duration = TimeSpan.FromMilliseconds(durMs);
            using var ease = CreateBezierEase(compositor, MotionProfile.PageHandoverExitCurve);
            var endOffset = new Vector3(0f, shift, 0f);

            using (var opacity = compositor.CreateScalarKeyFrameAnimation())
            {
                opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opacity.InsertKeyFrame(1f, 0f, ease);
                opacity.Duration = duration;
                opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Opacity", opacity);
            }

            using (var translation = compositor.CreateVector3KeyFrameAnimation())
            {
                translation.InsertExpressionKeyFrame(0f, "this.StartingValue");
                translation.InsertKeyFrame(1f, endOffset, ease);
                translation.Duration = duration;
                translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Translation", translation);
            }

            batch.End();
        }
        catch (Exception ex)
        {
            WindowMaterialTrace.MarkMotion("page-exit-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
            SettlePageTransition(page, visible: false);
        }
    }

    private static readonly ConditionalWeakTable<UIElement, HorizontalPillSlideState> HorizontalPillStates = new();

    /// <summary>
    /// 通用水平指示滑块（分段筛选器等）：由 GPU 合成层驱动横向位移 + 左缘锚定的宽度形变，
    /// 支持高速连点时以 this.StartingValue 从实时位置/宽度无缝改道，不产生逐帧布局。
    /// </summary>
    public static void SlideHorizontalPill(UIElement pill, double x, double width, bool animate)
        => HorizontalPillStates.GetValue(pill, static el => new HorizontalPillSlideState(el)).Move(x, width, animate);

    private static readonly ConditionalWeakTable<SelectorBar, AnimatedSelectorBarState> AnimatedSelectorBarStates = new();

    /// <summary>
    /// 通用 SelectorBar 跟手滑块：自动压制原生 PART_SelectedPipe，并用合成层绘制 16–28 DIP 短胶囊，
    /// 选中项变化时以 GPU 位移 + 宽度形变平滑跟随（支持连点改道），零逐帧布局。
    /// </summary>
    public static readonly DependencyProperty AnimatedSelectorBarProperty = DependencyProperty.RegisterAttached(
        "AnimatedSelectorBar", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not SelectorBar bar) return;
            if (e?.NewValue is true) AnimatedSelectorBarStates.GetValue(bar, static b => new AnimatedSelectorBarState(b)).Attach();
            else if (AnimatedSelectorBarStates.TryGetValue(bar, out var state)) state.Detach();
        }));
    public static bool GetAnimatedSelectorBar(DependencyObject element) => (bool)element.GetValue(AnimatedSelectorBarProperty);
    public static void SetAnimatedSelectorBar(DependencyObject element, bool value) => element.SetValue(AnimatedSelectorBarProperty, value);

    /// <summary>
    /// 页面动态调整筛选项 MinWidth/Padding/字号或切换语言后调用：
    /// 在下一个低优先级布局回合无动画地把胶囊对齐到当前选中项，避免与真实布局错位一帧。
    /// </summary>
    public static void RefreshAnimatedSelectorBar(SelectorBar? bar)
    {
        if (bar is null) return;
        if (AnimatedSelectorBarStates.TryGetValue(bar, out var state)) state.QueueLayoutUpdate();
    }

    private sealed class AnimatedSelectorBarState : ILivingMotionParticipant
    {
        private const float PillHeight = 3f;
        private const float PillRadius = 1.5f;
        private const float PillBottomInset = 4f;
        private const int MaxSuppressDepth = 14;

        private readonly SelectorBar _bar;
        private readonly HashSet<FrameworkElement> _hiddenNative = new();
        private readonly List<(DependencyObject Target, long Token)> _nativeCallbacks = new();
        private readonly HashSet<SelectorBarItem> _hookedItems = new();
        private ShapeVisual? _visual;
        private ShapeVisual? _pill;
        private CompositionRoundedRectangleGeometry? _geometry;
        private CompositionSpriteShape? _shape;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _batchHandler;
        private Vector3 _targetOffset;
        private float _targetWidth = 18f;
        private bool _positioned;
        private bool _attached;
        private bool _animating;
        private bool _layoutUpdateQueued;
        private bool _settleAfterAnimation;

        public AnimatedSelectorBarState(SelectorBar bar) => _bar = bar;

        public bool IsAnimating => _animating;

        public void SettleImmediate() => Update(animate: false);

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _bar.Loaded += OnLoaded;
            _bar.Unloaded += OnUnloaded;
            _bar.SelectionChanged += OnSelectionChanged;
            _bar.SizeChanged += OnSizeChanged;
            _bar.ActualThemeChanged += OnActualThemeChanged;
            Motion.PreferencesChanged += OnPreferencesChanged;
            if (_bar.IsLoaded) OnLoaded(_bar, null!);
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _bar.Loaded -= OnLoaded;
            _bar.Unloaded -= OnUnloaded;
            _bar.SelectionChanged -= OnSelectionChanged;
            _bar.SizeChanged -= OnSizeChanged;
            _bar.ActualThemeChanged -= OnActualThemeChanged;
            Motion.PreferencesChanged -= OnPreferencesChanged;
            foreach (var item in _hookedItems) item.SizeChanged -= OnItemSizeChanged;
            _hookedItems.Clear();
            DestroyVisual();
            ClearNativeCallbacks();
            _hiddenNative.Clear();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 缓存页面二次进入时 _visual 已在 Unloaded 销毁，这里按需重建并重新压制原生滑块。
            EnsureVisual();
            HookItems();
            SuppressNativePipes();
            QueueDeferredSuppress();
            Update(animate: false);
            QueueLayoutUpdate();
        }

        /// <summary>仅销毁合成对象；保留 <c>_bar.Loaded</c> 订阅，缓存页再次进入时自动重建滑块。</summary>
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            DestroyVisual();
            ClearNativeCallbacks();
            _hiddenNative.Clear();
            _positioned = false;
            _animating = false;
        }

        private void OnSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            HookItems();
            SuppressNativePipes();
            QueueDeferredSuppress();
            Update(animate: true);
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => QueueLayoutUpdate();

        private void OnItemSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 任意子项宽度变化（含左侧「全部 (25)」位数增减、MinWidth 预留生效、语言切换后文字变长）
            // 都会移动选中项的 origin.X，因此不能再只处理选中项本身。
            QueueLayoutUpdate();
        }

        /// <summary>
        /// 合并同一布局回合内的多次 SizeChanged，等 Arrange 完成后再无动画对齐一次。
        /// 低优先级回调保证此时 TransformToVisual 已拿到最终坐标。
        /// </summary>
        internal void QueueLayoutUpdate()
        {
            if (!_attached || _layoutUpdateQueued) return;
            _layoutUpdateQueued = true;
            var queue = _bar.DispatcherQueue;
            if (queue is null)
            {
                _layoutUpdateQueued = false;
                Update(animate: false);
                return;
            }
            if (!queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    _layoutUpdateQueued = false;
                    if (_animating)
                    {
                        // 滑动动画进行中直接 Settle 会让胶囊瞬移；等本批动画结束再校正。
                        _settleAfterAnimation = true;
                        return;
                    }
                    Update(animate: false);
                }))
            {
                _layoutUpdateQueued = false;
            }
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args) => UpdateAccent();

        private void OnPreferencesChanged()
        {
            if (_visual is null) return;
            UpdateAccent();
            if (!Enabled) SettleImmediate();
        }

        private void HookItems()
        {
            foreach (var item in _bar.Items.OfType<SelectorBarItem>())
            {
                if (_hookedItems.Add(item)) item.SizeChanged += OnItemSizeChanged;
            }
        }

        private void EnsureVisual()
        {
            if (_visual is not null) return;
            try
            {
                var host = ElementCompositionPreview.GetElementVisual(_bar);
                var compositor = host.Compositor;
                _geometry = compositor.CreateRoundedRectangleGeometry();
                _geometry.CornerRadius = new Vector2(PillRadius, PillRadius);
                _geometry.Size = new Vector2(18f, PillHeight);
                _shape = compositor.CreateSpriteShape(_geometry);
                _shape.FillBrush = compositor.CreateColorBrush(ResolveAccentColor());

                _pill = compositor.CreateShapeVisual();
                _pill.Size = new Vector2(18f, PillHeight);
                _pill.CenterPoint = new Vector3(9f, PillHeight * 0.5f, 0f);
                _pill.Shapes.Add(_shape);

                _visual = compositor.CreateShapeVisual();
                _visual.Size = new Vector2(Math.Max(1f, (float)_bar.ActualWidth), Math.Max(1f, (float)_bar.ActualHeight));
                _visual.Children.InsertAtTop(_pill);
                ElementCompositionPreview.SetElementChildVisual(_bar, _visual);
            }
            catch { }
        }

        private void DestroyVisual()
        {
            CancelBatch();
            try { ElementCompositionPreview.SetElementChildVisual(_bar, null); } catch { }
            try { _visual?.Children.RemoveAll(); } catch { }
            ObserveAccent(null);
            _pill = null;
            _geometry = null;
            _shape = null;
            _visual = null;
        }

        private SolidColorBrush? _accentSource;
        private long _accentToken;

        private void ObserveAccent(SolidColorBrush? brush)
        {
            if (ReferenceEquals(brush, _accentSource)) return;
            _accentSource?.UnregisterPropertyChangedCallback(SolidColorBrush.ColorProperty, _accentToken);
            _accentSource = brush;
            if (brush is not null)
                _accentToken = brush.RegisterPropertyChangedCallback(SolidColorBrush.ColorProperty, (_, _) =>
                {
                    if (_shape?.FillBrush is CompositionColorBrush fill) fill.Color = brush.Color;
                });
        }

        private Color ResolveAccentColor()
        {
            try
            {
                if (WindowMaterialPalette.ResolveThemeBrush(_bar, "AccentFillColorDefaultBrush") is SolidColorBrush accent)
                {
                    // 合成器仅复制初始颜色，在可见期间同步共享画刷的后续变色。
                    ObserveAccent(accent);
                    return accent.Color;
                }
            }
            catch { }
            return Color.FromArgb(255, 96, 205, 255);
        }

        private void UpdateAccent()
        {
            try
            {
                if (_shape?.FillBrush is CompositionColorBrush fill) fill.Color = ResolveAccentColor();
            }
            catch { }
        }

        private void Update(bool animate)
        {
            if (_visual is null || _pill is null || _geometry is null || _shape is null) return;
            if (_bar.SelectedItem is not SelectorBarItem selected || selected.ActualWidth < 1) return;
            try
            {
                _visual.Size = new Vector2(Math.Max(1f, (float)_bar.ActualWidth), Math.Max(1f, (float)_bar.ActualHeight));
                var origin = selected.TransformToVisual(_bar).TransformPoint(new Point(0, 0));
                var width = (float)Math.Clamp(selected.ActualWidth * 0.36, 16, 28);
                // 以选中项内部可见内容的渲染中心定位：MinWidth 预留与内边距不会把胶囊推离文字。
                var centerX = ResolveContentCenterX(selected) ?? (origin.X + selected.ActualWidth * 0.5);
                var height = Math.Max(1f, (float)_bar.ActualHeight);
                var y = Math.Max(0f, height - PillBottomInset);
                var targetOffset = new Vector3((float)Math.Max(0d, centerX - width * 0.5), y, 0f);

                _targetWidth = width;
                _pill.Size = new Vector2(width, PillHeight);
                _pill.CenterPoint = new Vector3(width * 0.5f, PillHeight * 0.5f, 0f);

                var travel = _positioned ? MathF.Abs(targetOffset.X - _targetOffset.X) : 0f;
                if (!animate || !Enabled || QualityLevel == MotionQualityLevel.Off || !_positioned || travel < 1f)
                {
                    Settle(targetOffset, width);
                    return;
                }

                var compositor = _pill.Compositor;
                var durationMs = QualityLevel == MotionQualityLevel.Light
                    ? Math.Clamp((int)MathF.Round(135f + MathF.Min(40f, travel / 450f * 40f)), 135, 175)
                    : Math.Clamp((int)MathF.Round(200f + MathF.Min(40f, travel / 450f * 40f)), 200, 240);
                var stretchFactor = Math.Clamp(1.04f + MathF.Min(0.14f, travel / 420f * 0.14f), 1.04f, 1.18f);
                var peakWidth = width * stretchFactor;
                var halfDelta = (peakWidth - width) * 0.5f;
                var duration = TimeSpan.FromMilliseconds(durationMs);

                CancelBatch();
                var batch = TryStartBatch(compositor);
                _pill.Scale = Vector3.One;
                _pill.StopAnimation("Offset");
                _geometry.StopAnimation("Size");
                _geometry.StopAnimation("Offset");

                using var ease = CreateBezierEase(compositor, MotionProfile.EnterCurve);
                using var stretchEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.18f, 1f), new Vector2(0.32f, 1f));

                // 仅通过几何 Size.X 与对称 Offset 表达最高 +18% 微伸展，绝不缩放 ShapeVisual 防止圆角端帽畸变
                using (var size = compositor.CreateVector2KeyFrameAnimation())
                {
                    size.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    size.InsertKeyFrame(0.32f, new Vector2(peakWidth, PillHeight), stretchEase);
                    size.InsertKeyFrame(1f, new Vector2(width, PillHeight), ease);
                    size.Duration = duration;
                    size.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _geometry.StartAnimation("Size", size);
                }
                using (var geoOffset = compositor.CreateVector2KeyFrameAnimation())
                {
                    geoOffset.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    geoOffset.InsertKeyFrame(0.32f, new Vector2(-halfDelta, 0f), stretchEase);
                    geoOffset.InsertKeyFrame(1f, Vector2.Zero, ease);
                    geoOffset.Duration = duration;
                    geoOffset.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _geometry.StartAnimation("Offset", geoOffset);
                }
                using (var offsetSpring = compositor.CreateSpringVector3Animation())
                {
                    offsetSpring.DampingRatio = 0.86f;
                    offsetSpring.Period = TimeSpan.FromMilliseconds(48);
                    offsetSpring.FinalValue = targetOffset;
                    offsetSpring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _pill.StartAnimation("Offset", offsetSpring);
                }

                TryEndBatch(batch);
                _targetOffset = targetOffset;
                _positioned = true;
                _animating = true;
                RegisterLivingParticipant(this);
            }
            catch { }
        }

        /// <summary>
        /// 查找选中项内部的可见文字/内容节点并返回其相对 SelectorBar 的水平中心；
        /// 找不到（模板尚未生成、全部隐藏）时返回 null 由调用方回退到整项中心。
        /// </summary>
        private double? ResolveContentCenterX(SelectorBarItem selected)
        {
            try
            {
                DependencyObject? textNode = null;
                DependencyObject? presenterNode = null;
                var queue = new Queue<DependencyObject>();
                queue.Enqueue(selected);
                var depth = 0;
                while (queue.Count > 0 && depth++ < 96)
                {
                    var node = queue.Dequeue();
                    if (node is TextBlock text && text.ActualWidth >= 1 && text.Opacity > 0.01)
                    {
                        textNode = text;
                        break;
                    }
                    if (presenterNode is null && node is ContentPresenter presenter &&
                        presenter.ActualWidth >= 1 && presenter.Opacity > 0.01)
                    {
                        presenterNode = presenter;
                    }
                    var count = VisualTreeHelper.GetChildrenCount(node);
                    for (var i = 0; i < count; i++)
                    {
                        var child = VisualTreeHelper.GetChild(node, i);
                        if (child is not null) queue.Enqueue(child);
                    }
                }

                if ((textNode ?? presenterNode) is not FrameworkElement target) return null;
                var origin = target.TransformToVisual(_bar).TransformPoint(new Point(0, 0));
                var width = target.ActualWidth;
                if (textNode is TextBlock tb && tb.TextAlignment != TextAlignment.Center &&
                    tb.HorizontalAlignment == HorizontalAlignment.Stretch)
                {
                    // SelectorBarItem 默认模板里的 TextBlock 会横向拉伸且默认左对齐：
                    // 只取 ActualWidth 的中心会把胶囊推到整项中心，而文字仍贴在左侧内边距上。
                    // 等宽 MinWidth 生效后这个偏差最明显，这里改用文本自身 DesiredSize 的中心。
                    var glyphWidth = tb.DesiredSize.Width;
                    if (glyphWidth >= 1 && glyphWidth < width - 0.5) width = glyphWidth;
                }
                return origin.X + width * 0.5;
            }
            catch
            {
                return null;
            }
        }

        private void Settle(Vector3 offset, float width)
        {
            try
            {
                CancelBatch();
                if (_pill is not null)
                {
                    _pill.StopAnimation("Offset");
                    _pill.StopAnimation("Scale");
                    _pill.Scale = Vector3.One;
                    _pill.Offset = offset;
                }
                if (_geometry is not null)
                {
                    _geometry.StopAnimation("Size");
                    _geometry.StopAnimation("Offset");
                    _geometry.Offset = Vector2.Zero;
                    _geometry.Size = new Vector2(width, PillHeight);
                }
            }
            catch { }
            _targetOffset = offset;
            _targetWidth = width;
            _positioned = true;
            _animating = false;
            _settleAfterAnimation = false;
        }

        private CompositionScopedBatch? TryStartBatch(Compositor compositor)
        {
            try
            {
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _batchHandler = (_, _) =>
                {
                    _animating = false;
                    if (ReferenceEquals(_batch, batch)) _batch = null;
                    if (_settleAfterAnimation)
                    {
                        _settleAfterAnimation = false;
                        QueueLayoutUpdate();
                    }
                };
                batch.Completed += _batchHandler;
                return batch;
            }
            catch
            {
                return null;
            }
        }

        private void TryEndBatch(CompositionScopedBatch? batch)
        {
            try { batch?.End(); } catch { }
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var handler = _batchHandler;
            _batch = null;
            _batchHandler = null;
            if (batch is null) return;
            try { if (handler is not null) batch.Completed -= handler; } catch { }
            try { batch.Dispose(); } catch { }
        }

        private void ClearNativeCallbacks()
        {
            foreach (var (target, token) in _nativeCallbacks)
            {
                try { target.UnregisterPropertyChangedCallback(UIElement.OpacityProperty, token); } catch { }
            }
            _nativeCallbacks.Clear();
        }

        /// <summary>延后一帧再压制一次，捕获延迟创建的模板节点。</summary>
        private void QueueDeferredSuppress()
        {
            try
            {
                _bar.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    try
                    {
                        if (_visual is null) return;
                        SuppressNativePipes();
                    }
                    catch { }
                });
            }
            catch { }
        }

        private void SuppressNativePipes()
        {
            try
            {
                Walk(_bar, 0);
            }
            catch { }

            void Walk(DependencyObject node, int depth)
            {
                if (depth > MaxSuppressDepth) return;
                var count = VisualTreeHelper.GetChildrenCount(node);
                for (var i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(node, i);
                    if (child is FrameworkElement fe && IsNativePipe(fe)) Hide(fe);
                    Walk(child, depth + 1);
                }
            }

            void Hide(FrameworkElement element)
            {
                try
                {
                    element.Opacity = 0;
                    element.IsHitTestVisible = false;
                    // 合成层隐藏：WinUI 内部的选中胶囊合成动画无法再把旧滑块显出来，且不修改 Visibility，绝不触发 LayoutCycle。
                    ElementCompositionPreview.GetElementVisual(element).IsVisible = false;
                    if (_hiddenNative.Add(element))
                    {
                        var token = element.RegisterPropertyChangedCallback(UIElement.OpacityProperty, (sender, _) =>
                        {
                            if (sender is UIElement target && target.Opacity > 0.01) target.Opacity = 0;
                        });
                        _nativeCallbacks.Add((element, token));
                    }
                }
                catch { }
            }

            static bool IsNativePipe(FrameworkElement element)
            {
                if (element is SelectorBar or SelectorBarItem or ItemsView) return false;
                var name = element.Name ?? string.Empty;
                if (name.IndexOf("SelectedPipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("SelectionPipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("SelectionIndicator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("SelectionVisual", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
                return element is Microsoft.UI.Xaml.Shapes.Rectangle or Border
                    && element.ActualHeight is > 0 and <= 5
                    && element.ActualWidth > 0
                    && element.VerticalAlignment is VerticalAlignment.Bottom or VerticalAlignment.Stretch;
            }
        }
    }

    private sealed class HorizontalPillSlideState : ILivingMotionParticipant
    {
        private readonly UIElement _pill;
        private readonly Visual _visual;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private long _gen;
        private bool _animating;
        private double _currentX;
        private double _currentWidth;

        public bool IsAnimating => _animating;

        public HorizontalPillSlideState(UIElement pill)
        {
            _pill = pill;
            ElementCompositionPreview.SetIsTranslationEnabled(pill, true);
            _visual = ElementCompositionPreview.GetElementVisual(pill);
        }

        public void SettleImmediate()
        {
            _gen++;
            _animating = false;
            CancelBatch();
            try
            {
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", new Vector3((float)_currentX, 0f, 0f));
            }
            catch { }
        }

        public void Move(double x, double width, bool animate)
        {
            width = Math.Max(1.0, width);
            x = Math.Max(0.0, x);
            var target = new Vector3((float)x, 0f, 0f);
            var canAnimate = animate && Enabled && QualityLevel != MotionQualityLevel.Off && _pill is FrameworkElement { IsLoaded: true };

            if (!canAnimate)
            {
                _gen++;
                _animating = false;
                CancelBatch();
                if (_pill is FrameworkElement idle) idle.Width = width;
                try
                {
                    _visual.StopAnimation("Translation");
                    _visual.StopAnimation("Scale");
                    _visual.Scale = Vector3.One;
                    _visual.Properties.InsertVector3("Translation", target);
                }
                catch { }
                _currentX = x;
                _currentWidth = width;
                return;
            }

            var fromX = _currentWidth > 0 ? _currentX : x;
            var fromWidth = _currentWidth > 0 ? _currentWidth : width;
            var wasAnimating = _animating;
            var gen = ++_gen;
            CancelBatch();

            if (_pill is FrameworkElement fe)
            {
                fe.Width = width;
                if (fe.ActualHeight > 0) _visual.CenterPoint = new Vector3(0f, (float)(fe.ActualHeight * 0.5), 0f);
            }

            if (!wasAnimating)
            {
                // 首帧：左缘锚定在旧位置、宽度先保持旧宽，再形变到新目标
                try
                {
                    _visual.StopAnimation("Translation");
                    _visual.StopAnimation("Scale");
                    _visual.Properties.InsertVector3("Translation", new Vector3((float)fromX, 0f, 0f));
                    _visual.Scale = new Vector3((float)Math.Clamp(fromWidth / width, 0.05, 20.0), 1f, 1f);
                }
                catch { }
            }

            _currentX = x;
            _currentWidth = width;

            var compositor = _visual.Compositor;
            var duration = TimeSpan.FromMilliseconds(MotionProfile.HorizontalPillSlideDuration);
            var ease = CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            var completion = new TypedEventHandler<object, CompositionBatchCompletedEventArgs>((_, _) =>
            {
                if (gen != _gen) return;
                _animating = false;
                CancelBatch();
                try
                {
                    _visual.Scale = Vector3.One;
                    _visual.Properties.InsertVector3("Translation", new Vector3((float)_currentX, 0f, 0f));
                }
                catch { }
            });
            _completion = completion;
            batch.Completed += completion;

            _animating = true;
            RegisterLivingParticipant(this);

            using (var translation = compositor.CreateVector3KeyFrameAnimation())
            {
                translation.InsertExpressionKeyFrame(0f, "this.StartingValue");
                translation.InsertKeyFrame(1f, target, ease);
                translation.Duration = duration;
                translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Translation", translation);
            }

            using (var scale = compositor.CreateVector3KeyFrameAnimation())
            {
                scale.InsertExpressionKeyFrame(0f, "this.StartingValue");
                scale.InsertKeyFrame(1f, Vector3.One, ease);
                scale.Duration = duration;
                scale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Scale", scale);
            }

            batch.End();
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var completion = _completion;
            _batch = null;
            _completion = null;
            if (batch is null) return;
            try
            {
                if (completion is not null) batch.Completed -= completion;
                batch.Dispose();
            }
            catch { }
        }
    }

    /// <summary>侧边栏指示条切换：由主指示条自身在合成层持续弹性滑移并伴随纵向拉伸回弹。</summary>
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

    /// <summary>在合成层隐藏侧边栏指示条并终止未完成的过渡动画。</summary>
    public static void HidePill(UIElement? pill)
    {
        if (pill is null) return;
        var state = PillMotionStates.GetValue(pill, static el => new PillMotionState(el));
        state.Hide();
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
        var last = from;
        try
        {
            if (animate && Enabled && QualityLevel != MotionQualityLevel.Off && window.AppWindow is { IsVisible: true } && from != to)
            {
                var durationMs = Math.Max(1.0, ScaledDuration(MotionProfile.WindowResizeDuration));
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var lastResizeTimestamp = started;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                EventHandler<object>? onRender = null;
                onRender = (_, _) =>
                {
                    if (cancel.IsCancellationRequested || !Enabled || QualityLevel == MotionQualityLevel.Off || window.AppWindow is not { IsVisible: true } appWindow)
                    {
                        tcs.TrySetResult();
                        return;
                    }
                    var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    var progress = Math.Min(1.0, elapsedMs / durationMs);
                    var eased = MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, progress);
                    var height = progress >= 1.0 ? to : (int)Math.Round(from + (to - from) * eased);
                    var sinceLastResizeMs = System.Diagnostics.Stopwatch.GetElapsedTime(lastResizeTimestamp).TotalMilliseconds;
                    if (MotionProfile.ShouldApplyWindowResizeStep(height, last, to, sinceLastResizeMs))
                    {
                        try { appWindow.Resize(new Windows.Graphics.SizeInt32(width, height)); }
                        catch { tcs.TrySetResult(); return; }
                        last = height;
                        lastResizeTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    if (progress >= 1.0)
                    {
                        tcs.TrySetResult();
                    }
                };
                using var reg = cancel.Register(() => tcs.TrySetCanceled(cancel));
                CompositionTarget.Rendering += onRender;
                try
                {
                    await tcs.Task;
                }
                finally
                {
                    CompositionTarget.Rendering -= onRender;
                }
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
        using var ease = Ease(visual.Compositor);
        animation.InsertKeyFrame(1, to, ease);
        animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration));
        animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        return animation;
    }

    /// <summary>优先使用 CompositionColorBrush + this.StartingValue 执行纯 GPU 颜色渐变。</summary>
    public static void AnimateColor(CompositionColorBrush brush, Color color, bool animate = true, int duration = MotionProfile.BackdropSurface)
    {
        if (!animate || !Enabled || QualityLevel == MotionQualityLevel.Off)
        {
            try { brush.StopAnimation("Color"); brush.Color = color; } catch { }
            return;
        }
        try
        {
            var compositor = brush.Compositor;
            var scaledMs = Math.Max(1, ScaledDuration(MotionProfile.Bounded(duration)));
            using var anim = compositor.CreateColorKeyFrameAnimation();
            using var ease = Ease(compositor);
            anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            anim.InsertKeyFrame(1f, color, ease);
            anim.Duration = TimeSpan.FromMilliseconds(scaledMs);
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            brush.StartAnimation("Color", anim);
        }
        catch { try { brush.Color = color; } catch { } }
    }

    public static void AnimateColor(SolidColorBrush brush, Color color, bool animate = true, int duration = MotionProfile.BackdropSurface)
        => ColorTargets.GetValue(brush, b => new ColorTarget(b)).Set(color, animate, duration);

    private sealed class ColorTarget(SolidColorBrush brush)
    {
        internal bool IsAnimating => _storyboard is not null && !IsTimedOut();
        public SolidColorBrush Brush { get; } = brush;
        private Storyboard? _storyboard;
        private EventHandler<object>? _completion;
        private Color _startColor;
        private Color _destination;
        private long _startedTickMs;
        private long _startedTimestamp;
        private int _budgetMs;

        private bool IsTimedOut()
        {
            if (_storyboard is null) return false;
            return unchecked(Environment.TickCount64 - _startedTickMs) > (_budgetMs * 3L + 500L);
        }

        private Color SampleInterpolatedColor()
        {
            if (_storyboard is null || _budgetMs <= 0) return Brush.Color;
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds;
            var progress = Math.Clamp(elapsedMs / _budgetMs, 0.0, 1.0);
            var t = MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, progress);
            var (a, r, g, b) = MotionProfile.InterpolateColorLinear(
                _startColor.A, _startColor.R, _startColor.G, _startColor.B,
                _destination.A, _destination.R, _destination.G, _destination.B,
                t);
            return Color.FromArgb(a, r, g, b);
        }

        public void Set(Color color, bool animate, int duration)
        {
            if (IsTimedOut()) Settle();
            var canAnimate = animate && Enabled && QualityLevel != MotionQualityLevel.Off;
            if (_storyboard is not null && _destination == color && canAnimate)
            {
                return;
            }
            Color current;
            try
            {
                current = _storyboard is not null ? SampleInterpolatedColor() : Brush.Color;
            }
            catch (Exception ex)
            {
                WindowMaterialTrace.MarkMotion("color-read-error", Coordinator.OsAnimationsEnabled, Coordinator.IsSuppressed, true, ex.Message);
                return;
            }
            Stop();
            _destination = color;
            _startColor = current;
            if (!canAnimate || current == color)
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
            var scaledDuration = Math.Max(1, ScaledDuration(MotionProfile.Bounded(duration)));
            var animation = new ColorAnimationUsingKeyFrames
            {
                Duration = new Duration(TimeSpan.FromMilliseconds(scaledDuration)),
                EnableDependentAnimation = false
            };
            // 采样线性光空间关键帧，避免 XAML sRGB 直线插值在深浅主题过渡中段发灰。
            const int segments = 4;
            for (var i = 0; i <= segments; i++)
            {
                var p = i / (double)segments;
                var eased = MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, p);
                var (a, r, g, b) = MotionProfile.InterpolateColorLinear(
                    current.A, current.R, current.G, current.B,
                    color.A, color.R, color.G, color.B,
                    eased);
                animation.KeyFrames.Add(new LinearColorKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(scaledDuration * p)),
                    Value = i == 0 ? current : (i == segments ? color : Color.FromArgb(a, r, g, b))
                });
            }
            Storyboard.SetTarget(animation, Brush);
            Storyboard.SetTargetProperty(animation, "Color");
            var storyboard = new Storyboard();
            storyboard.Children.Add(animation);
            _completion = (_, _) => { if (ReferenceEquals(_storyboard, storyboard)) Settle(); };
            _storyboard = storyboard;
            _startedTickMs = Environment.TickCount64;
            _startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _budgetMs = scaledDuration;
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
        private readonly UIElement _pill;
        private readonly AuxTarget _aux;
        private bool _hasTarget;
        private bool _isHidden = true;
        private bool _hasTranslationInitialized;
        private Vector3 _destination;
        private Vector3 _animFromPos;
        private long _animStartMs;
        private int _animDurMs;

        public PillMotionState(UIElement pill)
        {
            _pill = pill;
            _aux = new AuxTarget(pill, v =>
            {
                v.StopAnimation("Translation");
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");
                _animDurMs = 0;
                _animFromPos = _destination;
                v.Properties.InsertVector3("Translation", _destination);
                _hasTranslationInitialized = true;
                v.Scale = Vector3.One;
                v.Opacity = _isHidden ? 0f : 1f;
            });
            // 初始定位前在合成层置为全透明，避免在 Canvas 默认原点闪现
            _aux.Visual.Opacity = 0f;
        }

        public string Move(Vector3 destination, bool animate)
        {
            var previousDest = _destination;
            var hadTarget = _hasTarget;
            var wasHidden = _isHidden;
            var rowChanged = hadTarget && MathF.Abs(previousDest.Y - destination.Y) >= 1f;
            var isAnimating = _aux.IsAnimating;
            var motionEnabled = Enabled && QualityLevel != MotionQualityLevel.Off;

            if (hadTarget && !wasHidden && !rowChanged && Vector3.DistanceSquared(_destination, destination) < 0.01f && !isAnimating)
            {
                _aux.Settle();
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
                isAnimating);

            if (disposition == PillMoveDisposition.AlignInFlight)
            {
                // 同行布局微调时保留进行中的弹性滑移与拉伸动画，仅在坐标变化时平滑纠正目标坐标
                if (Vector3.DistanceSquared(_destination, destination) > 0.25f)
                {
                    _destination = destination;
                    if (_aux.IsAnimating)
                    {
                        try
                        {
                            var compositor = _aux.Visual.Compositor;
                            using var alignAnim = compositor.CreateVector3KeyFrameAnimation();
                            alignAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                            alignAnim.InsertKeyFrame(1f, destination, Ease(compositor));
                            alignAnim.Duration = TimeSpan.FromMilliseconds(90);
                            alignAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                            _aux.Visual.StartAnimation("Translation", alignAnim);
                        }
                        catch
                        {
                            _aux.Visual.Properties.InsertVector3("Translation", destination);
                        }
                    }
                    else
                    {
                        _aux.Visual.Properties.InsertVector3("Translation", destination);
                    }
                }
                return "align";
            }

            if (disposition == PillMoveDisposition.SettleImmediate)
            {
                _isHidden = false;
                _hasTarget = true;
                _destination = destination;
                _animFromPos = destination;
                _aux.Settle();
                return "settle";
            }

            _isHidden = false;
            var startPos = EstimateLivePosition(previousDest);
            var travelY = MathF.Abs(destination.Y - startPos.Y);
            var (peakScaleX, peakScaleY, squashX, squashY) = PillMotionPolicy.ComputeElasticStretchScale(travelY, QualityLevel);
            var expandMs = PillMotionPolicy.ComputeTravelDurationMs(travelY, QualityLevel, MotionProfile.NavigationIndicatorExpandDuration);

            _hasTarget = true;
            _animFromPos = startPos;
            _destination = destination;
            _animStartMs = Environment.TickCount64;
            _animDurMs = expandMs;

            _aux.Start(expandMs, (v, compositor) =>
            {
                using var ease = Ease(compositor);
                var dur = TimeSpan.FromMilliseconds(expandMs);

                if (!_hasTranslationInitialized)
                {
                    v.Properties.InsertVector3("Translation", startPos);
                    _hasTranslationInitialized = true;
                }
                v.CenterPoint = center;

                // 基于 this.StartingValue 从当前实际合成帧平滑衔接至目标行，支持高速连点折返不瞬移、不留残影
                using var transAnim = compositor.CreateVector3KeyFrameAnimation();
                transAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                transAnim.InsertKeyFrame(1f, destination, ease);
                transAnim.Duration = dur;
                transAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;

                using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                if (travelY >= 4f)
                {
                    using var stretchEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.20f, 1f), new Vector2(0.36f, 1f));
                    scaleAnim.InsertKeyFrame(0.36f, new Vector3(peakScaleX, peakScaleY, 1f), stretchEase);
                    scaleAnim.InsertKeyFrame(0.76f, new Vector3(squashX, squashY, 1f), ease);
                }
                else
                {
                    scaleAnim.InsertKeyFrame(0.50f, new Vector3(peakScaleX, peakScaleY, 1f), ease);
                }
                using var exitEase = NaturalExitEase(compositor);
                scaleAnim.InsertKeyFrame(1f, Vector3.One, exitEase);
                scaleAnim.Duration = dur;
                scaleAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;

                using var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opAnim.InsertKeyFrame(1f, 1f, ease);
                opAnim.Duration = TimeSpan.FromMilliseconds(Math.Min(90, expandMs));
                opAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;

                v.StartAnimation("Translation", transAnim);
                v.StartAnimation("Scale", scaleAnim);
                v.StartAnimation("Opacity", opAnim);
            }, semantic: true);
            return "animate";
        }

        private Vector3 EstimateLivePosition(Vector3 fallback)
        {
            if (!_hasTarget) return fallback;
            if (!_aux.IsAnimating || _animDurMs <= 0) return _destination;
            var t = Math.Clamp((Environment.TickCount64 - _animStartMs) / (double)_animDurMs, 0.0, 1.0);
            var p = (float)MotionProfile.EvaluateCubicBezier(MotionProfile.EnterCurve, t);
            return Vector3.Lerp(_animFromPos, _destination, p);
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
                scaleAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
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
            _aux.Cancel();
            _animDurMs = 0;
            try
            {
                _aux.Visual.StopAnimation("Translation");
                _aux.Visual.StopAnimation("Scale");
                _aux.Visual.StopAnimation("Opacity");
                _aux.Visual.Scale = Vector3.One;
                _aux.Visual.Opacity = 0f;
            }
            catch { }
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
    }
    private static readonly ConditionalWeakTable<ComboBox, ComboBoxMotionState> ComboBoxStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, PopupSurfaceMotionState> PopupSurfaceStates = new();
    private static readonly ConditionalWeakTable<FrameworkElement, ToolTipMotionState> ToolTipStates = new();
    private static readonly ConditionalWeakTable<InfoBadge, BadgeMotionState> BadgeStates = new();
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

    /// <summary>侧边栏数字角标（InfoBadge）出现/递增脉冲/归零收缩动效。</summary>
    public static readonly DependencyProperty BadgeMotionProperty = DependencyProperty.RegisterAttached(
        "BadgeMotion", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not InfoBadge badge) return;
            if (e?.NewValue is true) BadgeStates.GetValue(badge, b => new BadgeMotionState(b)).Attach();
            else if (BadgeStates.TryGetValue(badge, out var state)) state?.Detach();
        }));
    public static bool GetBadgeMotion(DependencyObject element) => (bool)element.GetValue(BadgeMotionProperty);
    public static void SetBadgeMotion(DependencyObject element, bool value) => element.SetValue(BadgeMotionProperty, value);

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

    /// <summary>暂时抑制 ItemsMotion 的新增项入场动画（筛选切换等整表刷新场景）。</summary>
    public static void BeginSuppressNewItemEntrance(ItemsRepeater? repeater)
    {
        if (repeater is null) return;
        if (RepeaterStates.TryGetValue(repeater, out var state)) state.SetSuppressAddEntrance(true);
    }

    public static void EndSuppressNewItemEntrance(ItemsRepeater? repeater)
    {
        if (repeater is null) return;
        if (RepeaterStates.TryGetValue(repeater, out var state)) state.SetSuppressAddEntrance(false);
    }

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

    /// <summary>通用侧边栏按键选中态：让非 NavigationViewItem 控件复用主导航的悬停扩散、按压回弹与选中底色动效。</summary>
    public static readonly DependencyProperty NavSelectedProperty = DependencyProperty.RegisterAttached(
        "NavSelected", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is Control ctrl && NavHoverSpreadStates.TryGetValue(ctrl, out var state)) state?.OnNavSelectedChanged();
        }));
    public static bool GetNavSelected(DependencyObject element) => (bool)element.GetValue(NavSelectedProperty);
    public static void SetNavSelected(DependencyObject element, bool value) => element.SetValue(NavSelectedProperty, value);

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

    private static DropdownOrigin PlacePopupOutsideAnchor(FrameworkElement surface, FrameworkElement? trigger, bool normalizeTranslation = true)
    {
        if (trigger?.IsLoaded != true || surface.XamlRoot is not { Content: { } rootVisual } root) return default;
        var popup = FindOwningPopup(surface);
        if (popup is null) return default;
        try
        {
            if (normalizeTranslation)
            {
                // 合成位移不参与 XAML TransformToVisual，先归零再量测，保证偏移量不会被重复累加
                try
                {
                    var visual = ElementCompositionPreview.GetElementVisual(surface);
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
            }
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
            var isLight = QualityLevel == MotionQualityLevel.Light;
            var durMs = expanded
                ? (isLight ? MotionProfile.CardExpandDurationLight : MotionProfile.CardExpandDuration)
                : (isLight ? MotionProfile.CardCollapseDurationLight : MotionProfile.CardCollapseDuration);
            var curve = expanded ? MotionProfile.CardExpandCurve : MotionProfile.CardCollapseCurve;
            aux.Start(durMs, (v, compositor) =>
            {
                using var ease = CreateBezierEase(compositor, curve);
                using var anim = compositor.CreateScalarKeyFrameAnimation();
                anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                anim.InsertKeyFrame(1f, targetAngle, ease);
                anim.Duration = TimeSpan.FromMilliseconds(durMs);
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

        /// <summary>
        /// 下拉表面合成态复位：清除动画/裁剪/位移，并把容器合成不透明度设为指定值。
        /// 展开前统一置 0（先隐形 → 再定位 → 最后一次性揭示），收起与兜底置 1（绝不长期隐形）。
        /// </summary>
        private static void ApplyDropdownSurfaceState(Visual containerVisual, FrameworkElement? contentElement, float opacity)
        {
            containerVisual.StopAnimation("Opacity");
            containerVisual.StopAnimation("Translation");
            containerVisual.StopAnimation("Scale");
            containerVisual.Clip = null;
            containerVisual.Opacity = opacity;
            containerVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            containerVisual.Scale = Vector3.One;
            if (contentElement is null) return;
            try
            {
                var contentVisual = ElementCompositionPreview.GetElementVisual(contentElement);
                contentVisual.StopAnimation("Opacity");
                contentVisual.StopAnimation("Translation");
                contentVisual.StopAnimation("Scale");
                contentVisual.Clip = null;
                contentVisual.Opacity = 1f;
                contentVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                contentVisual.Scale = Vector3.One;
            }
            catch { }
        }

        /// <summary>可读态复位：容器与内容全部回到不透明、无裁剪、无位移。</summary>
        private static void ResetDropdownSurface(Visual containerVisual, FrameworkElement? contentElement) =>
            ApplyDropdownSurfaceState(containerVisual, contentElement, 1f);

        /// <summary>定位前隐形态：容器合成不透明度归零，等 PlacePopupOutsideAnchor 完成后再显影。</summary>
        private static void HideDropdownSurface(Visual containerVisual, FrameworkElement? contentElement) =>
            ApplyDropdownSurfaceState(containerVisual, contentElement, 0f);

        // Reveal from the trigger edge without scaling text or fading the frosted plate.
        private static void StartComboDropdownReveal(
            AuxTarget containerAux,
            FrameworkElement surface,
            FrameworkElement? content,
            DropdownOrigin origin)
        {
            if (!Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                ResetDropdownSurface(containerAux.Visual, content);
                return;
            }

            var width = MathF.Ceiling(Math.Max(1f, (float)surface.ActualWidth));
            var height = MathF.Ceiling(Math.Max(1f, (float)surface.ActualHeight));
            var light = QualityLevel == MotionQualityLevel.Light;
            var durMs = light ? PopupBlurPolicy.LightRevealDurationMs : PopupBlurPolicy.RevealDurationMs;
            var radius = surface is Border border ? (float)border.CornerRadius.TopLeft : 0f;

            var minFloor = MathF.Max(radius * 2f, height * (light ? 0.35f : 0.22f));
            var initialHeight = MathF.Min(height, MathF.Ceiling(Math.Max(PopupBlurPolicy.InitialRevealHeight(height, radius, light), minFloor)));
            containerAux.Start(durMs, (v, compositor) =>
            {
                var geometry = compositor.CreateRoundedRectangleGeometry();
                geometry.Size = new Vector2(width, initialHeight);
                geometry.Offset = new Vector2(0, origin.FromBottom ? height - initialHeight : 0);
                geometry.CornerRadius = new Vector2(radius);
                v.Clip = compositor.CreateGeometricClip(geometry);
                v.Opacity = 1f;

                using var ease = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.14f, 0.92f), new Vector2(0.22f, 1f));
                using var reveal = compositor.CreateVector2KeyFrameAnimation();
                reveal.Duration = TimeSpan.FromMilliseconds(durMs);
                reveal.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                reveal.InsertKeyFrame(0f, geometry.Size);
                reveal.InsertKeyFrame(1f, new Vector2(width, height), ease);
                geometry.StartAnimation("Size", reveal);
                if (origin.FromBottom)
                {
                    // Both animations use the same batch and easing to keep the bottom edge fixed.
                    using var offsetReveal = compositor.CreateVector2KeyFrameAnimation();
                    offsetReveal.Duration = reveal.Duration;
                    offsetReveal.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    offsetReveal.InsertKeyFrame(0f, geometry.Offset);
                    offsetReveal.InsertKeyFrame(1f, Vector2.Zero, ease);
                    geometry.StartAnimation("Offset", offsetReveal);
                }
                if (content is not null)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(content, true);
                    var child = ElementCompositionPreview.GetElementVisual(content);
                    child.StopAnimation("Opacity");
                    child.Opacity = 0f;
                    using var op = compositor.CreateScalarKeyFrameAnimation();
                    op.InsertKeyFrame(0f, 0f);
                    op.InsertKeyFrame(1f, 1f, ease);
                    op.Duration = TimeSpan.FromMilliseconds(85);
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    child.StartAnimation("Opacity", op);

                    using var slide = compositor.CreateVector3KeyFrameAnimation();
                    slide.Duration = reveal.Duration;
                    slide.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    slide.InsertKeyFrame(0f, new Vector3(0, origin.FromBottom ? 8f : -8f, 0));
                    slide.InsertKeyFrame(1f, Vector3.Zero, ease);
                    child.StartAnimation("Translation", slide);
                }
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
            private TextBlock? _openSelectionText;
            private ContentPresenter? _contentPresenter;
            private FrameworkElement? _placeholderText;
            private bool _placeholderHiddenByFallback;
            private bool _waitingSize;
            private int _layoutRetries;
            private int _queuedNormalGen = -1;
            private bool _overlapGuardAttached;
            private bool _overlapGuardBusy;
            private int _overlapAdjustCount;
            private double _overlapLastX = double.NaN;
            private double _overlapLastY = double.NaN;
            private Microsoft.UI.Dispatching.DispatcherQueueTimer? _visibilityWatchdog;

            private static bool Animated => Enabled && QualityLevel != MotionQualityLevel.Off;

            public void Attach()
            {
                if (_attached) return;
                _attached = true;
                combo.Loaded += OnComboLoaded;
                combo.DropDownOpened += OnDropDownOpened;
                combo.DropDownClosed += OnDropDownClosed;
                combo.SelectionChanged += OnSelectionChanged;
                combo.Unloaded += OnUnloaded;
                if (combo.IsLoaded) EnsureParts();
            }

            public void Detach()
            {
                if (!_attached) return;
                _attached = false;
                _layoutRetries = 0;
                StopWatchdog();
                combo.Loaded -= OnComboLoaded;
                combo.DropDownOpened -= OnDropDownOpened;
                combo.DropDownClosed -= OnDropDownClosed;
                combo.SelectionChanged -= OnSelectionChanged;
                combo.Unloaded -= OnUnloaded;
                DetachPopupSizeWait();
                DetachOverlapGuard();
                _queuedNormalGen = -1;
                _popupAux?.Settle();
                _glyphAux?.Settle();
                HideOpenSelectionFallback();
                RestorePopupLimits(_popupBorder);
            }

            private void OnUnloaded(object sender, RoutedEventArgs e)
            {
                _openGen++;
                _layoutRetries = 0;
                StopWatchdog();
                DetachPopupSizeWait();
                DetachOverlapGuard();
                _queuedNormalGen = -1;
                _popupAux?.Settle();
                _glyphAux?.Settle();
                HideOpenSelectionFallback();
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
                    // 若动画已正常跑完且未处于等待排版状态，则不打扰；仅在排版阻塞或合成批超时时兜底显影
                    if (!_waitingSize && !_popupAux.IsAnimating) return;
                    DetachPopupSizeWait();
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
                _openSelectionText ??= FindDescendantByName(combo, "OpenSelectionFallbackText") as TextBlock;
                _contentPresenter ??= FindDescendantByName(combo, "ContentPresenter") as ContentPresenter;
                _placeholderText ??= FindDescendantByName(combo, "PlaceholderTextBlock");
                _popupBorder ??= FindDescendantByName(combo, "PopupBorder");
                if (_popupBorder is not null)
                {
                    _popupContent ??= (_popupBorder as Border)?.Child as FrameworkElement
                                     ?? FindDescendantByName(_popupBorder, "ScrollViewer");
                    _popupAux ??= new AuxTarget(_popupBorder, v => ResetDropdownSurface(v, _popupContent));
                }
                PreferLocalPopup();
            }

            private void OnComboLoaded(object sender, RoutedEventArgs e) => EnsureParts();

            // Keep the menu in the same composition tree as the content it blurs.
            private void PreferLocalPopup()
            {
                try
                {
                    var popup = (_popupBorder is not null ? FindOwningPopup(_popupBorder) : null)
                                ?? FindDescendantByName(combo, "Popup") as Microsoft.UI.Xaml.Controls.Primitives.Popup;
                    if (popup is not null && !popup.ShouldConstrainToRootBounds) popup.ShouldConstrainToRootBounds = true;
                }
                catch { }
            }

            private void OnDropDownOpened(object? sender, object e)
            {
                if (!combo.IsDropDownOpen) return;
                var gen = ++_openGen;
                _layoutRetries = 0;
                ResetOverlapBreaker();
                StopWatchdog();
                DetachPopupSizeWait();
                EnsureParts();
                AnimateGlyph(open: true);
                SyncOpenSelectionFallback();

                if (_popupBorder is null || _popupAux is null) return;
                WindowMaterialPalette.ApplyPopupSurface(_popupBorder, combo);

                // 首帧即隐形：在 PlacePopupOutsideAnchor 完成前绝不以原生位置整块露脸，
                // 否则会先全尺寸闪现、下一帧再被瞬移并缩回重播，形成肉眼可见的抽搐。
                // 显影由 PlayPopupOpen（定位后一次性揭示）与 VisibilityWatchdog（超时兜底）共同保证。
                HideDropdownSurface(_popupAux.Visual, _popupContent);
                PlayPopupOpen(gen);
            }

            private void OnPopupBorderSizeChanged(object sender, SizeChangedEventArgs e)
            {
                if (!_waitingSize || !combo.IsDropDownOpen) return;
                if (e.NewSize.Height < 1 || e.NewSize.Width < 1) return;
                DetachPopupSizeWait();
                // 首帧排版完成后再等一个 Normal 优先级 tick，确保原生 ComboBox 的 ArrangePopup 已经落位
                QueueNormalPlacement(_openGen);
            }

            /// <summary>原生排版本就是异步的：拿到有效尺寸后再延后一个 Normal tick 定位，避免被原生重新摆回正中。</summary>
            private void QueueNormalPlacement(int gen)
            {
                if (_queuedNormalGen == gen) return;
                _queuedNormalGen = gen;
                if (combo.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                {
                    if (_queuedNormalGen != gen) return;
                    _queuedNormalGen = -1;
                    if (!_attached || gen != _openGen || !combo.IsDropDownOpen) return;
                    DetachPopupSizeWait();
                    PlayPopupOpen(gen, arrangeSettled: true);
                }) != true)
                {
                    _queuedNormalGen = -1;
                    _popupAux?.Settle();
                }
            }

            private void BeginPopupSizeWait(int gen)
            {
                if (_popupBorder is null) return;
                if (!_waitingSize)
                {
                    _waitingSize = true;
                    _popupBorder.SizeChanged += OnPopupBorderSizeChanged;
                }
                ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
            }

            /// <summary>
            /// 定位与揭示：一旦拿到有效尺寸就先 PlacePopupOutsideAnchor 摆到锚点外侧，再一次性启动展开动画。
            /// 全程不经过 DispatcherQueuePriority.Low 多帧排队，杜绝“先显影后瞬移”。
            /// </summary>
            private void PlayPopupOpen(int gen, bool arrangeSettled = false)
            {
                if (gen != _openGen || _popupBorder is null || _popupAux is null) return;
                if (!combo.IsDropDownOpen) { StopWatchdog(); _popupAux.Settle(); return; }
                if (_popupBorder.ActualWidth < 1 || _popupBorder.ActualHeight < 1)
                {
                    BeginPopupSizeWait(gen);
                    return;
                }
                if (!arrangeSettled)
                {
                    // 弹窗仍处于 Opacity = 0，等原生 ArrangePopup 收尾后再一次性定位 + 揭示
                    QueueNormalPlacement(gen);
                    ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
                    return;
                }
                var origin = PlacePopupOutsideAnchor(_popupBorder, combo);
                if (origin.SizeChanged && PopupBlurPolicy.CanDeferPopupLayout(_layoutRetries))
                {
                    _layoutRetries++;
                    BeginPopupSizeWait(gen);
                    return;
                }
                AttachOverlapGuard();
                if (!Animated)
                {
                    _popupAux.Settle();
                    return;
                }
                StartComboDropdownReveal(_popupAux, _popupBorder, _popupContent, origin);
                var revealDur = QualityLevel == MotionQualityLevel.Light ? PopupBlurPolicy.LightRevealDurationMs : PopupBlurPolicy.RevealDurationMs;
                ArmVisibilityWatchdog(gen, revealDur + 180);
            }

            /// <summary>
            /// 原生 ComboBox 偶尔会在后续排版中把弹窗拉回锚点正中：展开期间持续监听 LayoutUpdated，
            /// 一旦检测到与母选项重叠就立刻重新摆到外侧，绝不遮挡按钮本身。
            /// </summary>
            private void AttachOverlapGuard()
            {
                if (_popupBorder is null || _overlapGuardAttached) return;
                _overlapGuardAttached = true;
                _popupBorder.LayoutUpdated += OnPopupLayoutUpdated;
            }

            private void DetachOverlapGuard()
            {
                if (_popupBorder is null || !_overlapGuardAttached) return;
                _overlapGuardAttached = false;
                _popupBorder.LayoutUpdated -= OnPopupLayoutUpdated;
            }

            private void OnPopupLayoutUpdated(object? sender, object e)
            {
                if (_overlapGuardBusy || _popupBorder is null || !combo.IsDropDownOpen) return;
                if (!PopupOverlapsAnchor(_popupBorder, combo)) return;
                _overlapGuardBusy = true;
                try
                {
                    var before = ReadPopupOffset(_popupBorder);
                    PlacePopupOutsideAnchor(_popupBorder, combo);
                    var after = ReadPopupOffset(_popupBorder);
                    _overlapAdjustCount++;
                    var moved = Math.Abs(after.X - before.X) + Math.Abs(after.Y - before.Y);
                    if (_overlapAdjustCount > MaxOverlapAdjustments || moved < MinOverlapAdjustmentDip)
                    {
                        // 屏幕边缘物理空间不足以避开锚点时，每次布局通道都会重摆，进而再触发布局——
                        // 这里一旦连续调整无实效就立即熔断，宁可保留轻微重叠也不能让 UI 线程烧在布局循环里。
                        DetachOverlapGuard();
                        UiHangWatchdog.Record("combo-overlap-breaker",
                            $"count={_overlapAdjustCount} moved={moved:0.##}dip size={_popupBorder.ActualWidth:0.##}x{_popupBorder.ActualHeight:0.##}");
                    }
                }
                catch { }
                finally { _overlapGuardBusy = false; }
            }

            private const int MaxOverlapAdjustments = 3;
            private const double MinOverlapAdjustmentDip = 1.0;

            private void ResetOverlapBreaker()
            {
                _overlapAdjustCount = 0;
                _overlapLastX = double.NaN;
                _overlapLastY = double.NaN;
            }

            private (double X, double Y) ReadPopupOffset(FrameworkElement surface)
            {
                try
                {
                    if (surface.XamlRoot?.Content is FrameworkElement root)
                    {
                        var bounds = surface.TransformToVisual(root).TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
                        _overlapLastX = bounds.X;
                        _overlapLastY = bounds.Y;
                        return (bounds.X, bounds.Y);
                    }
                }
                catch { }
                return (double.IsNaN(_overlapLastX) ? 0 : _overlapLastX, double.IsNaN(_overlapLastY) ? 0 : _overlapLastY);
            }

            private static bool PopupOverlapsAnchor(FrameworkElement surface, FrameworkElement trigger)
            {
                try
                {
                    if (trigger.IsLoaded != true || surface.XamlRoot?.Content is not FrameworkElement root) return false;
                    var anchor = trigger.TransformToVisual(root).TransformBounds(new Rect(0, 0, trigger.ActualWidth, trigger.ActualHeight));
                    var popup = surface.TransformToVisual(root).TransformBounds(new Rect(0, 0, surface.ActualWidth, surface.ActualHeight));
                    var overlap = RectHelper.Intersect(anchor, popup);
                    return overlap.Width > 4 && overlap.Height > 4;
                }
                catch { return false; }
            }

            private void OnDropDownClosed(object? sender, object e)
            {
                _openGen++;
                _layoutRetries = 0;
                ResetOverlapBreaker();
                StopWatchdog();
                DetachPopupSizeWait();
                DetachOverlapGuard();
                _queuedNormalGen = -1;
                EnsureParts();
                HideOpenSelectionFallback();
                _popupAux?.Settle();
                RestorePopupLimits(_popupBorder);
                AnimateGlyph(open: false);
            }

            private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
            {
                if (!_attached) return;
                if (!combo.IsDropDownOpen)
                {
                    HideOpenSelectionFallback();
                    return;
                }
                // 展开态切换选中项：原生 ContentPresenter 若已重新填充内容就让位，避免与兜底标题重影
                if (_contentPresenter?.Content is not null) HideOpenSelectionFallback();
                else SyncOpenSelectionFallback();
            }

            /// <summary>
            /// 展开态兜底标题：原生 ComboBox 会把选中项从按钮表面移回弹窗列表，
            /// 母按钮的 ContentPresenter 会被清空；在弹窗被移到锚点外侧后必须自行补回标题。
            /// </summary>
            private void SyncOpenSelectionFallback()
            {
                if (_openSelectionText is null) return;
                var text = combo.IsEditable ? null : ResolveSelectedDisplayText();
                if (!combo.IsDropDownOpen || string.IsNullOrEmpty(text))
                {
                    HideOpenSelectionFallback();
                    return;
                }
                _openSelectionText.Text = text;
                _openSelectionText.Visibility = Visibility.Visible;
                // 展开瞬间 ContentPresenter 被清空，模板里的占位文本会同时显形；兜底标题可见期间先收起，避免叠字
                if (_placeholderText is { Visibility: Visibility.Visible })
                {
                    _placeholderHiddenByFallback = true;
                    _placeholderText.Visibility = Visibility.Collapsed;
                }
            }

            private void HideOpenSelectionFallback()
            {
                if (_openSelectionText is not null)
                {
                    _openSelectionText.Visibility = Visibility.Collapsed;
                    _openSelectionText.Text = string.Empty;
                }
                if (_placeholderHiddenByFallback && _placeholderText is not null)
                {
                    _placeholderText.Visibility = Visibility.Visible;
                }
                _placeholderHiddenByFallback = false;
            }

            /// <summary>
            /// 解析当前选中项的显示文本：依次兼容 SelectionBoxItem、静态 ComboBoxItem.Content、
            /// ItemsSource + DisplayMemberPath 的数据对象属性，最后回退 SelectedItem.ToString()。
            /// </summary>
            private string? ResolveSelectedDisplayText()
            {
                var selection = combo.SelectedItem;
                var box = combo.SelectionBoxItem;

                if (Normalize(selection as string) is { } selectionText) return selectionText;
                if (Normalize(box as string) is { } boxText) return boxText;

                if (selection is ComboBoxItem selectedItem) return TextOf(selectedItem.Content) ?? TextOf(box);
                if (box is ComboBoxItem boxItem) return TextOf(boxItem.Content);

                if (!string.IsNullOrWhiteSpace(combo.DisplayMemberPath))
                {
                    if (ResolveMemberPath(selection, combo.DisplayMemberPath) is { } fromSelection) return fromSelection;
                    if (ResolveMemberPath(box, combo.DisplayMemberPath) is { } fromBox) return fromBox;
                }

                return TextOf(selection) ?? TextOf(box);
            }

            private static string? TextOf(object? value) => value switch
            {
                null => null,
                string text => Normalize(text),
                ComboBoxItem item => TextOf(item.Content),
                TextBlock block => Normalize(block.Text),
                _ => Normalize(value.ToString())
            };

            private static string? Normalize(string? text) =>
                string.IsNullOrWhiteSpace(text) ? null : text.Trim();

            private static string? ResolveMemberPath(object? value, string path)
            {
                var current = value;
                foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (current is null) return null;
                    var property = current.GetType().GetProperty(
                        segment,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.IgnoreCase);
                    if (property is null) return null;
                    current = property.GetValue(current);
                }
                return TextOf(current);
            }

            private void AnimateGlyph(bool open)
            {
                if (_glyph is null || _glyphAux is null) return;
                var targetAngle = open ? 180f : 0f;
                var duration = open ? 210 : MotionProfile.DropdownClose;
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
                        using var ease = open ? Ease(compositor) : RevealEase(compositor);
                        using var anim = compositor.CreateScalarKeyFrameAnimation();
                        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                        anim.InsertKeyFrame(1f, targetAngle, ease);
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
            private FrameworkElement? _content => (_surface as Border)?.Child as FrameworkElement;
            private readonly AuxTarget _aux;
            private bool _attached;
            private bool _waitingSize;
            private int _openGen;
            private int _layoutRetries;
            private Microsoft.UI.Dispatching.DispatcherQueueTimer? _visibilityWatchdog;

            public PopupSurfaceMotionState(FrameworkElement surface)
            {
                _surface = surface;
                _aux = new AuxTarget(surface, v => ResetDropdownSurface(v, _content));
            }

            private static bool Animated => Enabled && QualityLevel != MotionQualityLevel.Off;

            public void Attach()
            {
                if (_attached) return;
                _attached = true;
                PreferLocalPopup();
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

            private void PreferLocalPopup()
            {
                try
                {
                    var popup = FindOwningPopup(_surface);
                    if (popup is not null && !popup.ShouldConstrainToRootBounds) popup.ShouldConstrainToRootBounds = true;
                }
                catch { }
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
                    if (!_waitingSize && !_aux.IsAnimating) return;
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
                PreferLocalPopup();
                // 先行分流材质（树内 Acrylic / 窗口化 DesktopAcrylicBackdrop / 纯色），
                // 后续同一次打开内的定位与动画不再重复重写主题资源。
                WindowMaterialPalette.ApplyPopupSurface(_surface, ResolveTrigger());
                // 已经完成测量并具备尺寸的菜单直接按最终位置揭示，避免先闪隐再重现；
                // 只有尚未测量的表面才需要先隐形等待定位。
                var parent = VisualTreeHelper.GetParent(_surface);
                var isMenuSurface = parent is MenuFlyoutPresenter or FlyoutPresenter;
                if (!isMenuSurface || _surface.ActualWidth < 1)
                {
                    HideDropdownSurface(_aux.Visual, _content);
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
                if (_surface.ActualWidth < 1 || _surface.ActualHeight < 1)
                {
                    BeginSizeWait(gen);
                    return;
                }
                var trigger = ResolveTrigger();
                var origin = PlacePopupOutsideAnchor(_surface, trigger);
                if (origin.SizeChanged && PopupBlurPolicy.CanDeferPopupLayout(_layoutRetries))
                {
                    _layoutRetries++;
                    BeginSizeWait(gen);
                    return;
                }
                if (!Animated)
                {
                    _aux.Settle();
                    return;
                }
                StartComboDropdownReveal(_aux, _surface, _content, origin);
                var revealDur = QualityLevel == MotionQualityLevel.Light ? PopupBlurPolicy.LightRevealDurationMs : PopupBlurPolicy.RevealDurationMs;
                ArmVisibilityWatchdog(gen, revealDur + 180);
            }

            private void BeginSizeWait(int gen)
            {
                if (!_waitingSize)
                {
                    _waitingSize = true;
                    _surface.SizeChanged += OnSizeChanged;
                }
                ArmVisibilityWatchdog(gen, PopupBlurPolicy.VisibilityWatchdogMs);
            }

            private FrameworkElement? ResolveTrigger() =>
                FindOwningPopup(_surface)?.PlacementTarget as FrameworkElement ??
                (_surface.XamlRoot?.Content is { } root ? FindOpenFlyoutTarget(root) : null);
        }

    private sealed class ToolTipMotionState(FrameworkElement root)
    {
        private bool _attached;
        private int _gen;
        private float _lastShiftY = 4f;
        private readonly AuxTarget _aux = new(root, v =>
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
            root.Loaded += OnLoaded;
            root.Unloaded += OnUnloaded;
            if (root is ToolTip tt)
            {
                tt.Opened += OnToolTipOpened;
                tt.Closed += OnToolTipClosed;
            }
            if (root.IsLoaded) PlayIn();
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _gen++;
            root.Loaded -= OnLoaded;
            root.Unloaded -= OnUnloaded;
            if (root is ToolTip tt)
            {
                tt.Opened -= OnToolTipOpened;
                tt.Closed -= OnToolTipClosed;
            }
            _aux.Settle();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => PlayIn();
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _gen++;
            _aux.Settle();
        }
        private void OnToolTipOpened(object sender, RoutedEventArgs e) => PlayIn();
        private void OnToolTipClosed(object sender, RoutedEventArgs e) => PlayOut();

        private (Vector3 Center, float ShiftY) ResolveAnchorAndShift()
        {
            var w = root.ActualWidth > 0 ? (float)root.ActualWidth : 100f;
            var h = root.ActualHeight > 0 ? (float)root.ActualHeight : 32f;
            var placedBelow = false;
            if (root is ToolTip tt)
            {
                var placement = tt.Placement;
                if (tt.PlacementTarget is FrameworkElement target)
                {
                    if (placement == Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Mouse)
                        placement = ToolTipService.GetPlacement(target);
                    try
                    {
                        var tipPos = root.TransformToVisual(null).TransformPoint(new Point(0, 0));
                        var targetPos = target.TransformToVisual(null).TransformPoint(new Point(0, 0));
                        if (Math.Abs(tipPos.Y - targetPos.Y) > 1.0)
                            placedBelow = tipPos.Y > targetPos.Y;
                        else
                            placedBelow = placement == Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom;
                    }
                    catch
                    {
                        placedBelow = placement == Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom;
                    }
                }
                else
                {
                    placedBelow = placement == Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Bottom;
                }
            }
            var anchorY = placedBelow ? 0f : h;
            var shiftY = placedBelow ? -4f : 4f;
            return (new Vector3(w * 0.5f, anchorY, 0f), shiftY);
        }

        private void PlayIn()
        {
            var gen = ++_gen;
            if (!Enabled || QualityLevel == MotionQualityLevel.Off || !root.IsLoaded) { _aux.Settle(); return; }
            var enterMs = Math.Max(1, ScaledDuration(MotionProfile.TooltipEnterDuration));
            var opacityMs = Math.Max(1, ScaledDuration(MotionProfile.TooltipIn));
            _aux.Start(enterMs, (v, compositor) =>
            {
                if (gen != _gen) return;
                var (center, shiftY) = ResolveAnchorAndShift();
                _lastShiftY = shiftY;
                v.CenterPoint = center;
                v.Opacity = 0f;
                v.Properties.InsertVector3("Translation", new Vector3(0f, shiftY, 0f));
                v.Scale = new Vector3(0.96f, 0.96f, 1f);

                using var ease = Ease(compositor);
                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0, "this.StartingValue");
                op.InsertKeyFrame(1, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(opacityMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0, "this.StartingValue");
                tr.InsertKeyFrame(1, Vector3.Zero, ease);
                tr.Duration = TimeSpan.FromMilliseconds(enterMs);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0, "this.StartingValue");
                sc.InsertKeyFrame(1, Vector3.One, ease);
                sc.Duration = TimeSpan.FromMilliseconds(enterMs);
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);
            });
        }

        private void PlayOut()
        {
            var gen = ++_gen;
            if (!Enabled || QualityLevel == MotionQualityLevel.Off || !root.IsLoaded) { _aux.Settle(); return; }
            var exitMs = Math.Max(1, ScaledDuration(MotionProfile.TooltipExitDuration));
            _aux.Start(exitMs, (v, compositor) =>
            {
                if (gen != _gen) return;
                var (center, _) = ResolveAnchorAndShift();
                v.CenterPoint = center;
                using var ease = CreateBezierEase(compositor, MotionProfile.FadeOutCurve);
                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0, "this.StartingValue");
                op.InsertKeyFrame(1, 0f, ease);
                op.Duration = TimeSpan.FromMilliseconds(exitMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0, "this.StartingValue");
                tr.InsertKeyFrame(1, new Vector3(0f, _lastShiftY * 0.75f, 0f), ease);
                tr.Duration = TimeSpan.FromMilliseconds(exitMs);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0, "this.StartingValue");
                sc.InsertKeyFrame(1, new Vector3(0.96f, 0.96f, 1f), ease);
                sc.Duration = TimeSpan.FromMilliseconds(exitMs);
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);
            });
        }
    }

    private sealed class BadgeMotionState : ILivingMotionParticipant
    {
        private readonly InfoBadge _badge;
        private bool _attached;
        private long _valueToken;
        private int _lastValue;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completed;
        private long _animUntilMs;
        private int _gen;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        internal BadgeMotionState(InfoBadge badge)
        {
            _badge = badge;
            _lastValue = badge.Value;
        }

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _lastValue = _badge.Value;
            _badge.Loaded += OnLoaded;
            _badge.Unloaded += OnUnloaded;
            _badge.SizeChanged += OnSizeChanged;
            _valueToken = _badge.RegisterPropertyChangedCallback(InfoBadge.ValueProperty, OnValueChanged);
            if (_badge.IsLoaded) SettleImmediate();
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _badge.Loaded -= OnLoaded;
            _badge.Unloaded -= OnUnloaded;
            _badge.SizeChanged -= OnSizeChanged;
            _badge.UnregisterPropertyChangedCallback(InfoBadge.ValueProperty, _valueToken);
            SettleImmediate();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _lastValue = _badge.Value;
            SettleImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => SettleImmediate();

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(_badge);
                if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
                {
                    v.CenterPoint = new Vector3((float)(e.NewSize.Width * 0.5), (float)(e.NewSize.Height * 0.5), 0f);
                }
            }
            catch { }
        }

        private void OnValueChanged(DependencyObject sender, DependencyProperty dp)
        {
            var prev = _lastValue;
            var next = _badge.Value;
            _lastValue = next;
            if (prev == next) return;

            if (!Enabled || QualityLevel == MotionQualityLevel.Off || !_badge.IsLoaded)
            {
                SettleImmediate();
                return;
            }

            if (prev <= 0 && next > 0)
            {
                AnimateAppear();
            }
            else if (prev > 0 && next <= 0)
            {
                AnimateDisappear();
            }
            else if (prev > 0 && next > prev)
            {
                AnimateIncrementPulse();
            }
        }

        private void SyncCenter(Visual v)
        {
            var w = _badge.ActualWidth > 0 ? (float)_badge.ActualWidth : 18f;
            var h = _badge.ActualHeight > 0 ? (float)_badge.ActualHeight : 18f;
            v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
        }

        private void AnimateAppear()
        {
            CancelBatch();
            var gen = ++_gen;
            try
            {
                _badge.Visibility = Visibility.Visible;
                var v = ElementCompositionPreview.GetElementVisual(_badge);
                var c = v.Compositor;
                SyncCenter(v);
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");
                v.Scale = new Vector3(0.65f, 0.65f, 1f);
                v.Opacity = 0f;

                const int durMs = 200;
                Volatile.Write(ref _animUntilMs, Environment.TickCount64 + durMs + 16L);
                RegisterLivingParticipant(this);

                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) =>
                {
                    if (gen != _gen || !ReferenceEquals(_batch, batch)) return;
                    Volatile.Write(ref _animUntilMs, 0);
                    CancelBatch();
                };
                batch.Completed += _completed;

                using var spring = c.CreateSpringVector3Animation();
                spring.DampingRatio = 0.72f;
                spring.Period = TimeSpan.FromMilliseconds(46);
                spring.FinalValue = Vector3.One;
                spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", spring);

                using var ease = Ease(c);
                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(140);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                batch.End();
            }
            catch { SettleImmediate(); }
        }

        private void AnimateIncrementPulse()
        {
            CancelBatch();
            var gen = ++_gen;
            try
            {
                _badge.Visibility = Visibility.Visible;
                var v = ElementCompositionPreview.GetElementVisual(_badge);
                var c = v.Compositor;
                SyncCenter(v);
                const int durMs = 160;
                Volatile.Write(ref _animUntilMs, Environment.TickCount64 + durMs + 16L);
                RegisterLivingParticipant(this);

                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) =>
                {
                    if (gen != _gen || !ReferenceEquals(_batch, batch)) return;
                    Volatile.Write(ref _animUntilMs, 0);
                    CancelBatch();
                };
                batch.Completed += _completed;

                using var fast = CreateBezierEase(c, MotionProfile.CardExpandCurve);
                using var smooth = Ease(c);
                using var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sc.InsertKeyFrame(0.42f, new Vector3(1.14f, 1.14f, 1f), fast);
                sc.InsertKeyFrame(1f, Vector3.One, smooth);
                sc.Duration = TimeSpan.FromMilliseconds(durMs);
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                v.Opacity = 1f;
                batch.End();
            }
            catch { SettleImmediate(); }
        }

        private void AnimateDisappear()
        {
            CancelBatch();
            var gen = ++_gen;
            try
            {
                if (_badge.Visibility != Visibility.Visible) return;
                var v = ElementCompositionPreview.GetElementVisual(_badge);
                var c = v.Compositor;
                SyncCenter(v);

                const int durMs = 110;
                Volatile.Write(ref _animUntilMs, Environment.TickCount64 + durMs + 16L);
                RegisterLivingParticipant(this);

                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) =>
                {
                    if (gen != _gen || !ReferenceEquals(_batch, batch)) return;
                    Volatile.Write(ref _animUntilMs, 0);
                    CancelBatch();
                    try
                    {
                        if (_badge.Value <= 0)
                        {
                            _badge.Visibility = Visibility.Collapsed;
                        }
                        v.StopAnimation("Scale");
                        v.StopAnimation("Opacity");
                        v.Scale = Vector3.One;
                        v.Opacity = 1f;
                    }
                    catch { }
                };
                batch.Completed += _completed;

                using var ease = CreateBezierEase(c, MotionProfile.FadeOutCurve);
                using var sc = c.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sc.InsertKeyFrame(1f, new Vector3(0.65f, 0.65f, 1f), ease);
                sc.Duration = TimeSpan.FromMilliseconds(durMs);
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = TimeSpan.FromMilliseconds(durMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                batch.End();
            }
            catch { SettleImmediate(); }
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var completed = _completed;
            _batch = null;
            _completed = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        public void SettleImmediate()
        {
            _gen++;
            Volatile.Write(ref _animUntilMs, 0);
            CancelBatch();
            try
            {
                var show = _badge.Value != 0;
                _badge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                var v = ElementCompositionPreview.GetElementVisual(_badge);
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");
                v.Scale = Vector3.One;
                v.Opacity = show ? 1f : 0f;
            }
            catch { }
        }
    }

    private sealed class SmoothProgressState(ProgressBar bar)
    {
        private bool _attached;
        private double _lastValue = bar.Value;
        private object? _lastDataContext;
        private FrameworkElement? _indicator;
        private Visual? _indicatorVisual;
        private InsetClip? _indicatorClip;
        private long _lastAnimTickMs;
        private long _animStartTimestamp;
        private int _animDurationMs;
        private double _animFromFrac;
        private double _animToFrac;
        private double _renderedFrac;
        private double _pendingTargetFrac = -1;
        private bool _hasPending;
        private bool _animActive;
        private bool _wasIndeterminate;
        private long _indetToken;
        private long _errorToken;
        private long _pausedToken;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _flushTimer;

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _lastValue = bar.Value;
            _renderedFrac = ComputeFraction(bar.Value);
            _lastDataContext = bar.DataContext;
            _wasIndeterminate = bar.IsIndeterminate;
            bar.ValueChanged += OnValueChanged;
            bar.DataContextChanged += OnDataContextChanged;
            bar.Unloaded += OnUnloaded;
            _indetToken = bar.RegisterPropertyChangedCallback(ProgressBar.IsIndeterminateProperty, OnStatePropertyChanged);
            _errorToken = bar.RegisterPropertyChangedCallback(ProgressBar.ShowErrorProperty, OnStatePropertyChanged);
            _pausedToken = bar.RegisterPropertyChangedCallback(ProgressBar.ShowPausedProperty, OnStatePropertyChanged);
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            StopFlushTimer();
            bar.ValueChanged -= OnValueChanged;
            bar.DataContextChanged -= OnDataContextChanged;
            bar.Unloaded -= OnUnloaded;
            if (_indetToken != 0) { try { bar.UnregisterPropertyChangedCallback(ProgressBar.IsIndeterminateProperty, _indetToken); } catch { } _indetToken = 0; }
            if (_errorToken != 0) { try { bar.UnregisterPropertyChangedCallback(ProgressBar.ShowErrorProperty, _errorToken); } catch { } _errorToken = 0; }
            if (_pausedToken != 0) { try { bar.UnregisterPropertyChangedCallback(ProgressBar.ShowPausedProperty, _pausedToken); } catch { } _pausedToken = 0; }
            ResetImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopFlushTimer();
            _lastValue = bar.Value;
            _renderedFrac = ComputeFraction(bar.Value);
            ResetImmediate();
        }

        private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            if (!ReferenceEquals(_lastDataContext, args.NewValue))
            {
                StopFlushTimer();
                _lastDataContext = args.NewValue;
                _lastValue = bar.Value;
                _renderedFrac = ComputeFraction(bar.Value);
                ResetImmediate();
            }
        }

        private void OnStatePropertyChanged(DependencyObject sender, DependencyProperty dp)
        {
            var indet = bar.IsIndeterminate;
            var leftIndeterminate = _wasIndeterminate && !indet;
            _wasIndeterminate = indet;

            if (indet || bar.ShowError || bar.ShowPaused)
            {
                StopFlushTimer();
                ResetImmediate();
                return;
            }
            if (leftIndeterminate)
            {
                EnsureIndicator();
                _renderedFrac = ComputeFraction(bar.Value);
                PlaySoftRevealTransition();
            }
        }

        private double ComputeFraction(double value)
        {
            var range = bar.Maximum - bar.Minimum;
            if (range <= 0.0001) return 0.0;
            return Math.Clamp((value - bar.Minimum) / range, 0.0, 1.0);
        }

        private void EnsureIndicator()
        {
            if (_indicatorVisual is not null) return;
            if (FindDescendantByName(bar, "DeterminateProgressBarIndicator") is FrameworkElement indicator)
            {
                _indicator = indicator;
                _indicatorVisual = ElementCompositionPreview.GetElementVisual(indicator);
                try
                {
                    _indicatorClip = _indicatorVisual.Compositor.CreateInsetClip(0f, 0f, 0f, 0f);
                    _indicatorVisual.Clip = _indicatorClip;
                }
                catch { _indicatorClip = null; }
            }
        }

        private void StopFlushTimer()
        {
            _hasPending = false;
            _pendingTargetFrac = -1;
            _flushTimer?.Stop();
        }

        private void ScheduleFlush(long delayMs)
        {
            if (!_attached || !bar.IsLoaded) return;
            if (_flushTimer is null)
            {
                _flushTimer = bar.DispatcherQueue.CreateTimer();
                _flushTimer.IsRepeating = false;
                _flushTimer.Tick += (_, _) =>
                {
                    if (!_attached || !_hasPending) return;
                    var target = _pendingTargetFrac;
                    _hasPending = false;
                    _pendingTargetFrac = -1;
                    ApplyClipToFraction(target, force: true);
                };
            }
            _flushTimer.Stop();
            _flushTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, delayMs));
            _flushTimer.Start();
        }

        private void PlaySoftRevealTransition()
        {
            if (_indicatorVisual is null || !Enabled || QualityLevel == MotionQualityLevel.Off || !bar.IsLoaded)
            {
                ResetImmediate();
                return;
            }
            try
            {
                var v = _indicatorVisual;
                v.StopAnimation("Opacity");
                v.Opacity = 0.25f;
                var durMs = Math.Max(1, ScaledDuration(MotionProfile.ProgressStateTransitionDuration));
                using var anim = v.Compositor.CreateScalarKeyFrameAnimation();
                using var ease = CreateBezierEase(v.Compositor, MotionProfile.EnterCurve);
                anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                anim.InsertKeyFrame(1f, 1f, ease);
                anim.Duration = TimeSpan.FromMilliseconds(durMs);
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", anim);
            }
            catch { ResetImmediate(); }
        }

        private void ResetImmediate()
        {
            _animActive = false;
            _hasPending = false;
            _pendingTargetFrac = -1;
            if (_indicatorVisual is null) return;
            try
            {
                _indicatorVisual.StopAnimation("Scale");
                _indicatorVisual.StopAnimation("Opacity");
                _indicatorVisual.Opacity = 1f;
                _indicatorVisual.Scale = Vector3.One;
                if (_indicatorClip is not null)
                {
                    _indicatorClip.StopAnimation("RightInset");
                    _indicatorClip.RightInset = 0f;
                }
            }
            catch { }
        }

        private double ResolveLiveFraction(double fallbackPrevFrac)
        {
            if (!_animActive || _animDurationMs <= 0) return fallbackPrevFrac;
            var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(_animStartTimestamp).TotalMilliseconds;
            var t = Math.Clamp(elapsedMs / _animDurationMs, 0.0, 1.0);
            if (t >= 1.0)
            {
                _animActive = false;
                _renderedFrac = _animToFrac;
                return _animToFrac;
            }
            var eased = MotionProfile.EvaluateCubicBezier(MotionProfile.SmoothProgressCurve, t);
            return Math.Clamp(_animFromFrac + (_animToFrac - _animFromFrac) * eased, 0.0, 1.0);
        }

        private void OnValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            var prev = _lastValue;
            var next = e.NewValue;
            _lastValue = next;

            EnsureIndicator();
            if (_indicatorVisual is null || _indicatorClip is null) return;

            var max = bar.Maximum;
            var min = bar.Minimum;
            var range = max - min;
            if (range <= 0.0001) { StopFlushTimer(); ResetImmediate(); return; }

            if (!Enabled || QualityLevel == MotionQualityLevel.Off || !bar.IsLoaded || bar.Visibility != Visibility.Visible
                || bar.IsIndeterminate || bar.ShowError || bar.ShowPaused || next <= min)
            {
                StopFlushTimer();
                _renderedFrac = ComputeFraction(next);
                ResetImmediate();
                return;
            }

            // 重试回退时用短促柔和淡入代替硬闪切。
            if (next < prev - 0.0001)
            {
                StopFlushTimer();
                ResetImmediate();
                _renderedFrac = ComputeFraction(next);
                PlaySoftRevealTransition();
                return;
            }

            var nextFrac = Math.Clamp((next - min) / range, 0.0, 1.0);
            var isTerminal = next >= max - 0.0001;
            var now = Environment.TickCount64;
            var elapsedSinceTick = unchecked(now - _lastAnimTickMs);
            var accumulatedDelta = nextFrac - ResolveLiveFraction(_renderedFrac);

            if (!isTerminal && (accumulatedDelta < MotionProfile.ProgressMinDeltaFraction || elapsedSinceTick < MotionProfile.ProgressThrottleMs))
            {
                _pendingTargetFrac = nextFrac;
                _hasPending = true;
                var waitMs = Math.Max(16, MotionProfile.ProgressThrottleMs - elapsedSinceTick);
                ScheduleFlush(waitMs);
                return;
            }

            StopFlushTimer();
            ApplyClipToFraction(nextFrac, force: isTerminal);
        }

        private void ApplyClipToFraction(double nextFrac, bool force)
        {
            if (_indicatorVisual is null || _indicatorClip is null) return;
            _lastAnimTickMs = Environment.TickCount64;

            var liveFrac = ResolveLiveFraction(_renderedFrac);
            if (nextFrac <= liveFrac + 0.0005)
            {
                if (force && nextFrac >= 0.9995)
                {
                    _renderedFrac = 1.0;
                    ResetImmediate();
                }
                return;
            }

            var trackWidth = bar.ActualWidth > 1.0 ? bar.ActualWidth : (_indicator?.ActualWidth ?? 0.0);
            if (trackWidth <= 1.0)
            {
                _renderedFrac = nextFrac;
                ResetImmediate();
                return;
            }

            var rightInset = Math.Max(0f, (float)((nextFrac - liveFrac) * trackWidth));
            if (rightInset < 0.5f)
            {
                _renderedFrac = nextFrac;
                ResetImmediate();
                return;
            }

            var baseDurationMs = Math.Clamp((int)Math.Round(180.0 + Math.Min(1.0, (nextFrac - liveFrac) * 4.0) * 60.0), 180, 240);
            var durationMs = Math.Max(1, ScaledDuration(baseDurationMs));
            try
            {
                var v = _indicatorVisual;
                var clip = _indicatorClip;
                v.Scale = Vector3.One;
                clip.StopAnimation("RightInset");
                clip.RightInset = rightInset;
                using var anim = v.Compositor.CreateScalarKeyFrameAnimation();
                using var ease = CreateBezierEase(v.Compositor, MotionProfile.SmoothProgressCurve);
                anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                anim.InsertKeyFrame(1f, 0f, ease);
                anim.Duration = TimeSpan.FromMilliseconds(durationMs);
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                clip.StartAnimation("RightInset", anim);

                _animFromFrac = liveFrac;
                _animToFrac = nextFrac;
                _renderedFrac = nextFrac;
                _animStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                _animDurationMs = durationMs;
                _animActive = true;
            }
            catch { ResetImmediate(); }
        }
    }

    private sealed class InfoBarMotionState(InfoBar bar) : ILivingMotionParticipant
    {
        private bool _attached;
        private long _isOpenToken;
        private float _lastKnownHeight;
        private bool _pendingOpenFlip;
        private InsetClip? _clip;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completed;
        private readonly List<UIElement> _siblings = new();
        private long _animUntilMs;
        private int _gen;

        public bool IsAnimating => Volatile.Read(ref _animUntilMs) > Environment.TickCount64;

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _lastKnownHeight = bar.ActualHeight > 0 ? (float)bar.ActualHeight : 0f;
            _isOpenToken = bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, OnIsOpenChanged);
            bar.SizeChanged += OnSizeChanged;
            bar.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            bar.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, _isOpenToken);
            bar.SizeChanged -= OnSizeChanged;
            bar.Unloaded -= OnUnloaded;
            SettleImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => SettleImmediate();

        private void OnIsOpenChanged(DependencyObject sender, DependencyProperty dp)
        {
            if (GetSuppressAutoMotion(bar) || !bar.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                _pendingOpenFlip = false;
                if (!bar.IsOpen) _lastKnownHeight = 0f;
                SettleImmediate();
                return;
            }
            if (bar.IsOpen)
            {
                _pendingOpenFlip = true;
                if (bar.ActualHeight > 1.0)
                {
                    _pendingOpenFlip = false;
                    StartFlip(opening: true, height: (float)bar.ActualHeight);
                }
                else
                {
                    try
                    {
                        var v = ElementCompositionPreview.GetElementVisual(bar);
                        v.Opacity = 0f;
                    }
                    catch { }
                }
            }
            else
            {
                // 极速关闭时无条件清除待展开标记，防止 SizeChanged 未到达导致 Opacity 永久残留 0。
                _pendingOpenFlip = false;
                if (_lastKnownHeight > 1.0f)
                {
                    var h = _lastKnownHeight;
                    _lastKnownHeight = 0f;
                    StartFlip(opening: false, height: h);
                }
                else
                {
                    SettleImmediate();
                }
            }
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            var h = (float)e.NewSize.Height;
            if (h > 1.0f)
            {
                _lastKnownHeight = h;
                if (_pendingOpenFlip && bar.IsOpen && !GetSuppressAutoMotion(bar) && Enabled && QualityLevel != MotionQualityLevel.Off)
                {
                    _pendingOpenFlip = false;
                    StartFlip(opening: true, height: h);
                }
            }
            else if (!bar.IsOpen && _lastKnownHeight > 1.0f && !GetSuppressAutoMotion(bar) && Enabled && QualityLevel != MotionQualityLevel.Off)
            {
                _pendingOpenFlip = false;
                var collapseH = _lastKnownHeight;
                _lastKnownHeight = 0f;
                StartFlip(opening: false, height: collapseH);
            }
        }

        private void StartFlip(bool opening, float height)
        {
            if (height < 1f) return;
            CancelBatch();
            ResetSiblings();
            var gen = ++_gen;
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(bar);
                var c = v.Compositor;
                _clip ??= c.CreateInsetClip(0f, 0f, 0f, 0f);
                var durMs = Math.Max(1, ScaledDuration(opening ? MotionProfile.InfoBarOpenDuration : MotionProfile.InfoBarCloseDuration));
                var opMs = Math.Max(1, ScaledDuration(MotionProfile.InfoBarOpacityDuration));
                var dur = TimeSpan.FromMilliseconds(durMs);
                Volatile.Write(ref _animUntilMs, Environment.TickCount64 + durMs + 16L);
                RegisterLivingParticipant(this);

                CollectFollowingSiblings();
                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) =>
                {
                    if (gen != _gen || !ReferenceEquals(_batch, batch)) return;
                    SettleImmediate();
                };
                batch.Completed += _completed;

                using var ease = CreateBezierEase(c, opening ? MotionProfile.CardExpandCurve : MotionProfile.CardCollapseCurve);
                v.Clip = _clip;
                _clip.StopAnimation("BottomInset");
                v.StopAnimation("Opacity");

                if (opening)
                {
                    _clip.BottomInset = height;
                    using var clipAnim = c.CreateScalarKeyFrameAnimation();
                    clipAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    clipAnim.InsertKeyFrame(1f, 0f, ease);
                    clipAnim.Duration = dur;
                    clipAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _clip.StartAnimation("BottomInset", clipAnim);

                    v.Opacity = 0f;
                    using var op = c.CreateScalarKeyFrameAnimation();
                    op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    op.InsertKeyFrame(1f, 1f, ease);
                    op.Duration = TimeSpan.FromMilliseconds(opMs);
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Opacity", op);
                }
                else
                {
                    using var clipAnim = c.CreateScalarKeyFrameAnimation();
                    clipAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    clipAnim.InsertKeyFrame(1f, height, ease);
                    clipAnim.Duration = dur;
                    clipAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _clip.StartAnimation("BottomInset", clipAnim);

                    using var op = c.CreateScalarKeyFrameAnimation();
                    op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    op.InsertKeyFrame(1f, 0f, ease);
                    op.Duration = TimeSpan.FromMilliseconds(Math.Min(opMs, durMs));
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    v.StartAnimation("Opacity", op);
                }

                var siblingStartY = opening ? -height : height;
                foreach (var sibling in _siblings)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(sibling, true);
                    var sv = ElementCompositionPreview.GetElementVisual(sibling);
                    sv.StopAnimation("Translation");
                    var existing = sv.Properties.TryGetVector3("Translation", out var cur) == CompositionGetValueStatus.Succeeded
                        ? cur
                        : Vector3.Zero;
                    sv.Properties.InsertVector3("Translation", new Vector3(existing.X, existing.Y + siblingStartY, existing.Z));
                    using var tr = c.CreateVector3KeyFrameAnimation();
                    tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                    tr.Duration = dur;
                    tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    sv.StartAnimation("Translation", tr);
                }

                batch.End();
            }
            catch { SettleImmediate(); }
        }

        private void CollectFollowingSiblings()
        {
            _siblings.Clear();
            DependencyObject? cur = bar;
            for (var depth = 0; depth < 6 && cur is not null; depth++)
            {
                DependencyObject? parent = null;
                try { parent = VisualTreeHelper.GetParent(cur); } catch { }
                if (parent is StackPanel stack && stack.Orientation == Orientation.Vertical)
                {
                    var idx = stack.Children.IndexOf(cur as UIElement);
                    if (idx >= 0)
                    {
                        for (int i = idx + 1; i < stack.Children.Count; i++)
                        {
                            var child = stack.Children[i];
                            if (child.Visibility == Visibility.Visible) _siblings.Add(child);
                        }
                    }
                }
                cur = parent;
            }
        }

        private void ResetSiblings()
        {
            foreach (var sibling in _siblings)
            {
                try
                {
                    var sv = ElementCompositionPreview.GetElementVisual(sibling);
                    sv.StopAnimation("Translation");
                    sv.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
            }
            _siblings.Clear();
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var completed = _completed;
            _batch = null;
            _completed = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        public void SettleImmediate()
        {
            _gen++;
            _pendingOpenFlip = false;
            Volatile.Write(ref _animUntilMs, 0);
            CancelBatch();
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(bar);
                v.StopAnimation("Opacity");
                v.Opacity = 1f;
                v.Clip = null;
                if (_clip is not null)
                {
                    _clip.StopAnimation("BottomInset");
                    _clip.BottomInset = 0f;
                }
            }
            catch { }
            ResetSiblings();
        }
    }

    private sealed class RecentEntranceBox { public long TickMs; }
    private static readonly ConditionalWeakTable<FrameworkElement, RecentEntranceBox> RecentItemEntrances = new();

    /// <summary>统一列表新增项入场编排（ItemsMotion 与 PulseNewTopItems 共用去重，240ms + y:10→0 + 前 6 项 24ms 错峰）。</summary>
    internal static void AnimateStaggeredItemEntrance(FrameworkElement child, int staggerIndex, float shiftY = 10f, int durationMs = 240, int stepDelayMs = 24)
    {
        if (!child.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off) return;
        var now = Environment.TickCount64;
        var box = RecentItemEntrances.GetOrCreateValue(child);
        if (unchecked(now - box.TickMs) < 120L) return;
        box.TickMs = now;

        var clampedDelay = Math.Clamp(staggerIndex, 0, 5) * stepDelayMs;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(child, true);
            var v = ElementCompositionPreview.GetElementVisual(child);
            v.StopAnimation("Translation");
            v.StopAnimation("Opacity");
            v.Opacity = 0f;
            v.Properties.InsertVector3("Translation", new Vector3(0f, shiftY, 0f));

            var c = v.Compositor;
            using var ease = Ease(c);
            using var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(0f, 0f);
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = TimeSpan.FromMilliseconds(Math.Min(durationMs, 180));
            if (clampedDelay > 0)
            {
                op.DelayTime = TimeSpan.FromMilliseconds(clampedDelay);
                op.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            }
            op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", op);

            using var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(0f, new Vector3(0f, shiftY, 0f));
            tr.InsertKeyFrame(1f, Vector3.Zero, ease);
            tr.Duration = TimeSpan.FromMilliseconds(durationMs);
            if (clampedDelay > 0)
            {
                tr.DelayTime = TimeSpan.FromMilliseconds(clampedDelay);
                tr.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            }
            tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Translation", tr);
        }
        catch { }
    }

    private sealed class RepeaterMotionState(ItemsRepeater repeater)
    {
        private bool _attached;
        private long _sourceToken;
        private System.Collections.Specialized.INotifyCollectionChanged? _observable;
        private readonly Dictionary<object, long> _pendingAdded = new(ReferenceEqualityComparer.Instance);
        private int _staggerBatchCount;
        private long _staggerBatchStartMs;
        private bool _suppressAdds;

        public void SetSuppressAddEntrance(bool suppress)
        {
            _suppressAdds = suppress;
            if (suppress) _pendingAdded.Clear();
        }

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
            if (!repeater.IsLoaded || !Enabled || _suppressAdds) return;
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
            if (unchecked(Environment.TickCount64 - ts) <= 500L && args.Element is FrameworkElement fe)
            {
                var now = Environment.TickCount64;
                if (unchecked(now - _staggerBatchStartMs) > 120L)
                {
                    _staggerBatchStartMs = now;
                    _staggerBatchCount = 0;
                }
                AnimateStaggeredItemEntrance(fe, _staggerBatchCount++, shiftY: 10f, durationMs: 240, stepDelayMs: 24);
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

        private bool IsControlSelected => control is NavigationViewItem { IsSelected: true } || Motion.GetNavSelected(control);

        internal void OnNavSelectedChanged() => OnSelectionChanged();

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
                using var ease = isEnterCurve ? Ease(compositor) : NaturalExitEase(compositor);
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

        private CompositionEasingFunction Ease(bool enter = true) =>
            enter ? Motion.Ease(_visual.Compositor) : CreateBezierEase(_visual.Compositor, MotionProfile.FadeOutCurve);

        private ScalarKeyFrameAnimation Scalar(float to, int duration, bool enter = true)
        {
            var animation = _visual.Compositor.CreateScalarKeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            using var ease = Ease(enter);
            animation.InsertKeyFrame(1, to, ease);
            animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration));
            animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            return animation;
        }

        private Vector3KeyFrameAnimation Vector(Vector3 to, int duration, bool enter = true)
        {
            var animation = _visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            using var ease = Ease(enter);
            animation.InsertKeyFrame(1, to, ease);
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
                using var opacity = Scalar(visible ? 1 : 0, duration, visible);
                if (delay > 0)
                {
                    opacity.DelayTime = TimeSpan.FromMilliseconds(delay);
                    opacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                }
                _visual.StartAnimation("Opacity", opacity);
                if (!_hasMoved && (offset != Vector3.Zero || running))
                {
                    using var translation = Vector(visible ? Vector3.Zero : offset, duration, visible);
                    if (delay > 0)
                    {
                        translation.DelayTime = TimeSpan.FromMilliseconds(delay);
                        translation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                    }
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
