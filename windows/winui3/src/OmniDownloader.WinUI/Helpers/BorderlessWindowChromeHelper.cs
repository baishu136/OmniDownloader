using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 透明边缘拖拽调整手柄控件：在 Windows 10 无原生框线模式下提供 8 向光标提示与窗口缩放交互。
/// </summary>
public sealed class EdgeResizeGrip : Grid
{
    private InputSystemCursorShape _cursorShape = InputSystemCursorShape.Arrow;

    public EdgeResizeGrip()
    {
        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
    }

    public InputSystemCursorShape CursorShape
    {
        get => _cursorShape;
        set
        {
            if (_cursorShape != value)
            {
                _cursorShape = value;
                ProtectedCursor = InputSystemCursor.Create(value);
            }
        }
    }
}

/// <summary>
/// Windows 10 无边框无缝标题栏控制器：
/// 通过 OverlappedPresenter.SetBorderAndTitleBar(false, false) 彻底剥离会绘制顶部 1px 亮线的 Win10 DWM 非客户区标题边线，
/// 同时完整提供标题栏拖动、双击最大化/还原、工作区对齐最大化以及八方向窗口缩放体验。
/// </summary>
public sealed class BorderlessWindowChromeHelper : IDisposable
{
    public enum ResizeDirection
    {
        Left,
        Right,
        Top,
        Bottom,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight
    }

    private int _minWindowDipWidth = 600;
    private int _minWindowDipHeight = 480;
    private bool _allowMaximize = true;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmncrpEnabled = 2;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint WsCaptionAndThickFrame = 0x00C40000;
    private const uint WsExWindowEdge = 0x00000100;
    private const long WsMaximizeBox = 0x00010000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsSysMenu = 0x00080000L;
    private const long WsCaption = 0x00C00000L;
    private const uint WmActivate = 0x0006;
    private const uint WmCancelMode = 0x001F;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmNcCalcSize = 0x0083;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmNcLButtonDblClk = 0x00A3;
    private const uint WmCaptureChanged = 0x0215;
    private const uint WmDpiChanged = 0x02E0;
    private const int HtCaption = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private static readonly UIntPtr BorderlessSubclassId = new(0x4F4D424C);

    private delegate IntPtr SubclassProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct NcCalcSizeParams
    {
        public Win32Rect Rgrc0;
        public Win32Rect Rgrc1;
        public Win32Rect Rgrc2;
        public IntPtr Lppos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Win32Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int CbSize;
        public Win32Rect RcMonitor;
        public Win32Rect RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32Point lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);


    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private readonly Window _window;
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private readonly Action<bool>? _onMaximizedChanged;
    private readonly FrameworkElement _dragRegion;
    private RectInt32 _nativeTitle;
    private readonly List<RectInt32> _nativeControls = new();
    private InputNonClientPointerSource? _nonClientInput;
    private Grid? _resizeLayer;
    private SubclassProcDelegate? _subclassProc;
    private bool _disposed;
    private string? _lastHitRegionSignature;
    private bool _hitRegionRefreshQueued;
    private double _restoredDpiScale = 1.0;

    private bool _isCustomMaximized;
    private RectInt32 _restoredBounds;

    private bool _isDraggingTitle;
    private Win32Point _dragStartCursor;
    private PointInt32 _dragStartWindowPos;

    private bool _isResizing;
    private EdgeResizeGrip? _activeResizeGrip;
    private ResizeDirection _resizeDir;
    private Win32Point _resizeStartCursor;
    private RectInt32 _resizeStartBounds;

    public bool IsMaximized => _isCustomMaximized;
    private bool _useNativeMove;
    public bool UseNativeMove
    {
        get => _useNativeMove;
        set
        {
            if (_useNativeMove == value) return;
            _useNativeMove = value;
            if (value)
            {
                ApplyNativeMoveWindowStyle();
            }
            if (_resizeLayer is not null) BuildResizeGrips(_resizeLayer);
        }
    }

