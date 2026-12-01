using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// Ghost-inspired native frame and restrained neutral content outlines.
// Existing window/card backgrounds remain unchanged. The shared brush uses
// existing interruptible color transitions and has no idle animation.
internal static class AeroEdges
{
    private static readonly ConditionalWeakTable<FrameworkElement, Edges> Windows = new();
    private static readonly ConditionalWeakTable<Border, Card> Cards = new();

    internal static void Apply(Window window, EffectiveBackdropKind kind, bool dark, bool animate, NavigationView? nav)
    {
        if (window.Content is not Grid root) return;
        var enabled = kind == EffectiveBackdropKind.Aero;
        if (!enabled && !Windows.TryGetValue(root, out _)) return;
        Windows.GetValue(root, _ => new Edges(window, root, nav)).Set(enabled, dark, kind, animate);
        if (enabled) GlassScene.VisitSurfaces(root, Track);
    }

    internal static void Track(Border border)
    {
        if (!ReferenceEquals(border.Style, Application.Current.Resources["OmniCardBorderStyle"])) return;
        Cards.GetValue(border, b => new Card(b)).Refresh();
    }

    private sealed class Card
    {
        private readonly Border _border;
        private bool _applied;
        private WeakReference<Edges>? _registered;
        internal Card(Border border) { _border = border; border.Loaded += (_, _) => Refresh(); }
        internal void Refresh()
        {
            if (_border.XamlRoot?.Content is FrameworkElement root && Windows.TryGetValue(root, out var owner) && owner.Enabled)
            {
                if (!_applied && _border.ReadLocalValue(Border.BorderBrushProperty) != DependencyProperty.UnsetValue) return;
                _border.BorderBrush = owner.Brush;
                _applied = true;
                if (_registered is null || !_registered.TryGetTarget(out var previous) || !ReferenceEquals(previous, owner))
                { _registered = new(owner); owner.Cards.Add(new(this)); }
            }
        }
        internal void Restore() { if (_applied) { _border.ClearValue(Border.BorderBrushProperty); _applied = false; } }
    }

    private sealed class Edges
    {
        private readonly Window _window;
        private readonly Grid _root;
        private readonly NavigationView? _nav;
        private Grid? _frame;
        private Border? _divider;
        private Border? _outer;
        private EdgeBrush? _brush;
        private bool _dark;
        private bool _active = true;
        private EffectiveBackdropKind _kind;
        private int _version;
        internal bool Enabled { get; private set; }
        internal Brush? Brush => _brush;
        internal readonly List<WeakReference<Card>> Cards = new();

        internal Edges(Window window, Grid root, NavigationView? nav)
        {
            _window = window; _root = root; _nav = nav;
            if (nav is not null) { nav.SizeChanged += NavSize; nav.DisplayModeChanged += NavDisplay; }
            window.Closed += OnClosed;
            window.Activated += OnActivated;
            Motion.PreferencesChanged += PreferencesChanged;
            window.AppWindow.Changed += WindowChanged;
        }

        private void OnClosed(object sender, WindowEventArgs args)
        {
            _window.Closed -= OnClosed;
            _window.Activated -= OnActivated;
            _version++; Enabled = false;
            if (_nav is not null) { _nav.SizeChanged -= NavSize; _nav.DisplayModeChanged -= NavDisplay; }
            Motion.PreferencesChanged -= PreferencesChanged;
            _window.AppWindow.Changed -= WindowChanged;
            Restore(true);
        }

        internal void Set(bool enabled, bool dark, EffectiveBackdropKind kind, bool animate)
        {
            if (enabled && Enabled && _dark == dark && _kind == kind) return;
            var version = ++_version; Enabled = enabled; _dark = dark; _kind = kind;
            if (enabled)
            {
                var compositor = ElementCompositionPreview.GetElementVisual(_root).Compositor;
                _brush ??= new EdgeBrush(compositor);
                if (_frame is null)
                {
                    _frame = new Grid { IsHitTestVisible = false };
                    Grid.SetRowSpan(_frame, Math.Max(1, _root.RowDefinitions.Count));
                    // Win11 owns its native outline. Win10's borderless HWND needs
                    // one physical-pixel client outline, not nested white rings.
                    _outer = new Border { BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent), CornerRadius = new CornerRadius(8) };
                    _frame.Children.Add(_outer);
                    if (_nav is not null)
                    {
                        _divider = new Border { Width = 1, BorderBrush = _brush, BorderThickness = new Thickness(1, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 42, 0, 0) };
                        _frame.Children.Add(_divider); UpdateDivider();
                    }
                    var splash = _root.Children.OfType<FrameworkElement>().FirstOrDefault(e => e.Name == "StartupSplash");
                    _root.Children.Insert(splash is null ? _root.Children.Count : _root.Children.IndexOf(splash), _frame);
                    if (animate) Motion.Arrive(_frame, 240, 0);
                }
                else Motion.SetVisible(_frame, true, 240, 0);
                UpdateWindowFrame(animate);
                _brush.Set(dark, kind == EffectiveBackdropKind.Aero, null, animate, null);
                Cards.RemoveAll(w => !w.TryGetTarget(out _));
                foreach (var weak in Cards) if (weak.TryGetTarget(out var card)) card.Refresh();
                return;
            }
            if (_brush is null) return;
            if (_frame is not null) Motion.SetVisible(_frame, false, 240, 0);
            var flat = dark ? Color.FromArgb(kind == EffectiveBackdropKind.NativeOriginal ? (byte)30 : (byte)34, 255, 255, 255)
                : Color.FromArgb(kind == EffectiveBackdropKind.NativeOriginal ? (byte)22 : (byte)26, 0, 0, 0);
            if (kind == EffectiveBackdropKind.Acrylic) flat = dark ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(105, 255, 255, 255);
            _brush.Set(dark, false, flat, animate, () => { if (version == _version && !Enabled) Restore(); });
        }

