using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

// One HWND, one temporary icon and a few major region visuals. No backend
// wait, per-frame layout work, extra window or persistent rendering handler.
internal sealed class SplashTransition : IDisposable
{
    private readonly Window _window;
    private readonly Grid _root, _overlay;
    private readonly FrameworkElement _content, _title, _navigation, _body;
    private readonly Image _icon, _targetIcon;
    private readonly Border _background = new() { IsHitTestVisible = false };
    private readonly Action? _releaseInitialSurface;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _iconReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CompositionScopedBatch? _batch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _handler;
    private EventHandler<object>? _visibleFrame;
    private XamlRoot? _xamlRoot;
    private double _rasterScale;
    private readonly float _originalTargetOpacity;
    private bool _started, _done;
    public Task Completion => _finished.Task;

    public SplashTransition(Window window, Grid root, FrameworkElement content, Grid overlay, Image icon,
        Image targetIcon, FrameworkElement title, FrameworkElement navigation, FrameworkElement body,
        Action? releaseInitialSurface = null)
    {
        _window = window; _root = root; _content = content; _overlay = overlay;
        _icon = icon; _targetIcon = targetIcon; _title = title; _navigation = navigation; _body = body;
        _releaseInitialSurface = releaseInitialSurface;
        icon.ImageOpened += IconOpened; icon.ImageFailed += IconFailed;
        if (icon.Source is null || icon.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapSource { PixelWidth: > 0 }) _iconReady.TrySetResult();
        overlay.Background = null; overlay.Children.Insert(0, _background);
        overlay.IsHitTestVisible = false; overlay.Visibility = Visibility.Visible;
        foreach (var element in new UIElement[] { content, icon, title, navigation, body }) ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var contentVisual = Visual(content); contentVisual.Scale = new(.97f, .97f, 1); contentVisual.Opacity = 0;
        var iconVisual = Visual(icon); iconVisual.Scale = new(.8f, .8f, 1); iconVisual.Opacity = 0;
        _originalTargetOpacity = Visual(targetIcon).Opacity; Visual(targetIcon).Opacity = 0;
        root.SizeChanged += SizeChanged; window.AppWindow.Changed += WindowChanged;
        window.Closed += Closed; Motion.PreferencesChanged += PreferencesChanged;
        UpdateTheme();
    }
    private static Visual Visual(UIElement element) => ElementCompositionPreview.GetElementVisual(element);
    public void UpdateTheme()
    {
        if (!_done) _background.Background = new SolidColorBrush(NativeShellHelper.StartupSurface(_root));
    }
    private void PreferencesChanged() { if (!Motion.Enabled) Finish(); }
    private void IconOpened(object sender, RoutedEventArgs args) => _iconReady.TrySetResult();
    private void IconFailed(object sender, ExceptionRoutedEventArgs args) => _iconReady.TrySetResult();
    private void SizeChanged(object sender, SizeChangedEventArgs args) { if (_started) Finish(); }
    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_started && (!sender.IsVisible || sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })) Finish();
    }
    private void Closed(object sender, WindowEventArgs args) => Finish();
    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    { if (sender.RasterizationScale != _rasterScale) Finish(); }

    public async void Start(Action onExitStarted)
    {
        if (_started || _done) return;
        _started = true;
        try
        {
            if (!Motion.Enabled) { Finish(); return; }
            await _iconReady.Task.WaitAsync(_cancel.Token);
            var content = Visual(_content); var icon = Visual(_icon);
            content.CenterPoint = new((float)_content.ActualWidth / 2, (float)_content.ActualHeight / 2, 0);
            icon.CenterPoint = new((float)_icon.ActualWidth / 2, (float)_icon.ActualHeight / 2, 0);
            ElementCompositionPreview.SetIsTranslationEnabled(_icon, true);
            _xamlRoot = _root.XamlRoot; _rasterScale = _xamlRoot.RasterizationScale; _xamlRoot.Changed += RootChanged;
            await content.Compositor.RequestCommitAsync();
            if (_done) return;
            var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _visibleFrame = (_, _) =>
            {
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= _visibleFrame;
                _visibleFrame = null; visible.TrySetResult();
            };
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += _visibleFrame;
            await visible.Task.WaitAsync(_cancel.Token);
            if (_done) return;
            _releaseInitialSurface?.Invoke();
#if PERFORMANCE_PROBE
            Diagnostics.StartupTrace.Splash(_root, "splash-icon-entry");
#endif
            await BatchAsync(() =>
            {
                Scalar(icon, "Opacity", 0, 1, MotionProfile.SplashEntry);
                Scale(icon, .8f, 1, MotionProfile.SplashEntry);
            });
            if (_done || !Motion.Enabled) { Finish(); return; }
            // Layout is already ready under the opaque cover, so the optional
            // stationary hold is skipped. Initialization has continued in parallel.
            var destination = TargetGeometry();
#if PERFORMANCE_PROBE
            Diagnostics.StartupTrace.SharedElement(_root, destination?.Translation, destination?.Scale);
#endif
            onExitStarted();
            await BatchAsync(() =>
            {
                Scalar(Visual(_background), "Opacity", 1, 0, MotionProfile.Startup);
                Scalar(content, "Opacity", 0, 1, MotionProfile.Startup);
                Scale(content, .97f, 1, MotionProfile.SplashTravel);
                Region(_title, Vector3.Zero, 0);
                Region(_navigation, new(-6, 0, 0), 25);
                Region(_body, new(0, 12, 0), 50);
                if (destination is { } target)
                {
                    Vector(icon, "Translation", Vector3.Zero, target.Translation, MotionProfile.SplashTravel);
                    Scale(icon, 1, target.Scale, MotionProfile.SplashTravel);
                }
                else
                {
                    Scalar(icon, "Opacity", 1, 0, MotionProfile.Startup);
                    Scale(icon, 1, .85f, MotionProfile.SplashTravel);
                }
            });
            Finish();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Services.AppServices.WriteCrashLog("SplashTransition", error); Finish(); }
    }

    private (Vector3 Translation, float Scale)? TargetGeometry()
    {
        if (!_targetIcon.IsLoaded || _targetIcon.Visibility != Visibility.Visible || _targetIcon.Source is null || _targetIcon.ActualWidth <= 0 || _icon.ActualWidth <= 0) return null;
        try
        {
            // Resolve inside the parent first: TransformToVisual(root) would
            // include the currently presented .97 parent scale. Its center is
            // invariant, so translate the local layout vector from that center.
            var center = new Point(_content.ActualWidth / 2, _content.ActualHeight / 2);
            var parentCenter = _content.TransformToVisual(_root).TransformPoint(center);
            var end = _targetIcon.TransformToVisual(_content).TransformPoint(new Point(_targetIcon.ActualWidth / 2, _targetIcon.ActualHeight / 2));
            var start = _icon.TransformToVisual(_root).TransformPoint(new Point(_icon.ActualWidth / 2, _icon.ActualHeight / 2));
            var x = parentCenter.X + end.X - center.X; var y = parentCenter.Y + end.Y - center.Y;
            if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x > _root.ActualWidth || y > _root.ActualHeight) return null;
            return (new((float)(x - start.X), (float)(y - start.Y), 0),
                (float)Math.Min(_targetIcon.ActualWidth / _icon.ActualWidth, _targetIcon.ActualHeight / _icon.ActualHeight));
        }
        catch (ArgumentException) { return null; }
    }
    private async Task BatchAsync(Action start)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = _batch = Visual(_root).Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _handler = (_, _) =>
        {
            if (!ReferenceEquals(_batch, batch)) return;
            CancelBatch(); completion.TrySetResult();
        };
        batch.Completed += _handler; start(); batch.End();
        await completion.Task.WaitAsync(_cancel.Token);
    }
    private static void Scalar(Visual visual, string property, float from, float to, int duration, int delay = 0)
    {
        using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, from); animation.InsertKeyFrame(1, to, Motion.Ease(visual.Compositor));
        animation.Duration = TimeSpan.FromMilliseconds(duration); animation.DelayTime = TimeSpan.FromMilliseconds(delay);
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay; animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        visual.StartAnimation(property, animation);
    }
    private static void Vector(Visual visual, string property, Vector3 from, Vector3 to, int duration, int delay = 0)
    {
        using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0, from); animation.InsertKeyFrame(1, to, Motion.Ease(visual.Compositor));
        animation.Duration = TimeSpan.FromMilliseconds(duration); animation.DelayTime = TimeSpan.FromMilliseconds(delay);
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay; animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        visual.StartAnimation(property, animation);
    }
    private static void Scale(Visual visual, float from, float to, int duration) => Vector(visual, "Scale", new(from, from, 1), new(to, to, 1), duration);
    private static void Region(FrameworkElement element, Vector3 offset, int delay)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true); var visual = Visual(element);
        Scalar(visual, "Opacity", 0, 1, MotionProfile.Startup, delay);
        Vector(visual, "Translation", offset, Vector3.Zero, MotionProfile.Startup, delay);
    }
    private void CancelBatch()
    {
        if (_batch is not { } batch) return;
        if (_handler is not null) batch.Completed -= _handler;
        _batch = null; _handler = null;
        try { batch.Dispose(); } catch (System.Runtime.InteropServices.COMException) { }
    }
    public void Finish()
    {
        if (_done) return;
        _done = true; _cancel.Cancel(); CancelBatch();
        _releaseInitialSurface?.Invoke();
#if PERFORMANCE_PROBE
        Diagnostics.StartupTrace.Splash(_root, "splash-finished");
        Diagnostics.StartupTrace.Backdrop(_window);
#endif
        if (_visibleFrame is not null) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= _visibleFrame;
        _visibleFrame = null;
        _root.SizeChanged -= SizeChanged; _window.AppWindow.Changed -= WindowChanged; _window.Closed -= Closed;
        if (_xamlRoot is not null) _xamlRoot.Changed -= RootChanged;
        _xamlRoot = null; Motion.PreferencesChanged -= PreferencesChanged;
        _icon.ImageOpened -= IconOpened; _icon.ImageFailed -= IconFailed;
        foreach (var element in new UIElement[] { _content, _icon, _title, _navigation, _body })
        {
            try
            {
                var visual = Visual(element); visual.StopAnimation("Scale"); visual.Scale = Vector3.One;
                visual.StopAnimation("Opacity"); visual.Opacity = 1;
                visual.StopAnimation("Translation"); visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch (System.Runtime.InteropServices.COMException) { /* XAML may already be tearing down its compositor. */ }
        }
        try { Visual(_targetIcon).Opacity = _originalTargetOpacity; Visual(_background).StopAnimation("Opacity"); }
        catch (System.Runtime.InteropServices.COMException) { }
        _root.Children.Remove(_overlay); _overlay.Children.Clear(); _overlay.Background = null; _background.Background = null; _icon.Source = null;
        _finished.TrySetResult(); _cancel.Dispose();
    }
    public void Dispose() => Finish();
}
