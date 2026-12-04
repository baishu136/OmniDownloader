using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>On-demand compositor transitions. No timers, render loop or per-control layers.</summary>
public static class Motion
{
    private static readonly ConditionalWeakTable<UIElement, Target> Targets = new();
    private static readonly List<WeakReference<Target>> Active = new();
    private static readonly object Gate = new();
    private static UISettings? _settings;
    private static volatile bool _systemEnabled = true;
    private static volatile bool _suppressed;
    private static readonly ConditionalWeakTable<Border, object> FeedbackTargets = new();
    private static readonly List<WeakReference<Border>> FeedbackSurfaces = new();
    private static Microsoft.UI.Dispatching.DispatcherQueue? _resourceDispatcher;
    internal static event Action? PreferencesChanged;
    private static readonly ConditionalWeakTable<SolidColorBrush, ColorTarget> ColorTargets = new();
    private static readonly List<WeakReference<ColorTarget>> ActiveColors = new();
#if PERFORMANCE_PROBE
    internal static bool? TestAnimationsEnabled = null;
    internal static void SetDiagnosticPreference(bool? value)
    {
        TestAnimationsEnabled=value;
        if(value==false)SettleActive();
        UpdateFeedback();
        PreferencesChanged?.Invoke();
    }
    internal static int ActiveAnimationCount { get { lock(Gate) return Active.Count(w=>w.TryGetTarget(out var t)&&t.IsAnimating); } }
    internal static int ActiveColorAnimationCount { get { lock(Gate) return ActiveColors.Count(w=>w.TryGetTarget(out var t)&&t.IsAnimating); } }
#endif
    public static bool Enabled
    {
        get
        {
            EnsureSettings();
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _systemEnabled = _settings!.AnimationsEnabled;
#if PERFORMANCE_PROBE
            if (TestAnimationsEnabled is { } enabled) return enabled && !_suppressed;
#endif
            return _systemEnabled && !_suppressed;
        }
    }

    private static void EnsureSettings()
    {
        if (_settings is not null) return;
        _settings = new UISettings();
        _systemEnabled = _settings.AnimationsEnabled;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _settings.AnimationsEnabledChanged += SettingsChanged;
    }

    private static void SettingsChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args)
    {
        _systemEnabled = sender.AnimationsEnabled;
        if (!_systemEnabled) SettleActive();
        _resourceDispatcher?.TryEnqueue(() => { UpdateFeedback(); PreferencesChanged?.Invoke(); });
    }

    public static void Initialize()
    {
        _resourceDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        EnsureSettings();
    }

    private static void ApplyFeedback(Border border)
    {
        var enabled = _systemEnabled;
#if PERFORMANCE_PROBE
        enabled=TestAnimationsEnabled??enabled;
#endif
        border.BackgroundTransition ??= new BrushTransition();
        border.BackgroundTransition.Duration = TimeSpan.FromMilliseconds(enabled ? MotionProfile.State : 0);
        foreach (var group in VisualStateManager.GetVisualStateGroups(border))
            foreach (var state in group.States)
                if (state.Storyboard is { } storyboard)
                    foreach (var animation in storyboard.Children.OfType<DoubleAnimation>())
                    {
                        animation.Duration = new Duration(TimeSpan.FromMilliseconds(enabled ? MotionProfile.State : 0));
                        animation.EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut };
                    }
    }

    private static void BindFeedback(Border border)
    {
        if (FeedbackTargets.TryGetValue(border, out _)) return;
        FeedbackTargets.Add(border, new object());
        FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out _));
        FeedbackSurfaces.Add(new(border));
        ApplyFeedback(border);
    }

    private static void UpdateFeedback()
    {
        FeedbackSurfaces.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in FeedbackSurfaces)
            if (weak.TryGetTarget(out var border))
                try { if (GetFeedback(border)) ApplyFeedback(border); } catch { /* Closed window. */ }
    }

    public static readonly DependencyProperty FeedbackProperty = DependencyProperty.RegisterAttached(
        "Feedback", typeof(bool), typeof(Motion), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not Border border) return;
            border.Loaded -= FeedbackLoaded;
            if ((bool)e.NewValue) { border.Loaded += FeedbackLoaded; if (border.IsLoaded) BindFeedback(border); }
        }));
    private static void FeedbackLoaded(object sender, RoutedEventArgs args) => BindFeedback((Border)sender);
    public static bool GetFeedback(DependencyObject element) => (bool)element.GetValue(FeedbackProperty);
    public static void SetFeedback(DependencyObject element, bool value) => element.SetValue(FeedbackProperty, value);

    public static void Suppress(bool value)
    {
        _suppressed = value;
        if (value) SettleActive();
        PreferencesChanged?.Invoke();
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
            if (target.Element.DispatcherQueue.HasThreadAccess) target.Settle();
            else target.Element.DispatcherQueue.TryEnqueue(() => target.Settle());
        }
        ColorTarget[] colors;
        lock (Gate) { colors = ActiveColors.Select(w => w.TryGetTarget(out var c) ? c : null).OfType<ColorTarget>().ToArray(); ActiveColors.Clear(); }
        foreach (var color in colors)
            if (color.Brush.DispatcherQueue.HasThreadAccess) color.Settle();
            else color.Brush.DispatcherQueue.TryEnqueue(color.Settle);
    }

    public static void Shutdown()
    {
        Suppress(true);
        if (_settings is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) _settings.AnimationsEnabledChanged -= SettingsChanged;
    }

    private static Target Get(UIElement element) => Targets.GetValue(element, e => new Target(e));
    internal static void Settle(UIElement element) { if (Targets.TryGetValue(element, out var target)) target.Settle(); }

    public static void Arrive(UIElement? element, int duration = MotionProfile.Page, float y = MotionProfile.EntryDistance, float x = 0, float initialOpacity = 0, int delay = 0)
    {
        if (element is null || element.Visibility != Visibility.Visible) return;
        try { Get(element).Fade(true, duration, new Vector3(x, y, 0), arrival: true, initialOpacity, delay); }
        catch { if (Targets.TryGetValue(element, out var target)) target.Settle(); element.Opacity = 1; }
    }

    public static void SetVisible(UIElement? element, bool visible, int duration = MotionProfile.Transient, float y = 0, Action? completed = null)
    {
        if (element is null) return;
        try { Get(element).Fade(visible, duration, new Vector3(0, y, 0), arrival: false, completed: completed); }
        catch { if (Targets.TryGetValue(element, out var target)) target.Settle(); element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed; element.Opacity = 1; completed?.Invoke(); }
    }

    public static void Move(UIElement element, Vector3 target, bool animate)
        => Get(element).Move(target, animate);

    // Only the auxiliary window's requested disclosure height changes. Startup
    // uses compositor transforms exclusively. No layout measurement per tick,
    // no timer survives the short resize, and reversal begins at the live size.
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
#if PERFORMANCE_PROBE
        internal bool IsAnimating => _storyboard is not null;