        private void Restore(bool closing = false)
        {
            foreach (var weak in Cards) if (weak.TryGetTarget(out var card)) card.Restore();
            if (closing) Cards.Clear();
            if (_frame is not null) _root.Children.Remove(_frame);
            _frame = null; _divider = null; _outer = null; _brush?.Dispose(); _brush = null;
        }
        private void PreferencesChanged() { if (!Motion.Enabled) Settle(); }
        private void OnActivated(object sender, WindowActivatedEventArgs args)
        {
            _active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (Enabled) NativeShellHelper.UpdateGhostAeroBorder(WinRT.Interop.WindowNative.GetWindowHandle(_window), _active);
            UpdateWindowFrame(false);
        }
        private void UpdateWindowFrame(bool animate)
        {
            if (_outer is null) return;
            var maximized = _window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Maximized };
            var thickness = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || maximized
                ? 0 : 1 / Math.Max(1, _root.XamlRoot?.RasterizationScale ?? NativeShellHelper.WindowScale(_window));
            var desired = new Thickness(thickness);
            if (!_outer.BorderThickness.Equals(desired)) _outer.BorderThickness = desired;
            var channel = _dark ? (byte)82 : (byte)160;
            var color = Color.FromArgb(_active ? (byte)160 : (byte)80, channel, channel, channel);
            Motion.AnimateColor((SolidColorBrush)_outer.BorderBrush, color, animate);
        }
        private void WindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
        {
            if (args.DidSizeChange || args.DidPositionChange || args.DidPresenterChange) UpdateWindowFrame(false);
            if (!sender.IsVisible || sender.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized }) Settle();
        }
        private void Settle()
        {
            _version++;
            if (_frame is not null) Motion.Settle(_frame);
            if (Enabled) _brush?.Set(_dark, _kind == EffectiveBackdropKind.Aero, null, false, null);
            else Restore();
        }
        private void NavSize(object sender, SizeChangedEventArgs args) => UpdateDivider();
        private void NavDisplay(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args) => UpdateDivider();
        private void UpdateDivider()
        {
            if (_divider is null || _nav is null) return;
            _divider.Visibility = _nav.DisplayMode == NavigationViewDisplayMode.Minimal ? Visibility.Collapsed : Visibility.Visible;
            var width = _nav.DisplayMode == NavigationViewDisplayMode.Expanded ? _nav.OpenPaneLength : _nav.CompactPaneLength;
            _divider.Margin = new Thickness(Math.Max(0, width - 1), 42, 0, 0);
        }
    }

    private sealed class EdgeBrush : XamlCompositionBrushBase, IDisposable
    {
        private readonly Compositor _compositor;
        private readonly CompositionLinearGradientBrush _native;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _complete;
        internal EdgeBrush(Compositor compositor)
        {
            _compositor = compositor; _native = compositor.CreateLinearGradientBrush();
            _native.StartPoint = Vector2.Zero; _native.EndPoint = Vector2.One;
            foreach (var offset in new[] { 0f, .22f, .48f, .70f, 1f }) _native.ColorStops.Add(compositor.CreateColorGradientStop(offset, Microsoft.UI.Colors.Transparent));
        }
        protected override void OnConnected() => CompositionBrush = _native;
        protected override void OnDisconnected() => CompositionBrush = null;
        private void Cancel()
        {
            if (_batch is not { } batch) return;
            if (_complete is not null) batch.Completed -= _complete;
            batch.Dispose(); _batch = null; _complete = null;
        }
        internal void Set(bool dark, bool neutral, Color? flat, bool animate, Action? finished)
        {
            Cancel();
            // Match the reference's restrained content boundary: black at
            // 18% in dark mode and 6.8% in light mode. No chromatic highlights.
            var border = neutral ? Color.FromArgb(dark ? (byte)46 : (byte)17, 0, 0, 0)
                : dark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0);
            var colors = Enumerable.Repeat(border, _native.ColorStops.Count).ToArray();
            if (!animate || !Motion.Enabled)
            {
                for (var i = 0; i < colors.Length; i++) { _native.ColorStops[i].StopAnimation("Color"); _native.ColorStops[i].Color = flat ?? colors[i]; }
                finished?.Invoke(); return;
            }
            var batch = _batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _complete = (_, _) => { if (ReferenceEquals(_batch, batch)) { Cancel(); finished?.Invoke(); } };
            batch.Completed += _complete;
            for (var i = 0; i < colors.Length; i++)
            {
                using var animation = _compositor.CreateColorKeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue"); animation.InsertKeyFrame(1, flat ?? colors[i], Motion.Ease(_compositor));
                animation.Duration = TimeSpan.FromMilliseconds(240); animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
                _native.ColorStops[i].StartAnimation("Color", animation);
            }
            batch.End();
        }
        public void Dispose()
        {
            Cancel();
            foreach (var stop in _native.ColorStops) stop.StopAnimation("Color");
            CompositionBrush = null; _native.Dispose();
        }
    }
}
