using System.Numerics;
using Microsoft.UI.Composition;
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
/// 阶段二标杆二：删除按键 → 卡片消解 → 独立保留垃圾桶代理 → 纸团弧线入桶 → 下方列表 FLIP 补位（第 11 节）。
/// 严格保证：
/// - 仅在真实删除确认并后端删除成功后才触发不可逆动画；取消或失败保持原卡片并闭合桶盖
/// - 若删除按钮位于卡片内部，使用独立临时视觉层在原位接管保留垃圾桶直到纸团投递结束并合盖
/// - 卡片内容缩小时柔和淡出衔接矢量纸团，禁止压缩为丑陋文字密集块
/// - 下方残存卡片采用一次真实布局变化 + 合成器 Translation FLIP 补位，绝不重建或整体重淡入
/// - 支持随时被切页、连删或降级模式即时安全打断与清理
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
        if (cardElement is null || trashButton is null || !cardElement.IsLoaded || !Motion.Enabled)
        {
            return null;
        }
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
            var trashOrigin = trashButton.TransformToVisual(overlay).TransformPoint(new Point(0, 0));

            if (double.IsNaN(cardOrigin.X) || double.IsNaN(cardOrigin.Y) ||
                cardElement.ActualWidth < 8 || cardElement.ActualHeight < 8 ||
                trashButton.ActualWidth < 4 || trashButton.ActualHeight < 4)
            {
                return null;
            }

            var cardBounds = new Rect(cardOrigin.X, cardOrigin.Y, cardElement.ActualWidth, cardElement.ActualHeight);
            var trashBounds = new Rect(trashOrigin.X, trashOrigin.Y, trashButton.ActualWidth, trashButton.ActualHeight);

            var beforeTopY = LinkedMotionCoordinator.CaptureVisibleItemsTopY(repeater, overlay);

            ImageSource? snapshot = null;
            // Light 轻量模式跳过单卡截图，降低离屏采样开销
            if (Motion.QualityLevel == MotionQualityLevel.Full)
            {
                var savedTrashOpacity = trashButton.Opacity;
                try
                {
                    // 截图前短暂隐去原卡片内的垃圾桶，避免缩小代理与原位独立垃圾桶重影
                    trashButton.Opacity = 0;
                    var rtb = new RenderTargetBitmap();
                    var renderTask = rtb.RenderAsync(cardElement).AsTask();
                    if (await Task.WhenAny(renderTask, Task.Delay(75)) == renderTask && rtb.PixelWidth > 0 && rtb.PixelHeight > 0)
                    {
                        snapshot = rtb;
                    }
                }
                catch { }
                finally
                {
                    trashButton.Opacity = savedTrashOpacity;
                }
            }

            var dangerBrush = WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniDangerBtnFg");
            var cardBg = (cardElement as Border)?.Background ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardSurfaceBrush");
            var cardBorder = (cardElement as Border)?.BorderBrush ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardBorderBrush");
            var paperFill = WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniCardHoverBrush")
                ?? WindowMaterialPalette.ResolveThemeBrush(cardElement, "OmniTagSurfaceBrush");
            var paperStroke = WindowMaterialPalette.ResolveThemeBrush(cardElement, "TextFillColorSecondaryBrush")
                ?? dangerBrush;
            var radius = (cardElement as Border)?.CornerRadius ?? new CornerRadius(8);

            return new DeleteVisualCapture(
                overlay,
                overlay,
                repeater,
                cardBounds,
                trashBounds,
                snapshot,
                beforeTopY,
                dangerBrush,
                cardBg,
                cardBorder,
                paperFill,
                paperStroke,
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

    /// <summary>
    /// 在列表项移除并触发单次布局后立即启动关联视觉编排：
    /// 0~100ms 桶盖张开 40°，60~360ms 卡片向垃圾桶收束，100~400ms 纸团弧线入桶，
    /// 300~450ms 桶盖关闭，300~610ms 下方残存卡片平滑 FLIP 补位。
    /// </summary>
    public static void Launch(DeleteVisualCapture capture, object logicalSource)
    {
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !capture.OverlayHost.IsLoaded)
        {
            return;
        }

        // 先对发生位移动作的其余列表项做 FLIP 上移（Light 轻量模式零延迟 190ms 快速补位，Full 模式 155ms 延迟 + 255ms 顺滑上移 = 410ms）
        var isFull = Motion.QualityLevel == MotionQualityLevel.Full;
        if (capture.Repeater is not null && capture.BeforeTopY.Count > 0)
        {
            try { capture.Repeater.UpdateLayout(); } catch { }
            LinkedMotionCoordinator.AnimateRepeaterReflow(
                capture.Repeater,
                capture.ReferenceRoot,
                capture.BeforeTopY,
                delayMs: isFull ? MotionProfile.DeleteListReflowDelay : 0,
                durationMs: isFull ? MotionProfile.DeleteListReflowDuration : 190);
        }

        if (!isFull)
        {
            // Light 轻量模式：只播放简要无纸团无副本轻退场提示
            LaunchLightVariant(capture, logicalSource);
            return;
        }

        var session = new DeleteChoreographySession(capture, logicalSource);
        LinkedMotionCoordinator.RegisterSession(session);
        session.Start();
    }

    private static void LaunchLightVariant(DeleteVisualCapture capture, object logicalSource)
    {
        var session = new LightDeleteSession(capture, logicalSource);
        LinkedMotionCoordinator.RegisterSession(session);
        session.Start();
    }

    private sealed class LightDeleteSession(DeleteVisualCapture cap, object source) : ILinkedChoreographySession
    {
        private Border? _lightPlate;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completed;
        private bool _settled;

        public object Source => source;
        public object? Target => cap.Repeater;
        public bool IsAnimating => !_settled && _batch is not null;

        public void Start()
        {
            try
            {
                _lightPlate = new Border
                {
                    Width = cap.CardBounds.Width,
                    Height = cap.CardBounds.Height,
                    CornerRadius = cap.CardRadius,
                    Background = cap.CardBgBrush,
                    BorderBrush = cap.CardBorderBrush,
                    BorderThickness = new Thickness(1),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(_lightPlate, cap.CardBounds.X);
                Canvas.SetTop(_lightPlate, cap.CardBounds.Y);
                cap.OverlayHost.Children.Add(_lightPlate);

                ElementCompositionPreview.SetIsTranslationEnabled(_lightPlate, true);
                var v = ElementCompositionPreview.GetElementVisual(_lightPlate);
                var compositor = v.Compositor;
                v.CenterPoint = new Vector3((float)(cap.CardBounds.Width * 0.5), (float)(cap.CardBounds.Height * 0.5), 0f);

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _batch = batch;
                _completed = (_, _) => Cleanup();
                batch.Completed += _completed;

                var dur = TimeSpan.FromMilliseconds(160);
                var ease = Motion.NaturalExitEase(compositor);

                using var op = compositor.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0.90f);
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = dur;
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Opacity", op);

                using var sc = compositor.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(0f, Vector3.One);
                sc.InsertKeyFrame(1f, new Vector3(0.96f, 0.88f, 1f), ease);
                sc.Duration = dur;
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Scale", sc);

                using var tr = compositor.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0f, Vector3.Zero);
                tr.InsertKeyFrame(1f, new Vector3(-10f, 0f, 0f), ease);
                tr.Duration = dur;
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", tr);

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
            var b = _batch;
            var c = _completed;
            _batch = null;
            _completed = null;
            if (b is not null)
            {
                try { if (c is not null) b.Completed -= c; b.Dispose(); } catch { }
            }
            if (_lightPlate is not null)
            {
                try { cap.OverlayHost.Children.Remove(_lightPlate); } catch { }
                _lightPlate = null;
            }
        }
    }

    private sealed class DeleteChoreographySession(DeleteVisualCapture cap, object source) : ILinkedChoreographySession
    {
        private Border? _cardProxy;
        private Border? _trashProxyHost;
        private SemanticTrashIcon? _trashProxyIcon;
        private FrameworkElement? _paperBall;
        private CompositionScopedBatch? _masterBatch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _masterCompleted;
        private bool _cleaned;

        public object Source => source;
        public object? Target => cap.Repeater;
        public bool IsAnimating => !_cleaned && _masterBatch is not null;

        public void Start()
        {
            try
            {
                var overlay = cap.OverlayHost;
                var fallbackFill = new SolidColorBrush(Color.FromArgb(140, 128, 128, 136));
                var fallbackStroke = new SolidColorBrush(Color.FromArgb(200, 180, 184, 192));

                // 1. 卡片临时视觉代理（内容随缩小渐退衔接纸团，绝不压缩成脏糊文字群）
                _cardProxy = new Border
                {
                    Width = cap.CardBounds.Width,
                    Height = cap.CardBounds.Height,
                    CornerRadius = cap.CardRadius,
                    Background = cap.CardBgBrush ?? fallbackFill,
                    BorderBrush = cap.CardBorderBrush ?? fallbackStroke,
                    BorderThickness = new Thickness(1),
                    IsHitTestVisible = false
                };
                if (cap.CardSnapshot is not null)
                {
                    _cardProxy.Child = new Image
                    {
                        Source = cap.CardSnapshot,
                        Stretch = Stretch.Fill,
                        IsHitTestVisible = false
                    };
                }
                Canvas.SetLeft(_cardProxy, cap.CardBounds.X);
                Canvas.SetTop(_cardProxy, cap.CardBounds.Y);
                overlay.Children.Add(_cardProxy);

                // 2. 独立临时垃圾桶宿主代理（按钮在即将消失的卡片内，必须在桶位原处保留直到纸团进入且桶盖闭合）
                _trashProxyIcon = new SemanticTrashIcon
                {
                    IconSize = 15,
                    StrokeThickness = 1.4,
                    Foreground = cap.DangerBrush ?? fallbackStroke
                };
                _trashProxyHost = new Border
                {
                    Width = cap.TrashBtnBounds.Width,
                    Height = cap.TrashBtnBounds.Height,
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(14, 240, 82, 82)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(24, 240, 82, 82)),
                    BorderThickness = new Thickness(1),
                    Child = _trashProxyIcon,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(_trashProxyHost, cap.TrashBtnBounds.X);
                Canvas.SetTop(_trashProxyHost, cap.TrashBtnBounds.Y);
                overlay.Children.Add(_trashProxyHost);

                // 3. 简洁低饱和矢量纸团（初始隐藏，于 100ms 接管卡片收敛形态飞入桶口）
                _paperBall = SemanticTrashIcon.CreateVectorPaperBall(
                    cap.PaperStrokeBrush ?? fallbackStroke,
                    cap.PaperFillBrush ?? fallbackFill);
                var cardCenterX = (float)(cap.CardBounds.X + cap.CardBounds.Width * 0.44);
                var cardCenterY = (float)(cap.CardBounds.Y + cap.CardBounds.Height * 0.46);
                var trashCenterX = (float)(cap.TrashBtnBounds.X + cap.TrashBtnBounds.Width * 0.5);
                var trashCenterY = (float)(cap.TrashBtnBounds.Y + cap.TrashBtnBounds.Height * 0.5);

                // 纸团初始停靠在卡片视觉核心，紧贴卡片收缩方向衔接抛出
                var ballStartX = cardCenterX * 0.42f + trashCenterX * 0.58f - 9f;
                var ballStartY = cardCenterY * 0.42f + trashCenterY * 0.58f - 9f;
                Canvas.SetLeft(_paperBall, ballStartX);
                Canvas.SetTop(_paperBall, ballStartY);
                overlay.Children.Add(_paperBall);

                // 确保桶代理已初始化 Visual 并将桶盖由 25° 衔接开至 40°
                _trashProxyIcon.SetImmediateOpenForProxy(MotionProfile.DeleteHoverLidAngle, new Vector3(0.32f, -MotionProfile.DeleteHoverLidLiftDip, 0f));

                ElementCompositionPreview.SetIsTranslationEnabled(_cardProxy, true);
                ElementCompositionPreview.SetIsTranslationEnabled(_trashProxyHost, true);
                ElementCompositionPreview.SetIsTranslationEnabled(_paperBall, true);

                var cardV = ElementCompositionPreview.GetElementVisual(_cardProxy);
                var trashHostV = ElementCompositionPreview.GetElementVisual(_trashProxyHost);
                var ballV = ElementCompositionPreview.GetElementVisual(_paperBall);
                var compositor = cardV.Compositor;

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _masterBatch = batch;
                _masterCompleted = (_, _) => Cleanup();
                batch.Completed += _masterCompleted;

                // 阶段 A (0~90ms): 桶盖顺滑从当前态张开至 42°
                _trashProxyIcon.OpenWideForDelete();

                // 阶段 B (35~265ms): 卡片向删除键聚拢收束并在前半程保留清晰体态后再柔和移交纸团
                cardV.CenterPoint = new Vector3((float)(cap.CardBounds.Width * 0.5), (float)(cap.CardBounds.Height * 0.5), 0f);
                var cardDelta = new Vector3(trashCenterX - (float)(cap.CardBounds.X + cap.CardBounds.Width * 0.5),
                                            trashCenterY - (float)(cap.CardBounds.Y + cap.CardBounds.Height * 0.5), 0f);
                var cardDur = TimeSpan.FromMilliseconds(MotionProfile.DeleteCardShrinkDuration);
                var cardDelay = TimeSpan.FromMilliseconds(MotionProfile.DeleteCardShrinkDelay);
                var enterEase = Motion.Ease(compositor);
                var exitEase = Motion.NaturalExitEase(compositor);

                using var cardScale = compositor.CreateVector3KeyFrameAnimation();
                cardScale.InsertKeyFrame(0f, Vector3.One);
                cardScale.InsertKeyFrame(0.42f, new Vector3(0.68f, 0.56f, 1f), enterEase);
                cardScale.InsertKeyFrame(1f, new Vector3(0.16f, 0.18f, 1f), exitEase);
                cardScale.Duration = cardDur;
                cardScale.DelayTime = cardDelay;
                cardScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cardV.StartAnimation("Scale", cardScale);

                using var cardTrans = compositor.CreateVector3KeyFrameAnimation();
                cardTrans.InsertKeyFrame(0f, Vector3.Zero);
                cardTrans.InsertKeyFrame(1f, cardDelta * 0.90f, enterEase);
                cardTrans.Duration = cardDur;
                cardTrans.DelayTime = cardDelay;
                cardTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cardV.StartAnimation("Translation", cardTrans);

                using var cardOp = compositor.CreateScalarKeyFrameAnimation();
                cardOp.InsertKeyFrame(0f, 1f);
                cardOp.InsertKeyFrame(0.45f, 0.62f, enterEase);
                cardOp.InsertKeyFrame(0.78f, 0.12f, exitEase);
                cardOp.InsertKeyFrame(1f, 0f);
                cardOp.Duration = cardDur;
                cardOp.DelayTime = cardDelay;
                cardOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                cardV.StartAnimation("Opacity", cardOp);

                // 阶段 C (75~310ms): 矢量纸团接棒沿自然抛物线投入敞开的垃圾桶口并缩隐
                ballV.CenterPoint = new Vector3(9f, 9f, 0f);
                ballV.Opacity = 0f;
                ballV.Scale = new Vector3(0.70f, 0.70f, 1f);

                var ballEndX = trashCenterX - 9f - ballStartX;
                var ballEndY = (trashCenterY - 1.5f) - 9f - ballStartY;
                var arcLiftY = MathF.Min(ballEndY, 0f) - 20f; // 柔和的抛物线高点
                var ballDur = TimeSpan.FromMilliseconds(MotionProfile.DeletePaperBallDuration);
                var ballDelay = TimeSpan.FromMilliseconds(MotionProfile.DeletePaperBallDelay);

                using var ballTrans = compositor.CreateVector3KeyFrameAnimation();
                ballTrans.InsertKeyFrame(0f, Vector3.Zero);
                ballTrans.InsertKeyFrame(0.36f, new Vector3(ballEndX * 0.44f, arcLiftY, 0f), enterEase);
                ballTrans.InsertKeyFrame(0.84f, new Vector3(ballEndX, ballEndY - 2f, 0f), Motion.PageExitEase(compositor));
                ballTrans.InsertKeyFrame(1f, new Vector3(ballEndX, ballEndY + 1f, 0f));
                ballTrans.Duration = ballDur;
                ballTrans.DelayTime = ballDelay;
                ballTrans.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                ballV.StartAnimation("Translation", ballTrans);

                using var ballScale = compositor.CreateVector3KeyFrameAnimation();
                ballScale.InsertKeyFrame(0f, new Vector3(0.70f, 0.70f, 1f));
                ballScale.InsertKeyFrame(0.28f, new Vector3(1.08f, 1.04f, 1f), enterEase);
                ballScale.InsertKeyFrame(0.76f, new Vector3(0.82f, 0.82f, 1f), exitEase);
                ballScale.InsertKeyFrame(1f, new Vector3(0.18f, 0.18f, 1f), exitEase);
                ballScale.Duration = ballDur;
                ballScale.DelayTime = ballDelay;
                ballScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                ballV.StartAnimation("Scale", ballScale);

                using var ballRot = compositor.CreateScalarKeyFrameAnimation();
                ballRot.InsertKeyFrame(0f, -14f);
                ballRot.InsertKeyFrame(1f, 175f, enterEase);
                ballRot.Duration = ballDur;
                ballRot.DelayTime = ballDelay;
                ballRot.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                ballV.StartAnimation("RotationAngleInDegrees", ballRot);

                using var ballOp = compositor.CreateScalarKeyFrameAnimation();
                ballOp.InsertKeyFrame(0f, 0f);
                ballOp.InsertKeyFrame(0.16f, 1f, enterEase);
                ballOp.InsertKeyFrame(0.78f, 0.94f);
                ballOp.InsertKeyFrame(1f, 0f, exitEase);
                ballOp.Duration = ballDur;
                ballOp.DelayTime = ballDelay;
                ballOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                ballV.StartAnimation("Opacity", ballOp);

                // 阶段 D (195~355ms): 纸团落入桶口瞬间给予克制轻吞微缩放反馈，随后合盖并收尾淡出独立垃圾桶代理
                _trashProxyIcon.CloseLid(MotionProfile.DeleteLidCloseDuration, MotionProfile.DeleteLidCloseDelay);

                trashHostV.CenterPoint = new Vector3((float)(cap.TrashBtnBounds.Width * 0.5), (float)(cap.TrashBtnBounds.Height * 0.5), 0f);
                using var trashScale = compositor.CreateVector3KeyFrameAnimation();
                trashScale.InsertKeyFrame(0f, Vector3.One);
                trashScale.InsertKeyFrame(0.45f, new Vector3(1.07f, 0.95f, 1f), enterEase);
                trashScale.InsertKeyFrame(1f, new Vector3(0.90f, 0.90f, 1f), exitEase);
                trashScale.DelayTime = TimeSpan.FromMilliseconds(195);
                trashScale.Duration = TimeSpan.FromMilliseconds(160);
                trashScale.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                trashHostV.StartAnimation("Scale", trashScale);

                using var trashFade = compositor.CreateScalarKeyFrameAnimation();
                trashFade.InsertKeyFrame(0f, 1f);
                trashFade.InsertKeyFrame(0.72f, 1f);
                trashFade.InsertKeyFrame(1f, 0f, exitEase);
                trashFade.Duration = TimeSpan.FromMilliseconds(355);
                trashFade.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                trashHostV.StartAnimation("Opacity", trashFade);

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
            if (_cleaned) return;
            _cleaned = true;

            var b = _masterBatch;
            var c = _masterCompleted;
            _masterBatch = null;
            _masterCompleted = null;
            if (b is not null)
            {
                try { if (c is not null) b.Completed -= c; b.Dispose(); } catch { }
            }

            try
            {
                _trashProxyIcon?.SettleImmediate();
                if (_cardProxy is not null) cap.OverlayHost.Children.Remove(_cardProxy);
                if (_trashProxyHost is not null) cap.OverlayHost.Children.Remove(_trashProxyHost);
                if (_paperBall is not null) cap.OverlayHost.Children.Remove(_paperBall);
            }
            catch { }

            _cardProxy = null;
            _trashProxyHost = null;
            _trashProxyIcon = null;
            _paperBall = null;
        }
    }
}
