using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 参与工作区共享卡片容器变形动画（进入 / 退出内置播放器与图片查看器）的媒体视图契约。
/// 将纯媒体画面层与叠加交互控件层分离，使跨比例扩张过程中主体平滑跟随与渐变而绝不撕裂控件。
/// </summary>
internal interface IMediaTransitionView
{
    FrameworkElement TransitionMediaLayer { get; }
    IReadOnlyList<FrameworkElement> TransitionChromeElements { get; }
    void PrepareForEnterTransition();
    void OnEnterPlaybackThresholdReached();
    void CompleteEnterTransition();
    void PrepareForExitTransition();
    void SetTransitionCoverPoster(ImageSource? source);
}

/// <summary>
/// 点击卡片打开内置播放器或查看器时捕获的源卡片几何、边框样式与视觉快照。
/// </summary>
internal sealed class WorkspaceTransitionOrigin
{
    public WeakReference<FrameworkElement> SourceCard { get; }
    public Rect CardBounds { get; }
    public ImageSource? CardSnapshot { get; }
    public ImageSource? PreviewImage { get; }
    public Brush? CardBackground { get; }
    public Brush? CardBorderBrush { get; }
    public CornerRadius CardRadius { get; }

    private WorkspaceTransitionOrigin(
        FrameworkElement card,
        Rect cardBounds,
        ImageSource? cardSnapshot,
        ImageSource? previewImage,
        Brush? cardBackground,
        Brush? cardBorderBrush,
        CornerRadius cardRadius)
    {
        SourceCard = new WeakReference<FrameworkElement>(card);
        CardBounds = cardBounds;
        CardSnapshot = cardSnapshot;
        PreviewImage = previewImage;
        CardBackground = cardBackground;
        CardBorderBrush = cardBorderBrush;
        CardRadius = cardRadius;
    }

    public WorkspaceTransitionOrigin WithPreviewImage(ImageSource? previewImage) =>
        previewImage is null
            ? this
            : SourceCard.TryGetTarget(out var card)
                ? new WorkspaceTransitionOrigin(card, CardBounds, CardSnapshot, previewImage, CardBackground, CardBorderBrush, CardRadius)
                : this;

    public static async Task<WorkspaceTransitionOrigin?> TryCaptureAsync(
        FrameworkElement? sourceCard,
        FrameworkElement? hostArea,
        ImageSource? previewImage = null)
    {
        if (sourceCard is null || hostArea is null || !sourceCard.IsLoaded || !hostArea.IsLoaded)
            return null;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            return null;

        try
        {
            var topLeft = sourceCard.TransformToVisual(hostArea).TransformPoint(new Point(0, 0));
            if (double.IsNaN(topLeft.X) || double.IsNaN(topLeft.Y) ||
                sourceCard.ActualWidth < 16 || sourceCard.ActualHeight < 16 ||
                hostArea.ActualWidth < 32 || hostArea.ActualHeight < 32)
            {
                return null;
            }

            var bounds = new Rect(topLeft.X, topLeft.Y, sourceCard.ActualWidth, sourceCard.ActualHeight);
            if (bounds.Bottom < -40 || bounds.Top > hostArea.ActualHeight + 40)
            {
                return null;
            }

            // 限制截图宽度并设置 24ms 超时兜底，兼顾高分屏快照清晰度与首帧响应，超时时降级为无快照底板过渡
            ImageSource? snapshot = null;
            try
            {
                var rtb = new RenderTargetBitmap();
                var scaledWidth = (int)Math.Clamp(Math.Round(sourceCard.ActualWidth), 64, 960);
                var renderTask = rtb.RenderAsync(sourceCard, scaledWidth, 0).AsTask();
                _ = renderTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                var won = await Task.WhenAny(renderTask, Task.Delay(24)) == renderTask;
                if (won && rtb.PixelWidth > 0 && rtb.PixelHeight > 0)
                {
                    snapshot = rtb;
                }
            }
            catch { }

            var cardBg = (sourceCard as Border)?.Background
                ?? WindowMaterialPalette.ResolveThemeBrush(sourceCard, "OmniCardSurfaceBrush");
            var cardBorder = (sourceCard as Border)?.BorderBrush
                ?? WindowMaterialPalette.ResolveThemeBrush(sourceCard, "OmniCardBorderBrush");
            var radius = (sourceCard as Border)?.CornerRadius ?? new CornerRadius(6);

            return new WorkspaceTransitionOrigin(
                sourceCard,
                bounds,
                snapshot,
                previewImage,
                cardBg,
                cardBorder,
                radius);
        }
        catch
        {
            return null;
        }
    }

    public Rect ResolveTargetRect(FrameworkElement hostArea)
    {
        if (SourceCard.TryGetTarget(out var card) && card.IsLoaded && hostArea.IsLoaded &&
            card.ActualWidth >= 16 && card.ActualHeight >= 16)
        {
            try
            {
                var pt = card.TransformToVisual(hostArea).TransformPoint(new Point(0, 0));
                if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y))
                {
                    // 列表局部滚动或窗口缩放后仍可实时锁定最新位置；仅超出视野过多时安全钳制在可视区边缘内
                    var clampedY = Math.Clamp(pt.Y, -card.ActualHeight * 0.6, Math.Max(0, hostArea.ActualHeight - card.ActualHeight * 0.4));
                    var useY = (pt.Y + card.ActualHeight >= -60 && pt.Y <= hostArea.ActualHeight + 60) ? pt.Y : clampedY;
                    return new Rect(pt.X, useY, card.ActualWidth, card.ActualHeight);
                }
            }
            catch { }
        }
        var maxX = Math.Max(0, hostArea.ActualWidth - CardBounds.Width);
        var maxY = Math.Max(0, hostArea.ActualHeight - CardBounds.Height);
        return new Rect(
            Math.Clamp(CardBounds.X, 0, maxX),
            Math.Clamp(CardBounds.Y, -CardBounds.Height * 0.5, Math.Max(0, maxY)),
            Math.Max(16, CardBounds.Width),
            Math.Max(16, CardBounds.Height));
    }

    public void SetSourceCardOpacity(float opacity)
    {
        if (!SourceCard.TryGetTarget(out var card)) return;
        // 恢复不透明度时即使容器已被列表滚出或回收仍必须复位，避免复用容器遗留隐形状态
        if (opacity < 0.99f && !card.IsLoaded) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(card);
            v.StopAnimation("Opacity");
            v.Opacity = opacity;
        }
        catch { }
    }
}

