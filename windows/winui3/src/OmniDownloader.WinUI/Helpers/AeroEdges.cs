using System.Runtime.CompilerServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

// Win11 owns the native outline. Win10 uses a single neutral physical pixel;
// there are no optical rings, divider highlights or card-edge effects.
internal static class AeroEdges
{
    private static readonly ConditionalWeakTable<Grid, WindowOutline> Windows = new();
    internal static void Apply(Window window, EffectiveBackdropKind kind, bool dark, bool animate, NavigationView? nav)
    {
        if (window.Content is not Grid root) return;
        var enabled = !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) &&
            kind is EffectiveBackdropKind.Aero or EffectiveBackdropKind.MonochromeHalftone;
        if (!enabled && !Windows.TryGetValue(root, out _)) return;
        Windows.GetValue(root, _ => new WindowOutline(window, root)).Set(enabled, dark, animate);
    }

    private sealed class WindowOutline
    {
        private readonly Window _window;
        private readonly Grid _root;
        private readonly SolidColorBrush _brush = new();
        private Border? _border;
        private bool _enabled, _dark, _active = true;
        private bool? _lastMaximized;
        private double _lastScale;
        private Color? _lastColor;
        internal WindowOutline(Window window, Grid root)
        {
            _window = window; _root = root;
            window.Closed += Closed; window.Activated += Activated;
            window.AppWindow.Changed += Changed; root.SizeChanged += SizeChanged;
        }
        internal void Set(bool enabled, bool dark, bool animate)
        {
            _enabled = enabled; _dark = dark;
            if (!enabled)
            {
                if (_border is not null) _root.Children.Remove(_border);
                _border = null;
                _lastMaximized = null;
                _lastScale = 0;
                _lastColor = null;
                return;
            }
            if (_border is null)
            {
                _border = new Border { BorderBrush = _brush, IsHitTestVisible = false };
                Grid.SetRowSpan(_border, Math.Max(1, _root.RowDefinitions.Count));
                Grid.SetColumnSpan(_border, Math.Max(1, _root.ColumnDefinitions.Count));
                var splash = _root.Children.OfType<FrameworkElement>().FirstOrDefault(e => e.Name == "StartupSplash");
                _root.Children.Insert(splash is null ? _root.Children.Count : _root.Children.IndexOf(splash), _border);
            }
            Update(animate);
        }
        private void Update(bool animate)
        {
            if (_border is null) return;
            var scale = Math.Max(1.0, _root.XamlRoot?.RasterizationScale ?? NativeShellHelper.WindowScale(_window));
            var area = DisplayArea.GetFromWindowId(_window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var position = _window.AppWindow.Position; var size = _window.AppWindow.Size;
            var maximized = _window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } ||
                position.X == area.X && position.Y == area.Y && size.Width >= area.Width && size.Height >= area.Height;
            if (_lastMaximized != maximized || Math.Abs(_lastScale - scale) > 0.01)
            {
                _lastMaximized = maximized;
                _lastScale = scale;
                var thickness = new Thickness(maximized ? 0 : 1 / scale);
                if (!_border.BorderThickness.Equals(thickness)) _border.BorderThickness = thickness;
            }
            var channel = _dark ? (byte)82 : (byte)160;
            var targetColor = Color.FromArgb(_active ? (byte)160 : (byte)80, channel, channel, channel);
            if (_lastColor != targetColor)
            {
                _lastColor = targetColor;
                Motion.AnimateColor(_brush, targetColor, animate);
            }
        }
        private void Activated(object sender, WindowActivatedEventArgs args)
        {
            _active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (_enabled) Update(false);
        }
        private void Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (!_enabled) return;
            if (args.DidSizeChange || args.DidPresenterChange)
            {
                Update(false);
                return;
            }
            if (args.DidPositionChange)
            {
                var scale = Math.Max(1.0, _root.XamlRoot?.RasterizationScale ?? NativeShellHelper.WindowScale(_window));
                if (_lastMaximized == true || Math.Abs(scale - _lastScale) > 0.01)
                {
                    Update(false);
                }
            }
        }
        private void SizeChanged(object sender, SizeChangedEventArgs args) { if (_enabled) Update(false); }
        private void Closed(object sender, WindowEventArgs args)
        {
            _window.Closed -= Closed; _window.Activated -= Activated; _window.AppWindow.Changed -= Changed;
            _root.SizeChanged -= SizeChanged; Set(false, _dark, false); Windows.Remove(_root);
        }
    }
}
