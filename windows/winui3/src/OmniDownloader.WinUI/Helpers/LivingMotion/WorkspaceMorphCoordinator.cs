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

/// <summary>
/// 参与工作区“圆角氛围容器连续形变 + Hero 缩略图独立飞行”的媒体视图契约。
/// 将背景/舞台画布层、纯控件层与真实 Hero 目标元素解耦，实现跨比例缩放与随时打断零闪烁交接。
/// </summary>
internal interface IMediaTransitionView
{
    FrameworkElement TransitionMediaLayer { get; }
    IReadOnlyList<FrameworkElement> TransitionChromeElements { get; }
    Rect? ResolveHeroTargetRect(FrameworkElement hostArea, Size hostSize);
    CornerRadius HeroTargetCornerRadius { get; }
    FrameworkElement? TransitionHeroRealElement { get; }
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
    public Brush? CardBackground { get; }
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
        Brush? cardBackground,
        Brush? cardBorderBrush,
        CornerRadius cardRadius)
    {
        SourceCard = new WeakReference<FrameworkElement>(card);
        SourceThumbnail = thumbnailElement is not null ? new WeakReference<FrameworkElement>(thumbnailElement) : null;
        CardBounds = cardBounds;
        ThumbnailBounds = thumbnailBounds;
        ThumbnailRadius = thumbnailRadius;
        PreviewImage = previewImage;
        CardBackground = cardBackground;
        CardBorderBrush = cardBorderBrush;
        CardRadius = cardRadius;
    }

    public WorkspaceTransitionOrigin WithPreviewImage(ImageSource? previewImage)
    {
        if (previewImage is null || !SourceCard.TryGetTarget(out var card))
        {
            return this;
        }
        FrameworkElement? thumbEl = null;
        SourceThumbnail?.TryGetTarget(out thumbEl);
        return new WorkspaceTransitionOrigin(
            card,
            CardBounds,
            thumbEl,
            ThumbnailBounds,
            ThumbnailRadius,
            previewImage,
            CardBackground,
            CardBorderBrush,
            CardRadius);
    }

    /// <summary>同步零等待捕获源卡片与左侧已加载缩略图的实时位置，点击当帧即刻触发动画首帧。</summary>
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
            var cardBg = (sourceCard as Border)?.Background
                ?? WindowMaterialPalette.ResolveThemeBrush(sourceCard, "OmniCardSurfaceBrush");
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

    public void SetSourceCardOpacity(float opacity, bool animateToZero = false, int fadeDurationMs = MotionProfile.MediaMorphEnterSourceCardFadeMs)
    {
        if (!SourceCard.TryGetTarget(out var card)) return;
        if (opacity < 0.99f && !card.IsLoaded) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(card);
            v.StopAnimation("Opacity");
            if (animateToZero && opacity <= 0.01f && Motion.Enabled)
            {
                var compositor = v.Compositor;
                using var anim = compositor.CreateScalarKeyFrameAnimation();
                using var ease = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverExitCurve);
                anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                anim.InsertKeyFrame(1f, 0f, ease);
                anim.Duration = TimeSpan.FromMilliseconds(Math.Clamp(fadeDurationMs, 40, 120));
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", anim);
                return;
            }
            v.Opacity = opacity;
        }
        catch { }
    }

    public void AnimateSourceCardReturn(TimeSpan duration, CompositionEasingFunction ease, bool delayToTail)
    {
        if (!SourceCard.TryGetTarget(out var card) || !card.IsLoaded) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(card);
            var compositor = v.Compositor;
            using var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (delayToTail)
            {
                anim.InsertKeyFrame(MotionProfile.MediaMorphExitSourceCardFadeStartRatio, 0f);
            }
            anim.InsertKeyFrame(1f, 1f, ease);
            anim.Duration = duration;
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Opacity", anim);
        }
        catch { }
    }
}

