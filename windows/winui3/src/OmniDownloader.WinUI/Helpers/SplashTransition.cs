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
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CompositionScopedBatch? _batch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _handler;
    private bool _started, _done;
    public Task Completion => _finished.Task;

    public SplashTransition(Grid root, FrameworkElement content, Grid overlay, Image icon)
    {
        _root = root; _content = content; _overlay = overlay; _icon = icon;
        overlay.IsHitTestVisible = false;
        overlay.Visibility = Visibility.Visible;
        ElementCompositionPreview.GetElementVisual(content).Scale = new(.95f, .95f, 1);
        Motion.PreferencesChanged += PreferencesChanged;
        UpdateTheme();
    }

    public void UpdateTheme()
    {
        if (!_done) _overlay.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(NativeShellHelper.StartupSurface(_root));
    }
    private void PreferencesChanged() { if (!Motion.Enabled) Finish(); }

    public async void Start(Action onExitStarted)
    {
        if (_started || _done) return;
        _started = true;
        try
        {
            if (!Motion.Enabled) { Finish(); return; }
            var shown = Stopwatch.GetTimestamp();
            var content = ElementCompositionPreview.GetElementVisual(_content);
            await content.Compositor.RequestCommitAsync();
            if (_done) return;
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
        Motion.PreferencesChanged -= PreferencesChanged;
        if (_batch is { } batch)
        {
            if (_handler is not null) batch.Completed -= _handler;
            batch.Dispose(); _batch = null; _handler = null;
        }
        foreach (var element in new UIElement[] { _content, _icon })
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Scale"); visual.Scale = Vector3.One;
        }
        var overlay = ElementCompositionPreview.GetElementVisual(_overlay);
        overlay.StopAnimation("Opacity"); overlay.Opacity = 0;
        _root.Children.Remove(_overlay); _overlay.Children.Clear(); _overlay.Background = null; _icon.Source = null;
        _finished.TrySetResult(); _cancel.Dispose();
    }
    public void Dispose() => Finish();
}
