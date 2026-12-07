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

// One HWND: a short native silhouette reveal includes the system backdrop,
// while Composition scales its XAML surface and brings the main regions in.
// Startup never depends on an image/backend, a snapshot, or a layout resize.
internal sealed class SplashTransition : IDisposable
{
    private readonly Window _window;
    private readonly Grid _root, _overlay;
    private readonly FrameworkElement _content, _title, _navigation, _body;
    private readonly Image _icon;
    private readonly Border _background = new() { IsHitTestVisible = false };
    private readonly Action? _releaseInitialSurface;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<UIElement, (Vector3 Scale, float Opacity, Vector3 Translation)> _originals = new();
    private readonly HashSet<UIElement> _scaled = new(), _faded = new(), _translated = new();
    private readonly Vector3 _rootCenter;
    private readonly bool _contentHitTest;
    private readonly PointerEventHandler _pointerInput;
    private readonly KeyEventHandler _keyInput;
    private readonly DispatcherQueueTimer _watchdog;
    private WindowEntranceClip? _windowClip;
    private CompositionScopedBatch? _batch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _handler;
    private EventHandler<object>? _visibleFrame;
    private XamlRoot? _xamlRoot;
    private double _rasterScale;
    private bool _started, _done, _released, _activated;
    public Task Completion => _finished.Task;

    public SplashTransition(Window window, Grid root, FrameworkElement content, Grid overlay, Image icon,
        Image targetIcon, FrameworkElement title, FrameworkElement navigation, FrameworkElement body,
        Action? releaseInitialSurface = null)
    {
        _window = window; _root = root; _content = content; _overlay = overlay;
        _icon = icon; _title = title; _navigation = navigation; _body = body;
        _releaseInitialSurface = releaseInitialSurface;
        _contentHitTest = content.IsHitTestVisible;
        content.IsHitTestVisible = false;
        Remember(root); Remember(content); Remember(title); Remember(body);
        _rootCenter = Visual(root).CenterPoint;
        _faded.Add(content);
        Visual(content).Opacity = 0;

        // The startup sheet belongs below the real shell. The legacy temporary
        // logo stays collapsed; the title's real icon remains untouched.
        _ = targetIcon;
        icon.Visibility = Visibility.Collapsed;
        overlay.Background = null; overlay.IsHitTestVisible = false;
        overlay.Visibility = Visibility.Collapsed;
        Grid.SetRowSpan(_background, Math.Max(1, root.RowDefinitions.Count));
        root.Children.Insert(0, _background);
        UpdateTheme();
        if (Motion.IsFullMotion)
            _windowClip = WindowEntranceClip.TryCreate(window, MotionProfile.WindowEntranceInitialScale, MotionProfile.WindowEntranceDuration);
        if (_windowClip is not null) _windowClip.Interrupted += Finish;

        root.SizeChanged += SizeChanged; window.AppWindow.Changed += WindowChanged;
        window.Closed += Closed; window.Activated += Activated;
        Motion.PreferencesChanged += PreferencesChanged;

        // Also covers a window hidden before Loaded/Rendering, or a compositor
        // that stops producing frames. This is one shot, never a polling timer.
        _watchdog = root.DispatcherQueue.CreateTimer();
        _watchdog.IsRepeating = false;
        _watchdog.Interval = TimeSpan.FromMilliseconds(1800);
        _watchdog.Tick += Watchdog;
        _watchdog.Start();
        _pointerInput = (_, _) => { if (_started) Finish(); };
        _keyInput = (_, _) => { if (_started) Finish(); };
        root.AddHandler(UIElement.PointerPressedEvent, _pointerInput, true);
        root.AddHandler(UIElement.KeyDownEvent, _keyInput, true);
    }

    private static Visual Visual(UIElement element) => ElementCompositionPreview.GetElementVisual(element);
    private void Remember(UIElement element)
    {
        if (_originals.ContainsKey(element)) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = Visual(element);
        visual.Properties.TryGetVector3("Translation", out var translation);
        _originals.Add(element, (visual.Scale, visual.Opacity, translation));
    }