    private void ApplyNativeMoveWindowStyle()
    {
        if (_hwnd == IntPtr.Zero || _disposed) return;
        try
        {
            // 原生 SC_MOVE / SC_SIZE / Aero Snap 需要 WS_THICKFRAME、WS_SYSMENU 与可选 WS_MAXIMIZEBOX，
            // 同时保持无 WS_CAPTION 并由 WM_NCCALCSIZE 保持 0px 无边框外观。
            var style = GetWindowLongPtr(_hwnd, GwlStyle).ToInt64();
            var next = (style & ~WsCaption) | WsThickFrame | WsMinimizeBox | WsSysMenu;
            next = _allowMaximize ? (next | WsMaximizeBox) : (next & ~WsMaximizeBox);
            if (next != style)
            {
                SetWindowLongPtr(_hwnd, GwlStyle, new IntPtr(next));
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
        }
        catch
        {
        }
    }

    public BorderlessWindowChromeHelper(
        Window window,
        FrameworkElement dragRegion,
        Grid resizeLayer,
        Action<bool>? onMaximizedChanged = null,
        bool useNativeMove = false)
    {
        _window = window;
        _appWindow = window.AppWindow;
        _hwnd = WindowNative.GetWindowHandle(window);
        _resizeLayer = resizeLayer;
        _onMaximizedChanged = onMaximizedChanged;
        _dragRegion = dragRegion;
        _useNativeMove = useNativeMove;
        dragRegion.SizeChanged += DragRegionSizeChanged;
        dragRegion.Loaded += DragRegionLoaded;
        _appWindow.Changed += AppWindowChanged;
        window.Closed += WindowClosed;

        ConfigureBorderlessPresenter();
        AttachDragEvents(dragRegion);
        BuildResizeGrips(resizeLayer);

        _restoredDpiScale = _hwnd != IntPtr.Zero ? Math.Max(1.0, GetDpiForWindow(_hwnd) / 96.0) : 1.0;
        _restoredBounds = new RectInt32(
            _appWindow.Position.X,
            _appWindow.Position.Y,
            _appWindow.Size.Width,
            _appWindow.Size.Height);
    }

    private void ConfigureBorderlessPresenter()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            // 关闭 Win10 DWM 原生框线与系统标题栏，从源头杜绝 1px 灰色/白色顶部细线
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = true;
            presenter.IsMinimizable = true;
            presenter.IsMaximizable = _allowMaximize;
        }

        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                if (_useNativeMove)
                {
                    var style = GetWindowLongPtr(_hwnd, GwlStyle).ToInt64();
                    var next = (style & ~WsCaption) | WsThickFrame | WsMinimizeBox | WsSysMenu;
                    next = _allowMaximize ? (next | WsMaximizeBox) : (next & ~WsMaximizeBox);
                    if (next != style)
                    {
                        _ = SetWindowLongPtr(_hwnd, GwlStyle, new IntPtr(next));
                    }
                }
                else
                {
                    // 彻底清除残留的 WS_DLGFRAME / WS_THICKFRAME / WS_EX_WINDOWEDGE，并拦截 WM_NCCALCSIZE 让客户区 100% 铺满整个窗口（0px 边框）
                    var style = unchecked((ulong)GetWindowLongPtr(_hwnd, GwlStyle).ToInt64());
                    var strippedStyle = style & ~WsCaptionAndThickFrame;
                    if (strippedStyle != style)
                    {
                        _ = SetWindowLongPtr(_hwnd, GwlStyle, unchecked((IntPtr)(long)strippedStyle));
                    }
                }

                var exStyle = unchecked((ulong)GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64());
                var strippedEx = exStyle & ~WsExWindowEdge;
                if (strippedEx != exStyle)
                {
                    _ = SetWindowLongPtr(_hwnd, GwlExStyle, unchecked((IntPtr)(long)strippedEx));
                }

                _subclassProc = BorderlessWindowProc;
                _ = SetWindowSubclass(_hwnd, _subclassProc, BorderlessSubclassId, UIntPtr.Zero);

