using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>Chrome 控件层的独立过渡描述：关联视觉节点及其收起方向偏移量。</summary>
public readonly record struct ChromeTransitionSpec(FrameworkElement Element, Vector3 HiddenOffset);

/// <summary>
/// 媒体视图提供封面落点、画面层和控制层。
/// </summary>
internal interface IMediaTransitionView
{
    FrameworkElement TransitionMediaLayer { get; }
    IReadOnlyList<FrameworkElement> TransitionChromeElements { get; }
    IReadOnlyList<ChromeTransitionSpec> TransitionChromeSpecs =>
        TransitionChromeElements.Select(el => new ChromeTransitionSpec(el, new Vector3(0f, 8f, 0f))).ToArray();
    Rect? ResolveHeroTargetRect(FrameworkElement hostArea, Size hostSize);
    CornerRadius HeroTargetCornerRadius { get; }
    Stretch HeroImageStretch { get; }
    FrameworkElement? TransitionHeroRealElement { get; }
    bool CanTakeOverHeroOnExit => false;
    void PrepareHeroElementForTakeover(bool exitMode) { }
    ImageSource? ResolveExitHeroImageSource();
    void PrepareForEnterTransition();
    void OnEnterPlaybackThresholdReached();
    void CompleteEnterTransition();
    void PrepareForExitTransition();
    void SetTransitionCoverPoster(ImageSource? source);
}

/// <summary>
/// 点击卡片打开内置播放器或查看器时同步零等待捕获的源卡片、源缩略图几何及材质样本。
/// </summary>
internal sealed class WorkspaceTransitionOrigin
{
    public WeakReference<FrameworkElement> SourceCard { get; }
    public WeakReference<FrameworkElement>? SourceThumbnail { get; }
    public Rect CardBounds { get; }
    public Rect? ThumbnailBounds { get; }
    public CornerRadius ThumbnailRadius { get; }
    public ImageSource? PreviewImage { get; }
    public Brush? CardBorderBrush { get; }
    public CornerRadius CardRadius { get; }
    /// <summary>仅当卡片内存在有效缩略图几何与图片源时才启用 Hero 飞行，否则自动退化为纯容器形变。</summary>
    public bool HasThumbnailOrigin =>
        ThumbnailBounds is { Width: >= 12, Height: >= 12 } && PreviewImage is not null;

    private WorkspaceTransitionOrigin(
        FrameworkElement card,
        Rect cardBounds,
        FrameworkElement? thumbnailElement,
        Rect? thumbnailBounds,
        CornerRadius thumbnailRadius,
        ImageSource? previewImage,
        Brush? cardBorderBrush,
        CornerRadius cardRadius)
    {
        SourceCard = new WeakReference<FrameworkElement>(card);
        SourceThumbnail = thumbnailElement is not null ? new WeakReference<FrameworkElement>(thumbnailElement) : null;
        CardBounds = cardBounds;
        ThumbnailBounds = thumbnailBounds;
        ThumbnailRadius = thumbnailRadius;
        PreviewImage = previewImage;
        CardBorderBrush = cardBorderBrush;
        CardRadius = cardRadius;
    }

    public static WorkspaceTransitionOrigin? TryCapture(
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

            var thumbInfo = MediaWindowCoordinator.ExtractLoadedCardThumbnailInfo(sourceCard, hostArea, previewImage);
            var cardBorder = (sourceCard as Border)?.BorderBrush
                ?? WindowMaterialPalette.ResolveThemeBrush(sourceCard, "OmniCardBorderBrush");
            var radius = (sourceCard as Border)?.CornerRadius ?? new CornerRadius(6);

            // 若卡片内未找到有效可见缩略图容器，不凭空构造缩略图区域，以遵循无图卡片纯容器降级原则
            var resolvedPreview = thumbInfo.Bounds is not null ? (thumbInfo.ImageSource ?? previewImage) : previewImage;

            return new WorkspaceTransitionOrigin(
                sourceCard,
                bounds,
                thumbInfo.TargetElement,
                thumbInfo.Bounds,
                thumbInfo.CornerRadius,
                resolvedPreview,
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

    /// <summary>退场时动态重新测量源缩略图最新位置，兼容列表滚动、窗口大小微调与虚拟化回收降级。</summary>
    public Rect ResolveThumbnailTargetRect(FrameworkElement hostArea, Rect? fallbackCardRect = null)
    {
        var cardRect = fallbackCardRect ?? ResolveTargetRect(hostArea);
        if (SourceThumbnail is not null &&
            SourceThumbnail.TryGetTarget(out var thumb) &&
            thumb.IsLoaded &&
            hostArea.IsLoaded &&
            thumb.ActualWidth >= 12 &&
            thumb.ActualHeight >= 12)
        {
            try
            {
                var pt = thumb.TransformToVisual(hostArea).TransformPoint(new Point(0, 0));
                if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y) &&
                    pt.Y + thumb.ActualHeight >= -60 && pt.Y <= hostArea.ActualHeight + 60)
                {
                    return new Rect(pt.X, pt.Y, thumb.ActualWidth, thumb.ActualHeight);
                }
            }
            catch { }
        }

        // 若缩略图控件已因滚动被回收或不可见，保持其相对卡片的原始偏移回落，无原始记录时退化到卡片左侧估算槽位
        if (ThumbnailBounds is { Width: >= 12, Height: >= 12 } origThumb)
        {
            var relX = Math.Clamp(origThumb.X - CardBounds.X, 4.0, Math.Max(4.0, cardRect.Width - origThumb.Width));
            var relY = Math.Clamp(origThumb.Y - CardBounds.Y, 4.0, Math.Max(4.0, cardRect.Height - origThumb.Height));
            return new Rect(cardRect.X + relX, cardRect.Y + relY, origThumb.Width, origThumb.Height);
        }

        var estW = Math.Clamp(80.0, 24.0, Math.Max(24.0, cardRect.Width * 0.35));
        var estH = Math.Clamp(50.0, 20.0, Math.Max(20.0, cardRect.Height - 16.0));
        return new Rect(
            cardRect.X + 16.0,
            cardRect.Y + Math.Max(8.0, (cardRect.Height - estH) * 0.5),
            estW,
            estH);
    }

}

