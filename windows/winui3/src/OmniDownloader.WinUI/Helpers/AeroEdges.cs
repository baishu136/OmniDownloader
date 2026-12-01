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

// Static optical approximation, not a refraction or backdrop blur. One GPU
// gradient brush per window is shared by the existing card borders. Only the
// thin outer frame/divider adds visual elements; there is no idle animation.
internal static class AeroEdges
{
    private static readonly ConditionalWeakTable<FrameworkElement, Edges> Windows = new();
    private static readonly ConditionalWeakTable<Border, Card> Cards = new();

    internal static void Apply(Window window, EffectiveBackdropKind kind, bool dark, bool animate, NavigationView? nav)
    {
        if (window.Content is not Grid root) return;
        var enabled = kind == EffectiveBackdropKind.Aero || BackdropStyleLogic.IsHalftone(kind);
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
            Motion.PreferencesChanged += PreferencesChanged;
            window.AppWindow.Changed += WindowChanged;
        }

        private void OnClosed(object sender, WindowEventArgs args)
        {
            _window.Closed -= OnClosed;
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
                _brush ??= new EdgeBrush(ElementCompositionPreview.GetElementVisual(_root).Compositor);
                if (_frame is null)
                {
                    _frame = new Grid { IsHitTestVisible = false };
                    Grid.SetRowSpan(_frame, Math.Max(1, _root.RowDefinitions.Count));
                    _outer = new Border { BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(9) };
                    _frame.Children.Add(_outer);
                    _frame.Children.Add(new Border { BorderThickness = new Thickness(1), BorderBrush = _brush, CornerRadius = new CornerRadius(8) });
                    _frame.Children.Add(new Border { Margin = new Thickness(2), BorderThickness = new Thickness(.5), BorderBrush = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)), CornerRadius = new CornerRadius(6) });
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
                _outer!.BorderBrush = new SolidColorBrush(kind == EffectiveBackdropKind.Aero ? Color.FromArgb(12, 255, 255, 255) : Color.FromArgb(12, 210, 228, 255));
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
        private void WindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
        {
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
            var colors = new[] { Color.FromArgb(dark ? (byte)148 : (byte)174, 255, 255, 255), Color.FromArgb(78, 172, 217, 255), Color.FromArgb(18, 255, 255, 255), Color.FromArgb(64, 255, 208, 177), Color.FromArgb(112, 204, 226, 255) };
            if (neutral) for (var i = 0; i < colors.Length; i++) colors[i] = Color.FromArgb(colors[i].A, 255, 255, 255);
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
