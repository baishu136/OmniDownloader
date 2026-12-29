using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

// 通透玻璃 · 呼吸舒展：单个 HWND 内纯 GPU Composition 开屏。
// 不使用 SetWindowRgn 裁切，也不插入实心遮罩板 —— 首帧即透出 Mica / Acrylic / Aero 材质，
// 图标与壳层按 0-220 / 190-430 / 240-580ms 三段交叠舒展，任意时刻可被输入柔顺打断。
internal sealed class SplashTransition : IDisposable
{
    private const float IconStartScale = 0.86f;
    private const float IconExitScale = 0.94f;
    private const float IconExitShiftY = -10f;
    private const float TitleShiftY = -8f;
    private const float NavShiftX = -16f;
    private const float BodyStartScale = 0.965f;
    private const float BodyShiftY = 22f;

    private readonly Window _window;
    private readonly Grid _root;
    private readonly Grid _overlay;
    private readonly Image _icon;
    private readonly FrameworkElement _title, _navigation, _body;
    private readonly Action? _releaseInitialSurface;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Visual _iconVisual, _titleVisual, _navigationVisual, _bodyVisual;
    private readonly DispatcherQueueTimer _watchdog;
    private readonly PointerEventHandler _pointerInput;
    private readonly KeyEventHandler _keyInput;

    private CompositionScopedBatch? _batch;
    private CompositionScopedBatch? _iconBatch;
    private DispatcherQueueTimer? _stageTimer;
    private Action? _stageAction;
    private long _stageGen;
    private EventHandler<object>? _visibleFrame;
    private XamlRoot? _xamlRoot;
    private double _rasterScale;
    private long _gen;
    private bool _started, _done, _released, _interrupted, _activated;

    public Task Completion => _finished.Task;

    public SplashTransition(Window window, Grid root, FrameworkElement content, Grid overlay, Image icon,
        Image targetIcon, FrameworkElement title, FrameworkElement navigation, FrameworkElement body,
        Action? releaseInitialSurface = null)
    {
        _window = window;
        _root = root;
        _overlay = overlay;
        _icon = icon;
        _title = title;
        _navigation = navigation;
        _body = body;
        _releaseInitialSurface = releaseInitialSurface;
        _ = content;
        _ = targetIcon;

        _iconVisual = Prepare(icon);
        _titleVisual = Prepare(title);
        _navigationVisual = Prepare(navigation);
        _bodyVisual = Prepare(body);

        // 开屏层保持透明、非命中，只负责承载图标；不再放任何实心挡板
        overlay.Background = null;
        overlay.IsHitTestVisible = false;
        overlay.Visibility = Visibility.Collapsed;

        // 首帧前把壳层设为待入场态（纯合成属性写入，零布局、零重排）
        ApplyStartState();

        window.AppWindow.Changed += WindowChanged;
        window.Closed += Closed;
        window.Activated += Activated;
        Motion.PreferencesChanged += PreferencesChanged;
        root.SizeChanged += SizeChanged;
        root.AddHandler(UIElement.PointerPressedEvent, _pointerInput = (_, _) => Interrupt(), true);
        root.AddHandler(UIElement.KeyDownEvent, _keyInput = (_, _) => Interrupt(), true);

        // 单次兜底：极端丢帧或窗口不可见时也不会永久停留在待入场态
        _watchdog = root.DispatcherQueue.CreateTimer();
        _watchdog.IsRepeating = false;
        _watchdog.Interval = TimeSpan.FromMilliseconds(MotionProfile.SplashWatchdogMs);
        _watchdog.Tick += Watchdog;
        _watchdog.Start();
    }