/// <summary>
/// 主工作区内置媒体播放器/图片查看器“圆角氛围容器连续形变 + Hero 缩略图独立飞行”编排器：
/// - 入场零等待触发：无阻塞截图，卡片柔和淡出；深色氛围容器单段“快起长收”展开，同时左侧缩略图沿同一主曲线飞抵播放器目标画框并在 0.78→0.98 无痕交接；
/// - 退场零延迟响应该曲线即刻收缩，容器前 72% 维持氛围底色、最后 ~28% 柔和融回卡片底色；Hero 同步飞回最新缩略图槽位，支持任意进度 Esc/关闭无缝折返。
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

    private Border? _solidBasePlate;
    private Border? _backdropProxy;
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
    private bool _hasActiveHeroFlight;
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
            _solidBasePlate = FindByName<Border>(root, "MorphBasePlate");
            _backdropProxy = FindByName<Border>(root, "MorphBackdrop");
            _heroHost = FindByName<Border>(root, "MorphHeroHost");
            _heroImage = FindByName<Image>(root, "MorphHeroImage");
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

    /// <summary>强制即时结束当前一切进出动画并 100% 复位宿主、Hero 层、真画面元素、原卡片与底层景深。</summary>
    public void ForceSettleImmediate(bool runPendingClose = true)
    {
        var pendingClose = _pendingFinalizeClose;
        _pendingFinalizeClose = null;
        _onEnterCompleted = null;
        _generation++;

        CancelAnimations(resetBackground: true);

        _origin?.SetSourceCardOpacity(1f);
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
        if (_backdropProxy is null || _heroHost is null || _heroImage is null)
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

        // 点击即刻响应：原卡片 80ms 内柔和淡出，工作区 0ms 以源卡片圆角裁切就位
        origin.SetSourceCardOpacity(0f, animateToZero: true, fadeDurationMs: MotionProfile.MediaMorphEnterSourceCardFadeMs);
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
            InitializeEnterMediaAndHero(transitionView, origin, refW, refH);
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
        if (_backdropProxy is null || _heroHost is null || _heroImage is null)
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
        if (!wasMidEnter)
        {
            origin.SetSourceCardOpacity(0f);
        }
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
        var exitHeroImg = transitionView.ResolveExitHeroImageSource() ?? origin.PreviewImage;
        var heroTargetRect = transitionView.ResolveHeroTargetRect(_host, hostSize);
        var useHeroFlight = exitHeroImg is not null && origin.HasThumbnailOrigin && heroTargetRect is { Width: >= 16, Height: >= 16 };
        var thumbTargetRect = useHeroFlight ? origin.ResolveThumbnailTargetRect(_host, targetRect) : default;

        EnsureOverlayElementsForExit(
            origin,
            transitionView,
            useHeroFlight,
            exitHeroImg,
            heroTargetRect ?? default,
            fullW,
            fullH,
            wasMidEnter);

        LaunchExitAnimations(
            gen,
            transitionView,
            targetRect,
            useHeroFlight,
            thumbTargetRect,
            fullW,
            fullH,
            wasMidEnter,
            elapsedEnterMs);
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

    private void ResetHeroVisual()
    {
        _hasActiveHeroFlight = false;
        _activeHeroW = 0;
        _activeHeroH = 0;
        if (_activeHeroRealElement is { } realEl)
        {
            try
            {
                var rv = ElementCompositionPreview.GetElementVisual(realEl);
                rv.StopAnimation("Opacity");
                rv.Opacity = 1f;
            }
            catch { }
            _activeHeroRealElement = null;
        }
        if (_heroHost is null) return;
        try
        {
            var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
            hv.StopAnimation("Opacity");
            hv.StopAnimation("Translation");
            hv.StopAnimation("Scale");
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
                _heroClipGeometry.StopAnimation("CornerRadius");
                _heroClipGeometry.StopAnimation("Size");
                _heroClipGeometry.CornerRadius = Vector2.Zero;
            }
            catch { }
        }
        if (_heroImage is not null) _heroImage.Source = null;
        _heroHost.Visibility = Visibility.Collapsed;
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

    private static Vector2 ComputeLocalHeroRadius(double screenRadius, double scaleX, double scaleY)
    {
        var r = (float)Math.Max(0.0, screenRadius);
        if (r <= 0.01f) return Vector2.Zero;
        return new Vector2(
            r / (float)Math.Max(0.05, scaleX),
            r / (float)Math.Max(0.05, scaleY));
    }

    private void ConfigureHeroForFlight(
        Compositor compositor,
        ImageSource imageSource,
        Rect heroTargetRect,
        CornerRadius heroTargetRadius,
        Rect initialDisplayRect,
        CornerRadius initialDisplayRadius)
    {
        if (_heroHost is null || _heroImage is null) return;

        var heroW = Math.Max(16.0, heroTargetRect.Width);
        var heroH = Math.Max(16.0, heroTargetRect.Height);
        _activeHeroW = heroW;
        _activeHeroH = heroH;

        _heroImage.Source = imageSource;
        _heroHost.Background = TransparentBrush;
        _heroHost.Width = heroW;
        _heroHost.Height = heroH;
        _heroHost.Margin = new Thickness(0);
        _heroHost.HorizontalAlignment = HorizontalAlignment.Left;
        _heroHost.VerticalAlignment = VerticalAlignment.Top;
        _heroHost.Visibility = Visibility.Visible;

        ElementCompositionPreview.SetIsTranslationEnabled(_heroHost, true);
        var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
        hv.CenterPoint = Vector3.Zero;
        hv.StopAnimation("Opacity");
        hv.StopAnimation("Translation");
        hv.StopAnimation("Scale");

        var initScaleX = (float)(Math.Max(8.0, initialDisplayRect.Width) / heroW);
        var initScaleY = (float)(Math.Max(8.0, initialDisplayRect.Height) / heroH);
        hv.Properties.InsertVector3("Translation", new Vector3((float)initialDisplayRect.X, (float)initialDisplayRect.Y, 0f));
        hv.Scale = new Vector3(initScaleX, initScaleY, 1f);
        hv.Opacity = 1f;

        _heroClipGeometry ??= compositor.CreateRoundedRectangleGeometry();
        _heroClipGeometry.StopAnimation("CornerRadius");
        _heroClipGeometry.StopAnimation("Size");
        _heroClipGeometry.Offset = Vector2.Zero;
        _heroClipGeometry.Size = new Vector2((float)heroW, (float)heroH);
        _heroClipGeometry.CornerRadius = ComputeLocalHeroRadius(initialDisplayRadius.TopLeft, initScaleX, initScaleY);
        _heroClip ??= compositor.CreateGeometricClip(_heroClipGeometry);
        hv.Clip = _heroClip;
    }

    private void PrepareOverlayShell(WorkspaceTransitionOrigin origin, double fullW, double fullH, bool isEnter)
    {
        _host.Background = TransparentBrush;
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

        if (_heroHost is not null && !isEnter)
        {
            ResetHeroVisual();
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

    private void InitializeEnterMediaAndHero(
        IMediaTransitionView transitionView,
        WorkspaceTransitionOrigin origin,
        double fullW,
        double fullH)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(_host).Compositor;
        var heroTarget = transitionView.ResolveHeroTargetRect(_host, new Size(fullW, fullH));
        var useHero = origin.HasThumbnailOrigin && heroTarget is { Width: >= 16, Height: >= 16 };
        _hasActiveHeroFlight = useHero;
        _activeHeroRealElement = transitionView.TransitionHeroRealElement;

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        mediaVisual.Opacity = 0f;

        if (useHero)
        {
            // 有独立 Hero 飞行时保持全屏背景/舞台零错位，避免交接帧发生位置偏移
            mediaVisual.Scale = Vector3.One;
            mediaVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            ConfigureHeroForFlight(
                compositor,
                origin.PreviewImage!,
                heroTarget!.Value,
                transitionView.HeroTargetCornerRadius,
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
            var bounds = origin.CardBounds;
            var deltaX = (float)((bounds.X + bounds.Width * 0.5) - (fullW * 0.5));
            var deltaY = (float)((bounds.Y + bounds.Height * 0.5) - (fullH * 0.5));
            var startScale = ComputeStartMediaScale(bounds, fullW, fullH);
            mediaVisual.Scale = new Vector3(startScale, startScale, 1f);
            mediaVisual.Properties.InsertVector3("Translation", new Vector3(deltaX, deltaY, 0f));
        }

        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(chrome, true);
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            cv.StopAnimation("Opacity");
            cv.StopAnimation("Translation");
            cv.Opacity = 0f;
            cv.Properties.InsertVector3("Translation", new Vector3(0f, 10f, 0f));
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
            if (!wasMidEnter)
            {
                var pv = ElementCompositionPreview.GetElementVisual(_backdropProxy);
                pv.StopAnimation("Opacity");
                pv.Opacity = 0f;
            }
        }

        _hasActiveHeroFlight = useHeroFlight;
        _activeHeroRealElement = transitionView.TransitionHeroRealElement;
        if (useHeroFlight && _heroHost is not null && _heroImage is not null && exitHeroImg is not null)
        {
            if (!wasMidEnter || _heroHost.Visibility != Visibility.Visible || _activeHeroW < 16 || _activeHeroH < 16)
            {
                ConfigureHeroForFlight(
                    compositor,
                    exitHeroImg,
                    heroTargetRect,
                    transitionView.HeroTargetCornerRadius,
                    heroTargetRect,
                    transitionView.HeroTargetCornerRadius);
                if (_activeHeroRealElement is not null)
                {
                    var rv = ElementCompositionPreview.GetElementVisual(_activeHeroRealElement);
                    rv.StopAnimation("Opacity");
                    rv.Opacity = 0f;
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

    private static float ComputeStartMediaScale(Rect bounds, double fullW, double fullH)
    {
        var ratioX = bounds.Width / Math.Max(1.0, fullW);
        var ratioY = bounds.Height / Math.Max(1.0, fullH);
        return Math.Clamp((float)Math.Max(ratioX, ratioY), 0.62f, 0.84f);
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

        // 布局完成帧再次精准解析 Hero 实景目标位置，确保与 view 排版一像素不差
        var heroTargetRect = transitionView.ResolveHeroTargetRect(_host, new Size(fullW, fullH));
        var useHero = origin.HasThumbnailOrigin && heroTargetRect is { Width: >= 16, Height: >= 16 };
        _hasActiveHeroFlight = useHero;
        _activeHeroRealElement = transitionView.TransitionHeroRealElement;

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);

        if (useHero)
        {
            mediaVisual.Scale = Vector3.One;
            mediaVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            mediaVisual.Opacity = 0f;
            ConfigureHeroForFlight(
                compositor,
                origin.PreviewImage!,
                heroTargetRect!.Value,
                transitionView.HeroTargetCornerRadius,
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

        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(chrome, true);
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            cv.StopAnimation("Opacity");
            cv.StopAnimation("Translation");
            cv.Opacity = 0f;
            cv.Properties.InsertVector3("Translation", new Vector3(0f, 10f, 0f));
        }

        ElementCompositionPreview.SetIsTranslationEnabled(_backgroundHost, true);
        var bgVisual = ElementCompositionPreview.GetElementVisual(_backgroundHost);
        bgVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        bgVisual.StopAnimation("Scale");
        bgVisual.StopAnimation("Opacity");

        // 从入场进度 ~42% 起触发音视频开播与控件层柔和浮现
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

        // 1) 圆角氛围容器几何：单段强减速快起长收连续撑满全窗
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

        // 2) 底色代理：前 25% 由卡片表面底色柔和融进深色氛围底板
        if (_backdropProxy is not null)
        {
            var pv = ElementCompositionPreview.GetElementVisual(_backdropProxy);
            using var pop = compositor.CreateScalarKeyFrameAnimation();
            pop.InsertKeyFrame(0f, 1f);
            pop.InsertKeyFrame(MotionProfile.MediaMorphEnterBackdropFadeRatio, 0f, fadeOutEase);
            pop.InsertKeyFrame(1f, 0f);
            pop.Duration = morphDur;
            pop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Opacity", pop);
        }

        // 3) 同源圆角动态描边：前 55% 期间贴合容器外廓柔和消隐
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

        // 4) Hero 缩略图独立飞行 vs 无图纯容器兜底
        if (useHero && _heroHost is not null)
        {
            var srcThumb = origin.ThumbnailBounds!.Value;
            var dstHero = heroTargetRect!.Value;
            var hv = ElementCompositionPreview.GetElementVisual(_heroHost);

            using (var heroTrans = compositor.CreateVector3KeyFrameAnimation())
            {
                heroTrans.InsertKeyFrame(0f, new Vector3((float)srcThumb.X, (float)srcThumb.Y, 0f));
                heroTrans.InsertKeyFrame(1f, new Vector3((float)dstHero.X, (float)dstHero.Y, 0f), enterCurve);
                heroTrans.Duration = morphDur;
                heroTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Translation", heroTrans);
            }
            using (var heroScale = compositor.CreateVector3KeyFrameAnimation())
            {
                var sx = (float)(Math.Max(8.0, srcThumb.Width) / _activeHeroW);
                var sy = (float)(Math.Max(8.0, srcThumb.Height) / _activeHeroH);
                heroScale.InsertKeyFrame(0f, new Vector3(sx, sy, 1f));
                heroScale.InsertKeyFrame(1f, Vector3.One, enterCurve);
                heroScale.Duration = morphDur;
                heroScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Scale", heroScale);
            }
            if (_heroClipGeometry is not null)
            {
                using var heroRad = compositor.CreateVector2KeyFrameAnimation();
                var sx = Math.Max(8.0, srcThumb.Width) / _activeHeroW;
                var sy = Math.Max(8.0, srcThumb.Height) / _activeHeroH;
                var dstR = (float)Math.Max(0.0, transitionView.HeroTargetCornerRadius.TopLeft);
                heroRad.InsertKeyFrame(0f, ComputeLocalHeroRadius(origin.ThumbnailRadius.TopLeft, sx, sy));
                heroRad.InsertKeyFrame(1f, new Vector2(dstR, dstR), enterCurve);
                heroRad.Duration = morphDur;
                heroRad.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _heroClipGeometry.StartAnimation("CornerRadius", heroRad);
            }

            // Hero 在 0.78→0.98 柔和淡出交叉溶解，交接给真实封面/视频画框/主图区
            using (var heroOp = compositor.CreateScalarKeyFrameAnimation())
            {
                heroOp.InsertKeyFrame(0f, 1f);
                heroOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio, 1f, linear);
                heroOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeEndRatio, 0f, chromeRevealEase);
                heroOp.InsertKeyFrame(1f, 0f);
                heroOp.Duration = morphDur;
                heroOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Opacity", heroOp);
            }

            // 真实前景（如 Audio 封面或 Gallery 主视口 CanvasRoot）同区间反向互补显出
            if (_activeHeroRealElement is not null)
            {
                var rv = ElementCompositionPreview.GetElementVisual(_activeHeroRealElement);
                using var realOp = compositor.CreateScalarKeyFrameAnimation();
                realOp.InsertKeyFrame(0f, 0f);
                realOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeStartRatio, 0f, linear);
                realOp.InsertKeyFrame(MotionProfile.MediaMorphEnterHeroCrossfadeEndRatio, 1f, chromeRevealEase);
                realOp.InsertKeyFrame(1f, 1f);
                realOp.Duration = morphDur;
                realOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                rv.StartAnimation("Opacity", realOp);
            }

            // 媒体氛围背景层（深黑舞台 / 音频渐变 / 画册底衬）在前 0.30 迅速就位，真实前景由 _activeHeroRealElement 在 0.78→0.98 接棒
            using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
            {
                mediaOp.InsertKeyFrame(0f, 0f);
                mediaOp.InsertKeyFrame(0.30f, 1f, chromeRevealEase);
                mediaOp.InsertKeyFrame(1f, 1f);
                mediaOp.Duration = morphDur;
                mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                mediaVisual.StartAnimation("Opacity", mediaOp);
            }
        }
        else
        {
            // 无缩略图兜底：媒体层按源卡片占比缩放平滑淡入
            var deltaX = (float)((bounds.X + bounds.Width * 0.5) - (fullW * 0.5));
            var deltaY = (float)((bounds.Y + bounds.Height * 0.5) - (fullH * 0.5));
            var startScale = ComputeStartMediaScale(bounds, fullW, fullH);

            mediaVisual.Opacity = 0f;
            mediaVisual.Scale = new Vector3(startScale, startScale, 1f);
            mediaVisual.Properties.InsertVector3("Translation", new Vector3(deltaX, deltaY, 0f));

            using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
            {
                mediaOp.InsertKeyFrame(0f, 0f);
                mediaOp.InsertKeyFrame(0.38f, 1f, chromeRevealEase);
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
        }

        // 5) 底层主列表微弱景深退让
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
            bgOp.InsertKeyFrame(1f, 0.88f, enterCurve);
            bgOp.Duration = morphDur;
            bgOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            bgVisual.StartAnimation("Opacity", bgOp);
        }

        // 6) 控件层（TransitionChromeElements）：从 0.42 进度柔和淡入并上浮 10 → 0，至 morphMs + tailMs 收尾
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
                ctrans.InsertKeyFrame(0f, new Vector3(0f, 10f, 0f));
                ctrans.InsertKeyFrame(tStartTotal, new Vector3(0f, 10f, 0f), linear);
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
        bool useHeroFlight,
        Rect thumbTargetRect,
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
            ? Math.Max(150, (int)Math.Round(fullExitMs * Math.Clamp(enterProgress + 0.25, 0.50, 1.0)))
            : fullExitMs;
        var exitDur = TimeSpan.FromMilliseconds(exitMs);

        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        var clipGeo = _clipGeometry!;
        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);

        ElementCompositionPreview.SetIsTranslationEnabled(_backgroundHost, true);
        var bgVisual = ElementCompositionPreview.GetElementVisual(_backgroundHost);
        bgVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        if (!wasMidEnter)
        {
            bgVisual.StopAnimation("Scale");
            bgVisual.StopAnimation("Opacity");
            bgVisual.Scale = new Vector3(0.985f, 0.985f, 1f);
            bgVisual.Opacity = 0.88f;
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

        // 1) 容器外框几何：取消前段停顿，立即从 this.StartingValue 沿退场主曲线收拢回原卡片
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

        // 2) 控件层：在前 35%（约 105ms）内迅速清场淡出
        var chromeExitDur = TimeSpan.FromMilliseconds(Math.Max(50, (int)Math.Round(exitMs * MotionProfile.MediaMorphExitChromeFadeRatio)));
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

        // 3) 氛围底板与卡片表面融回：前 72% 保持氛围底色，仅在最后 ~28%（0.72→1.00）将 _backdropProxy 融回卡片原底色
        if (_solidBasePlate is not null)
        {
            var bv = ElementCompositionPreview.GetElementVisual(_solidBasePlate);
            bv.Opacity = 1f;
        }
        if (_backdropProxy is not null)
        {
            var pv = ElementCompositionPreview.GetElementVisual(_backdropProxy);
            using var pop = compositor.CreateScalarKeyFrameAnimation();
            pop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterProgress >= 0.35)
            {
                pop.InsertKeyFrame(MotionProfile.MediaMorphExitBackdropRevealStartRatio, 0f, linear);
            }
            pop.InsertKeyFrame(1f, 1f, exitCurve);
            pop.Duration = exitDur;
            pop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Opacity", pop);
        }

        // 4) 同源动态边框在退场后半段柔和浮现贴合原卡片边缘
        if (_outlineShapeVisual is not null)
        {
            using var oop = compositor.CreateScalarKeyFrameAnimation();
            oop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterProgress >= 0.45)
            {
                oop.InsertKeyFrame(0.50f, 0.10f, linear);
            }
            oop.InsertKeyFrame(1f, 1f, exitCurve);
            oop.Duration = exitDur;
            oop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _outlineShapeVisual.StartAnimation("Opacity", oop);
        }

        // 5) Hero 缩略图平滑飞回缩略图槽位 vs 无缩略图兜底退场
        if (useHeroFlight && _heroHost is not null && _activeHeroW >= 16 && _activeHeroH >= 16)
        {
            var hv = ElementCompositionPreview.GetElementVisual(_heroHost);
            var endScaleX = (float)(Math.Max(8.0, thumbTargetRect.Width) / _activeHeroW);
            var endScaleY = (float)(Math.Max(8.0, thumbTargetRect.Height) / _activeHeroH);

            using (var heroTrans = compositor.CreateVector3KeyFrameAnimation())
            {
                heroTrans.InsertExpressionKeyFrame(0f, "this.StartingValue");
                heroTrans.InsertKeyFrame(1f, new Vector3((float)thumbTargetRect.X, (float)thumbTargetRect.Y, 0f), exitCurve);
                heroTrans.Duration = exitDur;
                heroTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Translation", heroTrans);
            }
            using (var heroScale = compositor.CreateVector3KeyFrameAnimation())
            {
                heroScale.InsertExpressionKeyFrame(0f, "this.StartingValue");
                heroScale.InsertKeyFrame(1f, new Vector3(endScaleX, endScaleY, 1f), exitCurve);
                heroScale.Duration = exitDur;
                heroScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Scale", heroScale);
            }
            if (_heroClipGeometry is not null)
            {
                using var heroRad = compositor.CreateVector2KeyFrameAnimation();
                heroRad.InsertExpressionKeyFrame(0f, "this.StartingValue");
                heroRad.InsertKeyFrame(1f, ComputeLocalHeroRadius(_origin.ThumbnailRadius.TopLeft, endScaleX, endScaleY), exitCurve);
                heroRad.Duration = exitDur;
                heroRad.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _heroClipGeometry.StartAnimation("CornerRadius", heroRad);
            }
            using (var heroOp = compositor.CreateScalarKeyFrameAnimation())
            {
                heroOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                if (wasMidEnter && enterProgress >= 0.72)
                {
                    heroOp.InsertKeyFrame(0.20f, 1f, chromeExitEase);
                }
                else if (!wasMidEnter)
                {
                    heroOp.InsertKeyFrame(0.10f, 1f, linear);
                }
                heroOp.InsertKeyFrame(0.92f, 1f);
                heroOp.InsertKeyFrame(1f, 0.96f);
                heroOp.Duration = exitDur;
                heroOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                hv.StartAnimation("Opacity", heroOp);
            }

            if (_activeHeroRealElement is not null)
            {
                var rv = ElementCompositionPreview.GetElementVisual(_activeHeroRealElement);
                using var realOp = compositor.CreateScalarKeyFrameAnimation();
                realOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                realOp.InsertKeyFrame(0.20f, 0f, chromeExitEase);
                realOp.InsertKeyFrame(1f, 0f);
                realOp.Duration = exitDur;
                realOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                rv.StartAnimation("Opacity", realOp);
            }

            using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
            {
                mediaOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                if (!wasMidEnter || enterProgress >= 0.45)
                {
                    mediaOp.InsertKeyFrame(0.65f, 1f, linear);
                }
                mediaOp.InsertKeyFrame(0.92f, 0f, exitCurve);
                mediaOp.InsertKeyFrame(1f, 0f);
                mediaOp.Duration = exitDur;
                mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                mediaVisual.StartAnimation("Opacity", mediaOp);
            }
        }
        else
        {
            var deltaX = (float)((targetRect.X + targetRect.Width * 0.5) - (fullW * 0.5));
            var deltaY = (float)((targetRect.Y + targetRect.Height * 0.5) - (fullH * 0.5));
            var exitStartScale = ComputeStartMediaScale(targetRect, fullW, fullH);

            using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
            {
                mediaOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
                mediaOp.InsertKeyFrame(0.75f, 0f, exitCurve);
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
        }

        // 6) 原卡片本身在最后 0.80→1.00 柔和淡回（早段打断则更早渐显），并在 batch 完成时保底置 1.0
        _origin.AnimateSourceCardReturn(exitDur, exitCurve, delayToTail: !wasMidEnter || enterProgress >= 0.35);

        // 7) 底层主界面平滑回弹到正常位置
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
        ResetHeroVisual();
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

        if (tv.TransitionHeroRealElement is { } realEl)
        {
            try
            {
                var rv = ElementCompositionPreview.GetElementVisual(realEl);
                rv.StopAnimation("Opacity");
                rv.Opacity = 1f;
            }
            catch { }
        }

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
