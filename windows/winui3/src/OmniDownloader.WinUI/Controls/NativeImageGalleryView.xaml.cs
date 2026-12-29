using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using ImageMagick;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace OmniDownloader.WinUI.Controls;

/// <summary>支持动态设置抓手/箭头鼠标指针的画布承载容器（按形状缓存句柄，避免拖拽每帧重建 COM 光标引发输入与合成抖动）。</summary>
public sealed class GalleryCursorStageGrid : Grid
{
    private InputSystemCursorShape? _currentShape;
    private readonly Dictionary<InputSystemCursorShape, InputSystemCursor> _cursorCache = new();

    public void SetCursorShape(InputSystemCursorShape shape)
    {
        if (_currentShape == shape) return;
        try
        {
            if (!_cursorCache.TryGetValue(shape, out var cursor))
            {
                cursor = InputSystemCursor.Create(shape);
                _cursorCache[shape] = cursor;
            }
            ProtectedCursor = cursor;
            _currentShape = shape;
        }
        catch { }
    }

    public void DisposeCursors()
    {
        try { ProtectedCursor = null; } catch { }
        _currentShape = null;
        foreach (var cursor in _cursorCache.Values)
        {
            try { cursor.Dispose(); } catch { }
        }
        _cursorCache.Clear();
    }
}

public sealed partial class NativeImageGalleryView : UserControl, IDisposable, IMediaTransitionView
{
    private sealed record CachedDecodedPage(
        ImageSource Source,
        int Width,
        int Height,
        bool HasAlpha,
        string Format,
        byte[] Bytes);

    private int ThumbnailTargetShortEdge => NativeShellHelper.ThumbnailWidth(
        _isGridMode ? 192 : _isSidebarOpen ? 128 : 88, XamlRoot?.RasterizationScale ?? 1);
    private int _prewarmDirection = 1;
    private readonly HashSet<int> _cachedPages = new();

    private readonly AppServices _services;
    private readonly IReadOnlyList<NativeImageEntry> _entries;
    private readonly IReadOnlyList<GalleryThumbItem> _thumbItems;
    private readonly string _title;
    private readonly Window? _owner;
    private readonly Action _close;
    private readonly object _zipLock = new();
    private readonly HashSet<int> _thumbRequested = new();
    private readonly CancellationTokenSource _lifetime = new();

    private byte[]? _bytes;
    private string _format = "";
    private Windows.Foundation.Point? _dragStart;
    private Windows.Foundation.Point _offset;
    private ImageDecodePipeline? _decodingPipeline;
    private CancellationTokenSource? _load;
    private int _index, _generation, _pendingPictureRevealGen, _pendingPageDirection, _pendingOverlayFadeGen;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _overlayFadeFallbackTimer;
    private int _currentImgWidth, _currentImgHeight;
    private int _sidebarAnimGen, _filmstripAnimGen, _modeSwapGen, _tabSwapGen, _hudToastGen, _backdropFadeGen;
    private long _preferAnimatedFitUntilTick;
    private long _lastPageTick;
    private bool _rapidPaging, _showingPagePreview;
    private int _selectedThumbIndex;
    private float _measuredFilmstripHeight = 70f;
    private float _lastAppliedGalleryStageOffsetY;
    private int _rotationDegrees;
    private float _lastFitZoomFactor = 1f;
    private float _targetZoomFactor = 1f;
    private bool _hasActiveTargetZoom;
    private bool _hasActiveTargetView;
    private double _targetOffsetH, _targetOffsetV;
    private bool _mirrored, _suppressMirrorEvent;
    private bool _transparent, _disposed, _fit = true;
    private bool _isGridMode;
    private bool _isSidebarOpen;
    private bool _userToggledSidebar, _autoCollapsedSidebar, _initialSized, _narrowToolbar;
    private bool _isInfoTab;
    private bool _hoveredGalleryTab, _hoveredInfoTab;
    private bool _visualPanelsInitialized;
    private bool _renderedFilmstripVisible;
    private bool _collapsedMetaShown;
    private bool _edgeLeftShown, _edgeRightShown;
    private bool _inTransition;
    private bool _transitionChromeRevealed;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hudToastTimer;
    private Windows.Foundation.Point _lastDragPoint;
    private Windows.Foundation.Point _panLatestPoint;
    private long _lastDragTick;
    private double _dragVelX, _dragVelY;
    private bool _panDirty;
    private bool _renderLoopHooked;
    private bool _inertiaActive;
    private long _inertiaStartTick;
    private double _inertiaStartH, _inertiaStartV, _inertiaDeltaH, _inertiaDeltaV;
    private string _lastZoomText = "100%";
    private readonly ConditionalWeakTable<FrameworkElement, GalleryCardMotionBinding> _wiredCards = new();
    private SolidColorBrush? _tabActiveFgBrush, _tabSecondaryFgBrush;
    private SolidColorBrush? _segActiveFgBrush, _segInactiveFgBrush;
    private bool _transitionClosing;
    private bool _initialLoadStarted;
    private ImageSource? _transitionHeroFallbackSource;
    private GalleryCanvasBackdropMode _backdropMode = GalleryCanvasBackdropMode.AutoCheckerboard;

    private sealed class GalleryCardMotionBinding
    {
        public bool IsGridCard;
        public bool Hovered;
    }

    public FrameworkElement TitleBar => DragRegion;
    public FrameworkElement TransitionMediaLayer => TransitionBackdropLayer;
    public IReadOnlyList<FrameworkElement> TransitionChromeElements => [HeaderToolbar, InspectorSidebar, FilmstripHost, GridOverviewHost, Checkerboard, CollapsedMetaBadge];
    public IReadOnlyList<ChromeTransitionSpec> TransitionChromeSpecs =>
    [
        new(HeaderToolbar, new System.Numerics.Vector3(0f, -8f, 0f)),
        new(InspectorSidebar, new System.Numerics.Vector3(14f, 0f, 0f)),
        new(FilmstripHost, new System.Numerics.Vector3(0f, 8f, 0f)),
        new(GridOverviewHost, new System.Numerics.Vector3(0f, 8f, 0f)),
        new(CollapsedMetaBadge, new System.Numerics.Vector3(0f, 8f, 0f)),
        new(Checkerboard, System.Numerics.Vector3.Zero)
    ];
    public CornerRadius HeroTargetCornerRadius => new(0);
    public Stretch HeroImageStretch => Stretch.UniformToFill;
    public FrameworkElement? TransitionHeroRealElement => GalleryFlightLayer;
    // 画布舞台 Grid 含边距与滚动视口内衬，退场时交由独立 MorphHeroImage 贴合 Picture 实测边界平滑收缩
    public bool CanTakeOverHeroOnExit => false;

    public void PrepareHeroElementForTakeover(bool exitMode)
    {
        try
        {
            var gv = ElementCompositionPreview.GetElementVisual(GalleryFlightLayer);
            gv.StopAnimation("Opacity");
            gv.Opacity = exitMode ? 0f : 1f;
        }
        catch { }
    }

    public ImageSource? ResolveExitHeroImageSource() =>
        Picture.Source ?? _transitionHeroFallbackSource ?? TransitionCenterImage.Source;

    public Windows.Foundation.Rect? ResolveHeroTargetRect(FrameworkElement hostArea, Windows.Foundation.Size hostSize)
    {
        var viewport = ResolveSingleViewportRect(hostArea, hostSize);

        // 若正处于正常未旋转且可见的退场过程，优先对齐 Picture 实际在视口内呈现的可见矩形
        if (_transitionClosing && !_isGridMode && (_rotationDegrees % 180) == 0 && !_mirrored &&
            Picture.Source is not null && Picture.IsLoaded && CanvasRoot.IsLoaded && hostArea.IsLoaded &&
            Picture.ActualWidth >= 8 && Picture.ActualHeight >= 8)
        {
            try
            {
                var xf = Picture.TransformToVisual(hostArea);
                var tl = xf.TransformPoint(new Windows.Foundation.Point(0, 0));
                var br = xf.TransformPoint(new Windows.Foundation.Point(Picture.ActualWidth, Picture.ActualHeight));
                var picRect = new Windows.Foundation.Rect(
                    Math.Min(tl.X, br.X),
                    Math.Min(tl.Y, br.Y),
                    Math.Abs(br.X - tl.X),
                    Math.Abs(br.Y - tl.Y));
                var left = Math.Max(viewport.Left, picRect.Left);
                var top = Math.Max(viewport.Top, picRect.Top);
                var right = Math.Min(viewport.Right, picRect.Right);
                var bottom = Math.Min(viewport.Bottom, picRect.Bottom);
                if (right - left >= 24 && bottom - top >= 24)
                {
                    return new Windows.Foundation.Rect(left, top, right - left, bottom - top);
                }
            }
            catch { }
        }

        double imgW = 0, imgH = 0;
        if (_currentImgWidth > 0 && _currentImgHeight > 0)
        {
            var quarterTurn = (_rotationDegrees % 180) != 0;
            imgW = quarterTurn ? _currentImgHeight : _currentImgWidth;
            imgH = quarterTurn ? _currentImgWidth : _currentImgHeight;
        }
        else if (_thumbItems.Count > _index &&
                 _thumbItems[_index].Thumbnail is Microsoft.UI.Xaml.Media.Imaging.BitmapSource tb &&
                 tb.PixelWidth > 0 && tb.PixelHeight > 0)
        {
            imgW = tb.PixelWidth;
            imgH = tb.PixelHeight;
        }
        else if (Picture.Source is BitmapSource picBmp && picBmp.PixelWidth > 0 && picBmp.PixelHeight > 0)
        {
            imgW = picBmp.PixelWidth;
            imgH = picBmp.PixelHeight;
        }
        else if (_transitionHeroFallbackSource is BitmapSource fallbackBmp && fallbackBmp.PixelWidth > 0 && fallbackBmp.PixelHeight > 0)
        {
            imgW = fallbackBmp.PixelWidth;
            imgH = fallbackBmp.PixelHeight;
        }

        var availW = Math.Max(32.0, viewport.Width > 40 ? viewport.Width - 20 : viewport.Width);
        var availH = Math.Max(32.0, viewport.Height > 40 ? viewport.Height - 20 : viewport.Height);
        if (imgW > 0 && imgH > 0)
        {
            var scale = Math.Min(1.0, Math.Min(availW / imgW, availH / imgH));
            var fitW = Math.Max(24.0, imgW * scale);
            var fitH = Math.Max(24.0, imgH * scale);
            return new Windows.Foundation.Rect(
                viewport.X + (viewport.Width - fitW) * 0.5,
                viewport.Y + (viewport.Height - fitH) * 0.5,
                fitW,
                fitH);
        }

        var estW = Math.Clamp(availW * 0.82, 48.0, availW);
        var estH = Math.Clamp(estW * 0.625, 48.0, availH);
        return new Windows.Foundation.Rect(
            viewport.X + (viewport.Width - estW) * 0.5,
            viewport.Y + (viewport.Height - estH) * 0.5,
            estW,
            estH);
    }

