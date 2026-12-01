using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

// Android SplashTransition: linear alpha, smoothstep cross-scale, one compositor
// clock. The visible hold overlaps asynchronous initialization; no window resizing or frame callbacks.
internal sealed class SplashTransition : IDisposable
{
    private readonly Grid _root;
    private readonly FrameworkElement _content;
    private readonly Grid _overlay;
    private readonly Image _icon;
    private readonly Func<long?>? _firstPaint;
    private readonly Action? _releaseInitialSurface;
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _iconReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CompositionScopedBatch? _batch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _handler;
    private bool _started, _done;
    private EventHandler<object>? _visibleFrame;
    public Task Completion => _finished.Task;

    public SplashTransition(Grid root, FrameworkElement content, Grid overlay, Image icon,
        Func<long?>? firstPaint = null, Action? releaseInitialSurface = null)
    {
        _root = root; _content = content; _overlay = overlay; _icon = icon;
        _firstPaint = firstPaint; _releaseInitialSurface = releaseInitialSurface;
        icon.ImageOpened += IconOpened;
        icon.ImageFailed += IconFailed;
        if (icon.Source is null || icon.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapSource { PixelWidth: > 0 }) _iconReady.TrySetResult();
        overlay.IsHitTestVisible = false;
        overlay.Visibility = Visibility.Visible;
        var contentVisual = ElementCompositionPreview.GetElementVisual(content);
        contentVisual.Scale = new(.95f, .95f, 1);
        contentVisual.Opacity = 0;
        Motion.PreferencesChanged += PreferencesChanged;
        UpdateTheme();
    }

    public void UpdateTheme()
    {
        if (!_done) _overlay.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(NativeShellHelper.StartupSurface(_root));
    }
    private void PreferencesChanged() { if (!Motion.Enabled) Finish(); }
    private void IconOpened(object sender, RoutedEventArgs args) => _iconReady.TrySetResult();
    private void IconFailed(object sender, ExceptionRoutedEventArgs args) => _iconReady.TrySetResult();

    public async void Start(Action onExitStarted)
    {
        if (_started || _done) return;
        _started = true;
        try
        {
            if (!Motion.Enabled) { Finish(); return; }
            var content = ElementCompositionPreview.GetElementVisual(_content);
            await _iconReady.Task.WaitAsync(_cancel.Token);
            await content.Compositor.RequestCommitAsync();
            if (_done) return;
            var visibleFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _visibleFrame = (_, _) =>
            {
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= _visibleFrame;
                _visibleFrame = null;
                visibleFrame.TrySetResult();
            };
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += _visibleFrame;
            await visibleFrame.Task.WaitAsync(_cancel.Token);
#if PERFORMANCE_PROBE
            Diagnostics.StartupTrace.Splash(_root, "splash-visible-frame");
#endif
            // The visible XAML root and splash have now been submitted. Do not
            // spend the visible hold on initial layout/compositor setup.
            var shown = _firstPaint?.Invoke() ?? Stopwatch.GetTimestamp();
            _releaseInitialSurface?.Invoke();
            var remaining = MotionProfile.SplashHold - Stopwatch.GetElapsedTime(shown).TotalMilliseconds;
            if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining), _cancel.Token);
            if (_done || !Motion.Enabled) { Finish(); return; }
            var icon = ElementCompositionPreview.GetElementVisual(_icon);
            content.CenterPoint = new(content.Size.X / 2, content.Size.Y / 2, 0);
            icon.CenterPoint = new(icon.Size.X / 2, icon.Size.Y / 2, 0);
            var overlay = ElementCompositionPreview.GetElementVisual(_overlay);
            var compositor = content.Compositor;
            _batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _handler = (_, _) => Finish(); _batch.Completed += _handler;
            using var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0, 1); fade.InsertKeyFrame(1, 0, compositor.CreateLinearEasingFunction());
            fade.Duration = TimeSpan.FromMilliseconds(MotionProfile.Startup);
            fade.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            using var pageScale = Scale(compositor, .95f, 1);
            using var iconScale = Scale(compositor, 1, .85f);
            onExitStarted();
            overlay.StartAnimation("Opacity", fade);
            using var reveal = compositor.CreateScalarKeyFrameAnimation();
            reveal.InsertKeyFrame(0, 0);
            reveal.InsertKeyFrame(1, 1, Motion.Smoothstep(compositor));
            reveal.Duration = TimeSpan.FromMilliseconds(MotionProfile.Startup);
            reveal.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            content.StartAnimation("Opacity", reveal);
            content.StartAnimation("Scale", pageScale);
            icon.StartAnimation("Scale", iconScale);
            _batch.End();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Services.AppServices.WriteCrashLog("SplashTransition", error); Finish(); }
    }

    private static Vector3KeyFrameAnimation Scale(Compositor compositor, float from, float to)
    {
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0, new(from, from, 1));
        animation.InsertKeyFrame(1, new(to, to, 1), Motion.Smoothstep(compositor));
        animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Startup);
        animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        return animation;
    }

    public void Finish()
    {
        if (_done) return;
        _done = true; _cancel.Cancel();
        _releaseInitialSurface?.Invoke();
#if PERFORMANCE_PROBE
        Diagnostics.StartupTrace.Splash(_root, "splash-finished");
#endif
        if (_visibleFrame is not null)
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= _visibleFrame;
            _visibleFrame = null;
        }
        Motion.PreferencesChanged -= PreferencesChanged;
        _icon.ImageOpened -= IconOpened;
        _icon.ImageFailed -= IconFailed;
        if (_batch is { } batch)
        {
            if (_handler is not null) batch.Completed -= _handler;
            batch.Dispose(); _batch = null; _handler = null;
        }
        foreach (var element in new UIElement[] { _content, _icon })
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Scale"); visual.Scale = Vector3.One;
            visual.StopAnimation("Opacity"); visual.Opacity = 1;
        }
        var overlay = ElementCompositionPreview.GetElementVisual(_overlay);
        overlay.StopAnimation("Opacity"); overlay.Opacity = 0;
        _root.Children.Remove(_overlay); _overlay.Children.Clear(); _overlay.Background = null; _icon.Source = null;
        _finished.TrySetResult(); _cancel.Dispose();
    }
    public void Dispose() => Finish();
}