#endif
        public SolidColorBrush Brush { get; } = brush;
        private Storyboard? _storyboard;
        private EventHandler<object>? _completion;
        private Color _destination;

        public void Set(Color color, bool animate, int duration)
        {
            if (_storyboard is not null && _destination == color && animate && Enabled)
            {
                // Preserve progress only while animation is still permitted.
                return;
            }
            var current = Brush.Color;
            Stop();
            _destination = color;
            if (!animate || !Enabled || current == color) { Brush.Color = color; return; }
            Brush.Color = current;
            var animation = new ColorAnimationUsingKeyFrames
            {
                Duration = new Duration(TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration))),
                EnableDependentAnimation = false
            };
            // Match the Composition bridge's progress, not only its duration.
            // A spline key frame remains an independent XAML color animation.
            animation.KeyFrames.Add(new DiscreteColorKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = current });
            animation.KeyFrames.Add(new SplineColorKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration))), Value = color,
                KeySpline = new KeySpline { ControlPoint1 = new(EaseOutX1, 1), ControlPoint2 = new(EaseOutX2, 1) }
            });
            Storyboard.SetTarget(animation, Brush); Storyboard.SetTargetProperty(animation, "Color");
            var storyboard = new Storyboard(); storyboard.Children.Add(animation);
            _completion = (_, _) => { if (ReferenceEquals(_storyboard, storyboard)) Settle(); };
            _storyboard = storyboard; storyboard.Completed += _completion;
            lock (Gate) { ActiveColors.RemoveAll(w => !w.TryGetTarget(out var c) || c._storyboard is null || ReferenceEquals(c, this)); ActiveColors.Add(new(this)); }
            storyboard.Begin();
        }

        private void Stop()
        {
            var storyboard = _storyboard; var completion = _completion; _storyboard = null; _completion = null;
            if (storyboard is null) return;
            if (completion is not null) storyboard.Completed -= completion;
            storyboard.Stop();
        }
        public void Settle() { Stop(); Brush.Color = _destination; }
    }

    // Only opt-in disclosure surfaces participate; native button/menu/dialog templates remain native.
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
        public bool IsAnimating => _batch is not null || _prepared;

        public Target(UIElement element)
        {
            Element = element; _visible = element.Visibility == Visibility.Visible; _hitTest = element.IsHitTestVisible;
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
            catch { /* A closed window may have already released its compositor. */ }
            // Keep the running presentation. StartAnimation replaces it using this.StartingValue.
        }

        private CompositionEasingFunction Ease() => Motion.Ease(_visual.Compositor);
        private ScalarKeyFrameAnimation Scalar(float to, int duration)
        {
            return ScalarTransition(_visual, to, duration);
        }
        private Vector3KeyFrameAnimation Vector(Vector3 to, int duration)
        {
            var animation = _visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue"); animation.InsertKeyFrame(1, to, Ease());
            animation.Duration = TimeSpan.FromMilliseconds(MotionProfile.Bounded(duration)); animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            return animation;
        }

        private void Begin(Action start)
        {
            _batch = _visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            var batch = _batch;
            _completion = (_, _) => { if (ReferenceEquals(_batch, batch)) Settle(); };
            batch.Completed += _completion;
            lock (Gate)
            {
                Active.RemoveAll(w => !w.TryGetTarget(out var t) || !t.IsAnimating || ReferenceEquals(t, this));
                Active.Add(new(this));
            }
            start(); batch.End();
        }

        public void Fade(bool visible, int duration, Vector3 offset, bool arrival, float initialOpacity = 0, int delay = 0, Action? completed = null)
        {
            if (_batch is not null && !_position && _visible == visible) { _settled = completed; return; }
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
            Begin(() =>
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
            if (_position && _destination == destination) return;
            CancelCompletion(); _position = true; _visible = true; _destination = destination;
            if (!animate || !Enabled) { Settle(); return; }
            Begin(() => _visual.StartAnimation("Translation", Vector(destination, MotionProfile.Page)));
        }

        public void Settle()
        {
            var settled = _settled; _settled = null;
            _prepared = false;
            try
            {
                CancelCompletion();
                _visual.StopAnimation("Opacity"); _visual.StopAnimation("Translation");
                _visual.Properties.InsertVector3("Translation", _destination);
                if (!_position) _visual.Opacity = _visible ? 1 : 0;
            }
            catch { /* The compositor can already be closed during window teardown. */ }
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