    private static Visual Prepare(FrameworkElement element)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        return ElementCompositionPreview.GetElementVisual(element);
    }

    private void ApplyStartState()
    {
        try
        {
            _iconVisual.Opacity = 0f;
            _iconVisual.Scale = new Vector3(IconStartScale, IconStartScale, 1f);
            _iconVisual.Properties.InsertVector3("Translation", Vector3.Zero);

            _titleVisual.Opacity = 0f;
            _titleVisual.Properties.InsertVector3("Translation", new Vector3(0f, TitleShiftY, 0f));

            _navigationVisual.Opacity = 0f;
            _navigationVisual.Properties.InsertVector3("Translation", new Vector3(NavShiftX, 0f, 0f));

            _bodyVisual.Opacity = 0f;
            _bodyVisual.Scale = new Vector3(BodyStartScale, BodyStartScale, 1f);
            _bodyVisual.Properties.InsertVector3("Translation", new Vector3(0f, BodyShiftY, 0f));
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    private void ApplyCenterPoints()
    {
        ApplyCenterPoint(_icon);
        ApplyCenterPoint(_title);
        ApplyCenterPoint(_navigation);
        ApplyCenterPoint(_body);

        static void ApplyCenterPoint(FrameworkElement element)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                visual.CenterPoint = new Vector3((float)(element.ActualWidth * 0.5), (float)(element.ActualHeight * 0.5), 0f);
            }
            catch (System.Runtime.InteropServices.COMException) { }
        }
    }

    private void Watchdog(DispatcherQueueTimer sender, object args) => SettleImmediate();

    private void SizeChanged(object sender, SizeChangedEventArgs args) => Interrupt();

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_done) return;
        var minimized = sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if ((_started || _activated) && (!sender.IsVisible || minimized))
        {
            SettleImmediate();
            return;
        }
        if (args.DidSizeChange || args.DidPositionChange) Interrupt();
    }

    private void Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            _activated = true;
            return;
        }
        Interrupt();
    }

    private void Closed(object sender, WindowEventArgs args) => SettleImmediate();

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale != _rasterScale || !sender.IsHostVisible) SettleImmediate();
    }

    private void PreferencesChanged()
    {
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) SettleImmediate();
    }

    public async void Start(Action onExitStarted)
    {
        if (_started || _done) return;
        _started = true;
        var gen = _gen;
        try
        {
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                SettleImmediate();
                onExitStarted();
                return;
            }

            _xamlRoot = _root.XamlRoot;
            if (_xamlRoot is null || !_xamlRoot.IsHostVisible)
            {
                SettleImmediate();
                onExitStarted();
                return;
            }
            _rasterScale = _xamlRoot.RasterizationScale;
            _xamlRoot.Changed += RootChanged;

            _overlay.Visibility = Visibility.Visible;
            ApplyCenterPoints();
            await CommitAsync(_bodyVisual.Compositor);
            if (_done || gen != _gen) return;

            // 首个可见帧后立刻释放初始防白闪表面，随后开始纯 GPU 编排
            await WaitFirstFrameAsync().WaitAsync(TimeSpan.FromMilliseconds(400));
            if (_done || gen != _gen) return;
            ReleaseInitialSurface();
            onExitStarted();

            ApplyCenterPoints();
            StartTimeline();
        }
        catch (TimeoutException) { SettleImmediate(); }
        catch (Exception error)
        {
            Services.AppServices.WriteCrashLog("SplashTransition", error);
            SettleImmediate();
        }
    }

    private void StartTimeline()
    {
        var gen = _gen;
        var compositor = _bodyVisual.Compositor;
        using var ease = Motion.Ease(compositor);

        using var iconExitEase = Motion.CreateBezierEase(compositor, MotionProfile.PageExitCurve);
        var iconDurationMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.SplashIconTimelineDuration));
        var iconDuration = TimeSpan.FromMilliseconds(iconDurationMs);
        var titleDelay = Motion.ScaledDuration(MotionProfile.SplashTitleDelay);
        var titleDuration = Math.Max(1, Motion.ScaledDuration(MotionProfile.SplashTitleDuration));
        var navDelay = Motion.ScaledDuration(MotionProfile.SplashNavDelay);
        var navDuration = Math.Max(1, Motion.ScaledDuration(MotionProfile.SplashNavDuration));
        var bodyDelay = Motion.ScaledDuration(MotionProfile.SplashBodyDelay);
        var bodyDuration = Math.Max(1, Motion.ScaledDuration(MotionProfile.SplashBodyDuration));

        // 图标批次独立收尾，确保开屏遮罩紧贴图标退隐结束即折叠；定时器仅作超时兜底。
        var iconBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _iconBatch = iconBatch;
        iconBatch.Completed += (_, _) =>
        {
            if (gen != _gen || !ReferenceEquals(_iconBatch, iconBatch)) return;
            _iconBatch = null;
            try { iconBatch.Dispose(); } catch (System.Runtime.InteropServices.COMException) { }
            CollapseOverlay();
        };

        using (var iconOpacity = compositor.CreateScalarKeyFrameAnimation())
        {
            iconOpacity.InsertKeyFrame(0f, 0f);
            iconOpacity.InsertKeyFrame(0.50f, 1f, ease);
            iconOpacity.InsertKeyFrame(1f, 0f, iconExitEase);
            iconOpacity.Duration = iconDuration;
            iconOpacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _iconVisual.StartAnimation("Opacity", iconOpacity);
        }
        using (var iconScale = compositor.CreateVector3KeyFrameAnimation())
        {
            iconScale.InsertKeyFrame(0f, new Vector3(IconStartScale, IconStartScale, 1f));
            iconScale.InsertKeyFrame(0.50f, Vector3.One, ease);
            iconScale.InsertKeyFrame(1f, new Vector3(IconExitScale, IconExitScale, 1f), iconExitEase);
            iconScale.Duration = iconDuration;
            iconScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _iconVisual.StartAnimation("Scale", iconScale);
        }
        using (var iconShift = compositor.CreateVector3KeyFrameAnimation())
        {
            iconShift.InsertKeyFrame(0f, Vector3.Zero);
            iconShift.InsertKeyFrame(0.50f, Vector3.Zero);
            iconShift.InsertKeyFrame(1f, new Vector3(0f, IconExitShiftY, 0f), iconExitEase);
            iconShift.Duration = iconDuration;
            iconShift.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _iconVisual.StartAnimation("Translation", iconShift);
        }
        iconBatch.End();

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _batch = batch;
        batch.Completed += (_, _) =>
        {
            if (gen != _gen) return;
            SettleImmediate();
        };

        // 标题栏
        Vector(_titleVisual, "Translation", Vector3.Zero, titleDuration, titleDelay, ease);
        Scalar(_titleVisual, "Opacity", 1f, titleDuration, titleDelay, ease);

        // 侧边栏
        Vector(_navigationVisual, "Translation", Vector3.Zero, navDuration, navDelay, ease);
        Scalar(_navigationVisual, "Opacity", 1f, navDuration, navDelay, ease);

        // 主工作区景深落位（透明度在 0.45 关键帧即达 1.0）
        Vector(_bodyVisual, "Scale", Vector3.One, bodyDuration, bodyDelay, ease);
        Vector(_bodyVisual, "Translation", Vector3.Zero, bodyDuration, bodyDelay, ease);
        Scalar(_bodyVisual, "Opacity", 1f, bodyDuration, bodyDelay, ease, revealAt: 0.45f);

        batch.End();

        ScheduleStage(MotionProfile.SplashWatchdogMs, CollapseOverlay);
    }

    /// <summary>柔顺打断：取消后续延迟阶段，所有未到位元素以 this.StartingValue 加速收敛，绝不硬设跳变。</summary>
    private void Interrupt()
    {
        if (!_started || _done || _interrupted) return;
        _interrupted = true;
        var gen = ++_gen;
        CancelBatch();
        StopStage();
        var compositor = _bodyVisual.Compositor;
        using var ease = Motion.Ease(compositor);

        var iconFadeMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.SplashInterruptIconFadeMs));
        var settleMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.SplashInterruptSettleMs));

        var iconBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _iconBatch = iconBatch;
        iconBatch.Completed += (_, _) =>
        {
            if (gen != _gen || !ReferenceEquals(_iconBatch, iconBatch)) return;
            _iconBatch = null;
            try { iconBatch.Dispose(); } catch (System.Runtime.InteropServices.COMException) { }
            CollapseOverlay();
        };
        Scalar(_iconVisual, "Opacity", 0f, iconFadeMs, 0, ease);
        iconBatch.End();
        ScheduleStage(MotionProfile.SplashWatchdogMs, CollapseOverlay);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _batch = batch;
        batch.Completed += (_, _) =>
        {
            if (gen != _gen) return;
            SettleImmediate();
        };

        Accelerate(_titleVisual, ease, settleMs);
        Accelerate(_navigationVisual, ease, settleMs);
        Accelerate(_bodyVisual, ease, settleMs);
        batch.End();

        static void Accelerate(Visual visual, CompositionEasingFunction ease, int durationMs)
        {
            Scalar(visual, "Opacity", 1f, durationMs, 0, ease);
            Vector(visual, "Translation", Vector3.Zero, durationMs, 0, ease);
            Vector(visual, "Scale", Vector3.One, durationMs, 0, ease);
        }
    }

    private void CollapseOverlay()
    {
        // Settlement marks the timeline done before cleanup, including on interruption.
        // Keep the icon hidden even if a late composition commit restores its opacity.
        try { _overlay.Visibility = Visibility.Collapsed; } catch (System.Runtime.InteropServices.COMException) { }
        try { _icon.Source = null; } catch (System.Runtime.InteropServices.COMException) { }
    }

    private void ScheduleStage(int delayMs, Action action)
    {
        _stageTimer ??= _root.DispatcherQueue.CreateTimer();
        _stageTimer.Stop();
        _stageAction = action;
        _stageGen = _gen;
        _stageTimer.IsRepeating = false;
        _stageTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
        _stageTimer.Tick -= OnStageTick;
        _stageTimer.Tick += OnStageTick;
        _stageTimer.Start();
    }

    private void OnStageTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        sender.Tick -= OnStageTick;
        if (_done || _stageGen != _gen) return;
        var action = _stageAction;
        _stageAction = null;
        action?.Invoke();
    }

    private void StopStage()
    {
        try { _stageTimer?.Stop(); } catch { }
        _stageAction = null;
    }

    private static void Scalar(Visual visual, string property, float to, int durationMs, int delayMs,
        CompositionEasingFunction ease, float? from = null, float? revealAt = null)
    {
        using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        if (from is { } start)
        {
            animation.InsertKeyFrame(0f, start);
        }
        else
        {
            animation.InsertExpressionKeyFrame(0f, "this.StartingValue");
        }
        if (revealAt is { } reveal && reveal > 0f && reveal < 1f)
        {
            animation.InsertKeyFrame(reveal, to, ease);
            animation.InsertKeyFrame(1f, to);
        }
        else
        {
            animation.InsertKeyFrame(1f, to, ease);
        }
        animation.Duration = TimeSpan.FromMilliseconds(Math.Max(1, durationMs));
        if (delayMs > 0)
        {
            animation.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation(property, animation);
    }

    private static void Vector(Visual visual, string property, Vector3 to, int durationMs, int delayMs,
        CompositionEasingFunction ease, Vector3? from = null)
    {
        using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        if (from is { } start)
        {
            animation.InsertKeyFrame(0f, start);
        }
        else
        {
            animation.InsertExpressionKeyFrame(0f, "this.StartingValue");
        }
        animation.InsertKeyFrame(1f, to, ease);
        animation.Duration = TimeSpan.FromMilliseconds(Math.Max(1, durationMs));
        if (delayMs > 0)
        {
            animation.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation(property, animation);
    }

    private void CancelBatch()
    {
        var iconBatch = _iconBatch;
        _iconBatch = null;
        if (iconBatch is not null)
        {
            try { iconBatch.Dispose(); } catch (System.Runtime.InteropServices.COMException) { }
        }
        var batch = _batch;
        _batch = null;
        if (batch is null) return;
        try { batch.Dispose(); } catch (System.Runtime.InteropServices.COMException) { }
    }

    private static async Task CommitAsync(Compositor compositor) => await compositor.RequestCommitAsync();

    private Task WaitFirstFrameAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _visibleFrame = (_, _) =>
        {
            if (_visibleFrame is null) return;
            CompositionTarget.Rendering -= _visibleFrame;
            _visibleFrame = null;
            tcs.TrySetResult();
        };
        CompositionTarget.Rendering += _visibleFrame;
        return tcs.Task;
    }

    private void ReleaseInitialSurface()
    {
        if (_released) return;
        _released = true;
        _releaseInitialSurface?.Invoke();
    }

    /// <summary>立即结算：仅在窗口最小化、关闭、关闭系统动画或动效等级为 Off 时使用。</summary>
    public void SettleImmediate()
    {
        if (_done) return;
        _done = true;
        _gen++;
        CollapseOverlay();
        try { _watchdog.Stop(); _watchdog.Tick -= Watchdog; } catch { }
        StopStage();
        CancelBatch();
        if (_visibleFrame is not null)
        {
            CompositionTarget.Rendering -= _visibleFrame;
            _visibleFrame = null;
        }
        try
        {
            _root.SizeChanged -= SizeChanged;
            _root.RemoveHandler(UIElement.PointerPressedEvent, _pointerInput);
            _root.RemoveHandler(UIElement.KeyDownEvent, _keyInput);
            _window.AppWindow.Changed -= WindowChanged;
            _window.Closed -= Closed;
            _window.Activated -= Activated;
            Motion.PreferencesChanged -= PreferencesChanged;
            if (_xamlRoot is not null) _xamlRoot.Changed -= RootChanged;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        _xamlRoot = null;

        SettleVisual(_iconVisual, Vector3.One, Vector3.Zero, 0f);
        SettleVisual(_titleVisual, Vector3.One, Vector3.Zero, 1f);
        SettleVisual(_navigationVisual, Vector3.One, Vector3.Zero, 1f);
        SettleVisual(_bodyVisual, Vector3.One, Vector3.Zero, 1f);

        try { ReleaseInitialSurface(); }
        finally { _finished.TrySetResult(); }
    }

    private static void SettleVisual(Visual visual, Vector3 scale, Vector3 translation, float opacity)
    {
        try
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Scale = scale;
            visual.Properties.InsertVector3("Translation", translation);
            visual.Opacity = opacity;
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>开屏不再使用实心遮罩，主题变化时无需换色；保留方法以兼容既有调用点。</summary>
    public void UpdateTheme() { }

    public void Finish() => SettleImmediate();

    public void Dispose() => SettleImmediate();
}