/// <summary>真实卡片留在列表中，工作区圆角裁剪与封面使用同一进度，淡入淡出只发生在交接端。</summary>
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

    private Border? _backgroundScrim;
    private float ScrimOpacity => _host.ActualTheme == ElementTheme.Light
        ? MotionProfile.MediaMorphBackgroundScrimOpacity * 0.5f
        : MotionProfile.MediaMorphBackgroundScrimOpacity;
    private Border? _heroHost;
    private Image? _heroImage;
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
    private CompositionRoundedRectangleGeometry? _heroClipGeometry;
    private CompositionGeometricClip? _heroClip;
    private CompositionRoundedRectangleGeometry? _heroRealClipGeometry;
    private CompositionGeometricClip? _heroRealClip;
    private ShapeVisual? _outlineShapeVisual;
    private CompositionSpriteShape? _outlineShape;
    private CompositionColorBrush? _outlineStrokeBrush;

    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _batchHandler;
    private DispatcherQueueTimer? _settleTimer;
    private DispatcherQueueTimer? _playbackTimer;
    private DispatcherQueueTimer? _layoutFallbackTimer;
    private EventHandler<object>? _layoutHandler;
    private RoutedEventHandler? _loadedHandler;
    private long _enterStartTickMs;
    private double _activeFullW;
    private double _activeFullH;
    private double _activeHeroW;
    private double _activeHeroH;
    private FrameworkElement? _activeHeroRealElement;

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

        if (_phase is MorphPhase.EnteringWaitLayout or MorphPhase.Entering)
        {
            var tv = _activeContent as IMediaTransitionView;
            var needsPlayback = _phase == MorphPhase.EnteringWaitLayout || _playbackTimer?.IsRunning == true;
            ForceSettleImmediate(runPendingClose: false);
            if (needsPlayback) tv?.OnEnterPlaybackThresholdReached();
            tv?.CompleteEnterTransition();
        }
        else if (_phase == MorphPhase.Exiting)
        {
            ForceSettleImmediate(runPendingClose: true);
        }
    }

    private void EnsureTemplateParts()
    {
        if (_backgroundScrim is null && _host.Parent is DependencyObject parentHost)
        {
            _backgroundScrim = FindByName<Border>(parentHost, "MorphBackgroundScrim");
        }
        if (_templatePartsResolved && _heroHost is not null) return;
        _host.ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(_host) > 0 &&
            VisualTreeHelper.GetChild(_host, 0) is DependencyObject root)
        {
            _heroHost = FindByName<Border>(root, "MorphHeroHost");
            _heroImage = FindByName<Image>(root, "MorphHeroImage");
            _outlineBorder = FindByName<Border>(root, "MorphOutline");
            _templatePartsResolved = _heroHost is not null && _heroImage is not null;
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

    /// <summary>强制即时结束当前一切进出动画并 100% 复位宿主、Hero 层、1:1 文本层、暗色遮罩与原卡片。</summary>
    public void ForceSettleImmediate(bool runPendingClose = true)
    {
        var pendingClose = _pendingFinalizeClose;
        _pendingFinalizeClose = null;
        _onEnterCompleted = null;
        _generation++;

        CancelAnimations(resetBackground: true);

        if (runPendingClose && pendingClose is null)
        {
            _origin = null;
            _activeContent = null;
        }

        if (_activeContent is IMediaTransitionView tv)
        {
            ResetMediaViewVisuals(tv);
        }

        if (runPendingClose && pendingClose is not null)
        {
            _origin = null;
            _activeContent = null;
            _phase = MorphPhase.Idle;
            try { pendingClose(); } catch { }
            ClearClipAndOverlays(keepTransparent: false);
            return;
        }

        ClearClipAndOverlays(keepTransparent: !runPendingClose);
        _phase = runPendingClose ? MorphPhase.Idle : MorphPhase.OpenedSteady;
    }

    // 先锁住首帧，再挂入内容。XAML 初次挂载可能在 Loaded 前提交一次全尺寸画面。
    public void StageEnter()
    {
        var visual = ElementCompositionPreview.GetElementVisual(_host);
        visual.StopAnimation("Opacity");
        visual.Opacity = 0f;
        _host.Background = TransparentBrush;
    }

    public bool TryBeginEnter(
        FrameworkElement content,
        WorkspaceTransitionOrigin? origin,
        Action? onEnterCompleted = null)
    {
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
        if (_heroHost is null || _heroImage is null)
        {
            _origin = null;
            _activeContent = content;
            _phase = MorphPhase.OpenedSteady;
            ClearClipAndOverlays();
            return false;
        }

        _origin = origin;
        _activeContent = content;
        _onEnterCompleted = onEnterCompleted;
        _phase = MorphPhase.EnteringWaitLayout;
        var gen = ++_generation;

        if (origin.PreviewImage is not null)
        {
            transitionView.SetTransitionCoverPoster(origin.PreviewImage);
        }
        transitionView.PrepareForEnterTransition();

        // 在进入布局等待首帧渲染前先将媒体背景、控件层与实景占位层合成透明度归零，彻底杜绝首帧布局未就绪前瞬闪
        try
        {
            var mv = ElementCompositionPreview.GetElementVisual(transitionView.TransitionMediaLayer);
            mv.StopAnimation("Opacity");
            mv.Opacity = 0f;
            if (origin.HasThumbnailOrigin && transitionView.TransitionHeroRealElement is { } heroReal)
            {
                var hrv = ElementCompositionPreview.GetElementVisual(heroReal);
                hrv.StopAnimation("Opacity");
                hrv.Opacity = 0f;
            }
            foreach (var chrome in transitionView.TransitionChromeElements)
            {
                var cv = ElementCompositionPreview.GetElementVisual(chrome);
                cv.StopAnimation("Opacity");
                cv.Opacity = 0f;
            }
        }
        catch { }

        var refW = _host.ActualWidth > 32 ? _host.ActualWidth : _backgroundHost.ActualWidth;
        var refH = _host.ActualHeight > 32 ? _host.ActualHeight : _backgroundHost.ActualHeight;
        ApplyClipGeometry(origin.CardBounds, (float)Math.Max(4.0, origin.CardRadius.TopLeft));
        PrepareOverlayShell(origin, Math.Max(320, refW), Math.Max(240, refH));

        void Start(double width, double height)
        {
            UnhookPendingLayout();
            try { LaunchEnterAnimations(gen, transitionView, origin, width, height); }
            catch (Exception ex)
            {
                Services.AppServices.WriteCrashLog("Morph.Enter", ex);
                ForceSettleImmediate(runPendingClose: false);
                _origin = null;
                transitionView.OnEnterPlaybackThresholdReached();
                transitionView.CompleteEnterTransition();
            }
        }

        // LayoutUpdated 可能早于子树 Loaded，过早绑定会漏掉实景层的跟随动画。
        bool Ready() => content.IsLoaded && _host.IsLoaded &&
            transitionView.TransitionHeroRealElement is not { IsLoaded: false };

        void TryStart()
        {
            if (gen != _generation || _phase != MorphPhase.EnteringWaitLayout) return;
            var fullW = _host.ActualWidth > 32 ? _host.ActualWidth : _backgroundHost.ActualWidth;
            var fullH = _host.ActualHeight > 32 ? _host.ActualHeight : _backgroundHost.ActualHeight;
            if (!Ready() || fullW < 32 || fullH < 32 || content.ActualWidth < 1 || content.ActualHeight < 1) return;

            Start(fullW, fullH);
        }

        if (Ready() && content.ActualWidth > 0 && content.ActualHeight > 0 && _host.ActualWidth > 32 && _host.ActualHeight > 32)
        {
            Start(_host.ActualWidth, _host.ActualHeight);
        }
        else
        {
            _loadedHandler = (_, _) => TryStart();
            content.Loaded += _loadedHandler;
            _layoutHandler = (_, _) => TryStart();
            _host.LayoutUpdated += _layoutHandler;

            _layoutFallbackTimer = _host.DispatcherQueue?.CreateTimer();
            if (_layoutFallbackTimer is not null)
            {
                _layoutFallbackTimer.IsRepeating = false;
                _layoutFallbackTimer.Interval = TimeSpan.FromMilliseconds(48);
                _layoutFallbackTimer.Tick += (_, _) =>
                {
                    if (gen != _generation || _phase != MorphPhase.EnteringWaitLayout) return;
                    var fw = _host.ActualWidth > 16 ? _host.ActualWidth : Math.Max(320, _backgroundHost.ActualWidth);
                    var fh = _host.ActualHeight > 16 ? _host.ActualHeight : Math.Max(240, _backgroundHost.ActualHeight);
                    Start(fw, fh);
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
            // 未完成首帧布局即关闭时，保留当前裁剪与覆盖层直接反向收敛，避免硬清闪烁。
            UnhookPendingLayout();
        }

        EnsureTemplateParts();
        if (_heroHost is null || _heroImage is null)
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

        // 仅清理异步批与计时器，完整保留场景各层的实时 Composition 值供 this.StartingValue 无缝折返
        CancelAnimations(resetBackground: false);

        _onEnterCompleted = null;
        _pendingFinalizeClose = finalizeClose;
        _phase = MorphPhase.Exiting;
        var gen = ++_generation;

        var origin = _origin;
        var targetRect = origin.ResolveTargetRect(_host);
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

        var hostSize = new Size(fullW, fullH);
        // 若播放器/看图器内部图像已与屏幕当前展示完全对齐，由 _heroHost 使用同源图像零闪变接管并飞回卡片槽位；
        // 最后着陆段再顺滑溶解回原卡片缩略图（支持在播放器中切换曲目或照片后再关闭）。
        var canTakeover = !wasMidEnter && transitionView.CanTakeOverHeroOnExit;
        var exitHeroImg = canTakeover
            ? transitionView.ResolveExitHeroImageSource()
            : (origin.SourceThumbnail?.TryGetTarget(out var thumb) == true && thumb.IsLoaded
                ? (thumb as Image)?.Source ?? MediaWindowCoordinator.ExtractLoadedCardThumbnail(thumb)
                : null);
        exitHeroImg ??= transitionView.ResolveExitHeroImageSource() ?? origin.PreviewImage;
        var heroTargetRect = transitionView.ResolveHeroTargetRect(_host, hostSize);
        var useHeroFlight = (!wasMidEnter || _followingFlight) && exitHeroImg is not null && origin.HasThumbnailOrigin && heroTargetRect is { Width: >= 16, Height: >= 16 };
        var thumbTargetRect = useHeroFlight ? origin.ResolveThumbnailTargetRect(_host, targetRect) : default;

        try
        {
            EnsureOverlayElementsForExit(
                origin,
                transitionView,
                useHeroFlight,
                exitHeroImg,
                heroTargetRect ?? default,
                fullW,
                fullH,
                wasMidEnter,
                canTakeover);

            LaunchExitAnimations(
                gen,
                transitionView,
                targetRect,
                useHeroFlight,
                thumbTargetRect,
                fullW,
                fullH,
                wasMidEnter,
                elapsedEnterMs,
                canTakeover);
        }
        catch (Exception ex)
        {
            Services.AppServices.WriteCrashLog("Morph.Exit", ex);
            ForceSettleImmediate(runPendingClose: true);
        }
        return true;
    }

    private void CancelAnimations(bool resetBackground)
    {
        UnhookPendingLayout();
        CancelBatch();
        StopPlaybackTimer();
        if (resetBackground)
        {
            ResetBackgroundScrimVisual();
        }
    }

    private void ResetBackgroundScrimVisual()
    {
        if (_backgroundScrim is null) return;
        try
        {
            var sv = ElementCompositionPreview.GetElementVisual(_backgroundScrim);
            sv.StopAnimation("Opacity");
            sv.Opacity = 0f;
        }
        catch { }
        _backgroundScrim.Visibility = Visibility.Collapsed;
    }

    private void ResetHeroVisual()
    {
        _flight?.StopAnimation("Bounds");
        _flight?.StopAnimation("ScreenRadius");
        _activeHeroW = 0;
        _activeHeroH = 0;
        if (_activeHeroRealElement is { } realEl)
        {
            try
            {
                var rv = ElementCompositionPreview.GetElementVisual(realEl);
                if (_followingFlight)
                {
                    rv.SafeStopAnimation("Scale");
                    rv.SafeStopAnimation("Translation");
                    rv.Scale = Vector3.One;
                    rv.CenterPoint = _originalPivot;
                    rv.Properties.InsertVector3("Translation", Vector3.Zero);
                    rv.Clip = null;
                }
                rv.StopAnimation("Opacity");
                rv.Opacity = 1f;
            }
            catch { }
            _followingFlight = false;
            _activeHeroRealElement = null;
        }
        if (_heroRealClipGeometry is not null)
        {
            try
            {
                _heroRealClipGeometry.StopAnimation("Size");
                _heroRealClipGeometry.StopAnimation("Offset");
                _heroRealClipGeometry.StopAnimation("CornerRadius");
            }
            catch { }
        }
        if (_heroHost is null) return;
        try
        {
            var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
            hv.SafeStopAnimation("Opacity");
            hv.SafeStopAnimation("Translation");
            hv.SafeStopAnimation("Translation.X");
            hv.SafeStopAnimation("Translation.Y");
            hv.SafeStopAnimation("Scale");
            hv.Opacity = 0f;
            hv.Scale = Vector3.One;
            hv.Properties.InsertVector3("Translation", Vector3.Zero);
            hv.Clip = null;
        }
        catch { }
        if (_heroClipGeometry is not null)
        {
            try
            {
                _heroClipGeometry.StopAnimation("Offset");
                _heroClipGeometry.StopAnimation("CornerRadius");
                _heroClipGeometry.StopAnimation("Size");
                _heroClipGeometry.Offset = Vector2.Zero;
                _heroClipGeometry.CornerRadius = Vector2.Zero;
            }
            catch { }
        }
        if (_heroImage is not null) _heroImage.Source = null;
        _heroHost.Visibility = Visibility.Collapsed;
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
            // 外层 _geometricClip 沿圆角边界精确裁剪一半描边宽度，2px 线宽在内侧恰好呈现出 1px 清晰轮廓线
            _outlineShape.StrokeThickness = 2.0f;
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

    // 在屏幕坐标中插值矩形，按每一帧的等比缩放反求本地裁剪。
    // 避免独立插值缩放和局部圆角导致中途圆角膨胀、竖图越过卡片边缘。
    private CompositionPropertySet? _flight;
    private Vector3 _originalPivot;
    private bool _followingFlight;

    private static IEnumerable<ChromeTransitionSpec> ChromeSpecs(IMediaTransitionView view, bool hasFlight)
    {
        foreach (var spec in view.TransitionChromeSpecs) yield return spec;
        if (!hasFlight && view.TransitionHeroRealElement is { } placeholder)
            yield return new ChromeTransitionSpec(placeholder, Vector3.Zero);
    }

    private static IEnumerable<FrameworkElement> ChromeLayers(IMediaTransitionView view, bool hasFlight)
    {
        foreach (var element in view.TransitionChromeElements) yield return element;
        if (!hasFlight && view.TransitionHeroRealElement is { } placeholder)
            yield return placeholder;
    }

    private void AnimateFlight(Rect target, double radius, TimeSpan duration, CompositionEasingFunction ease)
    {
        if (_flight is not { } flight) return;
        using var rect = flight.Compositor.CreateVector4KeyFrameAnimation();
        rect.InsertExpressionKeyFrame(0, "this.StartingValue");
        rect.InsertKeyFrame(1, Frame(target), ease);
        rect.Duration = duration;
        flight.StartAnimation("Bounds", rect);
        using var corner = flight.Compositor.CreateScalarKeyFrameAnimation();
        corner.InsertExpressionKeyFrame(0, "this.StartingValue");
        corner.InsertKeyFrame(1, (float)radius, ease);
        corner.Duration = duration;
        flight.StartAnimation("ScreenRadius", corner);
    }

    private static Vector4 Frame(Rect rect) => new((float)rect.X, (float)rect.Y,
        (float)Math.Max(1, rect.Width), (float)Math.Max(1, rect.Height));

    private void ConfigureHeroForFlight(
        Compositor compositor,
        ImageSource imageSource,
        Stretch heroStretch,
        Rect heroTargetRect,
        Rect initialDisplayRect,
        CornerRadius initialDisplayRadius)
    {
        if (_heroHost is null || _heroImage is null) return;

        var heroW = Math.Max(16.0, heroTargetRect.Width);
        var heroH = Math.Max(16.0, heroTargetRect.Height);
        _activeHeroW = heroW;
        _activeHeroH = heroH;

        var extent = heroStretch == Stretch.UniformToFill && imageSource is Microsoft.UI.Xaml.Media.Imaging.BitmapSource bmp
            ? MotionProfile.MediaCoverExtent(heroW, heroH, bmp.PixelWidth, bmp.PixelHeight)
            : (Width: heroW, Height: heroH);
        _heroImage.Stretch = heroStretch;
        _heroImage.Source = imageSource;
        _heroHost.Background = TransparentBrush;
        _heroHost.Width = extent.Width;
        _heroHost.Height = extent.Height;
        _heroHost.Margin = new Thickness(0);
        _heroHost.HorizontalAlignment = HorizontalAlignment.Left;
        _heroHost.VerticalAlignment = VerticalAlignment.Top;
        _heroHost.Visibility = Visibility.Visible;

        ElementCompositionPreview.SetIsTranslationEnabled(_heroHost, true);
        var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
        hv.CenterPoint = Vector3.Zero;
        hv.SafeStopAnimation("Opacity");
        hv.SafeStopAnimation("Translation");
        hv.SafeStopAnimation("Translation.X");
        hv.SafeStopAnimation("Translation.Y");
        hv.SafeStopAnimation("Scale");

        _heroClipGeometry ??= compositor.CreateRoundedRectangleGeometry();
        var flight = _flight ??= compositor.CreatePropertySet();
        flight.InsertVector4("Bounds", Frame(initialDisplayRect));
        flight.InsertScalar("ScreenRadius", (float)initialDisplayRadius.TopLeft);
        flight.InsertVector2("Extent", new Vector2((float)extent.Width, (float)extent.Height));
        void Bind(CompositionObject owner, string property, string formula, Visual? heroRef = null)
        {
            using var expression = compositor.CreateExpressionAnimation(formula);
            expression.SetReferenceParameter("f", flight);
            if (heroRef is not null) expression.SetReferenceParameter("hero", heroRef);
            owner.StartAnimation(property, expression);
        }
        const string scale = "Max(f.Bounds.Z / f.Extent.X, f.Bounds.W / f.Extent.Y)";

        Bind(hv, "Scale", $"Vector3({scale}, {scale}, 1.0)");
        Bind(hv, "Translation", $"Vector3(f.Bounds.X + (f.Bounds.Z - f.Extent.X * {scale}) * 0.5, f.Bounds.Y + (f.Bounds.W - f.Extent.Y * {scale}) * 0.5, 0.0)");
        Bind(_heroClipGeometry, "Size", $"Vector2(f.Bounds.Z / {scale}, f.Bounds.W / {scale})");
        Bind(_heroClipGeometry, "Offset", $"Vector2((f.Extent.X - f.Bounds.Z / {scale}) * 0.5, (f.Extent.Y - f.Bounds.W / {scale}) * 0.5)");
        Bind(_heroClipGeometry, "CornerRadius", "Vector2(f.ScreenRadius / Max(0.05, hero.Scale.X), f.ScreenRadius / Max(0.05, hero.Scale.Y))", hv);
        // 真实画面和封面在交叉淡化期间共用同一条路径与裁剪框，避免移动的封面或非同比例底框压在/溢出静止画面。
        if (_activeHeroRealElement is { IsLoaded: true } real)
        {
            var center = new Point(heroTargetRect.X + heroW / 2, heroTargetRect.Y + heroH / 2);
            var local = _host.TransformToVisual(real).TransformPoint(center);
            ElementCompositionPreview.SetIsTranslationEnabled(real, true);
            var rv = ElementCompositionPreview.GetElementVisual(real);
            _originalPivot = rv.CenterPoint;
            _followingFlight = true;
            rv.CenterPoint = new Vector3((float)local.X, (float)local.Y, 0);
            flight.InsertVector2("Anchor", new Vector2((float)center.X, (float)center.Y));
            flight.InsertVector2("Stage", new Vector2((float)heroW, (float)heroH));
            flight.InsertVector2("LocalAnchor", new Vector2((float)local.X, (float)local.Y));
            const string stageScale = "Max(f.Bounds.Z / f.Stage.X, f.Bounds.W / f.Stage.Y)";
            Bind(rv, "Scale", $"Vector3({stageScale}, {stageScale}, 1.0)");
            Bind(rv, "Translation", "Vector3(f.Bounds.X + f.Bounds.Z * 0.5 - f.Anchor.X, f.Bounds.Y + f.Bounds.W * 0.5 - f.Anchor.Y, 0.0)");

            _heroRealClipGeometry ??= compositor.CreateRoundedRectangleGeometry();
            _heroRealClip ??= compositor.CreateGeometricClip(_heroRealClipGeometry);
            Bind(_heroRealClipGeometry, "Size", $"Vector2(f.Bounds.Z / {stageScale}, f.Bounds.W / {stageScale})");
            Bind(_heroRealClipGeometry, "Offset", $"Vector2(f.LocalAnchor.X - (f.Bounds.Z / {stageScale}) * 0.5, f.LocalAnchor.Y - (f.Bounds.W / {stageScale}) * 0.5)");
            Bind(_heroRealClipGeometry, "CornerRadius", "Vector2(f.ScreenRadius / Max(0.05, hero.Scale.X), f.ScreenRadius / Max(0.05, hero.Scale.Y))", rv);
            rv.Clip = _heroRealClip;
        }
        hv.Opacity = 1f;
        _heroClip ??= compositor.CreateGeometricClip(_heroClipGeometry);
        hv.Clip = _heroClip;
    }

    private void PrepareOverlayShell(WorkspaceTransitionOrigin origin, double fullW, double fullH)
    {
        _host.Background = TransparentBrush;
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;

        if (_backgroundScrim is not null)
        {
            _backgroundScrim.Visibility = Visibility.Visible;
            var sv = ElementCompositionPreview.GetElementVisual(_backgroundScrim);
            sv.StopAnimation("Opacity");
            sv.Opacity = 0f;
        }

        if (_outlineBorder is not null)
        {
            EnsureOutlineShape(compositor, origin.CardBorderBrush, fullW, fullH);
            if (_outlineShapeVisual is not null)
            {
                _outlineShapeVisual.StopAnimation("Opacity");
                _outlineShapeVisual.Opacity = 1f;
            }
        }
    }

    private void EnsureOverlayElementsForExit(
        WorkspaceTransitionOrigin origin,
        IMediaTransitionView transitionView,
        bool useHeroFlight,
        ImageSource? exitHeroImg,
        Rect heroTargetRect,
        double fullW,
        double fullH,
        bool wasMidEnter,
        bool canTakeover)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
        if (_backgroundScrim is not null)
        {
            _backgroundScrim.Visibility = Visibility.Visible;
            if (!wasMidEnter)
            {
                var sv = ElementCompositionPreview.GetElementVisual(_backgroundScrim);
                sv.StopAnimation("Opacity");
                sv.Opacity = ScrimOpacity;
            }
        }
        _activeHeroRealElement = transitionView.TransitionHeroRealElement;
        if (useHeroFlight && _heroHost is not null && _heroImage is not null && exitHeroImg is not null)
        {
            _heroImage.Stretch = transitionView.HeroImageStretch;
            if (!wasMidEnter || _heroHost.Visibility != Visibility.Visible || _activeHeroW < 16 || _activeHeroH < 16)
            {
                ConfigureHeroForFlight(
                    compositor,
                    exitHeroImg,
                    transitionView.HeroImageStretch,
                    heroTargetRect,
                    heroTargetRect,
                    transitionView.HeroTargetCornerRadius);
                var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
                if (canTakeover)
                {
                    hv.Opacity = 1f;
                    transitionView.PrepareHeroElementForTakeover(exitMode: true);
                }
                else
                {
                    hv.Opacity = 0f;
                }
            }
            else
            {
                _heroImage.Source ??= exitHeroImg;
            }
        }
        else if (!wasMidEnter)
        {
            ResetHeroVisual();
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
        var totalMs = Math.Max(morphMs, morphMs + tailMs);

        var morphDur = TimeSpan.FromMilliseconds(morphMs);
        var totalDur = TimeSpan.FromMilliseconds(totalMs);
        var bounds = origin.CardBounds;

        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        var clipGeo = _clipGeometry!;
        EnsureOutlineShape(compositor, origin.CardBorderBrush, fullW, fullH);

        // 布局完成帧再次精准解析 Hero 实景目标位置，确保与 view 排版一像素不差
        var heroTargetRect = transitionView.ResolveHeroTargetRect(_host, new Size(fullW, fullH));
        var useHero = origin.HasThumbnailOrigin && heroTargetRect is { Width: >= 16, Height: >= 16 };
        _activeHeroRealElement = transitionView.TransitionHeroRealElement;

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);

        mediaVisual.Scale = Vector3.One;
        mediaVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        mediaVisual.Opacity = 0f;
        if (useHero)
        {
            ConfigureHeroForFlight(
                compositor,
                origin.PreviewImage!,
                transitionView.HeroImageStretch,
                heroTargetRect!.Value,
                origin.ThumbnailBounds!.Value,
                origin.ThumbnailRadius);
            if (_activeHeroRealElement is not null)
            {
                var rv = ElementCompositionPreview.GetElementVisual(_activeHeroRealElement);
                rv.StopAnimation("Opacity");
                rv.Opacity = 0f;
            }
        }
        else
        {
            ResetHeroVisual();
        }

        foreach (var spec in ChromeSpecs(transitionView, useHero))
        {
            ElementCompositionPreview.SetIsTranslationEnabled(spec.Element, true);
            var cv = ElementCompositionPreview.GetElementVisual(spec.Element);
            cv.StopAnimation("Opacity");
            cv.StopAnimation("Translation");
            cv.Opacity = 0f;
            cv.Properties.InsertVector3("Translation", spec.HiddenOffset);
        }

        // 在中段切层窗口同步点恢复音视频开播与控件可交互性
        var playThresholdMs = Math.Max(40, (int)Math.Round(morphMs * MotionProfile.MediaMorphEnterPlaybackTriggerRatio));
        _playbackTimer = _host.DispatcherQueue?.CreateTimer();
        if (_playbackTimer is not null)
        {
            _playbackTimer.IsRepeating = false;
            _playbackTimer.Interval = TimeSpan.FromMilliseconds(playThresholdMs);
            _playbackTimer.Tick += (_, _) =>
            {
                if (gen != _generation || _phase != MorphPhase.Entering) return;
                _playbackTimer = null;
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
            if (_playbackTimer is not null)
            {
                StopPlaybackTimer();
                transitionView.OnEnterPlaybackThresholdReached();
            }
            _phase = MorphPhase.OpenedSteady;
            ClearClipAndOverlays(keepTransparent: true);
            transitionView.CompleteEnterTransition();
            _onEnterCompleted?.Invoke();
            _onEnterCompleted = null;
        };
        batch.Completed += _batchHandler;

        using var enterCurve = Motion.CreateBezierEase(compositor, MotionProfile.MediaMorphEnterCurve);
        using var fadeOutEase = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverExitCurve);
        using var chromeRevealEase = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);
        using var stepHold = compositor.CreateStepEasingFunction(1);

        var startOff = new Vector2((float)bounds.X, (float)bounds.Y);
        var endOff = Vector2.Zero;
        var startSize = new Vector2((float)Math.Max(1.0, bounds.Width), (float)Math.Max(1.0, bounds.Height));
        var endSize = new Vector2((float)fullW, (float)fullH);
        var startR = new Vector2((float)Math.Max(4.0, origin.CardRadius.TopLeft), (float)Math.Max(4.0, origin.CardRadius.TopLeft));

        // 1) 外框容器几何：起步即动 iOS 容器曲线，连续撑满全窗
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

        // 3) 同源 1px 动态描边：前 45% 期间贴合容器外廓柔和消隐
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

        // 只有媒体背景淡入。封面与宿主不再叠乘透明度，避免首帧发暗。
        using (var reveal = compositor.CreateScalarKeyFrameAnimation())
        {
            reveal.InsertKeyFrame(0f, 0f);
            reveal.InsertKeyFrame(MotionProfile.MediaMorphEnterMediaRevealEndRatio, 1f, fadeOutEase);
            reveal.InsertKeyFrame(1f, 1f);
            reveal.Duration = morphDur;
            mediaVisual.StartAnimation("Opacity", reveal);
        }

        if (useHero && _heroHost is not null)
        {
            var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
            AnimateFlight(heroTargetRect!.Value, transitionView.HeroTargetCornerRadius.TopLeft, morphDur, enterCurve);

            using (var heroOp = compositor.CreateScalarKeyFrameAnimation())
            {
                heroOp.InsertKeyFrame(0f, 1f);
                heroOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio, 1f, stepHold);
                heroOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeEndRatio, 0f, fadeOutEase);
                heroOp.InsertKeyFrame(1f, 0f, stepHold);
                heroOp.Duration = morphDur;
                heroOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Opacity", heroOp);
            }

            if (_activeHeroRealElement is not null)
            {
                var rv = ElementCompositionPreview.GetElementVisual(_activeHeroRealElement);
                using var realOp = compositor.CreateScalarKeyFrameAnimation();
                realOp.InsertKeyFrame(0f, 0f);
                realOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio - 0.1f, 0f, stepHold);
                realOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio, 1f, chromeRevealEase);
                realOp.InsertKeyFrame(1f, 1f, stepHold);
                realOp.Duration = morphDur;
                realOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                rv.StartAnimation("Opacity", realOp);
            }

        }

        // 仅轻微压暗露在裁剪框外的列表，浅色主题减半。
        if (_backgroundScrim is not null)
        {
            var sv = ElementCompositionPreview.GetElementVisual(_backgroundScrim);
            using var scrimOp = compositor.CreateScalarKeyFrameAnimation();
            scrimOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            scrimOp.InsertKeyFrame(1f, ScrimOpacity, enterCurve);
            scrimOp.Duration = morphDur;
            scrimOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            sv.StartAnimation("Opacity", scrimOp);
        }

        // 7) 控件层（TransitionChromeSpecs）：逐元素方向位移归位与容器同刻收尾，消除尾部拖尾
        var tChromeStart = Math.Clamp(MotionProfile.MediaMorphEnterPlayRevealRatio, 0f, 0.90f);
        foreach (var spec in ChromeSpecs(transitionView, useHero))
        {
            var cv = ElementCompositionPreview.GetElementVisual(spec.Element);
            using (var cop = compositor.CreateScalarKeyFrameAnimation())
            {
                cop.InsertKeyFrame(0f, 0f);
                cop.InsertKeyFrame(tChromeStart, 0f, stepHold);
                cop.InsertKeyFrame(1f, 1f, chromeRevealEase);
                cop.Duration = totalDur;
                cop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Opacity", cop);
            }
            using (var ctrans = compositor.CreateVector3KeyFrameAnimation())
            {
                ctrans.InsertKeyFrame(0f, spec.HiddenOffset);
                ctrans.InsertKeyFrame(tChromeStart, spec.HiddenOffset, stepHold);
                ctrans.InsertKeyFrame(1f, Vector3.Zero, chromeRevealEase);
                ctrans.Duration = totalDur;
                ctrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Translation", ctrans);
            }
        }

        // 首次提交前所有层的初值、裁剪和动画均已就绪。
        hostVisual.Opacity = 1f;
        ArmSettlement(gen, totalDur);
        batch.End();
    }

    private void LaunchExitAnimations(
        long gen,
        IMediaTransitionView transitionView,
        Rect targetRect,
        bool useHeroFlight,
        Rect thumbTargetRect,
        double fullW,
        double fullH,
        bool wasMidEnter,
        long elapsedEnterMs,
        bool canTakeover)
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
            ? Math.Max(130, (int)Math.Round(fullExitMs * Math.Clamp(enterProgress + 0.25, 0.55, 1.0)))
            : fullExitMs;
        var exitDur = TimeSpan.FromMilliseconds(exitMs);
        // 实景、封面与外框同时到位，再以静止画面交接，避免缩略图与移动中的封面重影。
        const float landing = MotionProfile.MediaMorphExitLandingRatio;
        var travelDur = useHeroFlight ? TimeSpan.FromMilliseconds(exitMs * landing) : exitDur;

        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        var clipGeo = _clipGeometry!;
        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeBatch = batch;
        _batchHandler = (_, _) =>
        {
            if (gen != _generation || _phase != MorphPhase.Exiting) return;
            var finalize = _pendingFinalizeClose;
            _pendingFinalizeClose = null;
            CancelBatch();
            _phase = MorphPhase.Idle;
            _origin = null;
            _activeContent = null;
            // 先折叠工作区，再清理裁剪与遮罩层。
            try { finalize?.Invoke(); } catch { }
            ClearClipAndOverlays(keepTransparent: true);
        };
        batch.Completed += _batchHandler;

        using var exitCurve = Motion.CreateBezierEase(compositor, MotionProfile.MediaMorphExitCurve);
        using var chromeExitEase = Motion.CreateBezierEase(compositor, new MotionBezier(0.12f, 0.92f, 0.24f, 1.0f));
        using var stepHold = compositor.CreateStepEasingFunction(1);

        var cardOff = new Vector2((float)targetRect.X, (float)targetRect.Y);
        var cardSize = new Vector2((float)Math.Max(1.0, targetRect.Width), (float)Math.Max(1.0, targetRect.Height));
        var cardR = new Vector2((float)Math.Max(4.0, _origin!.CardRadius.TopLeft), (float)Math.Max(4.0, _origin.CardRadius.TopLeft));

        if (wasMidEnter)
        {
            var p = Math.Clamp(elapsedEnterMs / (double)fullEnterMs, 0.0, 1.0);
            var e = (float)MotionProfile.EvaluateCubicBezier(MotionProfile.MediaMorphEnterCurve, p);
            var startRect = _origin!.CardBounds;
            var startRad = (float)Math.Max(4.0, _origin.CardRadius.TopLeft);
            clipGeo.Offset = new Vector2(
                (float)startRect.X * (1f - e),
                (float)startRect.Y * (1f - e));
            clipGeo.Size = new Vector2(
                (float)(startRect.Width + (fullW - startRect.Width) * e),
                (float)(startRect.Height + (fullH - startRect.Height) * e));
            clipGeo.CornerRadius = new Vector2(startRad * (1f - e), startRad * (1f - e));
            mediaVisual.Opacity = Math.Clamp(e / MotionProfile.MediaMorphEnterMediaRevealEndRatio, 0f, 1f);
        }

        // 1) 容器外框几何：全程使用完整 exitDur 顺滑长减速落位，彻底消除提前刹停再原地消失造成的落位抽搐
        using (var offAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            offAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            offAnim.InsertKeyFrame(1f, cardOff, exitCurve);
            offAnim.Duration = travelDur;
            offAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Offset", offAnim);
        }
        using (var sizeAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            sizeAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            sizeAnim.InsertKeyFrame(1f, cardSize, exitCurve);
            sizeAnim.Duration = travelDur;
            sizeAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Size", sizeAnim);
        }
        using (var radAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            radAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            radAnim.InsertKeyFrame(1f, cardR, exitCurve);
            radAnim.Duration = travelDur;
            radAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("CornerRadius", radAnim);
        }

        // 控制层先于背景退场（fast-out 90ms 清场，逐元素按方向偏移收回）。
        var chromeExitDur = TimeSpan.FromMilliseconds(Math.Max(45, Math.Min(exitMs, Motion.ScaledDuration(90))));
        foreach (var spec in ChromeSpecs(transitionView, useHeroFlight))
        {
            var cv = ElementCompositionPreview.GetElementVisual(spec.Element);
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
                ctrans.InsertKeyFrame(1f, spec.HiddenOffset, chromeExitEase);
                ctrans.Duration = chromeExitDur;
                ctrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Translation", ctrans);
            }
        }

        // 背景底板从实时 StartingValue 平滑补间消隐（打断入场无向上跳变），轮廓描边连续中段浮现再消隐（无线性预斜坡折点）。
        using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
        {
            mediaOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter) mediaOp.InsertKeyFrame(0.28f, 1f, stepHold);
            mediaOp.InsertKeyFrame(0.76f, 0f, chromeExitEase);
            mediaOp.InsertKeyFrame(1f, 0f, stepHold);
            mediaOp.Duration = exitDur;
            mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Opacity", mediaOp);
        }
        if (_outlineShapeVisual is not null)
        {
            using var oop = compositor.CreateScalarKeyFrameAnimation();
            oop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            oop.InsertKeyFrame(0.52f, 0.68f, exitCurve);
            oop.InsertKeyFrame(1f, 0f, chromeExitEase);
            oop.Duration = exitDur;
            oop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _outlineShapeVisual.StartAnimation("Opacity", oop);
        }

        // 4) Hero 封面沿同一条平滑减速曲线飞回卡片缩略图槽位，于尾段 0.84 → 1.00 平滑淡出至 0f。
        if (useHeroFlight && _heroHost is not null && _activeHeroW >= 16 && _activeHeroH >= 16)
        {
            var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
            AnimateFlight(thumbTargetRect, _origin.ThumbnailRadius.TopLeft, travelDur, exitCurve);
            using (var heroOp = compositor.CreateScalarKeyFrameAnimation())
            {
                heroOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                if (!canTakeover) heroOp.InsertKeyFrame(0.18f, 1f, chromeExitEase);
                heroOp.InsertKeyFrame(landing, 1f, stepHold);
                heroOp.InsertKeyFrame(1f, 0f, chromeExitEase);
                heroOp.Duration = exitDur;
                heroOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Opacity", heroOp);
            }

            if (_activeHeroRealElement is not null && !canTakeover)
            {
                var rv = ElementCompositionPreview.GetElementVisual(_activeHeroRealElement);
                using var realOp = compositor.CreateScalarKeyFrameAnimation();
                realOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                realOp.InsertKeyFrame(0.28f, 0f, chromeExitEase);
                realOp.InsertKeyFrame(1f, 0f, stepHold);
                realOp.Duration = exitDur;
                realOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                rv.StartAnimation("Opacity", realOp);
            }
        }

        // 5) 封面完全落位后淡出宿主，无封面时沿用原节奏。
        var fadeStart = useHeroFlight ? landing : 0.72f;
        using (var hostOp = compositor.CreateScalarKeyFrameAnimation())
        {
            hostOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter) hostOp.InsertKeyFrame(fadeStart, 1f, stepHold);
            else hostOp.InsertKeyFrame(fadeStart, 1f, exitCurve);
            hostOp.InsertKeyFrame(1f, 0f, chromeExitEase);
            hostOp.Duration = exitDur;
            hostOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            hostVisual.StartAnimation("Opacity", hostOp);
        }

        // 6) 暗色 Scrim 同步随容器淡出至 0
        if (_backgroundScrim is not null)
        {
            var sv = ElementCompositionPreview.GetElementVisual(_backgroundScrim);
            using var scrimOp = compositor.CreateScalarKeyFrameAnimation();
            scrimOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            scrimOp.InsertKeyFrame(1f, 0f, exitCurve);
            scrimOp.Duration = exitDur;
            scrimOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            sv.StartAnimation("Opacity", scrimOp);
        }

        ArmSettlement(gen, exitDur);
        batch.End();
    }

    private void ClearClipAndOverlays(bool keepTransparent = false)
    {
        _activeFullW = 0;
        _activeFullH = 0;

        ResetHeroVisual();
        ResetBackgroundScrimVisual();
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


        _host.IsHitTestVisible = true;
        _host.Background = keepTransparent ? TransparentBrush : _defaultHostBackground;

        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
            hostVisual.StopAnimation("Opacity");
            hostVisual.Opacity = 1f;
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

        if (tv.TransitionHeroRealElement is { } realEl)
        {
            try
            {
                var rv = ElementCompositionPreview.GetElementVisual(realEl);
                rv.StopAnimation("Opacity");
                rv.StopAnimation("Scale");
                rv.StopAnimation("Translation");
                rv.Opacity = 1f;
                rv.Scale = Vector3.One;
                rv.Properties.InsertVector3("Translation", Vector3.Zero);
                rv.Clip = null;
            }
            catch { }
        }
        tv.PrepareHeroElementForTakeover(exitMode: false);

        foreach (var chrome in ChromeLayers(tv, false))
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

    // ScopedBatch 的完成事件丢失时也要释放输入与裁剪。只在动效期间挂一次计时器。
    private void ArmSettlement(long gen, TimeSpan duration)
    {
        var timer = _host.DispatcherQueue.CreateTimer();
        _settleTimer = timer;
        timer.IsRepeating = false;
        timer.Interval = duration + TimeSpan.FromMilliseconds(240);
        timer.Tick += (_, _) =>
        {
            if (gen != _generation || _settleTimer != timer) return;
            if (_phase == MorphPhase.Exiting) ForceSettleImmediate();
            else if (_phase == MorphPhase.Entering && _activeContent is IMediaTransitionView view)
            {
                var completed = _onEnterCompleted;
                var needsPlayback = _playbackTimer?.IsRunning == true;
                ForceSettleImmediate(runPendingClose: false);
                if (needsPlayback) view.OnEnterPlaybackThresholdReached();
                view.CompleteEnterTransition();
                completed?.Invoke();
            }
        };
        timer.Start();
    }

    private void CancelBatch()
    {
        _settleTimer?.Stop();
        _settleTimer = null;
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
