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
/// 参与工作区共享卡片缩放变形动画（进入 / 退出内置播放器）的媒体视图契约。
/// 将纯媒体画面层与叠加交互控件层分离，使不同比例扩展过程只裁剪清晰主体而绝不拉扯变形。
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
/// 点击卡片打开内置播放器时记录的源卡片几何与视觉快照信息。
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

            // 若卡片局部滚出工作区边界，安全钳制到工作区内合理起止矩形
            var bounds = new Rect(topLeft.X, topLeft.Y, sourceCard.ActualWidth, sourceCard.ActualHeight);
            if (bounds.Bottom < -40 || bounds.Top > hostArea.ActualHeight + 40)
            {
                return null;
            }

            ImageSource? snapshot = null;
            try
            {
                var rtb = new RenderTargetBitmap();
                var renderTask = rtb.RenderAsync(sourceCard).AsTask();
                if (await Task.WhenAny(renderTask, Task.Delay(28)) == renderTask &&
                    rtb.PixelWidth > 0 && rtb.PixelHeight > 0)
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
                if (!double.IsNaN(pt.X) && !double.IsNaN(pt.Y) &&
                    pt.Y + card.ActualHeight >= -60 && pt.Y <= hostArea.ActualHeight + 60)
                {
                    return new Rect(pt.X, pt.Y, card.ActualWidth, card.ActualHeight);
                }
            }
            catch { }
        }
        return CardBounds;
    }

    public void SetSourceCardOpacity(float opacity)
    {
        if (SourceCard.TryGetTarget(out var card) && card.IsLoaded)
        {
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(card);
                v.StopAnimation("Opacity");
                v.Opacity = opacity;
            }
            catch { }
        }
    }
}