    public void UpdateTheme()
    {
        if (!_done) _background.Background = new SolidColorBrush(NativeShellHelper.StartupSurface(_root));
    }
    private void PreferencesChanged() { if (!Motion.IsFullMotion) Finish(); }
    private void Watchdog(DispatcherQueueTimer sender, object args) => Finish();
    private void SizeChanged(object sender, SizeChangedEventArgs args) { if (_started) Finish(); }
    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_done) return;
        if (((_started || _activated) && !sender.IsVisible) || args.DidSizeChange || args.DidPositionChange ||
            sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) Finish();
    }
    private void Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) _activated = true;
        else if (_started || _activated) Finish();
    }
    private void Closed(object sender, WindowEventArgs args) => Finish();
    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale != _rasterScale || !sender.IsHostVisible) Finish();
    }

    public async void Start(Action onExitStarted)
    {
        if (_started || _done) return;
        _started = true;
        try
        {
            if (!Motion.Enabled) { Finish(); return; }
            _xamlRoot = _root.XamlRoot;
            if (_xamlRoot is null || !_xamlRoot.IsHostVisible) { Finish(); return; }
            _rasterScale = _xamlRoot.RasterizationScale;
            _xamlRoot.Changed += RootChanged;

            var root = Visual(_root);
            var fullEntrance = Motion.IsFullMotion && _windowClip is not null;
            root.CenterPoint = new((float)_root.ActualWidth / 2, (float)_root.ActualHeight / 2, 0);
            if (fullEntrance)
            {
                _scaled.Add(_root);
                root.Scale = _originals[_root].Scale * new Vector3(MotionProfile.WindowEntranceInitialScale, MotionProfile.WindowEntranceInitialScale, 1);
            }

            // MainNavigationHost also contains the page. Resolve the pane's
            // actual template surface so page and navigation do not inherit
            // one another's entrance transform or opacity.
            var navigation = FindPane(_navigation);
            if (navigation is not null) Remember(navigation);
            PrepareRegion(_title); PrepareRegion(_body);
            if (navigation is not null) PrepareRegion(navigation);
            Visual(_content).Opacity = _originals[_content].Opacity;

            await CommitAsync(root.Compositor).WaitAsync(TimeSpan.FromMilliseconds(500), _cancel.Token);
            if (_done) return;
            var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _visibleFrame = (_, _) =>
            {
                CompositionTarget.Rendering -= _visibleFrame;
                _visibleFrame = null;
                visible.TrySetResult();
            };
            CompositionTarget.Rendering += _visibleFrame;
            await visible.Task.WaitAsync(TimeSpan.FromMilliseconds(350), _cancel.Token);
            if (_done) return;
            ReleaseInitialSurface();
            // The first committed UI is usable while its visual entrance runs.
            // A user's first interaction settles our transforms immediately.
            _content.IsHitTestVisible = _contentHitTest;
            onExitStarted();
#if PERFORMANCE_PROBE
            Diagnostics.StartupTrace.Splash(_root, "window-entrance");
#endif
            var duration = fullEntrance ? MotionProfile.WindowEntranceDuration : MotionProfile.Micro;
            var regionDelay = fullEntrance ? MotionProfile.WindowEntranceRegionDelay : 0;
            var regionDuration = fullEntrance ? MotionProfile.WindowEntranceRegionDuration : MotionProfile.Micro;
            _windowClip?.Start();
            await BatchAsync(() =>
            {
                if (fullEntrance)
                    Vector(root, "Scale", root.Scale, _originals[_root].Scale, duration);
                Scalar(Visual(_background), "Opacity", 1, 0, regionDuration, regionDelay);
                Region(_title, fullEntrance ? new(-14, -10, 0) : Vector3.Zero, regionDuration, regionDelay);
                if (navigation is not null)
                    Region(navigation, fullEntrance ? new(-20, 14, 0) : Vector3.Zero, regionDuration, regionDelay);
                Region(_body, fullEntrance ? new(22, 18, 0) : Vector3.Zero, regionDuration, regionDelay);
            }, regionDelay + regionDuration);
            Finish();
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { Finish(); }
        catch (Exception error) { Services.AppServices.WriteCrashLog("SplashTransition", error); Finish(); }
    }

    private static FrameworkElement? FindPane(DependencyObject element)
    {
        if (element is FrameworkElement { Name: "PaneContentGrid" } pane) return pane;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindPane(VisualTreeHelper.GetChild(element, i)) is { } result) return result;
        return null;
    }

    private static async Task CommitAsync(Compositor compositor) => await compositor.RequestCommitAsync();
    private void PrepareRegion(FrameworkElement element)
    {
        _faded.Add(element);
        Visual(element).Opacity = 0;
    }
    private void Region(FrameworkElement element, Vector3 offset, int duration, int delay)
    {
        var visual = Visual(element);
        var original = _originals[element];
        _translated.Add(element);
        Scalar(visual, "Opacity", 0, original.Opacity, duration, delay);
        Vector(visual, "Translation", original.Translation + offset, original.Translation, duration, delay);
    }

    private async Task BatchAsync(Action start, int duration)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = _batch = Visual(_root).Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _handler = (_, _) =>
        {
            if (!ReferenceEquals(_batch, batch)) return;
            CancelBatch(); completion.TrySetResult();
        };
        batch.Completed += _handler; start(); batch.End();
        await completion.Task.WaitAsync(TimeSpan.FromMilliseconds(duration + 450), _cancel.Token);
    }
    private static void Scalar(Visual visual, string property, float from, float to, int duration, int delay = 0)
    {
        using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, from); animation.InsertKeyFrame(1, to, Motion.Ease(visual.Compositor));
        animation.Duration = TimeSpan.FromMilliseconds(duration); animation.DelayTime = TimeSpan.FromMilliseconds(delay);
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation(property, animation);
    }
    private static void Vector(Visual visual, string property, Vector3 from, Vector3 to, int duration, int delay = 0)
    {
        using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0, from); animation.InsertKeyFrame(1, to, Motion.Ease(visual.Compositor));
        animation.Duration = TimeSpan.FromMilliseconds(duration); animation.DelayTime = TimeSpan.FromMilliseconds(delay);
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation(property, animation);
    }
    private void CancelBatch()
    {
        if (_batch is not { } batch) return;
        if (_handler is not null) batch.Completed -= _handler;
        _batch = null; _handler = null;
        try { batch.Dispose(); } catch (System.Runtime.InteropServices.COMException) { }
    }
    private void ReleaseInitialSurface()
    {
        if (_released) return;
        _released = true;
        _releaseInitialSurface?.Invoke();
    }

    public void Finish()
    {
        if (_done) return;
        _done = true;
        _watchdog.Stop(); _watchdog.Tick -= Watchdog;
        _cancel.Cancel(); CancelBatch();
        if (_windowClip is not null)
        {
            _windowClip.Interrupted -= Finish;
            _windowClip.Dispose(); _windowClip = null;
        }
        if (_visibleFrame is not null) CompositionTarget.Rendering -= _visibleFrame;
        _visibleFrame = null;
        _root.SizeChanged -= SizeChanged; _window.AppWindow.Changed -= WindowChanged;
        _root.RemoveHandler(UIElement.PointerPressedEvent, _pointerInput);
        _root.RemoveHandler(UIElement.KeyDownEvent, _keyInput);
        _window.Closed -= Closed; _window.Activated -= Activated;
        if (_xamlRoot is not null) _xamlRoot.Changed -= RootChanged;
        _xamlRoot = null; Motion.PreferencesChanged -= PreferencesChanged;
        foreach (var (element, original) in _originals)
        {
            try
            {
                var visual = Visual(element);
                if (_scaled.Contains(element)) { visual.StopAnimation("Scale"); visual.Scale = original.Scale; }
                if (_faded.Contains(element)) { visual.StopAnimation("Opacity"); visual.Opacity = original.Opacity; }
                if (_translated.Contains(element))
                {
                    visual.StopAnimation("Translation"); visual.Properties.InsertVector3("Translation", original.Translation);
                }
                if (ReferenceEquals(element, _root)) visual.CenterPoint = _rootCenter;
            }
            catch (System.Runtime.InteropServices.COMException) { /* XAML may already be tearing down its compositor. */ }
        }
        _content.IsHitTestVisible = _contentHitTest;
        try { Visual(_background).StopAnimation("Opacity"); }
        catch (System.Runtime.InteropServices.COMException) { }
        _root.Children.Remove(_background); _background.Background = null;
        _root.Children.Remove(_overlay); _overlay.Children.Clear(); _overlay.Background = null; _icon.Source = null;
        try { ReleaseInitialSurface(); }
        finally
        {
#if PERFORMANCE_PROBE
            Diagnostics.StartupTrace.Splash(_root, "splash-finished");
            Diagnostics.StartupTrace.Backdrop(_window);
#endif
            _finished.TrySetResult(); _cancel.Dispose();
        }
    }
    public void Dispose() => Finish();
}