/// <summary>
/// 主工作区内置媒体播放器/图片查看器容器变形（Container Transform）编排器：
/// - 单段“快起长收”非线性曲线：入场与退场均零起步迟滞、全程物理连续、无机械两段换挡；
/// - 卡片快照按容器实时宽度做左上角锚定等比缩放，同源圆角矩形描边由 CompositionSpriteShape 实时贴合容器轮廓；
/// - 媒体图层按源卡片相对全窗比例动态起缩（clamp 0.62~0.84），与底层主导航景深退让协同运行；
/// - 支持任意进度按 Esc / 点击关闭瞬时从实时合成值无缝折返归位。
/// </summary>
internal sealed class WorkspaceMorphCoordinator
{
    public enum MorphPhase
    {
        Idle,
        EnteringWaitLayout,
        Entering,
        OpenedSteady,
        Exiting
    }

    private readonly ContentControl _host;
    private readonly FrameworkElement _backgroundHost;
    private readonly Brush? _defaultHostBackground;

    private Border? _backdropProxy;
    private Border? _solidBasePlate;
    private Image? _snapshotImage;
    private Border? _outlineBorder;
    private bool _templatePartsResolved;

    private MorphPhase _phase = MorphPhase.Idle;
    private long _generation;
    private WorkspaceTransitionOrigin? _origin;
    private FrameworkElement? _activeContent;
    private Action? _pendingFinalizeClose;
    private Action? _onEnterCompleted;

    private CompositionRoundedRectangleGeometry? _clipGeometry;
    private CompositionGeometricClip? _geometricClip;
    private ShapeVisual? _outlineShapeVisual;
    private CompositionSpriteShape? _outlineShape;
    private CompositionColorBrush? _outlineStrokeBrush;

    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _batchHandler;
    private DispatcherQueueTimer? _playbackTimer;
    private DispatcherQueueTimer? _layoutFallbackTimer;
    private EventHandler<object>? _layoutHandler;
    private RoutedEventHandler? _loadedHandler;
    private long _enterStartTickMs;
    private double _activeFullW;
    private double _activeFullH;

    public MorphPhase Phase => _phase;
    public bool HasActiveMorphOrigin => _origin is not null;
    public bool IsAnimatingOrWaiting => _phase is MorphPhase.EnteringWaitLayout or MorphPhase.Entering or MorphPhase.Exiting;
    public bool IsExiting => _phase == MorphPhase.Exiting;

    public WorkspaceMorphCoordinator(ContentControl host, FrameworkElement backgroundHost)
    {
        _host = host;
        _backgroundHost = backgroundHost;
        _defaultHostBackground = host.Background;
        _host.SizeChanged += Host_SizeChanged;
    }