/// <summary>
/// 主工作区内置媒体播放器共享元素连续变形编排器：
/// - 进入：卡片放大 → 40% 卡片文字内容完全消失并展示居中裁切且清晰可见的首帧画面 → 80% 放大变缓且音视频开播/UI控件开始显现 → 覆满全窗后再过约 0.2s 控件完全显现；
/// - 退出：先较慢缩放至约 80% 时控件彻底消失（仅保留视频画面/音频氛围背景/图片画面）→ 卡片加速缩小且媒体淡出、原卡片内容渐显归位至原卡片位置；
/// - 全程使用单一 GPU CompositionGeometricClip + 居中 Translation 跟踪，零帧间布局重排，完全支持进退途中即时可打断反向过渡。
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
    private readonly FrameworkElement _referenceArea;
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
    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _batchHandler;
    private DispatcherQueueTimer? _playbackTimer;
    private DispatcherQueueTimer? _layoutFallbackTimer;
    private EventHandler<object>? _layoutHandler;
    private RoutedEventHandler? _loadedHandler;
    private long _enterStartTickMs;

    public MorphPhase Phase => _phase;
    public bool HasActiveMorphOrigin => _origin is not null;
    public bool IsAnimatingOrWaiting => _phase is MorphPhase.EnteringWaitLayout or MorphPhase.Entering or MorphPhase.Exiting;
    public bool IsExiting => _phase == MorphPhase.Exiting;

    public WorkspaceMorphCoordinator(ContentControl host, FrameworkElement referenceArea)
    {
        _host = host;
        _referenceArea = referenceArea;
        _defaultHostBackground = host.Background;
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

    /// <summary>强制即时结束当前一切进出动画（用于切页、强制重开新播放器、布局恢复或窗口关闭）。</summary>
    public void ForceSettleImmediate(bool runPendingClose = true)
    {
        var pendingClose = _pendingFinalizeClose;
        _pendingFinalizeClose = null;
        _onEnterCompleted = null;
        _generation++;

        UnhookPendingLayout();
        CancelBatch();
        StopPlaybackTimer();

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

        // 0ms 即时用源卡片位置裁切工作区，并隐藏底层真卡片、启用卡片底色与快照覆盖，确保零闪烁首帧
        origin.SetSourceCardOpacity(0f);
        if (origin.PreviewImage is not null)
        {
            transitionView.SetTransitionCoverPoster(origin.PreviewImage);
        }
        transitionView.PrepareForEnterTransition();

        PrepareOverlayShell(origin, isEnter: true);
        ApplyClipGeometry(origin.CardBounds, (float)Math.Max(4.0, origin.CardRadius.TopLeft));

        var refW = _host.ActualWidth > 32 ? _host.ActualWidth : _referenceArea.ActualWidth;
        var refH = _host.ActualHeight > 32 ? _host.ActualHeight : _referenceArea.ActualHeight;
        if (refW > 32 && refH > 32)
        {
            InitializeEnterMediaVisuals(transitionView, origin, refW, refH);
        }

        void TryStart()
        {
            if (gen != _generation || _phase != MorphPhase.EnteringWaitLayout) return;
            var fullW = _host.ActualWidth > 32 ? _host.ActualWidth : _referenceArea.ActualWidth;
            var fullH = _host.ActualHeight > 32 ? _host.ActualHeight : _referenceArea.ActualHeight;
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
                    var fw = _host.ActualWidth > 16 ? _host.ActualWidth : Math.Max(320, _referenceArea.ActualWidth);
                    var fh = _host.ActualHeight > 16 ? _host.ActualHeight : Math.Max(240, _referenceArea.ActualHeight);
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

        // 若还在等待进入排版就已经点击关闭：即时平滑结束即可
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

        var fullW = _host.ActualWidth > 16 ? _host.ActualWidth : _referenceArea.ActualWidth;
        var fullH = _host.ActualHeight > 16 ? _host.ActualHeight : _referenceArea.ActualHeight;
        if (fullW < 32 || fullH < 32)
        {
            return false;
        }

        var wasMidEnter = _phase == MorphPhase.Entering;
        var elapsedEnterMs = Environment.TickCount64 - _enterStartTickMs;

        UnhookPendingLayout();
        CancelBatch();
        StopPlaybackTimer();

        _onEnterCompleted = null;
        _pendingFinalizeClose = finalizeClose;
        _phase = MorphPhase.Exiting;
        var gen = ++_generation;

        var origin = _origin;
        var targetRect = origin.ResolveTargetRect(_host);
        origin.SetSourceCardOpacity(0f);
        transitionView.PrepareForExitTransition();

        // 确保裁剪与底板、内容快照、边线就位（从当前值接管，不闪烁）
        _host.IsHitTestVisible = false;
        if (_host.Background != null && !ReferenceEquals(_host.Background, TransparentBrush))
        {
            _host.Background = TransparentBrush;
        }
        EnsureOverlayElementsForExit(origin, targetRect);
        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        if (_geometricClip is null || !ReferenceEquals(hostVisual.Clip, _geometricClip))
        {
            ApplyClipGeometry(new Rect(0, 0, fullW, fullH), 0f);
        }

        LaunchExitAnimations(gen, transitionView, targetRect, fullW, fullH, wasMidEnter, elapsedEnterMs);
        return true;
    }

    private SolidColorBrush ResolveOpaquePlateBrush()
    {
        var isDark = _host.ActualTheme == ElementTheme.Dark || _referenceArea.ActualTheme == ElementTheme.Dark;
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

    private void PrepareOverlayShell(WorkspaceTransitionOrigin origin, bool isEnter)
    {
        _host.Background = TransparentBrush;
        var bounds = origin.CardBounds;
        var radius = new CornerRadius(Math.Max(4.0, origin.CardRadius.TopLeft));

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
            _snapshotImage.Width = bounds.Width;
            _snapshotImage.Height = bounds.Height;
            _snapshotImage.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
            _snapshotImage.HorizontalAlignment = HorizontalAlignment.Left;
            _snapshotImage.VerticalAlignment = VerticalAlignment.Top;
            _snapshotImage.Visibility = origin.CardSnapshot is not null ? Visibility.Visible : Visibility.Collapsed;
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            sv.StopAnimation("Opacity");
            sv.Opacity = isEnter ? 1f : 0f;
        }

        if (_outlineBorder is not null)
        {
            _outlineBorder.BorderBrush = origin.CardBorderBrush
                ?? WindowMaterialPalette.ResolveThemeBrush(_host, "OmniCardBorderBrush");
            _outlineBorder.CornerRadius = radius;
            _outlineBorder.Visibility = Visibility.Visible;
            var ov = ElementCompositionPreview.GetElementVisual(_outlineBorder);
            ov.StopAnimation("Opacity");
            ov.Opacity = isEnter ? 1f : 0f;
        }
    }

    private void EnsureOverlayElementsForExit(WorkspaceTransitionOrigin origin, Rect targetRect)
    {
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
            _snapshotImage.Width = targetRect.Width;
            _snapshotImage.Height = targetRect.Height;
            _snapshotImage.Margin = new Thickness(targetRect.X, targetRect.Y, 0, 0);
            _snapshotImage.HorizontalAlignment = HorizontalAlignment.Left;
            _snapshotImage.VerticalAlignment = VerticalAlignment.Top;
            _snapshotImage.Visibility = _snapshotImage.Source is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_outlineBorder is not null)
        {
            _outlineBorder.BorderBrush ??= origin.CardBorderBrush
                ?? WindowMaterialPalette.ResolveThemeBrush(_host, "OmniCardBorderBrush");
            _outlineBorder.CornerRadius = new CornerRadius(Math.Max(4.0, origin.CardRadius.TopLeft));
            _outlineBorder.Visibility = Visibility.Visible;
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

    private static void InitializeEnterMediaVisuals(
        IMediaTransitionView transitionView,
        WorkspaceTransitionOrigin origin,
        double fullW,
        double fullH)
    {
        var bounds = origin.CardBounds;
        var deltaX = (float)((bounds.X + bounds.Width * 0.5) - (fullW * 0.5));
        var deltaY = (float)((bounds.Y + bounds.Height * 0.5) - (fullH * 0.5));

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        mediaVisual.Opacity = 0f;
        mediaVisual.Scale = new Vector3(0.90f, 0.90f, 1f);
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

        var deltaX = (float)((bounds.X + bounds.Width * 0.5) - (fullW * 0.5));
        var deltaY = (float)((bounds.Y + bounds.Height * 0.5) - (fullH * 0.5));

        var mediaLayer = transitionView.TransitionMediaLayer;
        ElementCompositionPreview.SetIsTranslationEnabled(mediaLayer, true);
        var mediaVisual = ElementCompositionPreview.GetElementVisual(mediaLayer);
        mediaVisual.CenterPoint = new Vector3((float)(fullW * 0.5), (float)(fullH * 0.5), 0f);
        mediaVisual.Opacity = 0f;
        mediaVisual.Scale = new Vector3(0.90f, 0.90f, 1f);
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

        // 第 80% 节点触发音视频正式开始播放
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

        // C1 切线匹配双段样条：前 56% 平滑起速穿越 40%（无中途停顿），在 80% 节点处切线连续接管并显著减速收尾至 100%
        using var enterMainCurve = Motion.CreateBezierEase(compositor, new MotionBezier(0.26f, 0.18f, 0.65f, 0.75f));
        using var enterTailDecel = Motion.CreateBezierEase(compositor, new MotionBezier(0.15f, 0.34f, 0.34f, 1.00f));
        using var fadeEase = Motion.CreateBezierEase(compositor, new MotionBezier(0.32f, 0.00f, 0.58f, 1.00f));
        using var chromeRevealEase = Motion.CreateBezierEase(compositor, MotionProfile.PageHandoverEnterCurve);
        using var linear = compositor.CreateLinearEasingFunction();

        var k40 = MotionProfile.MediaMorphEnterContentFadeRatio; // ~0.28 -> 卡片内容在此彻底消失，画面首帧完全显现
        var k80 = MotionProfile.MediaMorphEnterPlayRevealRatio;  // ~0.56 -> 80% 节点，速度连续接棒并开始减速

        static Vector2 LerpVec(Vector2 a, Vector2 b, float t) => Vector2.Lerp(a, b, t);
        var startOff = new Vector2((float)bounds.X, (float)bounds.Y);
        var endOff = Vector2.Zero;
        var startSize = new Vector2((float)Math.Max(1.0, bounds.Width), (float)Math.Max(1.0, bounds.Height));
        var endSize = new Vector2((float)fullW, (float)fullH);
        var startR = new Vector2((float)Math.Max(4.0, origin.CardRadius.TopLeft), (float)Math.Max(4.0, origin.CardRadius.TopLeft));

        // 1) 容器外框几何：C1 连续变形 0% → ~40%(顺滑掠过) → 80% → 100%（80% 后显著柔和减速）
        using (var offAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            offAnim.InsertKeyFrame(0f, startOff);
            offAnim.InsertKeyFrame(k80, LerpVec(startOff, endOff, 0.80f), enterMainCurve);
            offAnim.InsertKeyFrame(1f, endOff, enterTailDecel);
            offAnim.Duration = morphDur;
            offAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Offset", offAnim);
        }
        using (var sizeAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            sizeAnim.InsertKeyFrame(0f, startSize);
            sizeAnim.InsertKeyFrame(k80, LerpVec(startSize, endSize, 0.80f), enterMainCurve);
            sizeAnim.InsertKeyFrame(1f, endSize, enterTailDecel);
            sizeAnim.Duration = morphDur;
            sizeAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Size", sizeAnim);
        }
        using (var radAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            radAnim.InsertKeyFrame(0f, startR);
            radAnim.InsertKeyFrame(k80, startR * 0.25f, enterMainCurve);
            radAnim.InsertKeyFrame(1f, Vector2.Zero, enterTailDecel);
            radAnim.Duration = morphDur;
            radAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("CornerRadius", radAnim);
        }

        // 2) 卡片内容在放大到约 40% 时平滑彻底淡出
        if (_snapshotImage is not null && _snapshotImage.Visibility == Visibility.Visible)
        {
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            using var snapOp = compositor.CreateScalarKeyFrameAnimation();
            snapOp.InsertKeyFrame(0f, 1f);
            snapOp.InsertKeyFrame(0.60f, 0.36f, fadeEase);
            snapOp.InsertKeyFrame(1f, 0f, fadeEase);
            snapOp.Duration = TimeSpan.FromMilliseconds((int)Math.Round(morphMs * k40));
            snapOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            sv.StartAnimation("Opacity", snapOp);
        }

        // 卡片边框轮廓柔和消隐
        if (_outlineBorder is not null)
        {
            var ov = ElementCompositionPreview.GetElementVisual(_outlineBorder);
            using var outOp = compositor.CreateScalarKeyFrameAnimation();
            outOp.InsertKeyFrame(0f, 1f);
            outOp.InsertKeyFrame(0.55f, 0.42f, fadeEase);
            outOp.InsertKeyFrame(1f, 0f, linear);
            outOp.Duration = TimeSpan.FromMilliseconds((int)Math.Round(morphMs * 0.62));
            outOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            ov.StartAnimation("Opacity", outOp);
        }

        // 3) 媒体画面（视频首帧 / 音频背景 / 图片）：与裁剪框共享同一条 C1 曲线，中心严格零漂移跟踪！
        using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
        {
            mediaOp.InsertKeyFrame(0f, 0f);
            mediaOp.InsertKeyFrame(0.45f, 0.56f, fadeEase);
            mediaOp.InsertKeyFrame(1f, 1f, chromeRevealEase);
            mediaOp.Duration = TimeSpan.FromMilliseconds(Math.Max(90, (int)Math.Round(morphMs * k40 * 1.05)));
            mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Opacity", mediaOp);
        }
        using (var mediaTrans = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaTrans.InsertKeyFrame(0f, new Vector3(deltaX, deltaY, 0f));
            mediaTrans.InsertKeyFrame(k80, new Vector3(deltaX * 0.20f, deltaY * 0.20f, 0f), enterMainCurve);
            mediaTrans.InsertKeyFrame(1f, Vector3.Zero, enterTailDecel);
            mediaTrans.Duration = morphDur;
            mediaTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Translation", mediaTrans);
        }
        using (var mediaScale = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaScale.InsertKeyFrame(0f, new Vector3(0.90f, 0.90f, 1f));
            mediaScale.InsertKeyFrame(k80, new Vector3(0.98f, 0.98f, 1f), enterMainCurve);
            mediaScale.InsertKeyFrame(1f, Vector3.One, enterTailDecel);
            mediaScale.Duration = morphDur;
            mediaScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Scale", mediaScale);
        }

        // 4) UI 控件层：~80% 开始显现，100% 覆盖全窗后再过约 0.2s 完全显现！
        var t80Total = (float)(playThresholdMs / (double)totalMs);
        var t100Total = (float)(morphMs / (double)totalMs);
        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            using (var cop = compositor.CreateScalarKeyFrameAnimation())
            {
                cop.InsertKeyFrame(0f, 0f);
                cop.InsertKeyFrame(t80Total, 0f, linear);
                cop.InsertKeyFrame(t100Total, 0.56f, chromeRevealEase);
                cop.InsertKeyFrame(1f, 1f, chromeRevealEase);
                cop.Duration = totalDur;
                cop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cv.StartAnimation("Opacity", cop);
            }
            using (var ctrans = compositor.CreateVector3KeyFrameAnimation())
            {
                ctrans.InsertKeyFrame(0f, new Vector3(0f, 8f, 0f));
                ctrans.InsertKeyFrame(t80Total, new Vector3(0f, 8f, 0f), linear);
                ctrans.InsertKeyFrame(t100Total, new Vector3(0f, 1.5f, 0f), chromeRevealEase);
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
        var isLight = Motion.QualityLevel == MotionQualityLevel.Light;
        var fullExitMs = isLight ? MotionProfile.MediaMorphExitDurationLight : MotionProfile.MediaMorphExitDuration;
        // 如果在进入尚未到一半就被用户按 Esc 打断：按剩余进度按比例收紧时长，迅速无缝缩回卡片
        var enterScaleHint = wasMidEnter
            ? Math.Clamp(elapsedEnterMs / (double)(isLight ? MotionProfile.MediaMorphEnterDurationLight : MotionProfile.MediaMorphEnterDuration), 0.25, 1.0)
            : 1.0;
        var exitMs = wasMidEnter ? Math.Max(200, (int)Math.Round(fullExitMs * Math.Min(1.0, enterScaleHint + 0.15))) : fullExitMs;
        var exitDur = TimeSpan.FromMilliseconds(exitMs);

        var hostVisual = ElementCompositionPreview.GetElementVisual(_host);
        var compositor = hostVisual.Compositor;
        var clipGeo = _clipGeometry!;

        var deltaX = (float)((targetRect.X + targetRect.Width * 0.5) - (fullW * 0.5));
        var deltaY = (float)((targetRect.Y + targetRect.Height * 0.5) - (fullH * 0.5));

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
            _origin?.SetSourceCardOpacity(1f);
            _origin = null;
            _activeContent = null;
            ClearClipAndOverlays(keepTransparent: true);
            try { finalize?.Invoke(); } catch { }
        };
        batch.Completed += _batchHandler;

        // C1 切线匹配双段样条：前 42%（100%→80%）温柔收拢同时控件完全归零，在 80% 节点以相等切线斜率接力并显著加速回弹至原卡片
        using var slowStart = Motion.CreateBezierEase(compositor, new MotionBezier(0.28f, 0.08f, 0.68f, 0.52f));
        using var swiftShrink = Motion.CreateBezierEase(compositor, new MotionBezier(0.38f, 0.20f, 0.44f, 1.00f));
        using var chromeExitEase = Motion.CreateBezierEase(compositor, new MotionBezier(0.22f, 0.14f, 0.42f, 1.00f));
        using var cardRevealEase = Motion.CreateBezierEase(compositor, MotionProfile.CardExpandCurve);
        using var linear = compositor.CreateLinearEasingFunction();

        var slowRatio = MotionProfile.MediaMorphExitSlowRatio; // 0.42: 前 42% 慢速缩至 80% 大小，控件恰好在此完全消失

        static Vector2 LerpVec(Vector2 a, Vector2 b, float t) => Vector2.Lerp(a, b, t);
        var fullOff = Vector2.Zero;
        var cardOff = new Vector2((float)targetRect.X, (float)targetRect.Y);
        var fullSize = new Vector2((float)fullW, (float)fullH);
        var cardSize = new Vector2((float)Math.Max(1.0, targetRect.Width), (float)Math.Max(1.0, targetRect.Height));
        var cardR = new Vector2((float)Math.Max(4.0, _origin!.CardRadius.TopLeft), (float)Math.Max(4.0, _origin.CardRadius.TopLeft));

        // 1) 几何外形：0 → 80%(缓慢收缩) → 0%(缩小速度加快直抵原卡片位置与小圆角)
        using (var offAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            offAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                offAnim.InsertKeyFrame(slowRatio, LerpVec(fullOff, cardOff, 0.20f), slowStart);
            }
            offAnim.InsertKeyFrame(1f, cardOff, swiftShrink);
            offAnim.Duration = exitDur;
            offAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Offset", offAnim);
        }
        using (var sizeAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            sizeAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                sizeAnim.InsertKeyFrame(slowRatio, LerpVec(fullSize, cardSize, 0.20f), slowStart);
            }
            sizeAnim.InsertKeyFrame(1f, cardSize, swiftShrink);
            sizeAnim.Duration = exitDur;
            sizeAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("Size", sizeAnim);
        }
        using (var radAnim = compositor.CreateVector2KeyFrameAnimation())
        {
            radAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                radAnim.InsertKeyFrame(slowRatio, cardR * 0.55f, slowStart);
            }
            radAnim.InsertKeyFrame(1f, cardR, swiftShrink);
            radAnim.Duration = exitDur;
            radAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            clipGeo.StartAnimation("CornerRadius", radAnim);
        }

        // 2) UI 控件层：缩小到界面 80%（0..slowRatio）时彻底降为 0 完全消失！
        var chromeExitDur = TimeSpan.FromMilliseconds(Math.Max(60, (int)Math.Round(exitMs * slowRatio)));
        foreach (var chrome in transitionView.TransitionChromeElements)
        {
            var cv = ElementCompositionPreview.GetElementVisual(chrome);
            using var cop = compositor.CreateScalarKeyFrameAnimation();
            cop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            cop.InsertKeyFrame(1f, 0f, chromeExitEase);
            cop.Duration = chromeExitDur;
            cop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            cv.StartAnimation("Opacity", cop);
        }

        // 3) 卡片真实底色与边框先稳妥浮现托住过渡
        if (_solidBasePlate is not null)
        {
            var bv = ElementCompositionPreview.GetElementVisual(_solidBasePlate);
            using var bop = compositor.CreateScalarKeyFrameAnimation();
            bop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            bop.InsertKeyFrame(0.30f, 1f, linear);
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
            pop.InsertKeyFrame(0.45f, 1f, cardRevealEase);
            pop.InsertKeyFrame(1f, 1f);
            pop.Duration = exitDur;
            pop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            pv.StartAnimation("Opacity", pop);
        }
        if (_outlineBorder is not null)
        {
            var ov = ElementCompositionPreview.GetElementVisual(_outlineBorder);
            using var oop = compositor.CreateScalarKeyFrameAnimation();
            oop.InsertExpressionKeyFrame(0f, "this.StartingValue");
            oop.InsertKeyFrame(slowRatio, 0.35f, linear);
            oop.InsertKeyFrame(1f, 1f, swiftShrink);
            oop.Duration = exitDur;
            oop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            ov.StartAnimation("Opacity", oop);
        }

        // 4) 媒体画面（视频画面 / 音频氛围背景 / 图片画面）：
        // 前 slowRatio(80%) 保持 1.0 清晰可见，之后随加速收缩平滑消隐，中心与裁剪框共享同一条 C1 曲线！
        using (var mediaOp = compositor.CreateScalarKeyFrameAnimation())
        {
            mediaOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                mediaOp.InsertKeyFrame(slowRatio, 1f, linear);
            }
            mediaOp.InsertKeyFrame(0.88f, 0f, swiftShrink);
            mediaOp.InsertKeyFrame(1f, 0f);
            mediaOp.Duration = exitDur;
            mediaOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Opacity", mediaOp);
        }
        using (var mediaTrans = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaTrans.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                mediaTrans.InsertKeyFrame(slowRatio, new Vector3(deltaX * 0.20f, deltaY * 0.20f, 0f), slowStart);
            }
            mediaTrans.InsertKeyFrame(1f, new Vector3(deltaX, deltaY, 0f), swiftShrink);
            mediaTrans.Duration = exitDur;
            mediaTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Translation", mediaTrans);
        }
        using (var mediaScale = compositor.CreateVector3KeyFrameAnimation())
        {
            mediaScale.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                mediaScale.InsertKeyFrame(slowRatio, new Vector3(0.98f, 0.98f, 1f), slowStart);
            }
            mediaScale.InsertKeyFrame(1f, new Vector3(0.90f, 0.90f, 1f), swiftShrink);
            mediaScale.Duration = exitDur;
            mediaScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            mediaVisual.StartAnimation("Scale", mediaScale);
        }

        // 5) 原卡片内容：画面渐隐的同时渐渐显现，直至回到原卡片大小完好接管
        if (_snapshotImage is not null && _snapshotImage.Visibility == Visibility.Visible)
        {
            var sv = ElementCompositionPreview.GetElementVisual(_snapshotImage);
            using var snapOp = compositor.CreateScalarKeyFrameAnimation();
            snapOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            if (!wasMidEnter || enterScaleHint > 0.78)
            {
                snapOp.InsertKeyFrame(slowRatio, 0f, linear);
            }
            snapOp.InsertKeyFrame(0.96f, 1f, cardRevealEase);
            snapOp.InsertKeyFrame(1f, 1f);
            snapOp.Duration = exitDur;
            snapOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            sv.StartAnimation("Opacity", snapOp);
        }

        batch.End();
    }

    private void ClearClipAndOverlays(bool keepTransparent = false)
    {
        if (_solidBasePlate is not null) _solidBasePlate.Visibility = Visibility.Collapsed;
        if (_backdropProxy is not null) _backdropProxy.Visibility = Visibility.Collapsed;
        if (_snapshotImage is not null)
        {
            _snapshotImage.Visibility = Visibility.Collapsed;
            _snapshotImage.Source = null;
        }
        if (_outlineBorder is not null) _outlineBorder.Visibility = Visibility.Collapsed;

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
