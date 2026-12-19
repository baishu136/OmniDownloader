using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// Keeps application controls interactive inside an extended native title bar.
/// Caption buttons, drag regions and resize borders remain owned by Windows.
/// </summary>
internal sealed class TitleBarNativeRegions : IDisposable
{
    private readonly Window _window;
    private readonly AppWindow _appWindow;
    private readonly FrameworkElement _titleBar;
    private readonly FrameworkElement[] _interactiveControls;
    private readonly List<(FrameworkElement Control, long Visibility, long HitTest)> _propertyTokens = new();
    private XamlRoot? _xamlRoot;
    private InputNonClientPointerSource? _input;
    private RectInt32[]? _lastRects;
    private bool _disposed;
    private bool _closed;
    private int _refreshQueued;

    public TitleBarNativeRegions(Window window, FrameworkElement titleBar, FrameworkElement[] interactiveControls)
    {
        _window = window;
        _appWindow = window.AppWindow;
        _titleBar = titleBar;
        _interactiveControls = interactiveControls.ToArray();
        _titleBar.Loaded += TitleBarLoaded;
        _titleBar.Unloaded += TitleBarUnloaded;
        _titleBar.SizeChanged += ElementSizeChanged;
        foreach (var control in _interactiveControls)
        {
            control.SizeChanged += ElementSizeChanged;
            var visibility = control.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, ControlStateChanged);
            var hitTest = control.RegisterPropertyChangedCallback(UIElement.IsHitTestVisibleProperty, ControlStateChanged);
            _propertyTokens.Add((control, visibility, hitTest));
        }
        _appWindow.Changed += AppWindowChanged;
        _window.Closed += WindowClosed;
        Refresh();
    }

    /// <summary>Call after changing title-bar padding or application-control layout.</summary>
    public void Refresh(bool force = false)
    {
        if (force) _lastRects = null;
        if (_disposed || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        // Padding/group changes can move children without changing their size.
        // Let XAML finish the pending layout before reading their coordinates.
        if (!_window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_disposed) UpdateRegions();
        }))
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
        }
    }

    private void TitleBarLoaded(object sender, RoutedEventArgs args)
    {
        // SetTitleBar can recreate its native regions during Loaded.
        _lastRects = null;
        Refresh();
    }

    private void TitleBarUnloaded(object sender, RoutedEventArgs args)
    {
        SetXamlRoot(null);
        ClearRegions();
    }

    private void ElementSizeChanged(object sender, SizeChangedEventArgs args) => Refresh();
    private void ControlStateChanged(DependencyObject sender, DependencyProperty property) => Refresh();
    private void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Refresh();
    private void AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange) Refresh();
    }

    private void SetXamlRoot(XamlRoot? root)
    {
        if (ReferenceEquals(root, _xamlRoot)) return;
        if (_xamlRoot is not null) _xamlRoot.Changed -= XamlRootChanged;
        _xamlRoot = root;
        if (_xamlRoot is not null) _xamlRoot.Changed += XamlRootChanged;
    }

    private void UpdateRegions()
    {
        if (!_titleBar.IsLoaded || !_window.ExtendsContentIntoTitleBar ||
            _window.Content is not FrameworkElement root) return;
        SetXamlRoot(root.XamlRoot);
        var scale = _xamlRoot?.RasterizationScale ?? 1;
        if (!double.IsFinite(scale) || scale <= 0 || root.ActualWidth <= 0 || root.ActualHeight <= 0) return;

        try
        {
            // Insets are physical pixels. Never pass input through to a control
            // that accidentally overlaps the system-owned caption-button area.
            var leftLimit = Math.Max(0, _appWindow.TitleBar.LeftInset);
            var rightLimit = (int)Math.Ceiling(root.ActualWidth * scale) - Math.Max(0, _appWindow.TitleBar.RightInset);
            var bottomLimit = (int)Math.Ceiling(root.ActualHeight * scale);
            var rects = new List<RectInt32>(_interactiveControls.Length);
            foreach (var control in _interactiveControls)
            {
                if (!control.IsLoaded || control.ActualWidth <= 0 || control.ActualHeight <= 0 || !IsInteractive(control)) continue;
                var origin = control.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
                var left = Math.Max(leftLimit, (int)Math.Floor(origin.X * scale));
                var top = Math.Max(0, (int)Math.Floor(origin.Y * scale));
                var right = Math.Min(rightLimit, (int)Math.Ceiling((origin.X + control.ActualWidth) * scale));
                var bottom = Math.Min(bottomLimit, (int)Math.Ceiling((origin.Y + control.ActualHeight) * scale));
                if (right > left && bottom > top) rects.Add(new RectInt32(left, top, right - left, bottom - top));
            }
            var next = rects.ToArray();
            if (_lastRects is not null && _lastRects.SequenceEqual(next)) return;
            _input ??= InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
            _input.SetRegionRects(NonClientRegionKind.Passthrough, next);
            _lastRects = next;
        }
        catch (COMException)
        {
            _input = null;
            _lastRects = null;
        }
        catch (InvalidOperationException)
        {
            // The XAML/native target may be detaching. Retry only on a later
            // layout/lifecycle event, without a timer or synchronous wait.
            _lastRects = null;
        }
    }

    private bool IsInteractive(DependencyObject control)
    {
        for (DependencyObject? current = control; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement element && (element.Visibility != Visibility.Visible || !element.IsHitTestVisible)) return false;
            if (ReferenceEquals(current, _titleBar)) return true;
        }
        return false;
    }

    private void ClearRegions()
    {
        _lastRects = null;
        if (!_closed)
        {
            try { _input?.SetRegionRects(NonClientRegionKind.Passthrough, Array.Empty<RectInt32>()); }
            catch (COMException) { }
        }
        _input = null;
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _titleBar.Loaded -= TitleBarLoaded;
        _titleBar.Unloaded -= TitleBarUnloaded;
        _titleBar.SizeChanged -= ElementSizeChanged;
        foreach (var token in _propertyTokens)
        {
            token.Control.SizeChanged -= ElementSizeChanged;
            token.Control.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token.Visibility);
            token.Control.UnregisterPropertyChangedCallback(UIElement.IsHitTestVisibleProperty, token.HitTest);
        }
        _propertyTokens.Clear();
        _appWindow.Changed -= AppWindowChanged;
        _window.Closed -= WindowClosed;
        SetXamlRoot(null);
        ClearRegions();
    }
}
