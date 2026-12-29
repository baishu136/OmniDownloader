using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 单卡删除动效（批次处理 / 下载管理统一）：
/// 阶段 1（总约 300ms，Light 210ms）：在 OverlayHost 原位放置卡片外框代理，以卡片正中心为轴心由慢到快加速缩小；
///   内文字与其余卡片内容快速淡出，当缩小至原大小约 40%（约 220ms，Light 150ms）时卡片内容彻底消失；
/// 阶段 2（恰好在 40% 内容完全消失的同刻触发，约 270ms）：真实移除数据项后对残存卡片做纯 GPU Translation FLIP 平滑补位，
///   支持连续删除时以 this.StartingValue 平滑打断叠加。
/// 仅在真实删除成功后触发；取消、失败、切页、降级模式均即时安全清理。
/// </summary>
internal static class LivingDeleteChoreography
{
    internal sealed record DeleteVisualCapture(
        Canvas OverlayHost,
        FrameworkElement ReferenceRoot,
        ItemsRepeater? Repeater,
        Rect CardBounds,
        Rect TrashBtnBounds,
        ImageSource? CardSnapshot,
        string? PreviewTitle,
        Dictionary<object, double> BeforeTopY,
        Brush? DangerBrush,
        Brush? CardBgBrush,
        Brush? CardBorderBrush,
        Brush? PaperFillBrush,
        Brush? PaperStrokeBrush,
        CornerRadius CardRadius);

    private sealed class PendingReflowState
    {
        public readonly Dictionary<object, double> MergedBeforeY = new(ReferenceEqualityComparer.Instance);
        public UIElement? ReferenceRoot;
        public EventHandler<object>? LayoutHandler;
        public Microsoft.UI.Dispatching.DispatcherQueueTimer? SafetyTimer;
        public int Attempts;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ItemsRepeater, PendingReflowState> PendingReflows = new();