    private Windows.Foundation.Rect ResolveSingleViewportRect(FrameworkElement hostArea, Windows.Foundation.Size hostSize)
    {
        var showFilmstrip = _entries.Count > 1 && !_isSidebarOpen && !_isGridMode;
        var filmstripH = showFilmstrip ? (double)GetFilmstripClearanceHeight() : 0.0;
        if (!_isGridMode && CanvasRoot.IsLoaded && hostArea.IsLoaded &&
            CanvasRoot.ActualWidth >= 32 && CanvasRoot.ActualHeight >= 32)
        {
            try
            {
                var pt = CanvasRoot.TransformToVisual(hostArea).TransformPoint(new Windows.Foundation.Point(0, 0));
                if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y))
                {
                    return new Windows.Foundation.Rect(pt.X, pt.Y, CanvasRoot.ActualWidth, Math.Max(64.0, CanvasRoot.ActualHeight - filmstripH));
                }
            }
            catch { }
        }

        var topOffset = WindowTitleRow.Visibility == Visibility.Visible ? 34.0 : 0.0;
        var toolbarH = HeaderToolbar.ActualHeight > 24 ? HeaderToolbar.ActualHeight : 48.0;
        var sidebarW = _isSidebarOpen && !_isGridMode ? 278.0 : 0.0;
        var vw = Math.Max(64.0, hostSize.Width - sidebarW);
        var vh = Math.Max(64.0, hostSize.Height - topOffset - toolbarH - filmstripH);
        return new Windows.Foundation.Rect(0, topOffset + toolbarH, vw, vh);
    }

    public NativeImageGalleryView(
        AppServices services,
        string title,
        IReadOnlyList<NativeImageEntry> entries,
        int index = 0,
        Window? owner = null,
        Action? close = null)
    {
        _services = services;
        _title = title;
        _entries = entries;
        _selectedThumbIndex = _index = Math.Clamp(index, 0, Math.Max(0, entries.Count - 1));
        _owner = owner;
        _close = close ?? services.CloseWorkspace;

        _thumbItems = entries.Select((entry, idx) => new GalleryThumbItem
        {
            Index = idx,
            Label = ResolveThumbLabel(entry, idx),
            Entry = entry,
            IsSelected = idx == _index
        }).ToList();

        InitializeComponent();

        // 在控件挂载前即锁定与主窗一致的主题，彻底杜绝暗色模式下首帧以浅灰底色闪烁渲染
        RequestedTheme = ResolveInitialTheme(services, owner);

        // 独立窗模式展示专用标题栏行与置顶按钮；内嵌工作区模式展示弹出独立窗与关闭按钮
        WindowTitleRow.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        DragRegion.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        PinButton.Visibility = owner is null ? Visibility.Collapsed : Visibility.Visible;
        PopoutButton.Visibility = owner is null ? Visibility.Visible : Visibility.Collapsed;
        GalleryClose.Visibility = owner is null ? Visibility.Visible : Visibility.Collapsed;
        if (owner is not null)
        {
            WindowTitleText.Text = string.IsNullOrWhiteSpace(title) ? "OmniDownloader" : title;
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
            if (File.Exists(iconPath))
            {
                try { WindowTitleIcon.Source = new BitmapImage(new Uri(iconPath)); } catch { }
            }
        }

        // 多图/图集显示页码翻页，默认激活「图集」页签；启用侧边栏时隐藏底部快速预览入口，窗口 < 860 DIP 默认收起侧栏
        var multi = entries.Count > 1;
        Paging.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        var initialHostW = (owner?.Content as FrameworkElement)?.ActualWidth
            ?? (services.MainWindow?.Content as FrameworkElement)?.ActualWidth
            ?? 0;
        _isSidebarOpen = initialHostW <= 0 || initialHostW >= 860;
        _autoCollapsedSidebar = !_isSidebarOpen;
        _narrowToolbar = initialHostW > 0 && initialHostW < 860;
        _isInfoTab = !multi;
        SidebarToggleBtn.IsChecked = _isSidebarOpen;
        SidebarIcon.IsOpen = _isSidebarOpen;
        PinIcon.IsPinned = PinButton.IsChecked == true;

        FilmstripRepeater.ItemsSource = _thumbItems;
        SidebarGalleryRepeater.ItemsSource = _thumbItems;
        GridOverviewRepeater.ItemsSource = _thumbItems;

        _services.Loc.LanguageChanged += LanguageChanged;
        Scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(Scroller_PointerWheelChanged), true);
        Loaded += OnLoaded;
        _services.Performance.Idle += PrewarmGallery;
        _services.Performance.Profile.BudgetChanged += GalleryBudgetChanged;
        Unloaded += OnUnloaded;
        ActualThemeChanged += ThemeChanged;
        SizeChanged += View_SizeChanged;

        LeftEdge.PointerExited += (_, _) => { if (_edgeLeftShown) SetEdgeNavButtonVisible(LeftEdge, false, -10f, ref _edgeLeftShown); };
        RightEdge.PointerExited += (_, _) => { if (_edgeRightShown) SetEdgeNavButtonVisible(RightEdge, false, 10f, ref _edgeRightShown); };

        RefreshThemeBrushes();
        UpdateToolbarResponsiveLayout();
        ApplyViewAndSidebarVisuals(animate: false);
        _renderedFilmstripVisible = entries.Count > 1 && !_isGridMode && !_isSidebarOpen;
        _visualPanelsInitialized = true;
        UpdateBgModeTooltip();

        // 构造完成瞬间立即异步启动首图读取与解码，并同步排入可见区 480p 预览解码
        _initialLoadStarted = true;
        _ = LoadCurrentAsync();
        PreloadNearbyThumbnails(_index);
    }

    private static ElementTheme ResolveInitialTheme(AppServices services, Window? owner)
    {
        if (owner?.Content is FrameworkElement fe && fe.ActualTheme != ElementTheme.Default) return fe.ActualTheme;
        if (services.MainWindow?.Content is FrameworkElement mfe && mfe.ActualTheme != ElementTheme.Default) return mfe.ActualTheme;
        return string.Equals(services.LocalState.Current.Theme, "light", StringComparison.OrdinalIgnoreCase)
            ? ElementTheme.Light
            : ElementTheme.Dark;
    }

    private static string ResolveThumbLabel(NativeImageEntry entry, int idx)
    {
        if (!string.IsNullOrWhiteSpace(entry.ZipEntryName))
            return Path.GetFileName(entry.ZipEntryName);
        if (!string.IsNullOrWhiteSpace(entry.LocalFilePath))
            return Path.GetFileName(entry.LocalFilePath);
        if (!string.IsNullOrWhiteSpace(entry.Subtitle))
            return $"{idx + 1:00} · {entry.Subtitle}";
        return string.IsNullOrWhiteSpace(entry.Title) ? $"{idx + 1:00}" : entry.Title;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_inTransition) Focus(FocusState.Programmatic);
        if (!_initialLoadStarted)
        {
            _initialLoadStarted = true;
            await LoadCurrentAsync();
        }
        PreloadNearbyThumbnails(_index);
    }

    public void PrepareForEnterTransition()
    {
        if (_disposed) return;
        _transitionClosing = false;
        _inTransition = true;
        _transitionChromeRevealed = false;
        HeaderToolbar.IsHitTestVisible = false;
        WorkspaceBodyGrid.IsHitTestVisible = false;
        PrepareHeroElementForTakeover(exitMode: false);
        // 首段入场交由外层 MorphHeroHost 承载；仅当交接阈值前主图仍未落位时再显示中心占位图
        TransitionCenterImage.Visibility = Visibility.Collapsed;
        ResetTransitionCenterImageGeometry();
    }

    private void ResetTransitionCenterImageGeometry()
    {
        try
        {
            TransitionCenterImage.HorizontalAlignment = HorizontalAlignment.Stretch;
            TransitionCenterImage.VerticalAlignment = VerticalAlignment.Stretch;
            TransitionCenterImage.Width = double.NaN;
            TransitionCenterImage.Height = double.NaN;
            TransitionCenterImage.Margin = new Thickness(10);
            TransitionCenterImage.Clip = null;
        }
        catch { }
    }

    private void PositionTransitionCenterImageOverPicture()
    {
        try
        {
            if (Picture.Source is null || Picture.ActualWidth < 1 || Picture.ActualHeight < 1 ||
                GalleryHeroStage.ActualWidth < 1 || GalleryHeroStage.ActualHeight < 1)
                return;
            var bounds = Picture.TransformToVisual(GalleryHeroStage)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, Picture.ActualWidth, Picture.ActualHeight));
            if (double.IsNaN(bounds.X) || double.IsNaN(bounds.Y) ||
                !(bounds.Width > 0.5) || !(bounds.Height > 0.5))
                return;
            TransitionCenterImage.HorizontalAlignment = HorizontalAlignment.Left;
            TransitionCenterImage.VerticalAlignment = VerticalAlignment.Top;
            TransitionCenterImage.Width = bounds.Width;
            TransitionCenterImage.Height = bounds.Height;
            TransitionCenterImage.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
            if (Scroller.ActualWidth > 1 && Scroller.ActualHeight > 1)
            {
                var vp = Scroller.TransformToVisual(GalleryHeroStage)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, Scroller.ActualWidth, Scroller.ActualHeight));
                var left = Math.Max(bounds.X, vp.X);
                var top = Math.Max(bounds.Y, vp.Y);
                var right = Math.Min(bounds.X + bounds.Width, vp.X + vp.Width);
                var bottom = Math.Min(bounds.Y + bounds.Height, vp.Y + vp.Height);
                if (right > left + 0.5 && bottom > top + 0.5)
                {
                    TransitionCenterImage.Clip = new RectangleGeometry
                    {
                        Rect = new Windows.Foundation.Rect(left - bounds.X, top - bounds.Y, right - left, bottom - top)
                    };
                }
            }
        }
        catch { }
    }

    private void FadeOutTransitionCenterImage()
    {
        if (TransitionCenterImage.Visibility != Visibility.Visible) return;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            ClearPreviousPicture();
            return;
        }
        try
        {
            var tv = ElementCompositionPreview.GetElementVisual(TransitionCenterImage);
            var compositor = tv.Compositor;
            var gen = _generation;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            using var fadeOut = compositor.CreateScalarKeyFrameAnimation();
            fadeOut.InsertExpressionKeyFrame(0f, "this.StartingValue");
            using var ease = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);
            fadeOut.InsertKeyFrame(1f, 0f, ease);
            fadeOut.Duration = TimeSpan.FromMilliseconds(gen > 1 ? 70 :
                Motion.QualityLevel == MotionQualityLevel.Light ? 110 : 160);
            fadeOut.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            tv.StartAnimation("Opacity", fadeOut);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (_disposed || _transitionClosing || gen != _generation || Picture.Source is null || _pendingPictureRevealGen != 0) return;
                ClearPreviousPicture();
            };
            batch.End();
            _transitionChromeRevealed = false;
        }
        catch
        {
            ClearPreviousPicture();
        }
    }

    private void ShowPageOverlay(ImageSource source, bool preview)
    {
        _showingPagePreview = preview;
        if (preview) StatusText.Text = "";
        TransitionCenterImage.Source = source;
        ResetTransitionCenterImageGeometry();
        if (!preview) PositionTransitionCenterImageOverPicture();
        else
        {
            // 透明预览下不能透出上一张图片。
            var picture = ElementCompositionPreview.GetElementVisual(Picture);
            picture.StopAnimation("Opacity");
            picture.Opacity = 0f;
            if (_entries.Count > 1 && !_isSidebarOpen && !_isGridMode)
            {
                var margin = 10 + GetFilmstripClearanceHeight() * 0.5;
                TransitionCenterImage.Margin = new Thickness(10, margin, 10, margin);
            }
        }
        var overlay = ElementCompositionPreview.GetElementVisual(TransitionCenterImage);
        overlay.StopAnimation("Opacity");
        overlay.Opacity = 1f;
        TransitionCenterImage.Visibility = Visibility.Visible;
    }

    private void ClearPreviousPicture()
    {
        _showingPagePreview = false;
        TransitionCenterImage.Visibility = Visibility.Collapsed;
        TransitionCenterImage.Source = null;
        ResetTransitionCenterImageGeometry();
    }

    public void OnEnterPlaybackThresholdReached()
    {
        if (_disposed || _transitionClosing) return;
        _transitionChromeRevealed = true;
        HeaderToolbar.IsHitTestVisible = true;
        WorkspaceBodyGrid.IsHitTestVisible = true;
        if (Picture.Source is not null && _pendingPictureRevealGen == 0)
        {
            FadeOutTransitionCenterImage();
        }
        else if (_transitionHeroFallbackSource is not null)
        {
            ResetTransitionCenterImageGeometry();
            TransitionCenterImage.Source = _transitionHeroFallbackSource;
            try { ElementCompositionPreview.GetElementVisual(TransitionCenterImage).Opacity = 1f; } catch { }
            TransitionCenterImage.Visibility = Visibility.Visible;
        }
    }

    public void CompleteEnterTransition()
    {
        if (_disposed || _transitionClosing) return;
        _inTransition = false;
        if (Picture.Source is not null && _pendingPictureRevealGen == 0 && TransitionCenterImage.Visibility == Visibility.Visible)
            FadeOutTransitionCenterImage();
        else if (Picture.Source is null || _pendingPictureRevealGen != 0)
            _transitionChromeRevealed = true;
        HeaderToolbar.IsHitTestVisible = true;
        WorkspaceBodyGrid.IsHitTestVisible = true;
        if (_owner is null) Focus(FocusState.Programmatic);
    }

    public void PrepareForExitTransition()
    {
        if (_disposed) return;
        _transitionClosing = true;
        _inTransition = false;
        _sidebarAnimGen++;
        _filmstripAnimGen++;
        if (_filmstripLayoutHandler is not null)
        {
            FilmstripHost.LayoutUpdated -= _filmstripLayoutHandler;
            _filmstripLayoutHandler = null;
        }
        _modeSwapGen++;
        _tabSwapGen++;
        _hudToastGen++;
        _backdropFadeGen++;
        _hudToastTimer?.Stop();
        _overlayFadeFallbackTimer?.Stop();
        _pendingOverlayFadeGen = 0;
        _dragStart = null;
        try { PictureStage?.ReleasePointerCaptures(); } catch { }
        ForceStopRenderLoop();
        HeaderToolbar.IsHitTestVisible = false;
        WorkspaceBodyGrid.IsHitTestVisible = false;
        // 新图可能仍在等待布局。保留当前可见的衬图，随整个实景层一起退场。
        LeftEdge.Visibility = Visibility.Collapsed;
        RightEdge.Visibility = Visibility.Collapsed;
        _edgeLeftShown = _edgeRightShown = false;
        BottomHudToast.Visibility = Visibility.Collapsed;
        CollapsedMetaBadge.Visibility = Visibility.Collapsed;
        _collapsedMetaShown = false;
        StatusText.Visibility = Visibility.Collapsed;
        // Keep the actual picture visible until the coordinator crossfades the
        // return cover. Hiding it here creates a blank frame at the start of exit.
        _load?.Cancel();
    }

    public void SetTransitionCoverPoster(ImageSource? source)
    {
        if (source is not null)
        {
            _transitionHeroFallbackSource ??= source;
        }
    }

    internal bool HandleWindowEscape()
    {
        if (_disposed || _transitionClosing) return false;
        _close();
        return true;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Dispose();

    private void ThemeChanged(FrameworkElement sender, object args)
    {
        Checkerboard.Invalidate();
        RefreshThemeBrushes();
        ApplyViewAndSidebarVisuals(animate: false);
    }

    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        if (w <= 0) return;

        var animateChange = _initialSized;
        _initialSized = true;

        var narrow = w < 860;
        if (narrow != _narrowToolbar)
        {
            _narrowToolbar = narrow;
            UpdateToolbarResponsiveLayout();
        }

        // 窗口 < 860 DIP 自动折叠边栏以免挤压画布；当用户未手动干预时，回宽到 >= 920 DIP 可自动恢复
        if (w < 860 && _isSidebarOpen && !_userToggledSidebar)
        {
            _autoCollapsedSidebar = true;
            _isSidebarOpen = false;
            SidebarToggleBtn.IsChecked = false;
            ApplyViewAndSidebarVisuals(animate: animateChange);
            if (_fit && !_isGridMode)
            {
                DispatcherQueue.TryEnqueue(() => { if (!_disposed && _fit) Fit(animate: animateChange); });
            }
        }
        else if (w >= 920 && !_isSidebarOpen && _autoCollapsedSidebar && !_userToggledSidebar)
        {
            _autoCollapsedSidebar = false;
            _isSidebarOpen = true;
            SidebarToggleBtn.IsChecked = true;
            ApplyViewAndSidebarVisuals(animate: animateChange);
            if (_fit && !_isGridMode)
            {
                DispatcherQueue.TryEnqueue(() => { if (!_disposed && _fit) Fit(animate: animateChange); });
            }
        }
    }

    private Color ComputeBackdropBaseColor(GalleryCanvasBackdropMode mode)
    {
        var darkTheme = ActualTheme == ElementTheme.Dark;
        var pure = darkTheme && _services.LocalState.Current.UsePureBlackDarkMode;
        return mode switch
        {
            GalleryCanvasBackdropMode.DarkRoom => Color.FromArgb(255, 11, 13, 17),
            GalleryCanvasBackdropMode.LightCanvas => Color.FromArgb(255, 242, 243, 246),
            _ => pure ? Colors.Black : darkTheme ? Color.FromArgb(255, 13, 15, 19) : Color.FromArgb(255, 242, 243, 245)
        };
    }

    private void Checkerboard_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var darkTheme = ActualTheme == ElementTheme.Dark;
        var useDarkCanvas = _backdropMode switch
        {
            GalleryCanvasBackdropMode.DarkRoom => true,
            GalleryCanvasBackdropMode.LightCanvas => false,
            _ => darkTheme
        };

        var basis = ComputeBackdropBaseColor(_backdropMode);
        var tile = useDarkCanvas ? Color.FromArgb(255, 23, 25, 30) : Color.FromArgb(255, 226, 229, 233);
        args.DrawingSession.Clear(basis);

        var showChecker = _backdropMode == GalleryCanvasBackdropMode.ForceCheckerboard
            || (_backdropMode == GalleryCanvasBackdropMode.AutoCheckerboard && _entries.Count > 0 && _transparent);
        if (!showChecker) return;

        for (var y = 0; y < sender.ActualHeight; y += 12)
            for (var x = 0; x < sender.ActualWidth; x += 12)
                if (((x / 12 + y / 12) & 1) == 0)
                    args.DrawingSession.FillRectangle(x, y, 12, 12, tile);
    }

    private async Task LoadCurrentAsync()
    {
        if (_disposed || _transitionClosing || _entries.Count == 0) return;
        var gen = ++_generation;
        var now = Environment.TickCount64;
        var wasPending = _pendingPictureRevealGen != 0;
        _rapidPaging = gen > 1 && (wasPending || now - _lastPageTick < 300);
        _lastPageTick = now;
        _pendingPictureRevealGen = 0;
        _load?.Cancel();
        _load?.Dispose();
        _decodingPipeline?.Dispose();
        _decodingPipeline = null;

        if (gen == 1 && _inTransition)
        {
            // 保持过渡预览图平滑承接
        }
        else if (gen == 1)
        {
            TransitionCenterImage.Visibility = Visibility.Collapsed;
            TransitionCenterImage.Source = null;
            _transitionHeroFallbackSource = null;
        }

        _pendingOverlayFadeGen = 0;
        _overlayFadeFallbackTimer?.Stop();
        var cts = _load = new CancellationTokenSource();
        var direction = _pendingPageDirection;
        _pendingPageDirection = 0;
        var token = cts.Token;
        var entry = _entries[_index];
        var currentIndex = _index;

        _services.Performance.Interrupt();
        _prewarmDirection = direction < 0 ? -1 : 1;
        var cachedHit = _services.Performance.Images.Get<CachedDecodedPage>((this, currentIndex));
        // 已适配的同尺寸缓存页可以直接交换图源，无需重排、二次缩放或等待旧图淡出。
        var direct = cachedHit is not null && !wasPending && !_inTransition && _fit &&
            _rotationDegrees == 0 && !_mirrored && Picture.Source is not null &&
            cachedHit.Width == _currentImgWidth && cachedHit.Height == _currentImgHeight &&
            Picture.ActualWidth == cachedHit.Width && Picture.ActualHeight == cachedHit.Height &&
            Math.Abs(Scroller.ZoomFactor - _lastFitZoomFactor) < 0.0035f;
        if (direct)
        {
            if (TransitionCenterImage.Visibility == Visibility.Visible) ClearPreviousPicture();
        }
        else if (!wasPending && !_showingPagePreview && !_inTransition &&
                 Picture.Source is { } outgoing && (_rotationDegrees % 360) == 0 && !_mirrored)
        {
            ShowPageOverlay(outgoing, preview: false);
        }

        StopPanInertia();
        if (cachedHit is null)
        {
            _bytes = null;
            GalleryCopy.IsEnabled = false;
            SidebarSummaryText.Text = "";
            UpdateCollapsedMetaBadge(animate: false);
        }
        if (InfoMetadataRowsHost.Children.Count > 0) InfoMetadataRowsHost.Children.Clear();
        TitleText.Text = string.IsNullOrWhiteSpace(entry.Title)
            ? Path.GetFileName(string.IsNullOrEmpty(entry.LocalFilePath) ? entry.ZipEntryName : entry.LocalFilePath)
            : entry.Title;
        SubtitleText.Text = string.IsNullOrWhiteSpace(entry.Subtitle)
            ? (!string.IsNullOrEmpty(entry.Platform) ? entry.Platform : string.Empty)
            : entry.Subtitle;
        SubtitleText.Visibility = string.IsNullOrWhiteSpace(SubtitleText.Text) ? Visibility.Collapsed : Visibility.Visible;
        CounterText.Text = $"{_index + 1}/{_entries.Count}";
        StatusText.Text = "";
        UpdateSelectionStates();

        if (cachedHit is not null)
        {
            ApplyDecodedPageResult(
                cachedHit.Source,
                cachedHit.Width,
                cachedHit.Height,
                cachedHit.HasAlpha,
                cachedHit.Format,
                cachedHit.Bytes,
                currentIndex,
                gen,
                direct);
            _services.Performance.Interrupt();
            return;
        }

        var decoder = _decodingPipeline = new ImageDecodePipeline(DispatcherQueue);

        // 优先呈现当前页预览，无可用预览且等待超过 180ms 时显示加载提示。
        _ = ShowDelayedLoadingHintAsync(gen, token);

        try
        {
            byte[]? bytes = null;
            if (TryTakePrefetchedBytes(currentIndex, out var preBytes))
            {
                bytes = preBytes;
            }

            string name = File.Exists(entry.LocalFilePath)
                ? entry.LocalFilePath
                : (!string.IsNullOrEmpty(entry.ZipArchivePath) ? entry.ZipEntryName : entry.RemoteUrl);

            if (bytes is null)
            {
                if (File.Exists(entry.LocalFilePath))
                {
                    bytes = await File.ReadAllBytesAsync(entry.LocalFilePath, token);
                }
                else if (!string.IsNullOrEmpty(entry.ZipArchivePath))
                {
                    bytes = await PerformanceRuntime.RunDecode(() => ReadZipEntryBytes(entry.ZipArchivePath, entry.ZipEntryName), token);
                }
                else if (NativeShellHelper.TryGetCachedMediaBytes(entry.RemoteUrl, entry.TaskId, out var cachedBytes))
                {
                    bytes = cachedBytes;
                }
                else
                {
                    bytes = await NativeShellHelper.FetchPreviewImageBytesAsync(entry.RemoteUrl, entry.TaskId, token);
                }
            }

            token.ThrowIfCancellationRequested();
            if (bytes is null) throw new InvalidOperationException(_services.Loc.T("图片加载失败"));

            if (_thumbItems[currentIndex].Thumbnail is null)
            {
                _ = SeedCurrentThumbnailFromBytesAsync(currentIndex, bytes, name);
            }

            var source = await decoder.DecodeAsync(bytes, name, cancellationToken: token);
            if (_disposed || _transitionClosing || gen != _generation || currentIndex != _index)
            {
                decoder.Dispose();
                return;
            }

            _decodingPipeline = null;
            var w = decoder.Width;
            var h = decoder.Height;
            var alpha = decoder.HasAlpha;
            var fmt = decoder.Format;
            decoder.Dispose();

            if (source is not null && w > 0 && h > 0)
            {
                StoreDecodedPageCache(currentIndex, new CachedDecodedPage(source, w, h, alpha, fmt, bytes));
            }

            ApplyDecodedPageResult(source, w, h, alpha, fmt, bytes, currentIndex, gen, direct: false);
            _services.Performance.Interrupt();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_decodingPipeline, decoder)) _decodingPipeline = null;
            decoder.Dispose();
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_decodingPipeline, decoder)) _decodingPipeline = null;
            decoder.Dispose();
            if (_disposed || _transitionClosing || gen != _generation || currentIndex != _index) return;
            _pendingPictureRevealGen = 0;
            _pendingOverlayFadeGen = 0;
            _overlayFadeFallbackTimer?.Stop();
            Picture.Source = null;
            ClearPreviousPicture();
            StatusText.Text = _services.Loc.TranslateBackendText(ex.Message);
            AppServices.WriteCrashLog("Gallery.Decode", ex);
        }
    }

    private void ApplyDecodedPageResult(
        ImageSource? source,
        int width,
        int height,
        bool hasAlpha,
        string format,
        byte[] bytes,
        int currentIndex,
        int gen,
        bool direct)
    {
        if (_disposed || _transitionClosing || gen != _generation || currentIndex != _index) return;
        _currentImgWidth = width;
        _currentImgHeight = height;
        if (_transparent != hasAlpha)
        {
            _transparent = hasAlpha;
            Checkerboard.Invalidate();
        }

        if (direct)
        {
            Picture.Source = source;
            _transitionHeroFallbackSource = source;
            var visual = ElementCompositionPreview.GetElementVisual(Picture);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
        }
        else
        {
            _rotationDegrees = 0;
            _mirrored = false;
            _suppressMirrorEvent = true;
            MirrorBtn.IsChecked = false;
            MenuToggleMirror.IsChecked = false;
            _suppressMirrorEvent = false;

            // 先锁定 Picture 透明状态直到 Fit 与布局完成，杜绝设置 Source 后 100% 原始尺寸一帧左上角闪跳
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(Picture, true);
                var pv = ElementCompositionPreview.GetElementVisual(Picture);
                pv.StopAnimation("Opacity");
                pv.StopAnimation("Translation");
                pv.Opacity = 0f;
                pv.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }

            if (source is null) ClearPreviousPicture();
            Picture.Source = source;
            Picture.Width = width;
            Picture.Height = height;
            _transitionHeroFallbackSource = source;
            ApplyImageTransformGeometry();
        }

        _bytes = bytes;
        _format = format;
        GalleryCopy.IsEnabled = source is not null;
        UpdateDetails();
        StatusText.Text = source is null ? _services.Loc.T("图片加载失败") : "";
        if (direct) return;
        _fit = true;
        _pendingPictureRevealGen = source is not null ? gen : 0;

        if (!IsLoaded || Scroller.ActualWidth <= 1 || Scroller.ActualHeight <= 1 || source is null) return;
        // 一次输入突发内只为最后一张异尺寸图强制布局。之前的回调不能改写当前缩放。
        void FitPage()
        {
            if (_disposed || _transitionClosing || gen != _generation || _pendingPictureRevealGen != gen) return;
            try { Scroller.UpdateLayout(); } catch { }
            if (gen != _generation || _disposed || _transitionClosing) return;
            Fit(animate: false);
            DispatcherQueue.TryEnqueue(() => RevealFittedPicture(gen));
        }
        if (!_rapidPaging || !DispatcherQueue.TryEnqueue(FitPage)) FitPage();
    }

    private void RevealFittedPicture(int expectedGen)
    {
        if (_disposed || _transitionClosing || expectedGen != _generation || expectedGen != _pendingPictureRevealGen || Picture.Source is null) return;
        if (Scroller.ActualWidth <= 1 || Scroller.ActualHeight <= 1) return;
        _pendingPictureRevealGen = 0;
        var crossDissolveWithOverlay = !_inTransition &&
            TransitionCenterImage.Visibility == Visibility.Visible && TransitionCenterImage.Source is not null;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(Picture, true);
            var pv = ElementCompositionPreview.GetElementVisual(Picture);
            pv.StopAnimation("Translation");
            pv.Properties.InsertVector3("Translation", Vector3.Zero);
            if (_inTransition || _rapidPaging || crossDissolveWithOverlay)
            {
                // 入场过渡由外部协调器控制；切图交叉溶解时旧画面衬底仍覆盖在最上层，新图直接满透定位等待衬底淡出，杜绝位移重影与边缘抖动
                pv.StopAnimation("Opacity");
                pv.Opacity = 1f;
            }
            else if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
            {
                var dur = Motion.QualityLevel == MotionQualityLevel.Light ? 155 : 220;
                CompositionVectorHelper.AnimateScalar(pv, "Opacity", 1f, dur, MotionProfile.EnterCurve);
            }
            else
            {
                pv.Opacity = 1f;
            }
        }
        catch { }
        if (!_transitionClosing)
        {
            if (_inTransition && !_transitionChromeRevealed)
            {
                TransitionCenterImage.Visibility = Visibility.Collapsed;
                TransitionCenterImage.Source = null;
                ResetTransitionCenterImageGeometry();
            }
            else if (crossDissolveWithOverlay)
            {
                if (_rapidPaging || _showingPagePreview) ClearPreviousPicture();
                else BeginOverlayFade(expectedGen);
            }
            else if (!_inTransition || _transitionChromeRevealed)
            {
                FadeOutTransitionCenterImage();
            }
        }
    }

    private void BeginOverlayFade(int expectedGen)
    {
        if (_disposed || expectedGen != _generation || _transitionClosing) return;
        if (TransitionCenterImage.Visibility != Visibility.Visible || TransitionCenterImage.Source is null) return;
        // 旧画面衬底保持满透直到新图适配缩放真正生效，避免过渡首帧露出沿用旧缩放的新图造成重影抖动
        // ChangeView may complete synchronously or produce no event for equal-size
        // pages. Both paths must retire the previous picture for this generation.
        _pendingOverlayFadeGen = expectedGen;
        if (Math.Abs(Scroller.ZoomFactor - _lastFitZoomFactor) < 0.0035f)
        {
            CompletePendingOverlayFade();
            return;
        }
        if (_overlayFadeFallbackTimer is null)
        {
            _overlayFadeFallbackTimer = DispatcherQueue.CreateTimer();
            _overlayFadeFallbackTimer.IsRepeating = false;
            _overlayFadeFallbackTimer.Tick += (_, _) => CompletePendingOverlayFade();
        }
        _overlayFadeFallbackTimer.Stop();
        _overlayFadeFallbackTimer.Interval = TimeSpan.FromMilliseconds(120);
        _overlayFadeFallbackTimer.Start();
    }

    private void CompletePendingOverlayFade()
    {
        _overlayFadeFallbackTimer?.Stop();
        var gen = _pendingOverlayFadeGen;
        _pendingOverlayFadeGen = 0;
        if (_disposed || gen == 0 || gen != _generation || _transitionClosing) return;
        FadeOutTransitionCenterImage();
    }

    private void StoreDecodedPageCache(int index, CachedDecodedPage page)
    {
        if (_services.Performance.Profile.Budget.Cool) return;
        if (_services.Performance.Images.Put((this, index), page, page.Width, page.Height,
            () => _cachedPages.Remove(index), page.Bytes.LongLength)) _cachedPages.Add(index);
    }

    private void ReleasePageCache()
    {
        var images = _services.Performance.Images;
        var before = images.Bytes;
        foreach (var index in _cachedPages.ToArray()) images.Remove((this, index));
        _services.Performance.Profile.ReportReleased(before - images.Bytes);
    }

    private void GalleryBudgetChanged(ResourceBudget budget)
    {
        if (budget.Cool || budget.HighMemoryPressure) ReleasePageCache();
    }

    private async Task SeedCurrentThumbnailFromBytesAsync(int entryIndex, byte[] bytes, string fileName)
    {
        if (_disposed || entryIndex < 0 || entryIndex >= _thumbItems.Count) return;
        var item = _thumbItems[entryIndex];
        if (item.Thumbnail is not null || !_thumbRequested.Add(entryIndex)) return;
        try
        {
            using var lease = await _services.Performance.Decodes.EnterAsync(_lifetime.Token);
            var thumb = await DecodeThumbnailAsync(bytes, fileName, _lifetime.Token);
            if (!_disposed && thumb is not null) SetThumbnail(item, thumb);
        }
        catch { }
        finally { _thumbRequested.Remove(entryIndex); }
    }

    private void GalleryScrollChanged(object? sender, ScrollViewerViewChangedEventArgs args) =>
        _services.Performance.Interrupt();

    private void PrewarmGallery(CancellationToken idle)
    {
        if (_disposed || !IsLoaded || _transitionClosing || _entries.Count < 2 || idle.IsCancellationRequested) return;
        if (_inTransition || _decodingPipeline is not null || Environment.TickCount64 - _lastPageTick < 300) return;
        var ahead = _services.Performance.Profile.Budget.PredecodeScreensAhead;
        var center = _index;
        var screen = Math.Max(1, (int)Math.Ceiling(ActualWidth / 88));
        if (_isGridMode || _isSidebarOpen)
        {
            var repeater = _isGridMode ? GridOverviewRepeater : SidebarGalleryRepeater;
            var indices = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(repeater))
                .Select(i => repeater.GetElementIndex((UIElement)VisualTreeHelper.GetChild(repeater, i)))
                .Where(i => i >= 0).ToArray();
            if (indices.Length == 0) return;
            center = (indices.Max() + indices.Min()) / 2;
            screen = Math.Max(2, (int)(ActualHeight / 160) * (_isGridMode ? (int)Math.Max(1, ActualWidth / 180) : 2));
        }
        var radius = (int)Math.Ceiling(screen * (.5 + ahead));
        for (int offset = 0; offset <= radius; offset++)
        {
            if (center + offset < _thumbItems.Count) EnsureThumbnailAsync(_thumbItems[center + offset], idle);
            if (offset > 0 && center >= offset) EnsureThumbnailAsync(_thumbItems[center - offset], idle);
        }
        if (!_isGridMode && ahead >= 1) PreloadAdjacentDecodedPages(_index, _prewarmDirection, idle, (int)ahead);
    }

    private void PreloadAdjacentDecodedPages(int center, int step, CancellationToken idle, int count)
    {
        var targets = new[] { (center + step + _entries.Count) % _entries.Count, (center - step + _entries.Count) % _entries.Count };
        var lifetime = _load?.Token ?? _lifetime.Token;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (_disposed || idle.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(idle, lifetime);
            var ct = linked.Token;
            foreach (var idx in targets.Distinct().Take(count))
            {
                if (_disposed || ct.IsCancellationRequested) return;
                if (_cachedPages.Contains(idx)) continue;
                try
                {
                    var item = _entries[idx];
                    byte[]? data = TryTakePrefetchedBytes(idx, out var hit) ? hit : null;
                    var name = File.Exists(item.LocalFilePath)
                        ? item.LocalFilePath
                        : (!string.IsNullOrEmpty(item.ZipArchivePath) ? item.ZipEntryName : item.RemoteUrl);
                    if (data is null)
                    {
                        if (File.Exists(item.LocalFilePath)) data = await File.ReadAllBytesAsync(item.LocalFilePath, ct);
                        else if (!string.IsNullOrEmpty(item.ZipArchivePath)) data = await PerformanceRuntime.RunDecode(() => ReadZipEntryBytes(item.ZipArchivePath, item.ZipEntryName), ct);
                        else if (NativeShellHelper.TryGetCachedMediaBytes(item.RemoteUrl, item.TaskId, out var cBytes)) data = cBytes;
                    }
                    if (data is not { Length: > 0 and <= 16 * 1024 * 1024 } || _disposed || ct.IsCancellationRequested) continue;
                    using var dec = new ImageDecodePipeline(DispatcherQueue);
                    var src = await dec.DecodeAsync(data, name, animate: false, cancellationToken: ct);
                    if (src is not null && dec.Width > 0 && dec.Height > 0 && !_disposed && !ct.IsCancellationRequested)
                    {
                        StoreDecodedPageCache(idx, new CachedDecodedPage(src, dec.Width, dec.Height, dec.HasAlpha, dec.Format, data));
                    }
                }
                catch { }
            }
        });
    }

    private async Task ShowDelayedLoadingHintAsync(int expectedGen, CancellationToken token)
    {
        try
        {
            // 连翻时立即显示已选缩略图。单次切图给快速解码留两帧，避免短暂降清晰度。
            if (!_rapidPaging) await Task.Delay(32, token);
            if (_disposed || _transitionClosing || token.IsCancellationRequested ||
                expectedGen != _generation || _bytes is not null || _decodingPipeline is null) return;
            if (!_inTransition && expectedGen > 1 && _thumbItems[_index].Thumbnail is { } preview)
                ShowPageOverlay(preview, preview: true);
            await Task.Delay(_rapidPaging ? 180 : 148, token);
            if (_disposed || token.IsCancellationRequested || expectedGen != _generation || _decodingPipeline is null) return;
            if (!_inTransition && (!_showingPagePreview ||
                !ReferenceEquals(TransitionCenterImage.Source, _thumbItems[_index].Thumbnail)))
            {
                StatusText.Text = _services.Loc.T("正在加载...");
            }
        }
        catch { }
    }

    private bool TryTakePrefetchedBytes(int entryIndex, out byte[] bytes)
    {
        bytes = _services.Performance.Images.Get<CachedDecodedPage>((this, entryIndex))?.Bytes ?? [];
        return bytes.Length != 0;
    }

    private byte[] ReadZipEntryBytes(string zipPath, string entryName)
    {
        lock (_zipLock)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var item = zip.GetEntry(entryName) ?? throw new FileNotFoundException(entryName);
            using var input = item.Open();
            using var memory = new MemoryStream();
            input.CopyTo(memory);
            return memory.ToArray();
        }
    }

    private void UpdateSelectionStates()
    {
        if (_thumbItems.Count == 0) return;
        if (_selectedThumbIndex != _index)
        {
            _thumbItems[_selectedThumbIndex].IsSelected = false;
            _thumbItems[_index].IsSelected = true;
            _selectedThumbIndex = _index;
        }
        ScrollFilmstripToCurrent(instant: _rapidPaging);
        if (!_rapidPaging) PulseSelectedThumbnails();
        var gen = _generation;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_disposed && !_transitionClosing && gen == _generation) PreloadNearbyThumbnails(_index);
        });
    }

    private void PulseSelectedThumbnails()
    {
        if (_disposed || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_disposed) return;
            foreach (var repeater in new[] { FilmstripRepeater, SidebarGalleryRepeater })
            {
                if (repeater.Visibility != Visibility.Visible || repeater.TryGetElement(_index) is not FrameworkElement el || !el.IsLoaded) continue;
                try
                {
                    var vis = ElementCompositionPreview.GetElementVisual(el);
                    vis.CenterPoint = new Vector3((float)(el.ActualWidth * 0.5), (float)(el.ActualHeight * 0.5), 0f);
                    SemanticPulseHelper.PulseVector3(vis, "Scale", new Vector3(1.04f, 1.04f, 1f), Vector3.One, 190);
                }
                catch { }
            }
        });
    }

    private void ScrollFilmstripToCurrent(bool instant = false)
    {
        if (_entries.Count < 2 || _isGridMode || _isSidebarOpen) return;
        var gen = _generation;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || gen != _generation || _index < 0 || _index >= _thumbItems.Count) return;
            ScrollFilmstripToCurrentImmediate(instant || !Motion.Enabled);
        });
    }

    private void ScrollFilmstripToCurrentImmediate(bool disableAnimation)
    {
        if (_disposed || _entries.Count < 2 || _isGridMode || _isSidebarOpen || _index < 0 || _index >= _thumbItems.Count) return;
        try
        {
            if (!disableAnimation && FilmstripRepeater.TryGetElement(_index) is FrameworkElement el)
            {
                el.StartBringIntoView(new BringIntoViewOptions
                {
                    AnimationDesired = Motion.Enabled,
                    HorizontalAlignmentRatio = 0.5
                });
                UpdateFilmstripActiveIndicator(el, animate: true);
                return;
            }

            if (FilmstripRepeater.TryGetElement(_index) is FrameworkElement instantEl)
            {
                instantEl.StartBringIntoView(new BringIntoViewOptions
                {
                    AnimationDesired = false,
                    HorizontalAlignmentRatio = 0.5
                });
                UpdateFilmstripActiveIndicator(instantEl, animate: false);
                return;
            }

            var viewport = FilmstripScroller.ViewportWidth > 1 ? FilmstripScroller.ViewportWidth : FilmstripScroller.ActualWidth;
            var approxCenter = Math.Clamp(_index * 72.0 - viewport * 0.5 + 32.0, 0.0, Math.Max(0.0, FilmstripScroller.ScrollableWidth));
            FilmstripScroller.ChangeView(approxCenter, null, null, disableAnimation);
        }
        catch { }
    }

    private void PreloadNearbyThumbnails(int center)
    {
        if (_disposed || center < 0 || center >= _thumbItems.Count) return;
        EnsureThumbnailAsync(_thumbItems[center]);
        _services.Performance.Interrupt();
    }

    private bool Realized(int i) => FilmstripRepeater.TryGetElement(i) is not null ||
        GridOverviewRepeater.TryGetElement(i) is not null || SidebarGalleryRepeater.TryGetElement(i) is not null;

    private void ThumbClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        var i = sender.GetElementIndex(args.Element);
        if (_disposed || i < 0 || i >= _thumbItems.Count) return;
        var item = _thumbItems[i];
        if (_services.Performance.Images.Get<ImageSource>(item) is null)
            DispatcherQueue.TryEnqueue(() => { if (!_disposed && !Realized(i)) item.Thumbnail = null; });
    }

    private void ThumbRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (_disposed || args.Index < 0 || args.Index >= _thumbItems.Count) return;
        EnsureThumbnailAsync(_thumbItems[args.Index]);

        if (args.Element is FrameworkElement card)
        {
            var binding = _wiredCards.GetValue(card, el =>
            {
                var b = new GalleryCardMotionBinding { IsGridCard = ReferenceEquals(sender, GridOverviewRepeater) };
                if (b.IsGridCard)
                {
                    FrameworkElement ResolveCoverHost() =>
                        (PanelTransitionHelper.FindDescendantByTag(el, "GridCoverImage")?.Parent as FrameworkElement) ?? el;

                    el.PointerEntered += (_, _) =>
                    {
                        b.Hovered = true;
                        PanelTransitionHelper.AnimateInnerCoverHoverZoom(ResolveCoverHost(), true, hoverScale: 1.035f, cornerRadius: 4f);
                    };
                    el.PointerExited += (_, _) =>
                    {
                        b.Hovered = false;
                        PanelTransitionHelper.AnimateInnerCoverHoverZoom(ResolveCoverHost(), false, hoverScale: 1.035f, cornerRadius: 4f);
                    };
                    el.PointerCaptureLost += (_, _) =>
                    {
                        b.Hovered = false;
                        PanelTransitionHelper.AnimateInnerCoverHoverZoom(ResolveCoverHost(), false, hoverScale: 1.035f, cornerRadius: 4f);
                    };
                }
                return b;
            });

            if (binding.IsGridCard)
            {
                binding.Hovered = false;
                if (PanelTransitionHelper.FindDescendantByTag(card, "GridCoverImage") is { } img)
                {
                    try
                    {
                        var iv = ElementCompositionPreview.GetElementVisual(img);
                        iv.StopAnimation("Scale");
                        iv.Scale = Vector3.One;
                    }
                    catch { }
                }
            }
        }
    }

    private void SetThumbnail(GalleryThumbItem item, ImageSource thumb)
    {
        if (thumb is BitmapSource bitmap)
            _services.Performance.Images.Put(item, thumb, bitmap.PixelWidth, bitmap.PixelHeight,
                () => { if (!_disposed && !Realized(item.Index)) item.Thumbnail = null; });
        item.Thumbnail = thumb;
        if (item.Index == _index && _generation > 1 && _bytes is null &&
            _decodingPipeline is not null && !_inTransition && !_transitionClosing)
            ShowPageOverlay(thumb, preview: true);
    }

    private async void EnsureThumbnailAsync(GalleryThumbItem item, CancellationToken idle = default)
    {
        if (_disposed || idle.IsCancellationRequested) return;
        if (item.Thumbnail is not null)
        {
            _services.Performance.Images.Get<ImageSource>(item);
            return;
        }
        if (!_thumbRequested.Add(item.Index)) return;
        item.IsLoading = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, idle);
        var ct = linked.Token;
        try
        {
            var entry = item.Entry;
            ImageSource? thumb;
            if (TryTakePrefetchedBytes(item.Index, out var bytes) ||
                File.Exists(entry.LocalFilePath) || !string.IsNullOrEmpty(entry.ZipArchivePath))
            {
                using var lease = await _services.Performance.Decodes.EnterAsync(ct);
                var local = File.Exists(entry.LocalFilePath);
                if (bytes.Length == 0)
                    bytes = local ? await File.ReadAllBytesAsync(entry.LocalFilePath, ct)
                        : await PerformanceRuntime.RunDecode(() => ReadZipEntryBytes(entry.ZipArchivePath, entry.ZipEntryName), ct);
                thumb = await DecodeThumbnailAsync(bytes, local ? entry.LocalFilePath : entry.ZipEntryName, ct);
            }
            else
            {
                thumb = (await NativeShellHelper.LoadImageWithBytesAsync(entry.RemoteUrl, ThumbnailTargetShortEdge, ct, entry.TaskId)).Bitmap;
            }
            if (!_disposed && !ct.IsCancellationRequested && thumb is not null) SetThumbnail(item, thumb);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            _thumbRequested.Remove(item.Index);
            if (!_disposed)
            {
                item.IsLoading = false;
                if (idle.IsCancellationRequested && Realized(item.Index)) EnsureThumbnailAsync(item);
            }
        }
    }

    private static (int Width, int Height) ComputeThumbnailDecodeDimensions(uint origW, uint origH, int target)
    {
        if (origW == 0 || origH == 0) return (target, 0);
        var minSide = Math.Min(origW, origH);
        var maxSide = Math.Max(origW, origH);
        if (minSide <= target && maxSide <= (target * 2)) return (0, 0);

        double scale = target / (double)minSide;
        if (maxSide * scale > (target * 2))
        {
            scale = (target * 2) / (double)maxSide;
        }
        return ((int)Math.Max(1, Math.Round(origW * scale)), (int)Math.Max(1, Math.Round(origH * scale)));
    }

    private async Task<ImageSource?> DecodeThumbnailAsync(byte[] bytes, string fileName, CancellationToken ct)
    {
        if (bytes.Length == 0 || ct.IsCancellationRequested) return null;
        var ext = Path.GetExtension((fileName ?? "").Split('?', '#')[0]);
        if (!string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".avif", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".heic", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".jxl", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ext, ".psd", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
                var (dw, dh) = ComputeThumbnailDecodeDimensions(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight, ThumbnailTargetShortEdge);
                return await ImageDecodePipeline.DecodeThumbnailAsync(decoder,
                    dw > 0 ? dw : (int)decoder.OrientedPixelWidth, dh > 0 ? dh : (int)decoder.OrientedPixelHeight, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        var target = ThumbnailTargetShortEdge;
        var raw = await PerformanceRuntime.RunDecode(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var img = new MagickImage(bytes, new MagickReadSettings { FrameCount = 1 });
            img.AutoOrient();
            img.ColorSpace = ColorSpace.sRGB;
            var (dw, dh) = ComputeThumbnailDecodeDimensions(img.Width, img.Height, target);
            if (dw > 0 && dh > 0 && (dw < img.Width || dh < img.Height))
            {
                img.Resize(new MagickGeometry((uint)dw, (uint)dh) { IgnoreAspectRatio = false });
            }
            using var pixels = img.GetPixels();
            var bgra = pixels.ToByteArray(PixelMapping.BGRA)!;
            for (var i = 0; i < bgra.Length; i += 4)
            {
                var a = bgra[i + 3];
                bgra[i] = (byte)((bgra[i] * a + 127) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
            }
            return (Width: (int)img.Width, Height: (int)img.Height, Pixels: bgra);
        }, ct);

        if (ct.IsCancellationRequested || _disposed || raw.Width <= 0 || raw.Height <= 0) return null;
        var wb = new WriteableBitmap(raw.Width, raw.Height);
        using (var pixelStream = wb.PixelBuffer.AsStream())
        {
            pixelStream.Write(raw.Pixels);
        }
        wb.Invalidate();
        return wb;
    }

    private void ApplyImageTransformGeometry()
    {
        if (_currentImgWidth <= 0 || _currentImgHeight <= 0)
        {
            PictureTransform.Rotation = 0;
            PictureTransform.ScaleX = 1;
            return;
        }
        var rawW = (double)_currentImgWidth;
        var rawH = (double)_currentImgHeight;
        var quarterTurn = (_rotationDegrees % 180) != 0;
        var effectiveW = quarterTurn ? rawH : rawW;
        var effectiveH = quarterTurn ? rawW : rawH;
        PictureStage.Width = effectiveW;
        PictureStage.Height = effectiveH;
        PictureCanvas.Width = effectiveW;
        PictureCanvas.Height = effectiveH;
        Canvas.SetLeft(Picture, (effectiveW - rawW) * 0.5);
        Canvas.SetTop(Picture, (effectiveH - rawH) * 0.5);
        PictureTransform.Rotation = _rotationDegrees;
        PictureTransform.ScaleX = _mirrored ? -1 : 1;
    }

    private float GetFilmstripClearanceHeight()
    {
        if (FilmstripHost.ActualHeight > 12)
        {
            _measuredFilmstripHeight = (float)Math.Clamp(FilmstripHost.ActualHeight, 52.0, 88.0);
        }
        return _measuredFilmstripHeight;
    }

    private void SyncGalleryHeroStageClearance(bool animate)
    {
        var showFilmstrip = _entries.Count > 1 && !_isGridMode && !_isSidebarOpen;
        var targetY = (_fit && showFilmstrip) ? -(GetFilmstripClearanceHeight() * 0.5f) : 0f;
        if (Math.Abs(_lastAppliedGalleryStageOffsetY - targetY) < 0.75f) return;
        _lastAppliedGalleryStageOffsetY = targetY;

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(GalleryHeroStage, true);
            var sv = ElementCompositionPreview.GetElementVisual(GalleryHeroStage);
            if (!animate || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_visualPanelsInitialized)
            {
                sv.SafeStopAnimation("Translation");
                sv.Properties.InsertVector3("Translation", new Vector3(0f, targetY, 0f));
                return;
            }
            var dur = Motion.QualityLevel == MotionQualityLevel.Light ? 160 : 230;
            CompositionVectorHelper.AnimateVector3(sv, "Translation", new Vector3(0f, targetY, 0f), dur, MotionProfile.EnterCurve);
        }
        catch { }
    }

    private void Fit(bool animate = false, bool showHud = false)
    {
        if (_currentImgWidth <= 0 || _currentImgHeight <= 0) return;
        var quarterTurn = (_rotationDegrees % 180) != 0;
        double effectiveW = quarterTurn ? _currentImgHeight : _currentImgWidth;
        double effectiveH = quarterTurn ? _currentImgWidth : _currentImgHeight;
        var showFilmstrip = _entries.Count > 1 && !_isGridMode && !_isSidebarOpen;
        var filmstripClearance = showFilmstrip ? (double)GetFilmstripClearanceHeight() : 0.0;
        double availW = Scroller.ActualWidth > 40 ? Scroller.ActualWidth - 20 : Scroller.ActualWidth;
        double baseAvailH = Scroller.ActualHeight > 40 ? Scroller.ActualHeight - 20 : Scroller.ActualHeight;
        double availH = Math.Max(40.0, baseAvailH - filmstripClearance);
        if (availW <= 0 || availH <= 0) return;
        var factor = (float)Math.Min(1, Math.Min(availW / effectiveW, availH / effectiveH));
        _lastFitZoomFactor = Math.Clamp(factor, .1f, 10f);
        Zoom(factor, fit: true, anchorInScroller: null, animate: animate, showHud: showHud);
    }

    private void Zoom(float factor, bool fit = false, Windows.Foundation.Point? anchorInScroller = null, bool animate = true, bool showHud = false)
    {
        StopPanInertia();
        _fit = fit;
        SyncGalleryHeroStageClearance(animate);
        var nextFactor = Math.Clamp(factor, .1f, 10f);
        var prevTargetZoom = _hasActiveTargetZoom ? _targetZoomFactor : Math.Max(0.05f, Scroller.ZoomFactor);
        _targetZoomFactor = nextFactor;
        _hasActiveTargetZoom = true;

        var useSmooth = animate && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        double? targetH = null;
        double? targetV = null;
        if (!fit && Scroller.ViewportWidth > 1 && Scroller.ViewportHeight > 1)
        {
            var curH = _hasActiveTargetView ? _targetOffsetH : Scroller.HorizontalOffset;
            var curV = _hasActiveTargetView ? _targetOffsetV : Scroller.VerticalOffset;
            var ax = anchorInScroller?.X ?? Scroller.ViewportWidth * 0.5;
            var ay = anchorInScroller?.Y ?? Scroller.ViewportHeight * 0.5;
            var imgX = (curH + ax) / prevTargetZoom;
            var imgY = (curV + ay) / prevTargetZoom;
            targetH = Math.Max(0.0, imgX * nextFactor - ax);
            targetV = Math.Max(0.0, imgY * nextFactor - ay);
            _targetOffsetH = targetH.Value;
            _targetOffsetV = targetV.Value;
            _hasActiveTargetView = true;
        }
        else if (fit)
        {
            _hasActiveTargetView = false;
        }

        var zoomText = $"{nextFactor * 100:N0}%";
        if (!string.Equals(_lastZoomText, zoomText, StringComparison.Ordinal))
        {
            _lastZoomText = zoomText;
            ZoomButtonLabel.Text = zoomText;
        }
        Scroller.ChangeView(targetH, targetV, nextFactor, !useSmooth);
        UpdateStageCursor();
        if (showHud)
        {
            ShowBottomHud(zoomText, 0.9, monospace: true);
        }
    }

    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fit) Fit(animate: Environment.TickCount64 < _preferAnimatedFitUntilTick);
        if (_pendingPictureRevealGen > 0 && e.NewSize.Width > 1 && e.NewSize.Height > 1)
        {
            var expectedGen = _pendingPictureRevealGen;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () => RevealFittedPicture(expectedGen));
        }
    }

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var zoomText = $"{Scroller.ZoomFactor * 100:N0}%";
        if (!string.Equals(_lastZoomText, zoomText, StringComparison.Ordinal))
        {
            _lastZoomText = zoomText;
            ZoomButtonLabel.Text = zoomText;
        }
        if (!e.IsIntermediate)
        {
            _targetZoomFactor = Scroller.ZoomFactor;
            _hasActiveTargetZoom = true;
            _hasActiveTargetView = false;
            if (_pendingOverlayFadeGen != 0) CompletePendingOverlayFade();
        }
        if (_dragStart is null && !_inertiaActive)
        {
            UpdateStageCursor();
        }
    }

    private void Scroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var ptr = e.GetCurrentPoint(Scroller);
        var baseZoom = _hasActiveTargetZoom ? _targetZoomFactor : Scroller.ZoomFactor;
        var steps = ptr.Properties.MouseWheelDelta / 120f;
        var next = baseZoom * MathF.Pow(1.15f, steps);
        Zoom(next, fit: false, anchorInScroller: ptr.Position, animate: true, showHud: true);
        e.Handled = true;
    }

    private void Scroller_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var anchor = e.GetPosition(Scroller);
        if (_fit) Zoom(1f, fit: false, anchorInScroller: anchor, animate: true, showHud: true);
        else { _fit = true; Fit(animate: true, showHud: true); }
        e.Handled = true;
    }

    private async void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Count < 2) return;
        _pendingPageDirection = -1;
        _index = (_index + _entries.Count - 1) % _entries.Count;
        await LoadCurrentAsync();
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Count < 2) return;
        _pendingPageDirection = 1;
        _index = (_index + 1) % _entries.Count;
        await LoadCurrentAsync();
    }

    private async void FilmstripThumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GalleryThumbItem item } && item.Index != _index)
        {
            _pendingPageDirection = item.Index > _index ? 1 : -1;
            _index = item.Index;
            await LoadCurrentAsync();
        }
    }

    private async void GridOverviewItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: GalleryThumbItem item })
        {
            var changed = item.Index != _index;
            _pendingPageDirection = item.Index > _index ? 1 : (item.Index < _index ? -1 : 0);
            _index = item.Index;
            SwapGalleryModeView(toGrid: false, animate: true);
            if (changed) await LoadCurrentAsync();
            else
            {
                UpdateSelectionStates();
                if (_fit) Fit(animate: true);
            }
        }
    }

    private void SingleMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_isGridMode) return;
        SwapGalleryModeView(toGrid: false, animate: true);
        if (_fit) Fit(animate: false);
    }

    private void GridMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isGridMode) return;
        SwapGalleryModeView(toGrid: true, animate: true);
        PreloadNearbyThumbnails(_index);
    }

    private void SidebarToggle_Changed(object sender, RoutedEventArgs e)
    {
        var next = SidebarToggleBtn.IsChecked == true;
        if (_isSidebarOpen == next) return;
        _userToggledSidebar = true;
        _autoCollapsedSidebar = false;
        _isSidebarOpen = next;
        ApplyViewAndSidebarVisuals();
        if (_fit && !_isGridMode && (_isSidebarOpen || _entries.Count <= 1))
        {
            DispatcherQueue.TryEnqueue(() => { if (!_disposed && _fit) Fit(animate: true); });
        }
    }

    private void GalleryTab_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _hoveredGalleryTab = true;
        UpdateSidebarTabHoverAndIndicator(animate: true);
    }

    private void GalleryTab_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoveredGalleryTab = false;
        UpdateSidebarTabHoverAndIndicator(animate: true);
    }

    private void InfoTab_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _hoveredInfoTab = true;
        UpdateSidebarTabHoverAndIndicator(animate: true);
    }

    private void InfoTab_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _hoveredInfoTab = false;
        UpdateSidebarTabHoverAndIndicator(animate: true);
    }

    private void SidebarTabHeader_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateSidebarTabHoverAndIndicator(animate: false);

    private void ModeSegmentButtons_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateModeSegmentPill(animate: false);

    private void GalleryTab_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInfoTab) return;
        _isInfoTab = false;
        ApplyViewAndSidebarVisuals(animate: true, swapSidebarTabs: true, toInfoTab: false);
    }

    private void InfoTab_Click(object sender, RoutedEventArgs e)
    {
        if (_isInfoTab) return;
        _isInfoTab = true;
        ApplyViewAndSidebarVisuals(animate: true, swapSidebarTabs: true, toInfoTab: true);
    }

    private void RefreshThemeBrushes()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var pure = dark && _services.LocalState.Current.UsePureBlackDarkMode;
        TransitionBackdropLayer.Background = new SolidColorBrush(
            pure ? Colors.Black : dark ? Color.FromArgb(255, 13, 15, 19) : Color.FromArgb(255, 242, 243, 245));
        Brush ThemeBrush(string key, Color darkFallback, Color lightFallback) =>
            WindowMaterialPalette.ResolveThemeBrush(this, key) ?? new SolidColorBrush(dark ? darkFallback : lightFallback);

        var pillBg = new SolidColorBrush(dark ? Color.FromArgb(255, 240, 242, 246) : Color.FromArgb(255, 24, 27, 34));
        ModeSegmentPill.Background = pillBg;
        _segActiveFgBrush = new SolidColorBrush(dark ? Color.FromArgb(255, 18, 20, 24) : Colors.White);
        _segInactiveFgBrush = new SolidColorBrush(dark ? Color.FromArgb(196, 232, 236, 244) : Color.FromArgb(196, 36, 40, 48));

        var tabHoverBrush = new SolidColorBrush(dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0));
        GalleryTabHoverBg.Background = tabHoverBrush;
        InfoTabHoverBg.Background = tabHoverBrush;
        _tabActiveFgBrush = ThemeBrush("TextFillColorPrimaryBrush", Color.FromArgb(242, 245, 247, 250), Color.FromArgb(228, 23, 25, 28)) as SolidColorBrush
            ?? new SolidColorBrush(dark ? Color.FromArgb(242, 245, 247, 250) : Color.FromArgb(228, 23, 25, 28));
        _tabSecondaryFgBrush = ThemeBrush("TextFillColorSecondaryBrush", Color.FromArgb(180, 224, 228, 235), Color.FromArgb(160, 45, 50, 58)) as SolidColorBrush
            ?? new SolidColorBrush(dark ? Color.FromArgb(180, 224, 228, 235) : Color.FromArgb(160, 45, 50, 58));

        var transparentBg = new SolidColorBrush(Colors.Transparent);
        var hoverBg = ThemeBrush("OmniSubtleButtonHoverBrush", Color.FromArgb(24, 255, 255, 255), Color.FromArgb(16, 0, 0, 0));
        void ConfigureStaticSegmentBtn(Button btn)
        {
            btn.Resources["ButtonBackground"] = transparentBg;
            btn.Resources["ButtonBackgroundPointerOver"] = hoverBg;
            btn.Resources["ButtonBackgroundPressed"] = hoverBg;
            btn.Background = transparentBg;
        }
        ConfigureStaticSegmentBtn(SingleModeBtn);
        ConfigureStaticSegmentBtn(GridModeBtn);

        var checkedBg = ThemeBrush("OmniTagSurfaceBrush", Color.FromArgb(28, 255, 255, 255), Color.FromArgb(20, 0, 0, 0));
        var checkedBorder = ThemeBrush("OmniCardHoverBorderBrush", Color.FromArgb(46, 255, 255, 255), Color.FromArgb(32, 0, 0, 0));
        var checkedFg = ThemeBrush("AccentTextFillColorPrimaryBrush", Color.FromArgb(255, 245, 247, 250), Color.FromArgb(255, 18, 20, 24));
        void ConfigureStaticToggle(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton toggle)
        {
            toggle.Resources["ToggleButtonBackground"] = transparentBg;
            toggle.Resources["ToggleButtonBackgroundPointerOver"] = hoverBg;
            toggle.Resources["ToggleButtonBackgroundPressed"] = hoverBg;
            toggle.Resources["ToggleButtonBackgroundChecked"] = checkedBg;
            toggle.Resources["ToggleButtonBackgroundCheckedPointerOver"] = checkedBg;
            toggle.Resources["ToggleButtonBackgroundCheckedPressed"] = hoverBg;
            toggle.Resources["ToggleButtonBorderBrush"] = transparentBg;
            toggle.Resources["ToggleButtonBorderBrushPointerOver"] = transparentBg;
            toggle.Resources["ToggleButtonBorderBrushPressed"] = checkedBorder;
            toggle.Resources["ToggleButtonBorderBrushChecked"] = checkedBorder;
            toggle.Resources["ToggleButtonBorderBrushCheckedPointerOver"] = checkedBorder;
            toggle.Resources["ToggleButtonForeground"] = _tabActiveFgBrush;
            toggle.Resources["ToggleButtonForegroundPointerOver"] = _tabActiveFgBrush;
            toggle.Resources["ToggleButtonForegroundPressed"] = _tabActiveFgBrush;
            toggle.Resources["ToggleButtonForegroundChecked"] = checkedFg;
            toggle.Resources["ToggleButtonForegroundCheckedPointerOver"] = checkedFg;
            toggle.BorderThickness = new Thickness(1);
            toggle.ClearValue(Control.BorderBrushProperty);
        }
        ConfigureStaticToggle(SidebarToggleBtn);
        ConfigureStaticToggle(MirrorBtn);
        ConfigureStaticToggle(PinButton);
    }

    private void ApplyViewAndSidebarVisuals(bool animate = true, bool swapSidebarTabs = false, bool toInfoTab = false)
    {
        if (_tabActiveFgBrush is null) RefreshThemeBrushes();
        if (_isSidebarOpen && _isInfoTab && InfoMetadataRowsHost.Children.Count == 0) UpdateDetails();

        // 单图 / 网格切换：滑块胶囊横向移动，直接设定图标与文本前景，绕开 Button VSM 默认白色覆盖以防选区文字与浅色胶囊同色隐身
        var singleFg = !_isGridMode ? _segActiveFgBrush : _segInactiveFgBrush;
        var gridFg = _isGridMode ? _segActiveFgBrush : _segInactiveFgBrush;
        SingleModeIcon.Foreground = singleFg;
        SingleModeText.Foreground = singleFg;
        GridModeIcon.Foreground = gridFg;
        GridModeText.Foreground = gridFg;
        UpdateModeSegmentPill(animate && _visualPanelsInitialized);
        UpdateToolbarResponsiveLayout();

        if (!animate || !_visualPanelsInitialized)
        {
            SingleViewportGrid.Visibility = _isGridMode ? Visibility.Collapsed : Visibility.Visible;
            GridOverviewHost.Visibility = _isGridMode ? Visibility.Visible : Visibility.Collapsed;
        }

        // 启用侧边栏时隐藏底部快速预览入口；以底部覆盖抽屉 + 布局释放单步同步驱动，消除侧栏收起时的双跳与抽搐
        var showFilmstrip = _entries.Count > 1 && !_isGridMode && !_isSidebarOpen;
        SidebarIcon.IsOpen = _isSidebarOpen;
        if (!_visualPanelsInitialized)
        {
            FilmstripHost.Visibility = showFilmstrip ? Visibility.Visible : Visibility.Collapsed;
            ResetSidebarGridPlacement();
            InspectorSidebar.Visibility = _isSidebarOpen ? Visibility.Visible : Visibility.Collapsed;
            AnimateBottomHudElevation(showFilmstrip ? GetFilmstripClearanceHeight() : 0f, 0, MotionProfile.EnterCurve);
            SyncGalleryHeroStageClearance(animate: false);
        }
        else
        {
            _preferAnimatedFitUntilTick = Environment.TickCount64 + 480;

            var sidebarWasVisible = InspectorSidebar.Visibility == Visibility.Visible;
            if (sidebarWasVisible != _isSidebarOpen)
            {
                if (!_isSidebarOpen)
                {
                    // 收起侧栏：首帧先让出 Column 1 宽度并将侧栏改为右侧叠层淡滑离开，保证主视口与底部胶片带全宽零中途跳变
                    Grid.SetColumn(InspectorSidebar, 0);
                    Grid.SetColumnSpan(InspectorSidebar, 2);
                    InspectorSidebar.HorizontalAlignment = HorizontalAlignment.Right;
                }
                else
                {
                    ResetSidebarGridPlacement();
                }

                AnimatePanelSlide(InspectorSidebar, _isSidebarOpen, horizontal: true, offsetPx: 28f, ref _sidebarAnimGen,
                    afterHide: () =>
                    {
                        ResetSidebarGridPlacement();
                        if (!_disposed && _fit && !_isGridMode && _entries.Count <= 1) Fit(animate: true);
                    });
            }
            else if (_isSidebarOpen)
            {
                ResetSidebarGridPlacement();
            }

            if (_renderedFilmstripVisible != showFilmstrip)
            {
                _renderedFilmstripVisible = showFilmstrip;
                AnimateFilmstripDrawer(showFilmstrip);
            }
            else if (showFilmstrip)
            {
                ScrollFilmstripToCurrent();
            }
        }
        UpdateCollapsedMetaBadge(animate && _visualPanelsInitialized);
        Localized.SetToolTip(SidebarToggleBtn, _isSidebarOpen ? "收起侧栏" : "展开侧栏");

        GalleryTabText.Foreground = _isInfoTab ? _tabSecondaryFgBrush : _tabActiveFgBrush;
        InfoTabText.Foreground = _isInfoTab ? _tabActiveFgBrush : _tabSecondaryFgBrush;
        UpdateSidebarTabHoverAndIndicator(animate && _visualPanelsInitialized);
        if (swapSidebarTabs && animate && _visualPanelsInitialized)
        {
            var incoming = toInfoTab ? (FrameworkElement)SidebarInfoPanel : SidebarGalleryPanel;
            PanelTransitionHelper.SwapViewsDirectional(
                generation: ++_tabSwapGen,
                currentGeneration: () => _tabSwapGen,
                incoming: incoming,
                allViews: [SidebarGalleryPanel, SidebarInfoPanel],
                forward: toInfoTab,
                shiftX: 14f);
        }
        else
        {
            _tabSwapGen++;
            SidebarGalleryPanel.Visibility = _isInfoTab ? Visibility.Collapsed : Visibility.Visible;
            SidebarInfoPanel.Visibility = _isInfoTab ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SwapGalleryModeView(bool toGrid, bool animate)
    {
        if (_isGridMode == toGrid && _visualPanelsInitialized) return;
        _isGridMode = toGrid;
        var gen = ++_modeSwapGen;

        ApplyViewAndSidebarVisuals(animate: animate);

        if (!animate || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_visualPanelsInitialized)
        {
            SingleViewportGrid.Visibility = toGrid ? Visibility.Collapsed : Visibility.Visible;
            GridOverviewHost.Visibility = toGrid ? Visibility.Visible : Visibility.Collapsed;
            ResetElementViewTransform(SingleViewportGrid);
            ResetElementViewTransform(GridOverviewHost);
            return;
        }

        var outgoing = toGrid ? (FrameworkElement)SingleViewportGrid : GridOverviewHost;
        var incoming = toGrid ? (FrameworkElement)GridOverviewHost : SingleViewportGrid;
        var outScale = toGrid ? 0.97f : 1.03f;
        var inScale = toGrid ? 1.03f : 0.97f;
        var enterDur = Motion.QualityLevel == MotionQualityLevel.Light ? 170 : 240;
        var exitDur = Motion.QualityLevel == MotionQualityLevel.Light ? 110 : 150;

        try
        {
            incoming.Visibility = Visibility.Visible;
            var ov = ElementCompositionPreview.GetElementVisual(outgoing);
            var iv = ElementCompositionPreview.GetElementVisual(incoming);
            ov.CenterPoint = new Vector3((float)(Math.Max(1.0, outgoing.ActualWidth) * 0.5), (float)(Math.Max(1.0, outgoing.ActualHeight) * 0.5), 0f);
            iv.CenterPoint = new Vector3((float)(Math.Max(1.0, incoming.ActualWidth) * 0.5), (float)(Math.Max(1.0, incoming.ActualHeight) * 0.5), 0f);

            iv.StopAnimation("Opacity");
            iv.StopAnimation("Scale");
            iv.Opacity = 0f;
            iv.Scale = new Vector3(inScale, inScale, 1f);

            var compositor = iv.Compositor;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            using var enterEase = Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve);
            using var exitEase = Motion.CreateBezierEase(compositor, MotionProfile.FadeOutCurve);

            using var outOp = compositor.CreateScalarKeyFrameAnimation();
            outOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            outOp.InsertKeyFrame(1f, 0f, exitEase);
            outOp.Duration = TimeSpan.FromMilliseconds(exitDur);
            outOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            ov.StartAnimation("Opacity", outOp);

            using var outSc = compositor.CreateVector3KeyFrameAnimation();
            outSc.InsertExpressionKeyFrame(0f, "this.StartingValue");
            outSc.InsertKeyFrame(1f, new Vector3(outScale, outScale, 1f), exitEase);
            outSc.Duration = TimeSpan.FromMilliseconds(exitDur);
            outSc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            ov.StartAnimation("Scale", outSc);

            using var inOp = compositor.CreateScalarKeyFrameAnimation();
            inOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            inOp.InsertKeyFrame(1f, 1f, enterEase);
            inOp.Duration = TimeSpan.FromMilliseconds(enterDur);
            inOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            iv.StartAnimation("Opacity", inOp);

            using var inSc = compositor.CreateVector3KeyFrameAnimation();
            inSc.InsertExpressionKeyFrame(0f, "this.StartingValue");
            inSc.InsertKeyFrame(1f, Vector3.One, enterEase);
            inSc.Duration = TimeSpan.FromMilliseconds(enterDur);
            inSc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            iv.StartAnimation("Scale", inSc);

            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (_disposed || _modeSwapGen != gen) return;
                outgoing.Visibility = Visibility.Collapsed;
                ResetElementViewTransform(outgoing);
                ResetElementViewTransform(incoming);
            };
            batch.End();
        }
        catch
        {
            outgoing.Visibility = Visibility.Collapsed;
            incoming.Visibility = Visibility.Visible;
            ResetElementViewTransform(outgoing);
            ResetElementViewTransform(incoming);
        }
    }

    private static void ResetElementViewTransform(FrameworkElement el)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(el, true);
            var v = ElementCompositionPreview.GetElementVisual(el);
            v.StopAnimation("Opacity");
            v.StopAnimation("Scale");
            v.StopAnimation("Translation");
            v.Opacity = 1f;
            v.Scale = Vector3.One;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }
    }

    private void UpdateToolbarResponsiveLayout()
    {
        var single = !_isGridMode;
        MiddleToolsContainer.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        var inlineExtras = single && !_narrowToolbar;
        RotateBtn.Visibility = inlineExtras ? Visibility.Visible : Visibility.Collapsed;
        MirrorBtn.Visibility = inlineExtras ? Visibility.Visible : Visibility.Collapsed;
        BgModeBtn.Visibility = inlineExtras ? Visibility.Visible : Visibility.Collapsed;

        var overflowVisible = single && _narrowToolbar ? Visibility.Visible : Visibility.Collapsed;
        MenuOverflowSeparator.Visibility = overflowVisible;
        MenuRotateRight.Visibility = overflowVisible;
        MenuToggleMirror.Visibility = overflowVisible;
        MenuCycleBgMode.Visibility = overflowVisible;
        MenuResetTransform.IsEnabled = single;
    }

    private void UpdateCollapsedMetaBadge(bool animate)
    {
        var show = !_isGridMode && !_isSidebarOpen && !_transitionClosing && _currentImgWidth > 0 && _bytes is not null;
        if (show) CollapsedMetaText.Text = SidebarSummaryText.Text;
        if (_collapsedMetaShown == show) return;
        _collapsedMetaShown = show;
        if (!animate)
        {
            CollapsedMetaBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        Motion.SetVisible(CollapsedMetaBadge, show, 160, y: 6f);
    }

    private void UpdateModeSegmentPill(bool animate)
    {
        try
        {
            var activeBtn = _isGridMode ? GridModeBtn : SingleModeBtn;
            var w = activeBtn.ActualWidth;
            if (w <= 2 || !ModeSegmentButtons.IsLoaded) return;
            var targetX = (float)activeBtn.TransformToVisual(ModeSegmentButtons).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var prevW = double.IsNaN(ModeSegmentPill.Width) || ModeSegmentPill.Width <= 1 ? w : ModeSegmentPill.Width;
            ModeSegmentPill.Width = w;
            ElementCompositionPreview.SetIsTranslationEnabled(ModeSegmentPill, true);
            var pv = ElementCompositionPreview.GetElementVisual(ModeSegmentPill);
            pv.CenterPoint = new Vector3((float)(w * 0.5), (float)(ModeSegmentPill.ActualHeight * 0.5), 0f);
            if (!animate || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                pv.StopAnimation("Translation");
                pv.StopAnimation("Scale");
                pv.Properties.InsertVector3("Translation", new Vector3(targetX, 0f, 0f));
                pv.Scale = Vector3.One;
                return;
            }
            var dur = Motion.ScaledDuration(220);
            CompositionVectorHelper.AnimateVector3(pv, "Translation", new Vector3(targetX, 0f, 0f), dur, MotionProfile.EnterCurve);
            if (Math.Abs(prevW - w) > 1.5)
            {
                pv.Scale = new Vector3((float)(prevW / w), 1f, 1f);
                CompositionVectorHelper.AnimateVector3(pv, "Scale", Vector3.One, dur, MotionProfile.EnterCurve);
            }
        }
        catch { }
    }

    private void UpdateSidebarTabHoverAndIndicator(bool animate)
    {
        try
        {
            var canAnim = animate && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && SidebarTabHeaderGrid.IsLoaded;

            void ApplyTabState(Border hoverBg, TextBlock label, bool hovered)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(label, true);
                var bgVis = ElementCompositionPreview.GetElementVisual(hoverBg);
                var lv = ElementCompositionPreview.GetElementVisual(label);
                lv.CenterPoint = new Vector3((float)(label.ActualWidth * 0.5), (float)(label.ActualHeight * 0.5), 0f);
                var targetBgOp = hovered ? 1f : 0f;
                var targetShift = hovered ? new Vector3(0f, -1.5f, 0f) : Vector3.Zero;
                var targetScale = hovered ? new Vector3(1.035f, 1.035f, 1f) : Vector3.One;
                if (!canAnim)
                {
                    bgVis.StopAnimation("Opacity"); bgVis.Opacity = targetBgOp;
                    lv.StopAnimation("Translation"); lv.Properties.InsertVector3("Translation", targetShift);
                    lv.StopAnimation("Scale"); lv.Scale = targetScale;
                    return;
                }
                CompositionVectorHelper.AnimateScalar(bgVis, "Opacity", targetBgOp, hovered ? 115 : 145, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(lv, "Translation", targetShift, 145, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(lv, "Scale", targetScale, 145, MotionProfile.EnterCurve);
            }

            ApplyTabState(GalleryTabHoverBg, GalleryTabText, _hoveredGalleryTab);
            ApplyTabState(InfoTabHoverBg, InfoTabText, _hoveredInfoTab);

            var totalW = SidebarTabHeaderGrid.ActualWidth;
            if (totalW < 32) return;
            var colW = totalW * 0.5;
            var indW = Math.Max(16.0, colW - 32.0);
            SidebarTabIndicator.Width = indW;

            var targetX = (float)(_isInfoTab ? colW : 0.0);
            // 当指针悬停在未选中页签上时，底部指示条轻微向悬停页签方向探头预备（anticipation）
            var leanPx = 0f;
            var stretchScale = 1f;
            if (_hoveredInfoTab && !_isInfoTab) { leanPx = 12f; stretchScale = 1.08f; }
            else if (_hoveredGalleryTab && _isInfoTab) { leanPx = -12f; stretchScale = 1.08f; }

            ElementCompositionPreview.SetIsTranslationEnabled(SidebarTabIndicator, true);
            var iv = ElementCompositionPreview.GetElementVisual(SidebarTabIndicator);
            iv.CenterPoint = new Vector3((float)(indW * 0.5), 1.25f, 0f);
            var pos = new Vector3(targetX + leanPx, 0f, 0f);
            var sc = new Vector3(stretchScale, 1f, 1f);
            if (!canAnim)
            {
                iv.StopAnimation("Translation"); iv.Properties.InsertVector3("Translation", pos);
                iv.StopAnimation("Scale"); iv.Scale = sc;
                return;
            }
            var indDur = Motion.ScaledDuration(220);
            CompositionVectorHelper.AnimateVector3(iv, "Translation", pos, indDur, MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateVector3(iv, "Scale", sc, Math.Max(140, indDur - 25), MotionProfile.EnterCurve);
        }
        catch { }
    }

    private void ResetSidebarGridPlacement()
    {
        try
        {
            Grid.SetColumn(InspectorSidebar, 1);
            Grid.SetColumnSpan(InspectorSidebar, 1);
            InspectorSidebar.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        catch { }
    }

    private void AnimateBottomHudElevation(float clearanceY, int durationMs, MotionBezier curve)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(BottomHudLayer, true);
            var bv = ElementCompositionPreview.GetElementVisual(BottomHudLayer);
            var target = new Vector3(0f, -clearanceY, 0f);
            if (durationMs <= 0 || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_visualPanelsInitialized)
            {
                bv.SafeStopAnimation("Translation");
                bv.Properties.InsertVector3("Translation", target);
                return;
            }
            CompositionVectorHelper.AnimateVector3(bv, "Translation", target, durationMs, curve);
        }
        catch { }
    }

    private void EnsureBottomDrawerClip()
    {
        try
        {
            var sv = ElementCompositionPreview.GetElementVisual(SingleViewportGrid);
            sv.Clip ??= sv.Compositor.CreateInsetClip();
        }
        catch { }
    }

    private void UpdateFilmstripActiveIndicator(FrameworkElement itemEl, bool animate)
    {
        if (FilmstripActiveIndicator is null) return;
        try
        {
            var pt = itemEl.TransformToVisual(FilmstripRepeater).TransformPoint(new Windows.Foundation.Point(0, 0));
            var iv = ElementCompositionPreview.GetElementVisual(FilmstripActiveIndicator);
            var targetOffset = new Vector3((float)pt.X, (float)pt.Y, 0f);
            if (!animate || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || iv.Opacity < 0.05f)
            {
                iv.StopAnimation("Offset");
                iv.Offset = targetOffset;
                iv.Opacity = 1f;
                return;
            }
            CompositionVectorHelper.AnimateVector3(
                iv,
                "Offset",
                targetOffset,
                Motion.ScaledDuration(MotionProfile.GalleryFilmstripIndicatorDuration),
                MotionProfile.EnterCurve);
            iv.Opacity = 1f;
        }
        catch { }
    }

    private EventHandler<object>? _filmstripLayoutHandler;

    private void AnimateFilmstripDrawer(bool show)
    {
        var gen = ++_filmstripAnimGen;
        if (_filmstripLayoutHandler is not null)
        {
            FilmstripHost.LayoutUpdated -= _filmstripLayoutHandler;
            _filmstripLayoutHandler = null;
        }
        ElementCompositionPreview.SetIsTranslationEnabled(FilmstripHost, true);
        var pv = ElementCompositionPreview.GetElementVisual(FilmstripHost);

        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_visualPanelsInitialized)
        {
            pv.SafeStopAnimation("Opacity");
            pv.SafeStopAnimation("Translation");
            pv.Properties.InsertVector3("Translation", Vector3.Zero);
            pv.Opacity = 1f;
            FilmstripHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            AnimateBottomHudElevation(show ? GetFilmstripClearanceHeight() : 0f, 0, MotionProfile.EnterCurve);
            SyncGalleryHeroStageClearance(animate: false);
            if (show) ScrollFilmstripToCurrent(instant: true);
            return;
        }

        EnsureBottomDrawerClip();
        var c = pv.Compositor;

        if (show)
        {
            var enterDur = Motion.ScaledDuration(MotionProfile.GalleryFilmstripEnterDuration);
            var wasHidden = FilmstripHost.Visibility != Visibility.Visible;
            if (!wasHidden)
            {
                var h = GetFilmstripClearanceHeight();
                CompositionVectorHelper.AnimateVector3(pv, "Translation", Vector3.Zero, enterDur, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateScalar(pv, "Opacity", 1f, Math.Max(90, (int)(enterDur * 0.68f)), MotionProfile.EnterCurve);
                AnimateBottomHudElevation(h, enterDur, MotionProfile.EnterCurve);
                ScrollFilmstripToCurrent(instant: true);
                if (_fit && !_isGridMode) Fit(animate: true);
                return;
            }

            pv.SafeStopAnimation("Opacity");
            pv.SafeStopAnimation("Translation");
            pv.Opacity = 0f;
            var cachedH = GetFilmstripClearanceHeight();
            pv.Properties.InsertVector3("Translation", new Vector3(0f, cachedH, 0f));
            FilmstripHost.Visibility = Visibility.Visible;

            // 避免同步 UpdateLayout 阻塞：先用缓存高度启动升起，待首轮布局完成后异步校正滚动位置。
            void BeginRise()
            {
                if (_disposed || gen != _filmstripAnimGen || _isSidebarOpen || _isGridMode) return;
                try
                {
                    var h = GetFilmstripClearanceHeight();
                    pv.SafeStopAnimation("Opacity");
                    pv.SafeStopAnimation("Translation");
                    pv.Properties.InsertVector3("Translation", new Vector3(0f, h, 0f));
                    pv.Opacity = 0f;
                    CompositionVectorHelper.AnimateVector3(pv, "Translation", Vector3.Zero, enterDur, MotionProfile.EnterCurve);
                    CompositionVectorHelper.AnimateScalar(pv, "Opacity", 1f, Math.Max(90, (int)(enterDur * 0.72f)), MotionProfile.EnterCurve);
                    AnimateBottomHudElevation(h, enterDur, MotionProfile.EnterCurve);
                    if (_fit && !_isGridMode) Fit(animate: true);
                }
                catch { }
            }

            _filmstripLayoutHandler = (_, _) =>
            {
                if (_filmstripLayoutHandler is not null)
                {
                    FilmstripHost.LayoutUpdated -= _filmstripLayoutHandler;
                    _filmstripLayoutHandler = null;
                }
                if (_disposed || gen != _filmstripAnimGen) return;
                ScrollFilmstripToCurrentImmediate(disableAnimation: true);
            };
            FilmstripHost.LayoutUpdated += _filmstripLayoutHandler;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, BeginRise);
            return;
        }

        if (FilmstripHost.Visibility != Visibility.Visible)
        {
            AnimateBottomHudElevation(0f, Motion.ScaledDuration(150), MotionProfile.PageHandoverExitCurve);
            SyncGalleryHeroStageClearance(animate: true);
            return;
        }

        var exitH = GetFilmstripClearanceHeight();
        var exitDur = Motion.ScaledDuration(MotionProfile.GalleryFilmstripExitDuration);
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        using (var op = c.CreateScalarKeyFrameAnimation())
        using (var ease = Motion.CreateBezierEase(c, MotionProfile.FadeOutCurve))
        {
            op.InsertExpressionKeyFrame(0f, "this.StartingValue");
            op.InsertKeyFrame(1f, 0f, ease);
            op.Duration = TimeSpan.FromMilliseconds(Math.Max(85, (int)(exitDur * 0.75f)));
            op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Opacity", op);
        }
        using (var tr = c.CreateVector3KeyFrameAnimation())
        using (var ease = Motion.CreateBezierEase(c, MotionProfile.PageHandoverExitCurve))
        {
            tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
            tr.InsertKeyFrame(1f, new Vector3(0f, exitH, 0f), ease);
            tr.Duration = TimeSpan.FromMilliseconds(exitDur);
            tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Translation", tr);
        }
        AnimateBottomHudElevation(0f, exitDur, MotionProfile.PageHandoverExitCurve);
        if (_fit && !_isGridMode) Fit(animate: true);

        var captureGen = gen;
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (_disposed || captureGen != _filmstripAnimGen) return;
            FilmstripHost.Visibility = Visibility.Collapsed;
            pv.Properties.InsertVector3("Translation", Vector3.Zero);
            pv.Opacity = 1f;
        };
        batch.End();
    }

    private void AnimatePanelSlide(
        FrameworkElement panel,
        bool show,
        bool horizontal,
        float offsetPx,
        ref int genField,
        Action? afterHide)
    {
        var gen = ++genField;
        ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
        var pv = ElementCompositionPreview.GetElementVisual(panel);
        var hiddenVec = horizontal ? new Vector3(offsetPx, 0f, 0f) : new Vector3(0f, offsetPx, 0f);

        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_visualPanelsInitialized)
        {
            pv.SafeStopAnimation("Opacity");
            pv.SafeStopAnimation("Translation");
            pv.Properties.InsertVector3("Translation", Vector3.Zero);
            pv.Opacity = 1f;
            panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) afterHide?.Invoke();
            return;
        }

        var c = pv.Compositor;
        if (show)
        {
            var wasHidden = panel.Visibility != Visibility.Visible;
            panel.Visibility = Visibility.Visible;
            if (wasHidden)
            {
                pv.SafeStopAnimation("Opacity");
                pv.SafeStopAnimation("Translation");
                pv.Opacity = 0f;
                pv.Properties.InsertVector3("Translation", hiddenVec);
            }
            var dur = Motion.QualityLevel == MotionQualityLevel.Light ? 130 : 185;
            CompositionVectorHelper.AnimateScalar(pv, "Opacity", 1f, dur, MotionProfile.PageHandoverEnterCurve);
            CompositionVectorHelper.AnimateVector3(pv, "Translation", Vector3.Zero, dur, MotionProfile.PageHandoverEnterCurve);
            return;
        }

        if (panel.Visibility != Visibility.Visible) return;
        var exitDur = Motion.QualityLevel == MotionQualityLevel.Light ? 100 : 145;
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        using (var op = c.CreateScalarKeyFrameAnimation())
        using (var ease = Motion.CreateBezierEase(c, MotionProfile.PageHandoverExitCurve))
        {
            op.InsertExpressionKeyFrame(0f, "this.StartingValue");
            op.InsertKeyFrame(1f, 0f, ease);
            op.Duration = TimeSpan.FromMilliseconds(exitDur);
            op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Opacity", op);
        }
        using (var tr = c.CreateVector3KeyFrameAnimation())
        using (var ease = Motion.CreateBezierEase(c, MotionProfile.PageHandoverExitCurve))
        {
            tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
            tr.InsertKeyFrame(1f, hiddenVec, ease);
            tr.Duration = TimeSpan.FromMilliseconds(exitDur);
            tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Translation", tr);
        }
        var captureGen = gen;
        var getGen = horizontal ? (Func<int>)(() => _sidebarAnimGen) : (() => _filmstripAnimGen);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (_disposed || captureGen != getGen()) return;
            panel.Visibility = Visibility.Collapsed;
            pv.Properties.InsertVector3("Translation", Vector3.Zero);
            pv.Opacity = 1f;
            afterHide?.Invoke();
        };
        batch.End();
    }

    private long _lastRotateStartTs;
    private int _lastRotateDurationMs;
    private float _lastRotateStartDeg;

    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        if (_isGridMode) return;
        StopPanInertia();
        var preFit = _lastFitZoomFactor;
        _rotationDegrees = (_rotationDegrees + 90) % 360;
        ApplyImageTransformGeometry();
        if (_fit) Fit(animate: false, showHud: false);
        var postFit = _lastFitZoomFactor;

        if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && Picture.IsLoaded &&
            Picture.Width > 0 && Picture.Height > 0)
        {
            try
            {
                var elapsedMs = _lastRotateStartTs > 0
                    ? System.Diagnostics.Stopwatch.GetElapsedTime(_lastRotateStartTs).TotalMilliseconds
                    : double.MaxValue;
                var startDeg = MotionProfile.AccumulateInterruptibleRotationDeg(
                    elapsedMs,
                    _lastRotateDurationMs,
                    _lastRotateStartDeg,
                    stepDeg: -90f,
                    curve: MotionProfile.EnterCurve);
                var dur = Motion.ScaledDuration(MotionProfile.GalleryRotateDuration);
                _lastRotateStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
                _lastRotateDurationMs = dur;
                _lastRotateStartDeg = startDeg;

                var pv = ElementCompositionPreview.GetElementVisual(Picture);
                pv.CenterPoint = new Vector3((float)(Picture.Width * 0.5), (float)(Picture.Height * 0.5), 0f);
                pv.StopAnimation("RotationAngleInDegrees");
                pv.RotationAngleInDegrees = startDeg;
                CompositionVectorHelper.AnimateScalar(pv, "RotationAngleInDegrees", 0f, dur, MotionProfile.EnterCurve);
                if (_fit && postFit > 0 && preFit > 0 && Math.Abs(preFit - postFit) > 0.01f)
                {
                    var ratio = Math.Clamp(preFit / postFit, 0.35f, 2.5f);
                    pv.StopAnimation("Scale");
                    pv.Scale = new Vector3(ratio, ratio, 1f);
                    CompositionVectorHelper.AnimateVector3(pv, "Scale", Vector3.One, dur, MotionProfile.EnterCurve);
                }
            }
            catch { }
        }
    }

    private void Mirror_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressMirrorEvent || _isGridMode) return;
        ApplyMirrorWithFlip(MirrorBtn.IsChecked == true);
    }

    private void MenuMirror_Click(object sender, RoutedEventArgs e)
    {
        if (_isGridMode) return;
        var next = MenuToggleMirror.IsChecked;
        _suppressMirrorEvent = true;
        MirrorBtn.IsChecked = next;
        _suppressMirrorEvent = false;
        ApplyMirrorWithFlip(next);
    }

    private void ApplyMirrorWithFlip(bool mirrored)
    {
        if (_mirrored == mirrored) return;
        _mirrored = mirrored;
        MenuToggleMirror.IsChecked = mirrored;
        ApplyImageTransformGeometry();
        if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && Picture.IsLoaded &&
            Picture.Width > 0 && Picture.Height > 0)
        {
            try
            {
                var pv = ElementCompositionPreview.GetElementVisual(Picture);
                pv.CenterPoint = new Vector3((float)(Picture.Width * 0.5), (float)(Picture.Height * 0.5), 0f);
                pv.StopAnimation("Scale");
                pv.Scale = new Vector3(-1f, 1f, 1f);
                CompositionVectorHelper.AnimateVector3(pv, "Scale", Vector3.One, Motion.ScaledDuration(220), MotionProfile.EnterCurve);
            }
            catch { }
        }
    }

    private void BgMode_Click(object sender, RoutedEventArgs e)
    {
        var prevColor = ComputeBackdropBaseColor(_backdropMode);
        _backdropMode = (GalleryCanvasBackdropMode)(((int)_backdropMode + 1) % 4);
        UpdateBgModeTooltip();

        var canFade = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && Checkerboard.IsLoaded;
        if (canFade)
        {
            var fadeGen = ++_backdropFadeGen;
            CheckerboardFadeOverlay.Background = new SolidColorBrush(prevColor);
            CheckerboardFadeOverlay.Visibility = Visibility.Visible;
            try
            {
                var fv = ElementCompositionPreview.GetElementVisual(CheckerboardFadeOverlay);
                fv.StopAnimation("Opacity");
                fv.Opacity = 1f;
                Checkerboard.Invalidate();

                var compositor = fv.Compositor;
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                using var ease = Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve);
                using var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, 1f);
                fade.InsertKeyFrame(1f, 0f, ease);
                fade.Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(180));
                fade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                fv.StartAnimation("Opacity", fade);
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (_disposed || _backdropFadeGen != fadeGen) return;
                    CheckerboardFadeOverlay.Visibility = Visibility.Collapsed;
                };
                batch.End();
            }
            catch
            {
                CheckerboardFadeOverlay.Visibility = Visibility.Collapsed;
                Checkerboard.Invalidate();
            }
        }
        else
        {
            CheckerboardFadeOverlay.Visibility = Visibility.Collapsed;
            Checkerboard.Invalidate();
        }

        ShowBottomHud(_services.Loc.T(GetBackdropLabelKey(_backdropMode)), 1.1);
    }

    private void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        StopPanInertia();
        var prevRot = _rotationDegrees;
        var prevMirror = _mirrored;
        _rotationDegrees = 0;
        _mirrored = false;
        _suppressMirrorEvent = true;
        MirrorBtn.IsChecked = false;
        MenuToggleMirror.IsChecked = false;
        _suppressMirrorEvent = false;
        ApplyImageTransformGeometry();
        _fit = true;
        Fit(animate: true, showHud: true);

        if ((prevRot != 0 || prevMirror) && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off &&
            Picture.IsLoaded && Picture.Width > 0 && Picture.Height > 0)
        {
            try
            {
                var pv = ElementCompositionPreview.GetElementVisual(Picture);
                pv.CenterPoint = new Vector3((float)(Picture.Width * 0.5), (float)(Picture.Height * 0.5), 0f);
                var dur = Motion.ScaledDuration(260);
                if (prevRot != 0)
                {
                    var unwind = prevRot == 270 ? -90f : prevRot;
                    pv.StopAnimation("RotationAngleInDegrees");
                    pv.RotationAngleInDegrees = unwind;
                    CompositionVectorHelper.AnimateScalar(pv, "RotationAngleInDegrees", 0f, dur, MotionProfile.EnterCurve);
                }
                if (prevMirror)
                {
                    pv.StopAnimation("Scale");
                    pv.Scale = new Vector3(-1f, 1f, 1f);
                    CompositionVectorHelper.AnimateVector3(pv, "Scale", Vector3.One, dur, MotionProfile.EnterCurve);
                }
            }
            catch { }
        }
    }

    private string GetBackdropLabelKey(GalleryCanvasBackdropMode mode) => mode switch
    {
        GalleryCanvasBackdropMode.AutoCheckerboard => "切换画布背景（自动棋盘格）",
        GalleryCanvasBackdropMode.ForceCheckerboard => "切换画布背景（棋盘格）",
        GalleryCanvasBackdropMode.DarkRoom => "切换画布背景（深色暗房）",
        _ => "切换画布背景（浅色画布）"
    };

    private void UpdateBgModeTooltip()
    {
        var label = GetBackdropLabelKey(_backdropMode);
        Localized.SetToolTip(BgModeBtn, label);
        MenuCycleBgMode.Text = _services.Loc.T(label);
    }

    private void ShowBottomHud(string text, double seconds, bool monospace = false)
    {
        if (_disposed || _transitionClosing || string.IsNullOrWhiteSpace(text)) return;
        var gen = ++_hudToastGen;
        BottomHudText.Text = text;
        BottomHudText.FontFamily = monospace ? new FontFamily("Consolas") : FontFamily;

        if (_hudToastTimer is null)
        {
            _hudToastTimer = DispatcherQueue.CreateTimer();
            _hudToastTimer.IsRepeating = false;
            _hudToastTimer.Tick += (_, _) =>
            {
                _hudToastTimer?.Stop();
                if (_disposed || _transitionClosing) return;
                var hideGen = _hudToastGen;
                if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
                {
                    BottomHudToast.Visibility = Visibility.Collapsed;
                    return;
                }
                try
                {
                    var tv = ElementCompositionPreview.GetElementVisual(BottomHudToast);
                    var exitMs = Motion.ScaledDuration(MotionProfile.GalleryHudExitDuration);
                    var batch = tv.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    CompositionVectorHelper.AnimateScalar(tv, "Opacity", 0f, exitMs, MotionProfile.FadeOutCurve);
                    CompositionVectorHelper.AnimateVector3(tv, "Translation", new Vector3(0f, 6f, 0f), exitMs, MotionProfile.FadeOutCurve);
                    batch.Completed += (_, _) =>
                    {
                        batch.Dispose();
                        if (!_disposed && hideGen == _hudToastGen)
                        {
                            BottomHudToast.Visibility = Visibility.Collapsed;
                        }
                    };
                    batch.End();
                }
                catch { BottomHudToast.Visibility = Visibility.Collapsed; }
            };
        }

        _hudToastTimer.Stop();
        _hudToastTimer.Interval = TimeSpan.FromSeconds(seconds);

        var wasHidden = BottomHudToast.Visibility != Visibility.Visible;
        BottomHudToast.Visibility = Visibility.Visible;
        if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(BottomHudToast, true);
                var tv = ElementCompositionPreview.GetElementVisual(BottomHudToast);
                if (wasHidden)
                {
                    tv.StopAnimation("Opacity");
                    tv.StopAnimation("Translation");
                    tv.Opacity = 0f;
                    tv.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));
                    CompositionVectorHelper.AnimateScalar(tv, "Opacity", 1f, Motion.ScaledDuration(140), MotionProfile.EnterCurve);
                    CompositionVectorHelper.AnimateVector3(tv, "Translation", Vector3.Zero, Motion.ScaledDuration(160), MotionProfile.EnterCurve);
                }
                else
                {
                    // 持续更新（如连续缩放）时保持常亮，不再反复重启入场动画。
                    tv.StopAnimation("Opacity");
                    tv.StopAnimation("Translation");
                    tv.Opacity = 1f;
                    tv.Properties.InsertVector3("Translation", Vector3.Zero);
                }
            }
            catch { }
        }
        else
        {
            try
            {
                var tv = ElementCompositionPreview.GetElementVisual(BottomHudToast);
                tv.StopAnimation("Opacity");
                tv.StopAnimation("Translation");
                tv.Opacity = 1f;
                tv.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }
        }

        _hudToastTimer.Start();
    }

    private void ZoomPresetFit_Click(object sender, RoutedEventArgs e)
    {
        _fit = true;
        Fit(animate: true, showHud: true);
    }

    private void ZoomPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string raw } &&
            float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var factor))
        {
            Zoom(factor, fit: false, anchorInScroller: null, animate: true, showHud: true);
        }
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomOutOrIn(false);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomOutOrIn(true);
    private void Fit_Click(object sender, RoutedEventArgs e) { _fit = true; Fit(animate: true, showHud: true); }
    private void Actual_Click(object sender, RoutedEventArgs e) => Zoom(1f, fit: false, anchorInScroller: null, animate: true, showHud: true);
    private void Pin_Changed(object sender, RoutedEventArgs e)
    {
        var pinned = PinButton.IsChecked == true;
        PinIcon.IsPinned = pinned;
        NativeShellHelper.SetAlwaysOnTop(_owner, pinned);
    }
    private void Close_Click(object sender, RoutedEventArgs e) => _close();
    private void Popout_Click(object sender, RoutedEventArgs e)
    {
        var window = new NativeImageViewerWindow(_services, _title, _entries, _index);
        _transitionClosing = true;
        _services.DetachPlayback(this);
        Dispose();
        window.Activate();
    }

    private void External_Click(object sender, RoutedEventArgs e)
    {
        var path = _entries[_index].LocalFilePath;
        if (File.Exists(path)) NativeShellHelper.OpenWithShell(path);
    }

    private async void Locate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var item = _entries[_index];
            if (!string.IsNullOrEmpty(item.TaskId)) await _services.ApiClient.OpenTaskFileAsync(item.TaskId);
            else
            {
                var path = string.IsNullOrEmpty(item.LocalFilePath) ? item.ZipArchivePath : item.LocalFilePath;
                if (File.Exists(path)) NativeShellHelper.OpenWithShell(Path.GetDirectoryName(path)!);
            }
        }
        catch (Exception ex) { AppServices.WriteCrashLog("Gallery.Locate", ex); }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        MenuSaveOriginal.IsEnabled = false;
        try
        {
            var item = _entries[_index];
            if (item.AllowDownloadSingle)
            {
                await _services.ApiClient.SubmitDownloadTasksAsync([new CreateTaskItem
                {
                    Url = item.PostUrl,
                    Title = item.Title,
                    Author = item.Author,
                    DownloadType = "IMAGE",
                    ImagePlatform = item.Platform,
                    SelectedImageIds = [item.ImageResourceId],
                    MediaId = item.ContentId
                }]);
            }
            else
            {
                var owner = _owner ?? _services.Dialogs.OwnerWindow;
                if (owner is null) return;
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedFileName = Path.GetFileName(string.IsNullOrEmpty(item.LocalFilePath) ? item.ZipEntryName : item.LocalFilePath)
                };
                picker.FileTypeChoices.Add(_services.Loc.T("图片"), [Path.GetExtension(picker.SuggestedFileName) is { Length: > 0 } ext ? ext : ".png"]);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                var destination = await picker.PickSaveFileAsync();
                if (destination is null) return;
                if (File.Exists(item.LocalFilePath)) File.Copy(item.LocalFilePath, destination.Path, true);
                else if (File.Exists(item.ZipArchivePath))
                {
                    lock (_zipLock)
                    {
                        using var zip = ZipFile.OpenRead(item.ZipArchivePath);
                        zip.GetEntry(item.ZipEntryName)?.ExtractToFile(destination.Path, true);
                    }
                }
                else if (_bytes is { Length: > 0 } raw)
                {
                    await File.WriteAllBytesAsync(destination.Path, raw);
                }
            }
        }
        catch (Exception ex)
        {
            _services.MainVm.Notify(ex.Message, InfoBarSeverity.Error);
            AppServices.WriteCrashLog("Gallery.Save", ex);
        }
        finally
        {
            if (!_disposed)
            {
                SaveButton.IsEnabled = true;
                MenuSaveOriginal.IsEnabled = true;
            }
        }
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_entries.Count < 2 || _dragStart is not null || _isGridMode) return;
        var x = e.GetCurrentPoint(CanvasRoot).Position.X;
        var showLeft = x < 72;
        var showRight = x > CanvasRoot.ActualWidth - 72;
        if (showLeft != _edgeLeftShown) SetEdgeNavButtonVisible(LeftEdge, showLeft, -10f, ref _edgeLeftShown);
        if (showRight != _edgeRightShown) SetEdgeNavButtonVisible(RightEdge, showRight, 10f, ref _edgeRightShown);
    }

    private void Canvas_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_edgeLeftShown) SetEdgeNavButtonVisible(LeftEdge, false, -10f, ref _edgeLeftShown);
        if (_edgeRightShown) SetEdgeNavButtonVisible(RightEdge, false, 10f, ref _edgeRightShown);
    }

    private void SetEdgeNavButtonVisible(Button btn, bool show, float hiddenOffsetX, ref bool stateFlag)
    {
        stateFlag = show;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || (!btn.IsLoaded && !show))
        {
            btn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(btn, true);
            var v = ElementCompositionPreview.GetElementVisual(btn);
            if (show)
            {
                var wasHidden = btn.Visibility != Visibility.Visible;
                btn.Visibility = Visibility.Visible;
                if (wasHidden)
                {
                    v.StopAnimation("Opacity");
                    v.StopAnimation("Translation");
                    v.Opacity = 0f;
                    v.Properties.InsertVector3("Translation", new Vector3(hiddenOffsetX, 0f, 0f));
                }
                CompositionVectorHelper.AnimateScalar(v, "Opacity", 1f, 180, MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(v, "Translation", Vector3.Zero, 180, MotionProfile.EnterCurve);
            }
            else if (btn.Visibility == Visibility.Visible)
            {
                var compositor = v.Compositor;
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                CompositionVectorHelper.AnimateScalar(v, "Opacity", 0f, 140, MotionProfile.FadeOutCurve);
                CompositionVectorHelper.AnimateVector3(v, "Translation", new Vector3(hiddenOffsetX, 0f, 0f), 140, MotionProfile.FadeOutCurve);
                var capturedShow = ReferenceEquals(btn, LeftEdge) ? (Func<bool>)(() => _edgeLeftShown) : (() => _edgeRightShown);
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (!_disposed && !capturedShow())
                    {
                        btn.Visibility = Visibility.Collapsed;
                        v.Properties.InsertVector3("Translation", Vector3.Zero);
                    }
                };
                batch.End();
            }
        }
        catch { btn.Visibility = show ? Visibility.Visible : Visibility.Collapsed; }
    }

    private void PictureStage_PointerEntered(object sender, PointerRoutedEventArgs e) => UpdateStageCursor();

    private void PictureStage_PointerExited(object sender, PointerRoutedEventArgs e) => UpdateStageCursor();

    private void UpdateStageCursor()
    {
        if (_disposed || PictureStage is null) return;
        var canPan = !_isGridMode && (Scroller.ScrollableWidth > 1 || Scroller.ScrollableHeight > 1);
        var shape = _dragStart is not null
            ? InputSystemCursorShape.SizeAll
            : (canPan ? InputSystemCursorShape.Hand : InputSystemCursorShape.Arrow);
        PictureStage.SetCursorShape(shape);
    }

    private void Picture_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(PictureStage).Properties.IsLeftButtonPressed ||
            (Scroller.ScrollableWidth <= 0 && Scroller.ScrollableHeight <= 0)) return;
        _inertiaActive = false;
        _panDirty = false;
        if (!PictureStage.CapturePointer(e.Pointer)) return;
        e.Handled = true;
        var pos = e.GetCurrentPoint(CanvasRoot).Position;
        _dragStart = pos;
        _lastDragPoint = pos;
        _panLatestPoint = pos;
        _lastDragTick = Stopwatch.GetTimestamp();
        _dragVelX = _dragVelY = 0;
        _offset = new(Scroller.HorizontalOffset, Scroller.VerticalOffset);
        UpdateStageCursor();
    }

    private void Picture_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is null) return;
        e.Handled = true;
        var point = e.GetCurrentPoint(CanvasRoot).Position;
        var now = Stopwatch.GetTimestamp();
        var dt = (now - _lastDragTick) / (double)Stopwatch.Frequency;
        if (dt > 0.002)
        {
            var instVx = (point.X - _lastDragPoint.X) / dt;
            var instVy = (point.Y - _lastDragPoint.Y) / dt;
            _dragVelX = _dragVelX * 0.45 + instVx * 0.55;
            _dragVelY = _dragVelY * 0.45 + instVy * 0.55;
            _lastDragPoint = point;
            _lastDragTick = now;
        }
        // 高频鼠标移动仅记录最新目标位置，交由 CompositionTarget.Rendering 每渲染帧合批执行一次 ChangeView，避免高频布局/输入消息拥塞
        _panLatestPoint = point;
        _panDirty = true;
        EnsureRenderLoop();
    }

    private void Picture_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is not { } start) return;
        if (_panDirty)
        {
            _panDirty = false;
            var h = Math.Clamp(_offset.X + start.X - _panLatestPoint.X, 0.0, Math.Max(0.0, Scroller.ScrollableWidth));
            var v = Math.Clamp(_offset.Y + start.Y - _panLatestPoint.Y, 0.0, Math.Max(0.0, Scroller.ScrollableHeight));
            Scroller.ChangeView(h, v, null, true);
        }
        _dragStart = null;
        try { PictureStage.ReleasePointerCapture(e.Pointer); } catch { }
        e.Handled = true;

        var idleSec = (Stopwatch.GetTimestamp() - _lastDragTick) / (double)Stopwatch.Frequency;
        var speed = Math.Sqrt(_dragVelX * _dragVelX + _dragVelY * _dragVelY);
        if (idleSec < 0.055 && speed > 90 && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off &&
            (Scroller.ScrollableWidth > 1 || Scroller.ScrollableHeight > 1))
        {
            StartPanInertia(_dragVelX, _dragVelY);
        }
        else
        {
            StopRenderLoopIfIdle();
        }
        UpdateStageCursor();
    }

    private void StartPanInertia(double velX, double velY)
    {
        _inertiaStartH = Scroller.HorizontalOffset;
        _inertiaStartV = Scroller.VerticalOffset;
        _inertiaDeltaH = Math.Clamp(-velX * 0.095, -160.0, 160.0);
        _inertiaDeltaV = Math.Clamp(-velY * 0.095, -160.0, 160.0);
        _inertiaStartTick = Stopwatch.GetTimestamp();
        _inertiaActive = true;
        EnsureRenderLoop();
    }

    private void StopPanInertia()
    {
        _inertiaActive = false;
        _panDirty = false;
        StopRenderLoopIfIdle();
    }

    private void EnsureRenderLoop()
    {
        if (_renderLoopHooked || _disposed) return;
        _renderLoopHooked = true;
        CompositionTarget.Rendering += OnPanInertiaRendering;
    }

    private void StopRenderLoopIfIdle()
    {
        if (_renderLoopHooked && (!_inertiaActive && (!_panDirty || _dragStart is null)))
        {
            _renderLoopHooked = false;
            CompositionTarget.Rendering -= OnPanInertiaRendering;
        }
    }

    private void ForceStopRenderLoop()
    {
        _inertiaActive = false;
        _panDirty = false;
        if (!_renderLoopHooked) return;
        _renderLoopHooked = false;
        CompositionTarget.Rendering -= OnPanInertiaRendering;
    }

    private void OnPanInertiaRendering(object? sender, object e)
    {
        if (_disposed)
        {
            ForceStopRenderLoop();
            return;
        }
        if (_dragStart is { } start)
        {
            if (_panDirty)
            {
                _panDirty = false;
                var h = Math.Clamp(_offset.X + start.X - _panLatestPoint.X, 0.0, Math.Max(0.0, Scroller.ScrollableWidth));
                var v = Math.Clamp(_offset.Y + start.Y - _panLatestPoint.Y, 0.0, Math.Max(0.0, Scroller.ScrollableHeight));
                Scroller.ChangeView(h, v, null, true);
            }
            StopRenderLoopIfIdle();
            return;
        }
        if (!_inertiaActive)
        {
            StopRenderLoopIfIdle();
            return;
        }
        var durationSec = Motion.QualityLevel == MotionQualityLevel.Light ? 0.13 : 0.18;
        var elapsed = (Stopwatch.GetTimestamp() - _inertiaStartTick) / (double)Stopwatch.Frequency;
        var t = Math.Clamp(elapsed / durationSec, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
        Scroller.ChangeView(
            Math.Clamp(_inertiaStartH + _inertiaDeltaH * eased, 0.0, Math.Max(0.0, Scroller.ScrollableWidth)),
            Math.Clamp(_inertiaStartV + _inertiaDeltaV * eased, 0.0, Math.Max(0.0, Scroller.ScrollableHeight)),
            null,
            true);
        if (t >= 1.0)
        {
            _inertiaActive = false;
            StopRenderLoopIfIdle();
            UpdateStageCursor();
        }
    }

    private void LanguageChanged(object? sender, string language)
    {
        UpdateDetails();
        UpdateBgModeTooltip();
        Localized.SetToolTip(SidebarToggleBtn, _isSidebarOpen ? "收起侧栏" : "展开侧栏");
    }

    private void UpdateDetails()
    {
        if (_disposed || _currentImgWidth <= 0 || _currentImgHeight <= 0 || _bytes is null) return;
        string T(string key) => _services.Loc.T(key);
        var sizeText = _bytes.Length >= 1048576
            ? $"{_bytes.Length / 1048576.0:N2} MiB"
            : $"{_bytes.Length / 1024.0:N1} KiB";

        var summary = $"{_currentImgWidth}×{_currentImgHeight} · {_format} · {sizeText}";
        SidebarSummaryText.Text = summary;
        CollapsedMetaText.Text = summary;
        UpdateCollapsedMetaBadge(animate: false);
        if (!_isSidebarOpen || !_isInfoTab) return;

        var rows = new List<(string Label, string Value, bool Monospace)>
        {
            (T("分辨率"), $"{_currentImgWidth} × {_currentImgHeight}", true),
            (T("图片格式"), _format, true),
            (T("文件大小"), sizeText, true),
            (T("透明通道"), T(_transparent ? "有" : "无"), false)
        };
        if (_entries.Count > 1) rows.Add((T("页码"), CounterText.Text, true));

        var entry = _entries[_index];
        if (!string.IsNullOrWhiteSpace(entry.Platform)) rows.Add((T("来源平台"), entry.Platform, false));
        if (!string.IsNullOrWhiteSpace(entry.Author)) rows.Add((T("作者"), entry.Author, false));

        InfoMetadataRowsHost.Children.Clear();
        var defaultFont = FontFamily;
        var monoFont = new FontFamily("Consolas");
        for (int i = 0; i < rows.Count; i++)
        {
            var (label, value, isMono) = rows[i];
            if (i > 0)
            {
                InfoMetadataRowsHost.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(6, 0, 6, 0),
                    Background = WindowMaterialPalette.ResolveThemeBrush(this, "OmniCardInnerBorderBrush")
                        ?? new SolidColorBrush(Color.FromArgb(18, 128, 128, 128))
                });
            }

            var copyIcon = new SemanticCopyIcon { IconSize = 12 };
            var copyBtn = new Button
            {
                Content = copyIcon,
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                Opacity = 0,
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center
            };
            copyBtn.Click += (_, _) =>
            {
                var pkg = new DataPackage();
                pkg.SetText(value);
                Clipboard.SetContent(pkg);
                Clipboard.Flush();
                copyIcon.NotifyCopyResult(true);
            };

            var rowGrid = new Grid { ColumnSpacing = 6 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelBlock = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = _tabSecondaryFgBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var valueBlock = new TextBlock
            {
                Text = value,
                FontSize = 12,
                FontFamily = isMono ? monoFont : defaultFont,
                Foreground = _tabActiveFgBrush,
                TextAlignment = Microsoft.UI.Xaml.TextAlignment.Right,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = true,
                MaxWidth = 136,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(valueBlock, 1);
            Grid.SetColumn(copyBtn, 2);
            rowGrid.Children.Add(labelBlock);
            rowGrid.Children.Add(valueBlock);
            rowGrid.Children.Add(copyBtn);

            var rowContainer = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6, 6, 6),
                Background = new SolidColorBrush(Colors.Transparent),
                Child = rowGrid
            };
            rowContainer.PointerEntered += (_, _) =>
            {
                rowContainer.Background = WindowMaterialPalette.ResolveThemeBrush(this, "OmniSubtleButtonHoverBrush")
                    ?? new SolidColorBrush(Color.FromArgb(16, 128, 128, 128));
                copyBtn.IsHitTestVisible = true;
                if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
                {
                    var bv = ElementCompositionPreview.GetElementVisual(copyBtn);
                    CompositionVectorHelper.AnimateScalar(bv, "Opacity", 1f, 140, MotionProfile.EnterCurve);
                }
                else copyBtn.Opacity = 1;
            };
            rowContainer.PointerExited += (_, _) =>
            {
                rowContainer.Background = new SolidColorBrush(Colors.Transparent);
                copyBtn.IsHitTestVisible = false;
                if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
                {
                    var bv = ElementCompositionPreview.GetElementVisual(copyBtn);
                    CompositionVectorHelper.AnimateScalar(bv, "Opacity", 0f, 120, MotionProfile.FadeOutCurve);
                }
                else copyBtn.Opacity = 0;
            };
            InfoMetadataRowsHost.Children.Add(rowContainer);
        }
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_bytes is not { } bytes || _load is null || _disposed) return;
        GalleryCopy.IsEnabled = false;
        var token = _load.Token;
        try
        {
            var png = await Task.Run(() =>
            {
                if (bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return bytes;
                using var image = new MagickImage(bytes, new MagickReadSettings { FrameCount = 1 });
                image.AutoOrient();
                token.ThrowIfCancellationRequested();
                return image.ToByteArray(MagickFormat.Png);
            }, token);
            token.ThrowIfCancellationRequested();
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer()).AsTask(token);
            token.ThrowIfCancellationRequested();
            stream.Seek(0);
            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            CopyIcon.NotifyCopyResult(true);
            _services.MainVm.Notify(_services.Loc.T("图片已复制"), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            CopyIcon.NotifyCopyResult(false);
            _services.MainVm.Notify(_services.Loc.T("图片复制失败"), InfoBarSeverity.Error);
        }
        finally
        {
            if (!token.IsCancellationRequested && !_disposed) GalleryCopy.IsEnabled = true;
        }
    }

    private void Canvas_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Left: Previous_Click(this, new()); break;
            case VirtualKey.Right: Next_Click(this, new()); break;
            case VirtualKey.Escape: _close(); break;
            case VirtualKey.F:
            case VirtualKey.Number0: _fit = true; Fit(animate: true, showHud: true); break;
            case VirtualKey.Number1: Zoom(1f, fit: false, anchorInScroller: null, animate: true, showHud: true); break;
            case VirtualKey.Add:
            case (VirtualKey)187: ZoomOutOrIn(true); break;
            case VirtualKey.Subtract:
            case (VirtualKey)189: ZoomOutOrIn(false); break;
            case VirtualKey.R: Rotate_Click(this, new()); break;
            case VirtualKey.M: MirrorBtn.IsChecked = !(MirrorBtn.IsChecked == true); break;
            case VirtualKey.B: BgMode_Click(this, new()); break;
            case VirtualKey.S: SidebarToggleBtn.IsChecked = !(SidebarToggleBtn.IsChecked == true); break;
            case VirtualKey.G:
                if (_isGridMode) SingleMode_Click(this, new());
                else GridMode_Click(this, new());
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void ZoomOutOrIn(bool zoomIn)
    {
        if (_isGridMode) return;
        var baseZoom = _hasActiveTargetZoom ? _targetZoomFactor : Scroller.ZoomFactor;
        Zoom(zoomIn ? baseZoom * 1.25f : baseZoom / 1.25f, fit: false, anchorInScroller: null, animate: true, showHud: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sidebarAnimGen++;
        _filmstripAnimGen++;
        if (_filmstripLayoutHandler is not null)
        {
            FilmstripHost.LayoutUpdated -= _filmstripLayoutHandler;
            _filmstripLayoutHandler = null;
        }
        _modeSwapGen++;
        _tabSwapGen++;
        _hudToastGen++;
        _backdropFadeGen++;
        _hudToastTimer?.Stop();
        _hudToastTimer = null;
        _overlayFadeFallbackTimer?.Stop();
        _overlayFadeFallbackTimer = null;
        _pendingOverlayFadeGen = 0;
        ForceStopRenderLoop();
        PictureStage?.DisposeCursors();
        _lifetime.Cancel();
        _lifetime.Dispose();
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _services.Loc.LanguageChanged -= LanguageChanged;
        _bytes = null;
        _services.Performance.Idle -= PrewarmGallery;
        _services.Performance.Profile.BudgetChanged -= GalleryBudgetChanged;
        ReleasePageCache();
        foreach (var item in _thumbItems) _services.Performance.Images.Remove(item);
        _decodingPipeline?.Dispose();
        _decodingPipeline = null;
        Picture.Source = null;
        TransitionCenterImage.Source = null;
        _transitionHeroFallbackSource = null;
        foreach (var item in _thumbItems) item.Thumbnail = null;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        ActualThemeChanged -= ThemeChanged;
        SizeChanged -= View_SizeChanged;
        Checkerboard.RemoveFromVisualTree();
    }
}