                var policy = DwmncrpEnabled;
                _ = DwmSetWindowAttribute(_hwnd, DwmwaNcRenderingPolicy, ref policy, sizeof(int));
                _ = SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
            catch
            {
            }
        }
    }

    private bool IsNativeMaximizedNow() =>
        (_hwnd != IntPtr.Zero && IsZoomed(_hwnd)) ||
        _appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

    private void AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_disposed) return;
        // 纯位置移动（DidPositionChange）且未发生尺寸/最大化状态变更时直接跳过，避免热区重建开销
        if (!args.DidPresenterChange && !args.DidSizeChange) return;

        var maxNow = UseNativeMove && _allowMaximize ? IsNativeMaximizedNow() : _isCustomMaximized;
        if (maxNow != _isCustomMaximized)
        {
            SetMaximizedVisualState(maxNow);
        }
        else if (UseNativeMove)
        {
            QueueNativeHitRegionsRefresh();
        }
    }

    public void RefreshHitRegions(bool force = false)
    {
        if (UseNativeMove) QueueNativeHitRegionsRefresh(force);
    }

    private void QueueNativeHitRegionsRefresh(bool force = false)
    {
        if (_disposed || !UseNativeMove) return;
        if (force) _lastHitRegionSignature = null;
        if (_hitRegionRefreshQueued) return;
        _hitRegionRefreshQueued = true;
        if (!_window.DispatcherQueue.TryEnqueue(() =>
        {
            _hitRegionRefreshQueued = false;
            UpdateNativeHitRegions();
        }))
        {
            _hitRegionRefreshQueued = false;
        }
    }

    private IntPtr BorderlessWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uId, UIntPtr dwRefData)
    {
#if PERFORMANCE_PROBE
        if (UseNativeMove && uMsg is 0x00A1 or 0x0231 or 0x0232)
            Diagnostics.StartupTrace.Write(_window, $"native-chrome/{uMsg:X}/{wParam}", false, false);
#endif
        if (uMsg is WmCaptureChanged or WmCancelMode || (uMsg == WmActivate && (wParam.ToInt64() & 0xFFFF) == 0))
        {
            // 若曾进入指针捕获路径，任何捕获丢失、取消或失焦均安全复位状态
            EndTitleDrag(_dragRegion);
            if (_activeResizeGrip is { } grip)
            {
                EndResize(grip);
            }
            else
            {
                _isResizing = false;
            }
        }
        if (UseNativeMove && uMsg == WmDpiChanged)
        {
            QueueNativeHitRegionsRefresh(force: true);
        }
        if (UseNativeMove && uMsg == WmNcLButtonDblClk && wParam.ToInt64() == HtCaption)
        {
            if (_allowMaximize)
            {
                _window.DispatcherQueue.TryEnqueue(ToggleMaximizeRestore);
            }
            return IntPtr.Zero;
        }
        if (UseNativeMove && uMsg == WmGetMinMaxInfo)
        {
            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            var scale = Math.Max(1.0, GetDpiForWindow(hWnd) / 96d);
            info.MinTrackSize.X = (int)Math.Ceiling(_minWindowDipWidth * scale);
            info.MinTrackSize.Y = (int)Math.Ceiling(_minWindowDipHeight * scale);
            var monitor = MonitorFromWindow(hWnd, MonitorDefaultToNearest);
            var mi = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi))
            {
                var bounds = OmniDownloader.WinUI.Core.Services.WindowDragGeometry.ComputeMonitorMaxBounds(
                    new OmniDownloader.WinUI.Core.Services.PixelRect(mi.RcMonitor.Left, mi.RcMonitor.Top, mi.RcMonitor.Right, mi.RcMonitor.Bottom),
                    new OmniDownloader.WinUI.Core.Services.PixelRect(mi.RcWork.Left, mi.RcWork.Top, mi.RcWork.Right, mi.RcWork.Bottom));
                info.MaxPosition.X = bounds.MaxPosX;
                info.MaxPosition.Y = bounds.MaxPosY;
                info.MaxSize.X = bounds.MaxWidth;
                info.MaxSize.Y = bounds.MaxHeight;
            }
            Marshal.StructureToPtr(info, lParam, false);
            return IntPtr.Zero;
        }
        if (uMsg == WmNcCalcSize)
        {
            if (IsZoomed(hWnd))
            {
                if (wParam != IntPtr.Zero)
                {
                    var info = Marshal.PtrToStructure<NcCalcSizeParams>(lParam);
                    info.Rgrc0 = GetCurrentWorkArea();
                    Marshal.StructureToPtr(info, lParam, false);
                }
                else Marshal.StructureToPtr(GetCurrentWorkArea(), lParam, false);
            }
            // FALSE carries a RECT, TRUE an NCCALCSIZE_PARAMS. Both must use
            // the same full-window client geometry. DefSubclassProc for FALSE
            // otherwise reapplies WS_THICKFRAME's DPI-scaled resize borders.
            return IntPtr.Zero;
        }

        if (uMsg == WmNcDestroy && _subclassProc is not null)
        {
            var result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            var proc = _subclassProc;
            _subclassProc = null;
            try { RemoveWindowSubclass(hWnd, proc, uId); } catch { }
            return result;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private static bool IsInteractiveControl(DependencyObject element) =>
        element is ButtonBase
            or TextBox
            or PasswordBox
            or ComboBox
            or Slider
            or ToggleSwitch
            or SelectorBar
            or AutoSuggestBox
            or NumberBox
            or NavigationViewItemBase;

    private void UpdateNativeHitRegions()
    {
        if (_disposed || !UseNativeMove || !_dragRegion.IsLoaded || _window.Content is not FrameworkElement root) return;
        var scale = Math.Max(1.0, GetDpiForWindow(_hwnd) / 96d);
        var width = _appWindow.Size.Width;
        var height = _appWindow.Size.Height;
        if (width <= 0 || height <= 0) return;

        RectInt32 Bounds(FrameworkElement element)
        {
            var p = element.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
            return new((int)Math.Floor(p.X * scale), (int)Math.Floor(p.Y * scale), (int)Math.Ceiling(element.ActualWidth * scale), (int)Math.Ceiling(element.ActualHeight * scale));
        }

        _nativeTitle = Bounds(_dragRegion);
        _nativeControls.Clear();
        void Visit(DependencyObject parent)
        {
            var count = VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement { Visibility: Visibility.Visible } element)
                {
                    if (element.IsHitTestVisible && element.ActualWidth > 0 && element.ActualHeight > 0 && IsInteractiveControl(element))
                    {
                        _nativeControls.Add(Bounds(element));
                        continue;
                    }
                    Visit(child);
                }
            }
        }
        Visit(_dragRegion);

        var maximized = (_allowMaximize && IsNativeMaximizedNow())
            || _appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        var hash = new HashCode();
        hash.Add(scale);
        hash.Add(width);
        hash.Add(height);
        hash.Add(maximized);
        hash.Add(_nativeTitle.X);
        hash.Add(_nativeTitle.Y);
        hash.Add(_nativeTitle.Width);
        hash.Add(_nativeTitle.Height);
        hash.Add(_nativeControls.Count);
        foreach (var r in _nativeControls)
        {
            hash.Add(r.X);
            hash.Add(r.Y);
            hash.Add(r.Width);
            hash.Add(r.Height);
        }
        var sig = hash.ToHashCode().ToString();
        if (sig == _lastHitRegionSignature) return;
        _lastHitRegionSignature = sig;

        _nonClientInput ??= InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
        _nonClientInput.SetRegionRects(NonClientRegionKind.Caption, new[] { _nativeTitle });
        _nonClientInput.SetRegionRects(NonClientRegionKind.Passthrough, _nativeControls.Count > 0 ? _nativeControls.ToArray() : Array.Empty<RectInt32>());
        if (maximized)
        {
            // 最大化或全屏后移除四周可调整边框，确保右上角关闭按钮完全贴边命中（Fitts 定律）
            _nonClientInput.SetRegionRects(NonClientRegionKind.LeftBorder, Array.Empty<RectInt32>());
            _nonClientInput.SetRegionRects(NonClientRegionKind.RightBorder, Array.Empty<RectInt32>());
            _nonClientInput.SetRegionRects(NonClientRegionKind.TopBorder, Array.Empty<RectInt32>());
            _nonClientInput.SetRegionRects(NonClientRegionKind.BottomBorder, Array.Empty<RectInt32>());
        }
        else
        {
            var edge = Math.Max(4, (int)Math.Ceiling(4 * scale));
            // 从右向左让出顶部右上角标题栏按钮区域（防止 TopBorder / RightBorder 遮挡关闭/最大化/最小化按钮最外侧像素）
            var topRightExcludeLeft = width;
            var rightTopExcludeBottom = 0;
            if (_nativeControls.Count > 0)
            {
                var topCluster = _nativeControls
                    .Where(r => r.Y <= edge * 2)
                    .OrderByDescending(r => r.X)
                    .ToList();
                var gapTolerance = Math.Max(16, (int)Math.Ceiling(16 * scale));
                foreach (var r in topCluster)
                {
                    if (r.X + r.Width >= topRightExcludeLeft - gapTolerance)
                    {
                        topRightExcludeLeft = Math.Min(topRightExcludeLeft, r.X);
                        rightTopExcludeBottom = Math.Max(rightTopExcludeBottom, r.Y + r.Height);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            var topBorderW = Math.Max(0, topRightExcludeLeft - edge);
            var rightBorderH = Math.Max(0, height - rightTopExcludeBottom);
            _nonClientInput.SetRegionRects(NonClientRegionKind.LeftBorder, new[] { new RectInt32(0, 0, edge, height) });
            _nonClientInput.SetRegionRects(NonClientRegionKind.RightBorder, rightBorderH > 0 ? new[] { new RectInt32(width - edge, rightTopExcludeBottom, edge, rightBorderH) } : Array.Empty<RectInt32>());
            _nonClientInput.SetRegionRects(NonClientRegionKind.TopBorder, topBorderW > 0 ? new[] { new RectInt32(edge, 0, topBorderW, edge) } : Array.Empty<RectInt32>());
            _nonClientInput.SetRegionRects(NonClientRegionKind.BottomBorder, new[] { new RectInt32(0, height - edge, width, edge) });
        }
    }

    private void DragRegionSizeChanged(object sender, SizeChangedEventArgs args) => QueueNativeHitRegionsRefresh();
    private void DragRegionLoaded(object sender, RoutedEventArgs args) => QueueNativeHitRegionsRefresh(force: true);
    private void WindowClosed(object sender, WindowEventArgs args) => Dispose();
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isDraggingTitle = false;
        _isResizing = false;
        _activeResizeGrip = null;
        _window.Closed -= WindowClosed;
        _appWindow.Changed -= AppWindowChanged;
        _dragRegion.SizeChanged -= DragRegionSizeChanged;
        _dragRegion.Loaded -= DragRegionLoaded;
        DetachDragEvents(_dragRegion);
        try { _nonClientInput?.ClearAllRegionRects(); } catch (COMException) { }
        _nonClientInput = null;
        _nativeControls.Clear();
        if (_subclassProc is { } callback)
        {
            try { RemoveWindowSubclass(_hwnd, callback, BorderlessSubclassId); } catch { }
            _subclassProc = null;
        }
        _resizeLayer?.Children.Clear(); _resizeLayer = null;
    }

    private void AttachDragEvents(FrameworkElement dragRegion)
    {
        dragRegion.PointerPressed += DragRegion_PointerPressed;
        dragRegion.PointerMoved += DragRegion_PointerMoved;
        dragRegion.PointerReleased += DragRegion_PointerReleased;
        dragRegion.PointerCaptureLost += DragRegion_PointerCaptureLost;
        dragRegion.DoubleTapped += DragRegion_DoubleTapped;
    }

    private void DetachDragEvents(FrameworkElement dragRegion)
    {
        dragRegion.PointerPressed -= DragRegion_PointerPressed;
        dragRegion.PointerMoved -= DragRegion_PointerMoved;
        dragRegion.PointerReleased -= DragRegion_PointerReleased;
        dragRegion.PointerCaptureLost -= DragRegion_PointerCaptureLost;
        dragRegion.DoubleTapped -= DragRegion_DoubleTapped;
    }

    private void DragRegion_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (UseNativeMove) return;
        var pt = e.GetCurrentPoint(_dragRegion);
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (IsInteractiveAncestor(e.OriginalSource as DependencyObject, _dragRegion)) return;
        if (!GetCursorPos(out var cur)) return;

        _isDraggingTitle = true;
        _dragStartCursor = cur;
        _dragStartWindowPos = _appWindow.Position;
        NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, true);
        try { _dragRegion.CapturePointer(e.Pointer); } catch { }
    }

    private void DragRegion_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTitle) return;
        var pt = e.GetCurrentPoint(_dragRegion);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            EndTitleDrag(_dragRegion);
            return;
        }
        if (!GetCursorPos(out var cur)) return;

        var dx = cur.X - _dragStartCursor.X;
        var dy = cur.Y - _dragStartCursor.Y;

        if (_isCustomMaximized)
        {
            if (Math.Abs(dx) < 6 && Math.Abs(dy) < 6) return;
            // 最大化状态下拖拽标题栏，支持跨显示器负坐标与 DPI 比例还原
            var work = GetCurrentWorkArea();
            var curScale = _hwnd != IntPtr.Zero ? Math.Max(1.0, GetDpiForWindow(_hwnd) / 96.0) : 1.0;
            var restored = OmniDownloader.WinUI.Core.Services.WindowDragGeometry.ComputeMaximizeDragRestoreBounds(
                cur.X,
                cur.Y,
                new OmniDownloader.WinUI.Core.Services.PixelRect(work.Left, work.Top, work.Right, work.Bottom),
                _restoredBounds.Width > 200 ? _restoredBounds.Width : 1100,
                _restoredBounds.Height > 200 ? _restoredBounds.Height : 760,
                minWidth: (int)Math.Round(_minWindowDipWidth * curScale),
                minHeight: (int)Math.Round(_minWindowDipHeight * curScale),
                restoredDpiScale: _restoredDpiScale,
                targetDpiScale: curScale);
            SetMaximizedVisualState(false);
            _appWindow.MoveAndResize(new RectInt32(restored.X, restored.Y, restored.Width, restored.Height));
            _dragStartCursor = cur;
            _dragStartWindowPos = new PointInt32(restored.X, restored.Y);
            return;
        }

        _appWindow.Move(new PointInt32(_dragStartWindowPos.X + dx, _dragStartWindowPos.Y + dy));
    }

    private void DragRegion_PointerReleased(object sender, PointerRoutedEventArgs e) => EndTitleDrag(_dragRegion);
    private void DragRegion_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndTitleDrag(_dragRegion);
    private void DragRegion_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (UseNativeMove) return;
        if (IsInteractiveAncestor(e.OriginalSource as DependencyObject, _dragRegion)) return;
        ToggleMaximizeRestore();
    }

    private static bool IsInteractiveAncestor(DependencyObject? leaf, DependencyObject stopAt)
    {
        var cur = leaf;
        while (cur is not null && !ReferenceEquals(cur, stopAt))
        {
            if (IsInteractiveControl(cur) || cur is MenuFlyoutPresenter) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void EndTitleDrag(FrameworkElement dragRegion)
    {
        if (!_isDraggingTitle) return;
        _isDraggingTitle = false;
        NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, false);
        try { dragRegion.ReleasePointerCaptures(); } catch { }
        if (!_isCustomMaximized)
        {
            CaptureCurrentRestoredBounds();
        }
    }

    private void BuildResizeGrips(Grid layer)
    {
        layer.Children.Clear();
        if (UseNativeMove) { layer.Visibility = Visibility.Collapsed; UpdateNativeHitRegions(); return; }

        void AddGrip(ResizeDirection dir, InputSystemCursorShape shape, HorizontalAlignment hAlign, VerticalAlignment vAlign, double width, double height, Thickness margin = default)
        {
            var grip = new EdgeResizeGrip
            {
                CursorShape = shape,
                HorizontalAlignment = hAlign,
                VerticalAlignment = vAlign,
                Margin = margin
            };
            if (!double.IsNaN(width)) grip.Width = width;
            if (!double.IsNaN(height)) grip.Height = height;

            grip.PointerPressed += (_, e) =>
            {
                if (_isCustomMaximized) return;
                var pt = e.GetCurrentPoint(grip);
                if (!pt.Properties.IsLeftButtonPressed) return;
                if (!GetCursorPos(out var cur)) return;
                _isResizing = true;
                _activeResizeGrip = grip;
                _resizeDir = dir;
                _resizeStartCursor = cur;
                _resizeStartBounds = new RectInt32(
                    _appWindow.Position.X,
                    _appWindow.Position.Y,
                    _appWindow.Size.Width,
                    _appWindow.Size.Height);
                NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, true);
                try { grip.CapturePointer(e.Pointer); } catch { }
            };

            grip.PointerMoved += (_, e) =>
            {
                if (!_isResizing || _isCustomMaximized) return;
                var pt = e.GetCurrentPoint(grip);
                if (!pt.Properties.IsLeftButtonPressed)
                {
                    EndResize(grip);
                    return;
                }
                if (!GetCursorPos(out var cur)) return;
                ApplyResizeDelta(cur.X - _resizeStartCursor.X, cur.Y - _resizeStartCursor.Y);
            };

            grip.PointerReleased += (_, _) => EndResize(grip);
            grip.PointerCaptureLost += (_, _) => EndResize(grip);
            layer.Children.Add(grip);
        }

        // 四条边与四个角均保留 4~10px 命中宽度；右上角控制按钮区域让行（Fitts 定律），确保顶格点击关闭按钮不被截获
        AddGrip(ResizeDirection.Left, InputSystemCursorShape.SizeWestEast, HorizontalAlignment.Left, VerticalAlignment.Stretch, 5, double.NaN);
        AddGrip(ResizeDirection.Right, InputSystemCursorShape.SizeWestEast, HorizontalAlignment.Right, VerticalAlignment.Stretch, 5, double.NaN, new Thickness(0, 38, 0, 0));
        AddGrip(ResizeDirection.Top, InputSystemCursorShape.SizeNorthSouth, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 4, new Thickness(8, 0, 140, 0));
        AddGrip(ResizeDirection.Bottom, InputSystemCursorShape.SizeNorthSouth, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 5);

        AddGrip(ResizeDirection.TopLeft, InputSystemCursorShape.SizeNorthwestSoutheast, HorizontalAlignment.Left, VerticalAlignment.Top, 10, 10);
        AddGrip(ResizeDirection.BottomLeft, InputSystemCursorShape.SizeNortheastSouthwest, HorizontalAlignment.Left, VerticalAlignment.Bottom, 10, 10);
        AddGrip(ResizeDirection.BottomRight, InputSystemCursorShape.SizeNorthwestSoutheast, HorizontalAlignment.Right, VerticalAlignment.Bottom, 10, 10);

        layer.Visibility = Visibility.Visible;
    }

    private void EndResize(EdgeResizeGrip grip)
    {
        if (ReferenceEquals(_activeResizeGrip, grip)) _activeResizeGrip = null;
        if (!_isResizing) return;
        _isResizing = false;
        NativeShellHelper.SetWindowDraggingFrostedGlass(_window, _hwnd, false);
        try { grip.ReleasePointerCaptures(); } catch { }
        CaptureCurrentRestoredBounds();
    }

    private void ApplyResizeDelta(int dx, int dy)
    {
        var dpiScale = _hwnd != IntPtr.Zero ? GetDpiForWindow(_hwnd) / 96.0 : 1.0;
        var minW = (int)Math.Round(_minWindowDipWidth * Math.Max(1.0, dpiScale));
        var minH = (int)Math.Round(_minWindowDipHeight * Math.Max(1.0, dpiScale));

        var left = _resizeStartBounds.X;
        var top = _resizeStartBounds.Y;
        var right = left + _resizeStartBounds.Width;
        var bottom = top + _resizeStartBounds.Height;

        if (_resizeDir is ResizeDirection.Left or ResizeDirection.TopLeft or ResizeDirection.BottomLeft)
        {
            left = Math.Min(right - minW, left + dx);
        }
        if (_resizeDir is ResizeDirection.Right or ResizeDirection.TopRight or ResizeDirection.BottomRight)
        {
            right = Math.Max(left + minW, right + dx);
        }
        if (_resizeDir is ResizeDirection.Top or ResizeDirection.TopLeft or ResizeDirection.TopRight)
        {
            top = Math.Min(bottom - minH, top + dy);
        }
        if (_resizeDir is ResizeDirection.Bottom or ResizeDirection.BottomLeft or ResizeDirection.BottomRight)
        {
            bottom = Math.Max(top + minH, bottom + dy);
        }

        _appWindow.MoveAndResize(new RectInt32(left, top, right - left, bottom - top));
    }

    public void Minimize()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
        }
    }

    public void ConfigureBoundsLimits(int minDipWidth, int minDipHeight, bool allowMaximize)
    {
        _minWindowDipWidth = Math.Max(280, minDipWidth);
        _minWindowDipHeight = Math.Max(110, minDipHeight);
        _allowMaximize = allowMaximize;
        if (!allowMaximize && _isCustomMaximized)
        {
            SetMaximizedVisualState(false);
        }
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = allowMaximize;
        }
        if (UseNativeMove)
        {
            ApplyNativeMoveWindowStyle();
            QueueNativeHitRegionsRefresh(force: true);
        }
    }

    public void ToggleMaximizeRestore()
    {
        if (!_allowMaximize && !_isCustomMaximized) return;

        if (UseNativeMove && _appWindow.Presenter is OverlappedPresenter presenter)
        {
            if (IsNativeMaximizedNow())
            {
                SetMaximizedVisualState(false);
                presenter.Restore();
            }
            else
            {
                CaptureCurrentRestoredBounds();
                SetMaximizedVisualState(true);
                presenter.Maximize();
            }
            return;
        }

        if (_isCustomMaximized)
        {
            var bounds = _restoredBounds;
            SetMaximizedVisualState(false);
            if (bounds.Width >= 200 && bounds.Height >= 200)
            {
                _appWindow.MoveAndResize(bounds);
            }
            return;
        }

        CaptureCurrentRestoredBounds();
        var work = GetCurrentWorkArea();
        var workW = Math.Max(400, work.Right - work.Left);
        var workH = Math.Max(300, work.Bottom - work.Top);
        SetMaximizedVisualState(true);
        _appWindow.MoveAndResize(new RectInt32(work.Left, work.Top, workW, workH));
    }

    private void CaptureCurrentRestoredBounds()
    {
        _restoredDpiScale = _hwnd != IntPtr.Zero ? Math.Max(1.0, GetDpiForWindow(_hwnd) / 96.0) : 1.0;
        _restoredBounds = new RectInt32(
            _appWindow.Position.X,
            _appWindow.Position.Y,
            _appWindow.Size.Width,
            _appWindow.Size.Height);
    }

    private void SetMaximizedVisualState(bool maximized)
    {
        _isCustomMaximized = maximized;
        if (_resizeLayer is not null)
        {
            _resizeLayer.Visibility = (UseNativeMove || maximized) ? Visibility.Collapsed : Visibility.Visible;
        }
        if (UseNativeMove)
        {
            QueueNativeHitRegionsRefresh(force: true);
        }
        _onMaximizedChanged?.Invoke(maximized);
    }

    private Win32Rect GetCurrentWorkArea()
    {
        var mi = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi))
        {
            return mi.RcWork;
        }
        return new Win32Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
    }
}
