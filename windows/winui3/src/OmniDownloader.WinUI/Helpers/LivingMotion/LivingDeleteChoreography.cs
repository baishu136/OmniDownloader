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
/// 阶段 1（约 260ms，Light 180ms）：在 OverlayHost 原位放置卡片代理，以卡片正中心为轴心
///   沿正下方直线缩小至极小并淡出，不再使用垃圾桶代理或纸团抛物线；
/// 阶段 2（延迟 160ms，约 280ms）：真实移除数据项后对位置变化的可见卡片做纯 GPU Translation FLIP 补位，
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
        Dictionary<object, double> BeforeTopY,
        Brush? DangerBrush,
        Brush? CardBgBrush,
        Brush? CardBorderBrush,
        Brush? PaperFillBrush,
        Brush? PaperStrokeBrush,
        CornerRadius CardRadius);

    /// <summary>
    /// 在真实删除刚成功、尚未移除 VisibleEntries 数据前捕获卡片视觉副本与列表基线坐标。
    /// 批量删除时调用方不进入此单卡快照逻辑，保持轻量聚合反馈。
    /// </summary>
    public static async Task<DeleteVisualCapture?> PrepareAfterRealDeleteAsync(
        FrameworkElement? cardElement,
        FrameworkElement? trashButton,
        ItemsRepeater? repeater)
    {
        _ = trashButton;
        if (cardElement is null || !cardElement.IsLoaded || !Motion.Enabled) return null;
        if (Motion.QualityLevel == MotionQualityLevel.Off) return null;

        var overlay = LinkedMotionCoordinator.ResolveOverlayHost(cardElement);
        if (overlay is null || !overlay.IsLoaded) return null;

        if (!LinkedMotionCoordinator.AreInSameVisibleViewport(cardElement, overlay, out _, out _) &&
            !IsElementVisibleInsideOverlay(cardElement, overlay))
        {
            return null;
        }

        try
        {
            var cardOrigin = cardElement.TransformToVisual(overlay).TransformPoint(new Point(0, 0));
            if (double.IsNaN(cardOrigin.X) || double.IsNaN(cardOrigin.Y) ||
                cardElement.ActualWidth < 8 || cardElement.ActualHeight < 8)
            {
                return null;
            }

            var cardBounds = new Rect(cardOrigin.X, cardOrigin.Y, cardElement.ActualWidth, cardElement.ActualHeight);
            var beforeTopY = LinkedMotionCoordinator.CaptureVisibleItemsTopY(repeater, overlay);

            ImageSource? snapshot = null;
            if (Motion.QualityLevel == MotionQualityLevel.Full)
            {
                try
                {
                    var rtb = new RenderTargetBitmap();
                    var renderTask = rtb.RenderAsync(cardElement).AsTask();
                    if (await Task.WhenAny(renderTask, Task.Delay(75)) == renderTask && rtb.PixelWidth > 0 && rtb.PixelHeight > 0)
                    {
                        snapshot = rtb;
                    }
                }
                catch { }
            }

            var cardBg = (cardElement as Border)?.Background ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardSurfaceBrush");
            var cardBorder = (cardElement as Border)?.BorderBrush ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardBorderBrush");
            var radius = (cardElement as Border)?.CornerRadius ?? new CornerRadius(8);

            return new DeleteVisualCapture(
                overlay,
                overlay,
                repeater,
                cardBounds,
                default,
                snapshot,
                beforeTopY,
                null,
                cardBg,
                cardBorder,
                null,
                null,
                radius);
        }
        catch
        {
            return null;
        }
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
            void AfterLayout(object? sender, object args)
            {
                repeater.LayoutUpdated -= AfterLayout;
                if (!repeater.IsLoaded || !capture.OverlayHost.IsLoaded) return;
                LinkedMotionCoordinator.AnimateRepeaterReflow(
                    repeater,
                    capture.ReferenceRoot,
                    capture.BeforeTopY,
                    delayMs: isFull ? MotionProfile.DeleteReflowDelay : 110,
                    durationMs: isFull ? MotionProfile.DeleteReflowDuration : 200);
            }
            repeater.LayoutUpdated += AfterLayout;
            repeater.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => repeater.LayoutUpdated -= AfterLayout);
        }

        var session = new DeleteCardSession(capture, logicalSource);
        LinkedMotionCoordinator.RegisterSession(session);
        session.Start();
    }

    private sealed class DeleteCardSession(DeleteVisualCapture cap, object source) : ILinkedChoreographySession
    {
        private Border? _cardProxy;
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
                    _cardProxy.Child = new Image { Source = cap.CardSnapshot, Stretch = Stretch.Fill, IsHitTestVisible = false };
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
                var ease = Motion.Ease(compositor);

                // 沿正下方直线下沉：Translation 只改 Y，X 恒为 0
                using (var translation = compositor.CreateVector3KeyFrameAnimation())
                {
                    translation.InsertKeyFrame(0f, Vector3.Zero);
                    translation.InsertKeyFrame(0.35f, new Vector3(0f, (float)(height * 0.17), 0f), ease);
                    translation.InsertKeyFrame(1f, new Vector3(0f, (float)(height * 0.48), 0f), ease);
                    translation.Duration = duration;
                    translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Translation", translation);
                }

                // 前 35% 柔和收束到 0.86，随后长尾缩至 0.04
                using (var scale = compositor.CreateVector3KeyFrameAnimation())
                {
                    scale.InsertKeyFrame(0f, Vector3.One);
                    scale.InsertKeyFrame(0.35f, new Vector3(0.86f, 0.86f, 1f), ease);
                    scale.InsertKeyFrame(1f, new Vector3(0.04f, 0.04f, 1f), ease);
                    scale.Duration = duration;
                    scale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Scale", scale);
                }

                // 前 35% 维持可见形态（0.85），后 65% 平滑消散
                using (var opacity = compositor.CreateScalarKeyFrameAnimation())
                {
                    opacity.InsertKeyFrame(0f, 1f);
                    opacity.InsertKeyFrame(0.35f, 0.85f);
                    opacity.InsertKeyFrame(1f, 0f, ease);
                    opacity.Duration = duration;
                    opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    visual.StartAnimation("Opacity", opacity);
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

            if (_cardProxy is not null)
            {
                try { cap.OverlayHost.Children.Remove(_cardProxy); } catch { }
                _cardProxy = null;
            }
        }
    }
}