    /// <summary>
    /// 在真实删除刚成功、尚未移除 VisibleEntries 数据前捕获轻量卡片代理与列表基线坐标，
    /// 避免默认调用 RenderTargetBitmap 阻塞主线程。
    /// </summary>
    public static Task<DeleteVisualCapture?> PrepareAfterRealDeleteAsync(
        FrameworkElement? cardElement,
        FrameworkElement? trashButton,
        ItemsRepeater? repeater)
    {
        _ = trashButton;
        if (cardElement is null || !cardElement.IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            return Task.FromResult<DeleteVisualCapture?>(null);

        var overlay = LinkedMotionCoordinator.ResolveOverlayHost(cardElement);
        if (overlay is null || !overlay.IsLoaded) return Task.FromResult<DeleteVisualCapture?>(null);

        if (!LinkedMotionCoordinator.AreInSameVisibleViewport(cardElement, overlay, out _, out _) &&
            !IsElementVisibleInsideOverlay(cardElement, overlay))
        {
            return Task.FromResult<DeleteVisualCapture?>(null);
        }

        try
        {
            var cardOrigin = cardElement.TransformToVisual(overlay).TransformPoint(new Point(0, 0));
            if (double.IsNaN(cardOrigin.X) || double.IsNaN(cardOrigin.Y) ||
                cardElement.ActualWidth < 8 || cardElement.ActualHeight < 8)
            {
                return Task.FromResult<DeleteVisualCapture?>(null);
            }

            var cardBounds = new Rect(cardOrigin.X, cardOrigin.Y, cardElement.ActualWidth, cardElement.ActualHeight);
            var beforeTopY = LinkedMotionCoordinator.CaptureVisibleItemsTopY(repeater, overlay);
            var previewTitle = FindFirstVisibleTitle(cardElement);

            var cardBg = (cardElement as Border)?.Background ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardSurfaceBrush");
            var cardBorder = (cardElement as Border)?.BorderBrush ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardBorderBrush");
            var radius = (cardElement as Border)?.CornerRadius ?? new CornerRadius(8);

            return Task.FromResult<DeleteVisualCapture?>(new DeleteVisualCapture(
                overlay,
                overlay,
                repeater,
                cardBounds,
                default,
                null,
                previewTitle,
                beforeTopY,
                null,
                cardBg,
                cardBorder,
                null,
                null,
                radius));
        }
        catch
        {
            return Task.FromResult<DeleteVisualCapture?>(null);
        }
    }

    private static string? FindFirstVisibleTitle(DependencyObject root, int depth = 0)
    {
        if (depth > 8) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock { Visibility: Visibility.Visible } tb && !string.IsNullOrWhiteSpace(tb.Text))
            {
                return tb.Text;
            }
            var nested = FindFirstVisibleTitle(child, depth + 1);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static bool IsElementVisibleInsideOverlay(FrameworkElement el, FrameworkElement overlay)
    {
        try
        {
            var pt = el.TransformToVisual(overlay).TransformPoint(new Point(0, 0));
            return pt.Y + el.ActualHeight > 0 && pt.Y < overlay.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>列表项移除并触发单次布局后启动：卡片正中心向下缩小消失 + 残存卡片错峰下落补位。</summary>
    public static void Launch(DeleteVisualCapture capture, object logicalSource)
    {
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !capture.OverlayHost.IsLoaded) return;

        var isFull = Motion.QualityLevel == MotionQualityLevel.Full;
        if (capture.Repeater is not null && capture.BeforeTopY.Count > 0)
        {
            var repeater = capture.Repeater;
            var state = PendingReflows.GetOrCreateValue(repeater);
            // 连续删除时保留每项最早的基线 Y，将多次补位合并为同一次流畅滑动。
            foreach (var kv in capture.BeforeTopY)
            {
                state.MergedBeforeY.TryAdd(kv.Key, kv.Value);
            }
            state.ReferenceRoot = capture.ReferenceRoot;
            state.Attempts = 0;

            void Unhook()
            {
                if (state.LayoutHandler is not null)
                {
                    repeater.LayoutUpdated -= state.LayoutHandler;
                    state.LayoutHandler = null;
                }
                if (state.SafetyTimer is not null)
                {
                    try { state.SafetyTimer.Stop(); } catch { }
                    state.SafetyTimer = null;
                }
                state.MergedBeforeY.Clear();
            }

            if (state.LayoutHandler is null)
            {
                state.LayoutHandler = (_, _) =>
                {
                    if (!repeater.IsLoaded || !capture.OverlayHost.IsLoaded)
                    {
                        Unhook();
                        return;
                    }
                    var moved = LinkedMotionCoordinator.AnimateRepeaterReflow(
                        repeater,
                        state.ReferenceRoot ?? capture.ReferenceRoot,
                        state.MergedBeforeY,
                        delayMs: isFull ? MotionProfile.DeleteReflowDelay : MotionProfile.DeleteReflowDelayLight,
                        durationMs: isFull ? MotionProfile.DeleteReflowDuration : MotionProfile.DeleteReflowDurationLight);
                    if (moved > 0 || ++state.Attempts >= 6)
                    {
                        Unhook();
                    }
                };
                repeater.LayoutUpdated += state.LayoutHandler;
            }

            state.SafetyTimer?.Stop();
            state.SafetyTimer ??= repeater.DispatcherQueue?.CreateTimer();
            if (state.SafetyTimer is not null)
            {
                state.SafetyTimer.IsRepeating = false;
                state.SafetyTimer.Interval = TimeSpan.FromMilliseconds(140);
                state.SafetyTimer.Tick -= OnSafetyTick;
                state.SafetyTimer.Tick += OnSafetyTick;
                state.SafetyTimer.Start();
            }

            void OnSafetyTick(Microsoft.UI.Dispatching.DispatcherQueueTimer s, object e)
            {
                s.Tick -= OnSafetyTick;
                Unhook();
            }
        }

        var session = new DeleteCardSession(capture, logicalSource);
        LinkedMotionCoordinator.RegisterSession(session);
        session.Start();
    }

    private sealed class DeleteCardSession(DeleteVisualCapture cap, object source) : ILinkedChoreographySession
    {
        private Border? _cardProxy;
        private UIElement? _contentNode;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completed;
        private bool _settled;

        public object Source => source;
        public object? Target => cap.Repeater;
        public bool IsAnimating => !_settled && _batch is not null;

        public void Start()
        {
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !cap.OverlayHost.IsLoaded)
            {
                Cleanup();
                return;
            }

            try
            {
                var width = Math.Max(1.0, cap.CardBounds.Width);
                var height = Math.Max(1.0, cap.CardBounds.Height);

                _cardProxy = new Border
                {
                    Width = width,
                    Height = height,
                    CornerRadius = cap.CardRadius,
                    Background = cap.CardBgBrush,
                    BorderBrush = cap.CardBorderBrush,
                    BorderThickness = new Thickness(cap.CardBorderBrush is null ? 0 : 1),
                    IsHitTestVisible = false
                };
                if (cap.CardSnapshot is not null)
                {
                    _contentNode = new Image { Source = cap.CardSnapshot, Stretch = Stretch.Fill, IsHitTestVisible = false };
                    _cardProxy.Child = _contentNode;
                }
                else if (!string.IsNullOrWhiteSpace(cap.PreviewTitle))
                {
                    _contentNode = new TextBlock
                    {
                        Text = cap.PreviewTitle,
                        Margin = new Thickness(14, 12, 14, 12),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 2,
                        Opacity = 0.72,
                        IsHitTestVisible = false
                    };
                    _cardProxy.Child = _contentNode;
                }
                Canvas.SetLeft(_cardProxy, cap.CardBounds.X);
                Canvas.SetTop(_cardProxy, cap.CardBounds.Y);
                cap.OverlayHost.Children.Add(_cardProxy);

                ElementCompositionPreview.SetIsTranslationEnabled(_cardProxy, true);
                var visual = ElementCompositionPreview.GetElementVisual(_cardProxy);
                var compositor = visual.Compositor;
                // 轴心严格取卡片正中心
                visual.CenterPoint = new Vector3((float)(width * 0.5), (float)(height * 0.5), 0f);

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) => Cleanup();
                batch.Completed += _completed;

                var isLight = Motion.QualityLevel == MotionQualityLevel.Light;
                var durationMs = isLight ? MotionProfile.DeleteCardExitDurationLight : MotionProfile.DeleteCardExitDuration;
                var duration = TimeSpan.FromMilliseconds(durationMs);
                using var exitEase = Motion.CreateBezierEase(compositor, MotionProfile.FadeOutCurve);

                // 删卡：Scale 1.0 → 0.94 + Translation.Y 0 → -6 + Opacity 1 → 0（180ms）
                using (var scale = compositor.CreateVector3KeyFrameAnimation())
                {
                    scale.InsertKeyFrame(0f, Vector3.One);
                    scale.InsertKeyFrame(1f, new Vector3(0.94f, 0.94f, 1f), exitEase);
                    scale.Duration = duration;
                    scale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Scale", scale);
                }

                using (var shift = compositor.CreateVector3KeyFrameAnimation())
                {
                    shift.InsertKeyFrame(0f, Vector3.Zero);
                    shift.InsertKeyFrame(1f, new Vector3(0f, -6f, 0f), exitEase);
                    shift.Duration = duration;
                    shift.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Translation", shift);
                }

                using (var boxOpacity = compositor.CreateScalarKeyFrameAnimation())
                {
                    boxOpacity.InsertKeyFrame(0f, 1f);
                    boxOpacity.InsertKeyFrame(1f, 0f, exitEase);
                    boxOpacity.Duration = duration;
                    boxOpacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Opacity", boxOpacity);
                }

                // 内容层提前淡出，避免边缘与文字叠影
                if (_contentNode is not null)
                {
                    var contentVisual = ElementCompositionPreview.GetElementVisual(_contentNode);
                    using var contentOpacity = compositor.CreateScalarKeyFrameAnimation();
                    contentOpacity.InsertKeyFrame(0f, 1f);
                    contentOpacity.InsertKeyFrame(1f, 0f, exitEase);
                    contentOpacity.Duration = TimeSpan.FromMilliseconds(isLight ? MotionProfile.DeleteCardContentFadeDurationLight : MotionProfile.DeleteCardContentFadeDuration);
                    contentOpacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    contentVisual.StartAnimation("Opacity", contentOpacity);
                }

                batch.End();
            }
            catch
            {
                Cleanup();
            }
        }

        public void SettleImmediate() => Cleanup();

        public void Cleanup()
        {
            if (_settled) return;
            _settled = true;

            var batch = _batch;
            var completed = _completed;
            _batch = null;
            _completed = null;
            if (batch is not null)
            {
                try
                {
                    if (completed is not null) batch.Completed -= completed;
                    batch.Dispose();
                }
                catch { }
            }

            _contentNode = null;
            if (_cardProxy is not null)
            {
                try { cap.OverlayHost.Children.Remove(_cardProxy); } catch { }
                _cardProxy = null;
            }
        }
    }
}