    private void Host_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_activeFullW <= 32 || _activeFullH <= 32) return;
        if (Math.Abs(e.NewSize.Width - _activeFullW) <= 12 &&
            Math.Abs(e.NewSize.Height - _activeFullH) <= 12)
        {
            return;
        }

        // 变形过程中若发生剧烈窗体缩放/最大化，立即安全收敛并解除旧裁剪与背景缩放，防止错位裁切
        if (_phase is MorphPhase.EnteringWaitLayout or MorphPhase.Entering)
        {
            var tv = _activeContent as IMediaTransitionView;
            ForceSettleImmediate(runPendingClose: false);
            tv?.CompleteEnterTransition();
        }
        else if (_phase == MorphPhase.Exiting)
        {
            ForceSettleImmediate(runPendingClose: true);
        }
    }

    private void EnsureTemplateParts()
    {
        if (_templatePartsResolved && _backdropProxy is not null) return;
        _host.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(_host) > 0 &&
            VisualTreeHelper.GetChild(_host, 0) is DependencyObject root)
        {
            _backdropProxy = FindByName<Border>(root, "MorphBackdrop");
            _solidBasePlate = FindByName<Border>(root, "MorphBasePlate");
            _snapshotImage = FindByName<Image>(root, "MorphCardSnapshot");
            _outlineBorder = FindByName<Border>(root, "MorphOutline");
            _templatePartsResolved = _backdropProxy is not null;
        }
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T t && t.Name == name) return t;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindByName<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>强制即时结束当前一切进出动画并 100% 复位宿主、前景与底层景深状态。</summary>
    public void ForceSettleImmediate(bool runPendingClose = true)
    {
        var pendingClose = _pendingFinalizeClose;
        _pendingFinalizeClose = null;
        _onEnterCompleted = null;
        _generation++;

        CancelAnimations(resetBackground: true);

        if (_origin is { } oldOrigin)
        {
            oldOrigin.SetSourceCardOpacity(1f);
        }
        if (runPendingClose && pendingClose is null)
        {
            _origin = null;
            _activeContent = null;
        }

        ClearClipAndOverlays();
        if (_activeContent is IMediaTransitionView tv)
        {
            ResetMediaViewVisuals(tv);
        }

        _phase = runPendingClose ? MorphPhase.Idle : MorphPhase.OpenedSteady;
        if (runPendingClose && pendingClose is not null)
        {
            _origin = null;
            _activeContent = null;
            _phase = MorphPhase.Idle;
            try { pendingClose(); } catch { }
        }
    }

    public bool TryBeginEnter(
        FrameworkElement content,
        WorkspaceTransitionOrigin? origin,
        Action? onEnterCompleted = null)
    {
        ForceSettleImmediate(runPendingClose: true);
        if (origin is null || content is not IMediaTransitionView transitionView ||
            !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            _origin = null;
            _activeContent = content;
            _phase = MorphPhase.OpenedSteady;
            ClearClipAndOverlays();
            return false;
        }

        EnsureTemplateParts();
        if (_backdropProxy is null || _snapshotImage is null)
        {
            _origin = null;
            _activeContent = content;
            _phase = MorphPhase.OpenedSteady;
            return false;
        }

        _origin = origin;
        _activeContent = content;
        _onEnterCompleted = onEnterCompleted;
        _phase = MorphPhase.EnteringWaitLayout;
        var gen = ++_generation;

        // 0ms 即时用源卡片位置裁切工作区，并隐藏底层真卡片、就位卡片快照与动态边框
        origin.SetSourceCardOpacity(0f);
        if (origin.PreviewImage is not null)
        {
            transitionView.SetTransitionCoverPoster(origin.PreviewImage);
        }
        transitionView.PrepareForEnterTransition();

        var refW = _host.ActualWidth > 32 ? _host.ActualWidth : _backgroundHost.ActualWidth;
        var refH = _host.ActualHeight > 32 ? _host.ActualHeight : _backgroundHost.ActualHeight;
        ApplyClipGeometry(origin.CardBounds, (float)Math.Max(4.0, origin.CardRadius.TopLeft));
        PrepareOverlayShell(origin, Math.Max(320, refW), Math.Max(240, refH), isEnter: true);
        if (refW > 32 && refH > 32)
        {
            InitializeEnterMediaVisuals(transitionView, origin, refW, refH);
        }

        void TryStart()
        {
            if (gen != _generation || _phase != MorphPhase.EnteringWaitLayout) return;
            var fullW = _host.ActualWidth > 32 ? _host.ActualWidth : _backgroundHost.ActualWidth;
            var fullH = _host.ActualHeight > 32 ? _host.ActualHeight : _backgroundHost.ActualHeight;
            if (fullW < 32 || fullH < 32) return;

            UnhookPendingLayout();
            LaunchEnterAnimations(gen, transitionView, origin, fullW, fullH);
        }

        if (_host.IsLoaded && _host.ActualWidth > 32 && _host.ActualHeight > 32)
        {
            LaunchEnterAnimations(gen, transitionView, origin, _host.ActualWidth, _host.ActualHeight);
        }
        else
        {
            _loadedHandler = (_, _) => TryStart();
            content.Loaded += _loadedHandler;
            _layoutHandler = (_, _) => TryStart();
            _host.LayoutUpdated += _layoutHandler;

            _host.DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.High, TryStart);
            _layoutFallbackTimer = _host.DispatcherQueue?.CreateTimer();
            if (_layoutFallbackTimer is not null)
            {
                _layoutFallbackTimer.IsRepeating = false;
                _layoutFallbackTimer.Interval = TimeSpan.FromMilliseconds(16);
                _layoutFallbackTimer.Tick += (_, _) =>
                {
                    if (gen != _generation || _phase != MorphPhase.EnteringWaitLayout) return;
                    UnhookPendingLayout();
                    var fw = _host.ActualWidth > 16 ? _host.ActualWidth : Math.Max(320, _backgroundHost.ActualWidth);
                    var fh = _host.ActualHeight > 16 ? _host.ActualHeight : Math.Max(240, _backgroundHost.ActualHeight);
                    LaunchEnterAnimations(gen, transitionView, origin, fw, fh);
                };
                _layoutFallbackTimer.Start();
            }
        }
        return true;
    }

    public bool TryBeginExit(FrameworkElement content, Action finalizeClose)
    {
        if (_origin is null || !ReferenceEquals(_activeContent, content) ||
            content is not IMediaTransitionView transitionView ||
            !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off ||
            !_host.IsLoaded || _host.Visibility != Visibility.Visible)
        {
            return false;
        }

        if (_phase == MorphPhase.EnteringWaitLayout)
        {
            ForceSettleImmediate(runPendingClose: false);
            finalizeClose();
            _phase = MorphPhase.Idle;
            _origin = null;
            _activeContent = null;
            return true;
        }

        EnsureTemplateParts();
        if (_backdropProxy is null || _snapshotImage is null)
        {
            return false;
        }

        var fullW = _host.ActualWidth > 16 ? _host.ActualWidth : _backgroundHost.ActualWidth;
        var fullH = _host.ActualHeight > 16 ? _host.ActualHeight : _backgroundHost.ActualHeight;
        if (fullW < 32 || fullH < 32)
        {
            return false;
        }

        var wasMidEnter = _phase == MorphPhase.Entering;
        var elapsedEnterMs = Environment.TickCount64 - _enterStartTickMs;

        // 仅中断批处理与定时器，不直接强制重置背景宿主，保留实时合成值供退场曲线无缝折返
        CancelAnimations(resetBackground: false);

        _onEnterCompleted = null;
        _pendingFinalizeClose = finalizeClose;
        _phase = MorphPhase.Exiting;
        var gen = ++_generation;

        var origin = _origin;
        var targetRect = origin.ResolveTargetRect(_host);
        origin.SetSourceCardOpacity(0f);
        transitionView.PrepareForExitTransition();

        _host.IsHitTestVisible = false;
        if (_host.Background != null && !ReferenceEquals(_host.Background, TransparentBrush))
        {
            _host.Background = TransparentBrush;
        }
        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        if (_geometricClip is null || !ReferenceEquals(hostVisual.Clip, _geometricClip))
        {
            ApplyClipGeometry(new Rect(0, 0, fullW, fullH), 0f);
        }
        EnsureOverlayElementsForExit(origin, targetRect, fullW, fullH, wasMidEnter);

        LaunchExitAnimations(gen, transitionView, targetRect, fullW, fullH, wasMidEnter, elapsedEnterMs);
        return true;
    }

    private void CancelAnimations(bool resetBackground)
    {
        UnhookPendingLayout();
        CancelBatch();
        StopPlaybackTimer();
        if (resetBackground)
        {
            ResetBackgroundHostVisual();
        }
    }

    private void ResetBackgroundHostVisual()
    {
        try
        {
            var bgVisual = ElementCompositionPreview.GetElementVisual(_backgroundHost);
            bgVisual.StopAnimation("Scale");
            bgVisual.StopAnimation("Opacity");
            bgVisual.Scale = Vector3.One;
            bgVisual.Opacity = 1f;
        }
        catch { }
    }

    private void ResetSnapshotVisual()
    {
        if (_snapshotImage is null) return;
        try
        {
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            sv.StopAnimation("Opacity");
            sv.StopAnimation("Translation");
            sv.StopAnimation("Scale");
            sv.Opacity = 0f;
            sv.Scale = Vector3.One;
            sv.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }
    }

    private SolidColorBrush ResolveOpaquePlateBrush()
    {
        var isDark = _host.ActualTheme == ElementTheme.Dark || _backgroundHost.ActualTheme == ElementTheme.Dark;
        if (!isDark)
        {
            try { isDark = string.Equals(Services.AppServices.Current.LocalState.Current.Theme, "dark", StringComparison.OrdinalIgnoreCase); }
            catch { }
        }
        var pureBlack = false;
        if (isDark)
        {
            try { pureBlack = Services.AppServices.Current.LocalState.Current.UsePureBlackDarkMode; }
            catch { }
        }
        var color = !isDark
            ? Color.FromArgb(255, 245, 246, 249)
            : (pureBlack ? Colors.Black : Color.FromArgb(255, 28, 29, 34));
        return new SolidColorBrush(color);
    }

    private Color ResolveBorderStrokeColor(Brush? candidate)
    {
        if (candidate is SolidColorBrush scb && scb.Color.A > 0)
        {
            return scb.Color;
        }
        if (WindowMaterialPalette.ResolveThemeBrush(_host, "OmniCardBorderBrush") is SolidColorBrush themeBorder &&
            themeBorder.Color.A > 0)
        {
            return themeBorder.Color;
        }
        var isDark = _host.ActualTheme == ElementTheme.Dark || _backgroundHost.ActualTheme == ElementTheme.Dark;
        return isDark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(32, 0, 0, 0);
    }

    private void EnsureOutlineShape(Compositor compositor, Brush? strokeBrush, double fullW, double fullH)
    {
        if (_outlineBorder is null || _clipGeometry is null) return;
        var color = ResolveBorderStrokeColor(strokeBrush);
        _outlineStrokeBrush ??= compositor.CreateColorBrush(color);
        _outlineStrokeBrush.Color = color;

        if (_outlineShapeVisual is null)
        {
            _outlineShapeVisual = compositor.CreateShapeVisual();
            _outlineShape = compositor.CreateSpriteShape(_clipGeometry);
            _outlineShape.FillBrush = null;
            _outlineShape.StrokeThickness = 2.0f; // 外侧 1px 由同源裁剪遮罩裁齐，内侧保留清晰 1px 描边
            _outlineShape.StrokeBrush = _outlineStrokeBrush;
            _outlineShapeVisual.Shapes.Add(_outlineShape);
        }
        else if (_outlineShape is not null)
        {
            if (!ReferenceEquals(_outlineShape.Geometry, _clipGeometry))
            {
                _outlineShape.Geometry = _clipGeometry;
            }
            _outlineShape.StrokeBrush = _outlineStrokeBrush;
        }

        _outlineShapeVisual.Size = new Vector2((float)Math.Max(1.0, fullW), (float)Math.Max(1.0, fullH));
        ElementCompositionPreview.SetElementChildVisual(_outlineBorder, _outlineShapeVisual);
        _outlineBorder.Visibility = Visibility.Visible;
    }

    private void ConfigureSnapshotGeometry(
        Rect snapshotBounds,
        double fullW,
        bool primeFromFull,
        bool preserveLiveTransform)
    {
        if (_snapshotImage is null || _snapshotImage.Visibility != Visibility.Visible)
        {
            return;
        }
        _snapshotImage.Width = snapshotBounds.Width;
        _snapshotImage.Height = snapshotBounds.Height;
        _snapshotImage.Margin = new Thickness(0);
        _snapshotImage.HorizontalAlignment = HorizontalAlignment.Left;
        _snapshotImage.VerticalAlignment = VerticalAlignment.Top;

        ElementCompositionPreview.SetIsTranslationEnabled(_snapshotImage, true);
        var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
        sv.CenterPoint = Vector3.Zero;
        if (preserveLiveTransform)
        {
            return;
        }

        sv.StopAnimation("Translation");
        sv.StopAnimation("Scale");
        if (primeFromFull)
        {
            var fullScale = (float)(Math.Max(1.0, fullW) / Math.Max(1.0, snapshotBounds.Width));
            sv.Properties.InsertVector3("Translation", Vector3.Zero);
            sv.Scale = new Vector3(fullScale, fullScale, 1f);
        }
        else
        {
            sv.Properties.InsertVector3("Translation", new Vector3((float)snapshotBounds.X, (float)snapshotBounds.Y, 0f));
            sv.Scale = Vector3.One;
        }
    }

    private void PrepareOverlayShell(WorkspaceTransitionOrigin origin, double fullW, double fullH, bool isEnter)
    {
        _host.Background = TransparentBrush;
        var bounds = origin.CardBounds;
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;

        if (_solidBasePlate is not null)
        {
            _solidBasePlate.Background = ResolveOpaquePlateBrush();
            _solidBasePlate.Visibility = Visibility.Visible;
            var bv = ElementCompositionPreview.GetElementVisual(_solidBasePlate);
            bv.StopAnimation("Opacity");
            bv.Opacity = isEnter ? 1f : 0f;
        }

        if (_backdropProxy is not null)
        {
            _backdropProxy.Background = origin.CardBackground
                ?? WindowMaterialPalette.ResolveThemeBrush(_host, "OmniCardSurfaceBrush");
            _backdropProxy.Visibility = Visibility.Visible;
            var pv = ElementCompositionPreview.GetElementVisual(_backdropProxy);
            pv.StopAnimation("Opacity");
            pv.Opacity = isEnter ? 1f : 0f;
        }

        if (_snapshotImage is not null)
        {
            _snapshotImage.Source = origin.CardSnapshot;
            _snapshotImage.Visibility = origin.CardSnapshot is not null ? Visibility.Visible : Visibility.Collapsed;
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            sv.StopAnimation("Opacity");
            sv.Opacity = isEnter ? 1f : 0f;
            if (isEnter && _snapshotImage.Visibility == Visibility.Visible)
            {
                ConfigureSnapshotGeometry(bounds, fullW, primeFromFull: false, preserveLiveTransform: false);
            }
        }

        if (_outlineBorder is not null)
        {
            EnsureOutlineShape(compositor, origin.CardBorderBrush, fullW, fullH);
            if (_outlineShapeVisual is not null)
            {
                _outlineShapeVisual.StopAnimation("Opacity");
                _outlineShapeVisual.Opacity = isEnter ? 1f : 0f;
            }
        }
    }

    private void EnsureOverlayElementsForExit(
        WorkspaceTransitionOrigin origin,
        Rect targetRect,
        double fullW,
        double fullH,
        bool wasMidEnter)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
        if (_solidBasePlate is not null)
        {
            _solidBasePlate.Background = ResolveOpaquePlateBrush();
            _solidBasePlate.Visibility = Visibility.Visible;
        }
        if (_backdropProxy is not null)
        {
            _backdropProxy.Background ??= origin.CardBackground
                ?? WindowMaterialPalette.ResolveThemeBrush(_host, "OmniCardSurfaceBrush");
            _backdropProxy.Visibility = Visibility.Visible;
        }
        if (_snapshotImage is not null)
        {
            _snapshotImage.Source ??= origin.CardSnapshot;
            _snapshotImage.Visibility = _snapshotImage.Source is not null ? Visibility.Visible : Visibility.Collapsed;
            if (_snapshotImage.Visibility == Visibility.Visible)
            {
                if (!wasMidEnter)
                {
                    var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
                    sv.StopAnimation("Opacity");
                    sv.Opacity = 0f;
                }
                ConfigureSnapshotGeometry(targetRect, fullW, primeFromFull: !wasMidEnter, preserveLiveTransform: wasMidEnter);
            }
        }
        if (_outlineBorder is not null)
        {
            EnsureOutlineShape(compositor, origin.CardBorderBrush, fullW, fullH);
            if (!wasMidEnter && _outlineShapeVisual is not null)
            {
                _outlineShapeVisual.StopAnimation("Opacity");
                _outlineShapeVisual.Opacity = 0f;
            }
        }
    }

    private void ApplyClipGeometry(Rect bounds, float radius)
    {
        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        _clipGeometry ??= compositor.CreateRoundedRectangleGeometry();
        _clipGeometry.StopAnimation("Offset");
        _clipGeometry.StopAnimation("Size");
        _clipGeometry.StopAnimation("CornerRadius");
        _clipGeometry.Offset = new Vector2((float)bounds.X, (float)bounds.Y);
        _clipGeometry.Size = new Vector2((float)Math.Max(1.0, bounds.Width), (float)Math.Max(1.0, bounds.Height));
        _clipGeometry.CornerRadius = new Vector2(radius, radius);

        _geometricClip ??= compositor.CreateGeometricClip(_clipGeometry);
        hostVisual.Clip = _geometricClip;
    }

    private static float ComputeStartMediaScale(Rect bounds, double fullW, double fullH)
    {
        var ratioX = bounds.Width / Math.Max(1.0, fullW);
        var ratioY = bounds.Height / Math.Max(1.0, fullH);
        return Math.Clamp((float)Math.Max(ratioX, ratioY), 0.62f, 0.84f);
    }

    private static void InitializeEnterMediaVisuals(
        IMediaTransitionView transitionView,
        WorkspaceTransitionOrigin origin,
        double fullW,
        double fullH)
    {
        var bounds = origin.CardBounds;
        var deltaX = (float)((bounds.X + bounds.Width * 0.5) - (fullW * 0.5));
        var deltaY = (float)((bounds.Y + bounds.Height * 0.5) - (fullH * 0.5));
        var startScale = ComputeStartMediaScale(bounds, fullW, fullH);

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        mediaVisual.Opacity = 0f;
        mediaVisual.Scale = new Vector3(startScale, startScale, 1f);
        mediaVisual.Properties.InsertVector3("Translation", new Vector3(deltaX, deltaY, 0f));

        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(chrome, true);
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            cv.StopAnimation("Opacity");
            cv.StopAnimation("Translation");
            cv.Opacity = 0f;
            cv.Properties.InsertVector3("Translation", new Vector3(0f, 8f, 0f));
        }
    }

    private void LaunchEnterAnimations(
        long gen,
        IMediaTransitionView transitionView,
        WorkspaceTransitionOrigin origin,
        double fullW,
        double fullH)
    {
        _phase = MorphPhase.Entering;
        _enterStartTickMs = Environment.TickCount64;
        _activeFullW = fullW;
        _activeFullH = fullH;

        var isLight = Motion.QualityLevel == MotionQualityLevel.Light;
        var morphMs = isLight ? MotionProfile.MediaMorphEnterDurationLight : MotionProfile.MediaMorphEnterDuration;
        var tailMs = isLight ? MotionProfile.MediaMorphEnterControlsTailDurationLight : MotionProfile.MediaMorphEnterControlsTailDuration;
        var totalMs = morphMs + tailMs;

        var morphDur = TimeSpan.FromMilliseconds(morphMs);
        var totalDur = TimeSpan.FromMilliseconds(totalMs);
        var bounds = origin.CardBounds;

        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        var clipGeo = _clipGeometry!;
        EnsureOutlineShape(compositor, origin.CardBorderBrush, fullW, fullH);
        if (_snapshotImage is not null && _snapshotImage.Visibility == Visibility.Visible)
        {
            ConfigureSnapshotGeometry(bounds, fullW, primeFromFull: false, preserveLiveTransform: false);
        }

        var deltaX = (float)((bounds.X + bounds.Width * 0.5) - (fullW * 0.5));
        var deltaY = (float)((bounds.Y + bounds.Height * 0.5) - (fullH * 0.5));
        var startScale = ComputeStartMediaScale(bounds, fullW, fullH);

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        mediaVisual.Opacity = 0f;
        mediaVisual.Scale = new Vector3(startScale, startScale, 1f);
        mediaVisual.Properties.InsertVector3("Translation", new Vector3(deltaX, deltaY, 0f));

        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(chrome, true);
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            cv.StopAnimation("Opacity");
            cv.StopAnimation("Translation");
            cv.Opacity = 0f;
            cv.Properties.InsertVector3("Translation", new Vector3(0f, 8f, 0f));
        }

        ElementCompositionPreview.SetIsTranslationEnabled(_backgroundHost, true);
        var bgVisual = ElementCompositionPreview.GetElementVisual(_backgroundHost);
        bgVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        bgVisual.StopAnimation("Scale");
        bgVisual.StopAnimation("Opacity");

        // 在入场进度 ~45% 节点触发音视频开播或图集渐隐交接，控件从此处自然上浮显影
        var playThresholdMs = Math.Max(40, (int)Math.Round(morphMs * MotionProfile.MediaMorphEnterPlayRevealRatio));
        _playbackTimer = _host.DispatcherQueue?.CreateTimer();
        if (_playbackTimer is not null)
        {
            _playbackTimer.IsRepeating = false;
            _playbackTimer.Interval = TimeSpan.FromMilliseconds(playThresholdMs);
            _playbackTimer.Tick += (_, _) =>
            {
                if (gen != _generation || _phase != MorphPhase.Entering) return;
                transitionView.OnEnterPlaybackThresholdReached();
            };
            _playbackTimer.Start();
        }

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeBatch = batch;
        _batchHandler = (_, _) =>
        {
            if (gen != _generation || _phase != MorphPhase.Entering) return;
            CancelBatch();
            _phase = MorphPhase.OpenedSteady;
            ClearClipAndOverlays();
            transitionView.CompleteEnterTransition();
            _onEnterCompleted?.Invoke();
            _onEnterCompleted = null;
        };
        batch.Completed += _batchHandler;

        using var enterCurve = Motion.CreateBezierEase(compositor, MotionProfile.MediaMorphEnterCurve);
        using var fadeOutEase = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverExitCurve);
        using var chromeRevealEase = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);
        using var linear = compositor.CreateLinearEasingFunction();

        var startOff = new Vector2((float)bounds.X, (float)bounds.Y);
        var endOff = Vector2.Zero;
        var startSize = new Vector2((float)Math.Max(1.0, bounds.Width), (float)Math.Max(1.0, bounds.Height));
        var endSize = new Vector2((float)fullW, (float)fullH);
        var startR = new Vector2((float)Math.Max(4.0, origin.CardRadius.TopLeft), (float)Math.Max(4.0, origin.CardRadius.TopLeft));

        // 1) 容器外框几何：单段强减速“快起长收”，零机械换挡
        using (var offAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            offAnim.InsertKeyFrame(0f, startOff);
            offAnim.InsertKeyFrame(1f, endOff, enterCurve);
            offAnim.Duration = morphDur;
            offAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Offset", offAnim);
        }
        using (var sizeAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            sizeAnim.InsertKeyFrame(0f, startSize);
            sizeAnim.InsertKeyFrame(1f, endSize, enterCurve);
            sizeAnim.Duration = morphDur;
            sizeAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Size", sizeAnim);
        }
        using (var radAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            radAnim.InsertKeyFrame(0f, startR);
            radAnim.InsertKeyFrame(1f, Vector2.Zero, enterCurve);
            radAnim.Duration = morphDur;
            radAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("CornerRadius", radAnim);
        }

        // 2) 卡片内容快照（使用同源单段曲线等比缩放与左上角位移，并于前 0.36 丝滑淡出）
        if (_snapshotImage is not null && _snapshotImage.Visibility == Visibility.Visible)
        {
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            var snapStartOff = new Vector3((float)bounds.X, (float)bounds.Y, 0f);
            var snapEndScale = (float)(Math.Max(1.0, fullW) / Math.Max(1.0, bounds.Width));
            using (var snapTrans = compositor.CreateVector3KeyFrameAnimation())
            {
                snapTrans.InsertKeyFrame(0f, snapStartOff);
                snapTrans.InsertKeyFrame(1f, Vector3.Zero, enterCurve);
                snapTrans.Duration = morphDur;
                snapTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                sv.StartAnimation("Translation", snapTrans);
            }
            using (var snapScale = compositor.CreateVector3KeyFrameAnimation())
            {
                snapScale.InsertKeyFrame(0f, Vector3.One);
                snapScale.InsertKeyFrame(1f, new Vector3(snapEndScale, snapEndScale, 1f), enterCurve);
                snapScale.Duration = morphDur;
                snapScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                sv.StartAnimation("Scale", snapScale);
            }
            using (var snapOp = compositor.CreateScalarKeyFrameAnimation())
            {
                snapOp.InsertKeyFrame(0f, 1f);
                snapOp.InsertKeyFrame(MotionProfile.MediaMorphEnterContentFadeRatio, 0f, fadeOutEase);
                snapOp.InsertKeyFrame(1f, 0f);
                snapOp.Duration = morphDur;
                snapOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                sv.StartAnimation("Opacity", snapOp);
            }
        }

        // 3) 同源圆角矩形动态描边：前 55% 期间实时贴合容器外廓并柔和消隐
        if (_outlineShapeVisual is not null)
        {
            using var outOp = compositor.CreateScalarKeyFrameAnimation();
            outOp.InsertKeyFrame(0f, 1f);
            outOp.InsertKeyFrame(MotionProfile.MediaMorphOutlineEnterFadeRatio, 0f, fadeOutEase);
            outOp.InsertKeyFrame(1f, 0f);
            outOp.Duration = morphDur;
            outOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _outlineShapeVisual.StartAnimation("Opacity", outOp);
        }

        // 4) 媒体画布层：与容器共享同一单段曲线自动态 startScale 丝滑放大归位，前 0.38 完成交叉溶解
        using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
        {
            mediaOp.InsertKeyFrame(0f, 0f);
            mediaOp.InsertKeyFrame(MotionProfile.MediaMorphEnterMediaRevealRatio, 1f, chromeRevealEase);
            mediaOp.InsertKeyFrame(1f, 1f);
            mediaOp.Duration = morphDur;
            mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Opacity", mediaOp);
        }
        using (var mediaTrans = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaTrans.InsertKeyFrame(0f, new Vector3(deltaX, deltaY, 0f));
            mediaTrans.InsertKeyFrame(1f, Vector3.Zero, enterCurve);
            mediaTrans.Duration = morphDur;
            mediaTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Translation", mediaTrans);
        }
        using (var mediaScale = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaScale.InsertKeyFrame(0f, new Vector3(startScale, startScale, 1f));
            mediaScale.InsertKeyFrame(1f, Vector3.One, enterCurve);
            mediaScale.Duration = morphDur;
            mediaScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Scale", mediaScale);
        }

        // 5) 底层主界面极轻柔 GPU 景深退让（全屏遮挡结束后在 Complete 及时复位）
        using (var bgScale = compositor.CreateVector3KeyFrameAnimation())
        {
            bgScale.InsertExpressionKeyFrame(0f, "this.StartingValue");
            bgScale.InsertKeyFrame(1f, new Vector3(0.985f, 0.985f, 1f), enterCurve);
            bgScale.Duration = morphDur;
            bgScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            bgVisual.StartAnimation("Scale", bgScale);
        }
        using (var bgOp = compositor.CreateScalarKeyFrameAnimation())
        {
            bgOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            bgOp.InsertKeyFrame(1f, 0.86f, enterCurve);
            bgOp.Duration = morphDur;
            bgOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            bgVisual.StartAnimation("Opacity", bgOp);
        }

        // 6) UI 控件层：从约 0.45 进度起自然淡入并轻微上浮至尾段结束（totalMs = 510ms / Light 340ms）
        var tStartTotal = (float)(playThresholdMs / (double)totalMs);
        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            using (var cop = compositor.CreateScalarKeyFrameAnimation())
            {
                cop.InsertKeyFrame(0f, 0f);
                cop.InsertKeyFrame(tStartTotal, 0f, linear);
                cop.InsertKeyFrame(1f, 1f, chromeRevealEase);
                cop.Duration = totalDur;
                cop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Opacity", cop);
            }
            using (var ctrans = compositor.CreateVector3KeyFrameAnimation())
            {
                ctrans.InsertKeyFrame(0f, new Vector3(0f, 8f, 0f));
                ctrans.InsertKeyFrame(tStartTotal, new Vector3(0f, 8f, 0f), linear);
                ctrans.InsertKeyFrame(1f, Vector3.Zero, chromeRevealEase);
                ctrans.Duration = totalDur;
                ctrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Translation", ctrans);
            }
        }

        batch.End();
    }

    private void LaunchExitAnimations(
        long gen,
        IMediaTransitionView transitionView,
        Rect targetRect,
        double fullW,
        double fullH,
        bool wasMidEnter,
        long elapsedEnterMs)
    {
        _activeFullW = fullW;
        _activeFullH = fullH;

        var isLight = Motion.QualityLevel == MotionQualityLevel.Light;
        var fullEnterMs = isLight ? MotionProfile.MediaMorphEnterDurationLight : MotionProfile.MediaMorphEnterDuration;
        var fullExitMs = isLight ? MotionProfile.MediaMorphExitDurationLight : MotionProfile.MediaMorphExitDuration;
        var enterProgress = wasMidEnter
            ? Math.Clamp(elapsedEnterMs / (double)fullEnterMs, 0.12, 1.0)
            : 1.0;
        var exitMs = wasMidEnter
            ? Math.Max(160, (int)Math.Round(fullExitMs * Math.Clamp(enterProgress + 0.25, 0.50, 1.0)))
            : fullExitMs;
        var exitDur = TimeSpan.FromMilliseconds(exitMs);

        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        var clipGeo = _clipGeometry!;

        var deltaX = (float)((targetRect.X + targetRect.Width * 0.5) - (fullW * 0.5));
        var deltaY = (float)((targetRect.Y + targetRect.Height * 0.5) - (fullH * 0.5));
        var exitStartScale = ComputeStartMediaScale(targetRect, fullW, fullH);

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);

        ElementCompositionPreview.SetIsTranslationEnabled(_backgroundHost, true);
        var bgVisual = ElementCompositionPreview.GetElementVisual(_backgroundHost);
        bgVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        if (!wasMidEnter)
        {
            // 稳态退出前将前景全遮挡下的底层置回退让起手值，再从 this.StartingValue 丝滑弹回 1.0
            bgVisual.StopAnimation("Scale");
            bgVisual.StopAnimation("Opacity");
            bgVisual.Scale = new Vector3(0.985f, 0.985f, 1f);
            bgVisual.Opacity = 0.86f;
        }

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeBatch = batch;
        _batchHandler = (_, _) =>
        {
            if (gen != _generation || _phase != MorphPhase.Exiting) return;
            var finalize = _pendingFinalizeClose;
            _pendingFinalizeClose = null;
            CancelBatch();
            _phase = MorphPhase.Idle;
            _origin?.SetSourceCardOpacity(1f);
            _origin = null;
            _activeContent = null;
            ClearClipAndOverlays(keepTransparent: true);
            try { finalize?.Invoke(); } catch { }
        };
        batch.Completed += _batchHandler;

        using var exitCurve = Motion.CreateBezierEase(compositor, MotionProfile.MediaMorphExitCurve);
        using var chromeExitEase = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverExitCurve);
        using var linear = compositor.CreateLinearEasingFunction();

        var cardOff = new Vector2((float)targetRect.X, (float)targetRect.Y);
        var cardSize = new Vector2((float)Math.Max(1.0, targetRect.Width), (float)Math.Max(1.0, targetRect.Height));
        var cardR = new Vector2((float)Math.Max(4.0, _origin!.CardRadius.TopLeft), (float)Math.Max(4.0, _origin.CardRadius.TopLeft));

        // 1) 容器几何：单段强减速立即收缩归位，全程从 this.StartingValue 起手保证中途打断零跳变
        using (var offAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            offAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            offAnim.InsertKeyFrame(1f, cardOff, exitCurve);
            offAnim.Duration = exitDur;
            offAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Offset", offAnim);
        }
        using (var sizeAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            sizeAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            sizeAnim.InsertKeyFrame(1f, cardSize, exitCurve);
            sizeAnim.Duration = exitDur;
            sizeAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Size", sizeAnim);
        }
        using (var radAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            radAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            radAnim.InsertKeyFrame(1f, cardR, exitCurve);
            radAnim.Duration = exitDur;
            radAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("CornerRadius", radAnim);
        }

        // 2) UI 控件层：在前 ~38% 时段迅速清场淡出并轻柔下沉，避免缩放中视觉杂乱
        var chromeExitDur = TimeSpan.FromMilliseconds(Math.Max(55, (int)Math.Round(exitMs * 0.38)));
        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            using (var cop = compositor.CreateScalarKeyFrameAnimation())
            {
                cop.InsertExpressionKeyFrame(0f, "this.StartingValue");
                cop.InsertKeyFrame(1f, 0f, chromeExitEase);
                cop.Duration = chromeExitDur;
                cop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Opacity", cop);
            }
            using (var ctrans = compositor.CreateVector3KeyFrameAnimation())
            {
                ctrans.InsertExpressionKeyFrame(0f, "this.StartingValue");
                ctrans.InsertKeyFrame(1f, new Vector3(0f, 6f, 0f), chromeExitEase);
                ctrans.Duration = chromeExitDur;
                ctrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Translation", ctrans);
            }
        }

        // 3) 卡片底色与实体兜底垫板先柔和就位，承接媒体淡出
        if (_solidBasePlate is not null)
        {
            var bv = ElementCompositionPreview.GetElementVisual(_solidBasePlate);
            using var bop = compositor.CreateScalarKeyFrameAnimation();
            bop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            bop.InsertKeyFrame(0.28f, 1f, linear);
            bop.InsertKeyFrame(1f, 1f);
            bop.Duration = exitDur;
            bop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            bv.StartAnimation("Opacity", bop);
        }
        if (_backdropProxy is not null)
        {
            var pv = ElementCompositionPreview.GetElementVisual(_backdropProxy);
            using var pop = compositor.CreateScalarKeyFrameAnimation();
            pop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            pop.InsertKeyFrame(0.38f, 1f, exitCurve);
            pop.InsertKeyFrame(1f, 1f);
            pop.Duration = exitDur;
            pop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Opacity", pop);
        }

        // 4) 同源动态描边：退场后半段柔和浮现贴合原卡片边框（若入场前段被打断则直接平滑升至 1）
        if (_outlineShapeVisual is not null)
        {
            using var oop = compositor.CreateScalarKeyFrameAnimation();
            oop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterProgress >= 0.45)
            {
                oop.InsertKeyFrame(MotionProfile.MediaMorphExitSnapshotRevealStartRatio, 0.12f, linear);
            }
            oop.InsertKeyFrame(1f, 1f, exitCurve);
            oop.Duration = exitDur;
            oop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _outlineShapeVisual.StartAnimation("Opacity", oop);
        }

        // 5) 媒体层同步缩回动态 startScale 并移向卡片中心，后半段自然淡出交棒给回显卡片快照
        using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
        {
            mediaOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterProgress >= 0.50)
            {
                mediaOp.InsertKeyFrame(0.36f, 1f, linear);
                mediaOp.InsertKeyFrame(0.90f, 0f, exitCurve);
            }
            else
            {
                mediaOp.InsertKeyFrame(0.75f, 0f, exitCurve);
            }
            mediaOp.InsertKeyFrame(1f, 0f);
            mediaOp.Duration = exitDur;
            mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Opacity", mediaOp);
        }
        using (var mediaTrans = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaTrans.InsertExpressionKeyFrame(0f, "this.StartingValue");
            mediaTrans.InsertKeyFrame(1f, new Vector3(deltaX, deltaY, 0f), exitCurve);
            mediaTrans.Duration = exitDur;
            mediaTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Translation", mediaTrans);
        }
        using (var mediaScale = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaScale.InsertExpressionKeyFrame(0f, "this.StartingValue");
            mediaScale.InsertKeyFrame(1f, new Vector3(exitStartScale, exitStartScale, 1f), exitCurve);
            mediaScale.Duration = exitDur;
            mediaScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Scale", mediaScale);
        }

        // 6) 原卡片内容快照（以同源单段曲线从当前值等比缩回目标卡片位）：在 0.45→1.0 平滑接管，早段打断则直接平滑回显
        if (_snapshotImage is not null && _snapshotImage.Visibility == Visibility.Visible)
        {
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            var targetOff3 = new Vector3((float)targetRect.X, (float)targetRect.Y, 0f);
            using (var snapTrans = compositor.CreateVector3KeyFrameAnimation())
            {
                snapTrans.InsertExpressionKeyFrame(0f, "this.StartingValue");
                snapTrans.InsertKeyFrame(1f, targetOff3, exitCurve);
                snapTrans.Duration = exitDur;
                snapTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                sv.StartAnimation("Translation", snapTrans);
            }
            using (var snapScale = compositor.CreateVector3KeyFrameAnimation())
            {
                snapScale.InsertExpressionKeyFrame(0f, "this.StartingValue");
                snapScale.InsertKeyFrame(1f, Vector3.One, exitCurve);
                snapScale.Duration = exitDur;
                snapScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                sv.StartAnimation("Scale", snapScale);
            }
            using (var snapOp = compositor.CreateScalarKeyFrameAnimation())
            {
                snapOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                if (!wasMidEnter || enterProgress >= 0.45)
                {
                    snapOp.InsertKeyFrame(MotionProfile.MediaMorphExitSnapshotRevealStartRatio, 0f, linear);
                }
                snapOp.InsertKeyFrame(0.96f, 1f, exitCurve);
                snapOp.InsertKeyFrame(1f, 1f);
                snapOp.Duration = exitDur;
                snapOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                sv.StartAnimation("Opacity", snapOp);
            }
        }

        // 7) 底层主界面景深从当前值平滑回弹到 1.0
        using (var bgScale = compositor.CreateVector3KeyFrameAnimation())
        {
            bgScale.InsertExpressionKeyFrame(0f, "this.StartingValue");
            bgScale.InsertKeyFrame(1f, Vector3.One, exitCurve);
            bgScale.Duration = exitDur;
            bgScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            bgVisual.StartAnimation("Scale", bgScale);
        }
        using (var bgOp = compositor.CreateScalarKeyFrameAnimation())
        {
            bgOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            bgOp.InsertKeyFrame(1f, 1f, exitCurve);
            bgOp.Duration = exitDur;
            bgOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            bgVisual.StartAnimation("Opacity", bgOp);
        }

        batch.End();
    }

    private void ClearClipAndOverlays(bool keepTransparent = false)
    {
        _activeFullW = 0;
        _activeFullH = 0;

        if (_solidBasePlate is not null) _solidBasePlate.Visibility = Visibility.Collapsed;
        if (_backdropProxy is not null) _backdropProxy.Visibility = Visibility.Collapsed;
        ResetSnapshotVisual();
        if (_snapshotImage is not null)
        {
            _snapshotImage.Visibility = Visibility.Collapsed;
            _snapshotImage.Source = null;
        }
        if (_outlineShapeVisual is not null)
        {
            try
            {
                _outlineShapeVisual.StopAnimation("Opacity");
                _outlineShapeVisual.Opacity = 0f;
            }
            catch { }
        }
        if (_outlineBorder is not null) _outlineBorder.Visibility = Visibility.Collapsed;

        ResetBackgroundHostVisual();

        _host.IsHitTestVisible = true;
        _host.Background = keepTransparent ? TransparentBrush : _defaultHostBackground;

        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
            hostVisual.Clip = null;
        }
        catch { }
    }

    private static void ResetMediaViewVisuals(IMediaTransitionView tv)
    {
        try
        {
            var mv = ElementCompositionPreview.GetElementVisual(tv.TransitionMediaLayer);
            mv.StopAnimation("Opacity");
            mv.StopAnimation("Translation");
            mv.StopAnimation("Scale");
            mv.Opacity = 1f;
            mv.Scale = Vector3.One;
            mv.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }

        foreach (var chrome in tv.TransitionChromeElements)
        {
            try
            {
                var cv = ElementCompositionPreview.GetElementVisual(chrome);
                cv.StopAnimation("Opacity");
                cv.StopAnimation("Translation");
                cv.Opacity = 1f;
                cv.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }
        }
    }

    private void UnhookPendingLayout()
    {
        if (_layoutFallbackTimer is not null)
        {
            try { _layoutFallbackTimer.Stop(); } catch { }
            _layoutFallbackTimer = null;
        }
        if (_layoutHandler is not null)
        {
            _host.LayoutUpdated -= _layoutHandler;
            _layoutHandler = null;
        }
        if (_loadedHandler is not null && _activeContent is not null)
        {
            _activeContent.Loaded -= _loadedHandler;
            _loadedHandler = null;
        }
    }

    private void StopPlaybackTimer()
    {
        if (_playbackTimer is not null)
        {
            try { _playbackTimer.Stop(); } catch { }
            _playbackTimer = null;
        }
    }

    private void CancelBatch()
    {
        var batch = _activeBatch;
        var handler = _batchHandler;
        _activeBatch = null;
        _batchHandler = null;
        if (batch is null) return;
        try
        {
            if (handler is not null) batch.Completed -= handler;
            batch.Dispose();
        }
        catch { }
    }

    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
}
