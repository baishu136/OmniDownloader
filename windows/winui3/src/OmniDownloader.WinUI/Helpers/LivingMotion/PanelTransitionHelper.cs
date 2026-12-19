using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>边缘展开/折叠的裁剪锚点方向。</summary>
internal enum EdgeAnchor
{
    Top,
    Bottom,
    Right
}

/// <summary>
/// 弹窗与面板共用的纯 GPU Composition 过渡原语：
/// 支持边缘圆角 Clip 展开/收起、非对称方向交接、脉动反馈与任意进度无缝打断。
/// </summary>
internal static class PanelTransitionHelper
{
    private sealed class EdgeClipState
    {
        public int Gen;
        public bool UnloadedHooked;
        public EventHandler<object>? PendingLayoutHandler;
        public CompositionRoundedRectangleGeometry? ClipGeom;
        public CompositionGeometricClip? Clip;
        public Compositor? Compositor;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, EdgeClipState> EdgeStates = new();

    /// <summary>
    /// 通过 GPU <see cref="CompositionRoundedRectangleGeometry"/> + 透明度 + 轻量位移控制面板显隐，
    /// 支持中途打断与“先布局就绪、后播放动画”零闪烁展开。
    /// </summary>
    public static void SetEdgeClipVisible(
        FrameworkElement? element,
        bool visible,
        EdgeAnchor edge = EdgeAnchor.Top,
        float cornerRadius = 6f,
        float slideDistance = 8f,
        int openMs = 220,
        int closeMs = 170,
        bool immediate = false,
        Action? onCollapsed = null)
    {
        if (element is null) return;

        var state = EdgeStates.GetOrCreateValue(element);
        HookUnloaded(element, state);
        DetachPendingLayout(element, state);
        var gen = ++state.Gen;

        element.IsHitTestVisible = visible;
        var visual = ElementCompositionPreview.GetElementVisual(element);

        if (immediate || !Motion.Enabled)
        {
            ResetVisualAndClip(element, visual, state);
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) onCollapsed?.Invoke();
            return;
        }

        if (visible)
        {
            var wasVisible = element.Visibility == Visibility.Visible;
            element.Visibility = Visibility.Visible;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);

            var w = MathF.Ceiling((float)element.ActualWidth);
            var h = MathF.Ceiling((float)element.ActualHeight);
            if (!wasVisible || w < 2f || h < 2f)
            {
                if (!wasVisible && (w < 2f || h < 2f))
                {
                    // 首帧布局尚未完成前保持透明，避免 1 帧全高闪现
                    visual.SafeStopAnimation("Opacity");
                    visual.Opacity = 0f;
                    state.PendingLayoutHandler = (_, _) =>
                    {
                        DetachPendingLayout(element, state);
                        if (state.Gen != gen || element.Visibility != Visibility.Visible) return;
                        var lw = MathF.Ceiling((float)element.ActualWidth);
                        var lh = MathF.Ceiling((float)element.ActualHeight);
                        if (lw < 2f || lh < 2f)
                        {
                            ResetVisualAndClip(element, visual, state);
                            return;
                        }
                        RunEdgeOpen(visual, state, gen, edge, cornerRadius, slideDistance, openMs, lw, lh, isInterrupt: false);
                    };
                    element.LayoutUpdated += state.PendingLayoutHandler;
                    return;
                }
            }

            if (w < 2f || h < 2f)
            {
                ResetVisualAndClip(element, visual, state);
                return;
            }

            RunEdgeOpen(visual, state, gen, edge, cornerRadius, slideDistance, openMs, w, h, isInterrupt: wasVisible);
            return;
        }

        if (element.Visibility == Visibility.Collapsed)
        {
            ResetVisualAndClip(element, visual, state);
            onCollapsed?.Invoke();
            return;
        }

        var closeW = MathF.Ceiling((float)element.ActualWidth);
        var closeH = MathF.Ceiling((float)element.ActualHeight);
        if (closeW < 2f || closeH < 2f)
        {
            ResetVisualAndClip(element, visual, state);
            element.Visibility = Visibility.Collapsed;
            onCollapsed?.Invoke();
            return;
        }

        EnsureEdgeClip(visual, state, cornerRadius);
        var geom = state.ClipGeom!;
        if (visual.Clip is null)
        {
            geom.Offset = Vector2.Zero;
            geom.Size = new Vector2(closeW, closeH);
            visual.Clip = state.Clip;
        }

        var (endOffset, endSize, endTrans) = GetClosedGeometry(edge, closeW, closeH, slideDistance);
        var geomDur = Motion.ScaledDuration(closeMs);
        var opDur = Motion.ScaledDuration(Math.Min(closeMs, 125));

        var compositor = visual.Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (state.Gen != gen) return;
                element.Visibility = Visibility.Collapsed;
                ResetVisualAndClip(element, visual, state);
                onCollapsed?.Invoke();
            };

        CompositionVectorHelper.AnimateVector2(geom, "Size", endSize, geomDur, MotionProfile.CardCollapseCurve);
        CompositionVectorHelper.AnimateVector2(geom, "Offset", endOffset, geomDur, MotionProfile.CardCollapseCurve);
        CompositionVectorHelper.AnimateVector3(visual, "Translation", endTrans, geomDur, MotionProfile.CardCollapseCurve);
        CompositionVectorHelper.AnimateScalar(visual, "Opacity", 0f, opDur, MotionProfile.FadeOutCurve);
        batch.End();
    }

    /// <summary>同槽位方向交接（由调用方持有代次读回调，确保快速连续切换严格幂等）。</summary>
    public static void SwapViewsDirectional(
        int generation,
        Func<int> currentGeneration,
        FrameworkElement incoming,
        IReadOnlyList<FrameworkElement> allViews,
        bool forward,
        float shiftX = 16f,
        int outMs = 135,
        int inMs = 230,
        bool immediate = false,
        Action<FrameworkElement>? onCollapsed = null,
        bool vertical = false)
        => SwapViewsCore(generation, currentGeneration, incoming, allViews, forward, shiftX, outMs, inMs, immediate, onCollapsed, vertical);

    private static void SwapViewsCore(
        int generation,
        Func<int> currentGeneration,
        FrameworkElement incoming,
        IReadOnlyList<FrameworkElement> allViews,
        bool forward,
        float shiftX,
        int outMs,
        int inMs,
        bool immediate,
        Action<FrameworkElement>? onCollapsed,
        bool vertical)
    {
        var outgoing = new List<FrameworkElement>();
        foreach (var view in allViews)
        {
            if (ReferenceEquals(view, incoming)) continue;
            if (view.Visibility == Visibility.Visible) outgoing.Add(view);
        }

        if (immediate || !Motion.Enabled)
        {
            foreach (var view in allViews)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(view, true);
                var visual = ElementCompositionPreview.GetElementVisual(view);
                visual.SafeStopAnimation("Translation");
                visual.SafeStopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Opacity = 1f;
                var isTarget = ReferenceEquals(view, incoming);
                view.Visibility = isTarget ? Visibility.Visible : Visibility.Collapsed;
                view.IsHitTestVisible = isTarget;
                if (!isTarget) onCollapsed?.Invoke(view);
            }
            return;
        }

        var hasOutgoing = outgoing.Count > 0;
        var enterDur = Motion.ScaledDuration(inMs);
        var exitDur = Motion.ScaledDuration(outMs);
        var enterOpacityDur = Motion.ScaledDuration(Math.Min(inMs, 185));
        var enterDelay = hasOutgoing ? Motion.ScaledDuration(22) : 0;

        var wasIncomingVisible = incoming.Visibility == Visibility.Visible;
        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
        var inVisual = ElementCompositionPreview.GetElementVisual(incoming);
        if (!wasIncomingVisible)
        {
            inVisual.Opacity = 0f;
            var offset = forward ? shiftX : -shiftX;
            inVisual.Properties.InsertVector3("Translation", vertical ? new Vector3(0f, offset, 0f) : new Vector3(offset, 0f, 0f));
        }

        CompositionVectorHelper.AnimateVector3(inVisual, "Translation", Vector3.Zero, enterDur, MotionProfile.EnterCurve);
        CompositionVectorHelper.AnimateScalar(inVisual, "Opacity", 1f, enterOpacityDur, MotionProfile.EnterCurve, enterDelay);

        if (!hasOutgoing) return;

        var outVisualSample = ElementCompositionPreview.GetElementVisual(outgoing[0]);
        var batch = outVisualSample.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (currentGeneration() != generation) return;
            foreach (var v in outgoing)
            {
                if (ReferenceEquals(v, incoming)) continue;
                ElementCompositionPreview.SetIsTranslationEnabled(v, true);
                var vv = ElementCompositionPreview.GetElementVisual(v);
                vv.SafeStopAnimation("Translation");
                vv.SafeStopAnimation("Opacity");
                vv.Opacity = 1f;
                vv.Properties.InsertVector3("Translation", Vector3.Zero);
                v.Visibility = Visibility.Collapsed;
                onCollapsed?.Invoke(v);
            }
        };

        var exitOffset = forward ? -shiftX * 0.72f : shiftX * 0.72f;
        var exitTarget = vertical ? new Vector3(0f, exitOffset, 0f) : new Vector3(exitOffset, 0f, 0f);
        var exitOpacityDur = Motion.ScaledDuration(Math.Min(outMs, 115));
        foreach (var v in outgoing)
        {
            v.IsHitTestVisible = false;
            ElementCompositionPreview.SetIsTranslationEnabled(v, true);
            var ov = ElementCompositionPreview.GetElementVisual(v);
            CompositionVectorHelper.AnimateVector3(ov, "Translation", exitTarget, exitDur, MotionProfile.FadeOutCurve);
            CompositionVectorHelper.AnimateScalar(ov, "Opacity", 0f, exitOpacityDur, MotionProfile.FadeOutCurve);
        }
        batch.End();
    }

    /// <summary>单次悬停微卡片底色与 1px 描边覆盖层淡入淡出（140ms / 120ms）。</summary>
    public static void SetOverlayFade(FrameworkElement? overlay, bool hovered)
    {
        if (overlay is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(overlay);
        if (!Motion.Enabled)
        {
            visual.StopAnimation("Opacity");
            visual.Opacity = hovered ? 1f : 0f;
            return;
        }
        var dur = Motion.ScaledDuration(hovered ? 140 : 120);
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        CompositionVectorHelper.AnimateScalar(visual, "Opacity", hovered ? 1f : 0f, dur, curve);
    }

    /// <summary>大/中容器零过冲按压缩放（例如 0.988f）。</summary>
    public static void AnimateContainerPress(FrameworkElement? target, bool pressed, float pressedScale = 0.988f)
    {
        if (target is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(target);
        if (!Motion.Enabled)
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        var w = (float)target.ActualWidth;
        var h = (float)target.ActualHeight;
        if (w > 1f && h > 1f) visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
        var to = pressed ? new Vector3(pressedScale, pressedScale, 1f) : Vector3.One;
        var dur = Motion.ScaledDuration(pressed ? 75 : 165);
        var curve = pressed ? MotionProfile.CardExpandCurve : MotionProfile.EnterCurve;
        CompositionVectorHelper.AnimateVector3(visual, "Scale", to, dur, curve);
    }

    /// <summary>小控件确认微弹簧回弹（仅允许用于按钮/图标等小控件，DampingRatio 0.78f, Period 44ms）。</summary>
    public static void PlayCompactMicroSpringBounce(FrameworkElement? target, float kickScale = 0.92f)
    {
        if (target is null || !Motion.Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(target);
        var w = (float)target.ActualWidth;
        var h = (float)target.ActualHeight;
        if (w > 1f && h > 1f) visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
        visual.Scale = new Vector3(kickScale, kickScale, 1f);
        using var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = Vector3.One;
        spring.DampingRatio = 0.78f;
        spring.Period = TimeSpan.FromMilliseconds(44);
        spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation("Scale", spring);
    }

    /// <summary>220ms 水平微晃反馈（用于校验失败/未登录捕获提示，单多关键帧零覆写）。</summary>
    public static void PlayHorizontalShake(FrameworkElement? target, int totalDurationMs = 220)
    {
        if (target is null || !Motion.Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        var compositor = visual.Compositor;
        using var ease = Motion.CreateBezierEase(compositor, MotionProfile.EnterCurve);
        using var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(0.00f, Vector3.Zero);
        anim.InsertKeyFrame(0.18f, new Vector3(-6f, 0f, 0f), ease);
        anim.InsertKeyFrame(0.40f, new Vector3(5f, 0f, 0f), ease);
        anim.InsertKeyFrame(0.62f, new Vector3(-3.5f, 0f, 0f), ease);
        anim.InsertKeyFrame(0.82f, new Vector3(2f, 0f, 0f), ease);
        anim.InsertKeyFrame(1.00f, Vector3.Zero, ease);
        anim.Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(totalDurationMs));
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        visual.StartAnimation("Translation", anim);
    }

    /// <summary>文件拖拽抬起与落定微弹簧复位（Scale 0.982, Opacity 0.56）。</summary>
    public static void AnimateDragLift(FrameworkElement? target, bool dragging)
    {
        if (target is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(target);
        if (!Motion.Enabled)
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            return;
        }
        var w = (float)target.ActualWidth;
        var h = (float)target.ActualHeight;
        if (w > 1f && h > 1f) visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

        if (dragging)
        {
            CompositionVectorHelper.AnimateVector3(visual, "Scale", new Vector3(0.982f, 0.982f, 1f), Motion.ScaledDuration(120), MotionProfile.CardExpandCurve);
            CompositionVectorHelper.AnimateScalar(visual, "Opacity", 0.56f, Motion.ScaledDuration(120), MotionProfile.EnterCurve);
        }
        else
        {
            CompositionVectorHelper.AnimateScalar(visual, "Opacity", 1f, Motion.ScaledDuration(165), MotionProfile.EnterCurve);
            using var spring = visual.Compositor.CreateSpringVector3Animation();
            spring.FinalValue = Vector3.One;
            spring.DampingRatio = 0.80f;
            spring.Period = TimeSpan.FromMilliseconds(48);
            spring.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Scale", spring);
        }
    }

    private sealed class CoverZoomClipState
    {
        public int Gen;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, CoverZoomClipState> CoverZoomStates = new();

    /// <summary>已完成媒体封面内图悬停微缩放（1.0 ↔ 1.045，220ms / 180ms）。</summary>
    public static void AnimateInnerCoverHoverZoom(FrameworkElement? coverHost, bool hovered, float hoverScale = 1.045f, float cornerRadius = 6f)
    {
        if (coverHost is null) return;
        var img = SemanticIconBase.FindDescendant<Microsoft.UI.Xaml.Controls.Image>(coverHost);
        if (img is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(img);
        var state = CoverZoomStates.GetOrCreateValue(img);
        var gen = ++state.Gen;

        if (!Motion.Enabled || (hovered && img.Source is null))
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(img) is FrameworkElement resetHost)
            {
                try { ElementCompositionPreview.GetElementVisual(resetHost).Clip = null; } catch { }
            }
            return;
        }
        var w = img.ActualWidth > 1 ? (float)img.ActualWidth : 80f;
        var h = img.ActualHeight > 1 ? (float)img.ActualHeight : 50f;
        visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
        var clipHost = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(img) as FrameworkElement;
        if (hovered && clipHost is not null && clipHost.ActualWidth > 1 && clipHost.ActualHeight > 1)
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(clipHost);
            if (hostVisual.Clip is null)
            {
                var r = cornerRadius;
                if (clipHost is Border hostBorder)
                {
                    r = (float)Math.Max(0.0, hostBorder.CornerRadius.TopLeft - hostBorder.BorderThickness.Left);
                }
                else if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(clipHost) is Border parentBorder)
                {
                    r = (float)Math.Max(0.0, parentBorder.CornerRadius.TopLeft - parentBorder.BorderThickness.Left);
                }
                else if (clipHost is Grid hostGrid)
                {
                    r = (float)hostGrid.CornerRadius.TopLeft;
                }
                using var geom = hostVisual.Compositor.CreateRoundedRectangleGeometry();
                geom.Size = new Vector2((float)clipHost.ActualWidth, (float)clipHost.ActualHeight);
                geom.CornerRadius = new Vector2(r, r);
                hostVisual.Clip = hostVisual.Compositor.CreateGeometricClip(geom);
            }
        }

        if (hovered)
        {
            CompositionVectorHelper.AnimateVector3(
                visual,
                "Scale",
                new Vector3(hoverScale, hoverScale, 1f),
                Motion.ScaledDuration(220),
                MotionProfile.EnterCurve);
            return;
        }

        var compositor = visual.Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        CompositionVectorHelper.AnimateVector3(
            visual,
            "Scale",
            Vector3.One,
            Motion.ScaledDuration(180),
            MotionProfile.NaturalExitCurve);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (state.Gen != gen) return;
            if (clipHost is not null)
            {
                try { ElementCompositionPreview.GetElementVisual(clipHost).Clip = null; } catch { }
            }
        };
        batch.End();
    }

    /// <summary>在可视树中按 Tag 查找首个子元素，用于定位卡片徽章、轮廓层等局部视觉节点。</summary>
    public static FrameworkElement? FindDescendantByTag(DependencyObject? root, string tag)
    {
        if (root is null) return null;
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Tag as string, tag, StringComparison.Ordinal))
            {
                return fe;
            }
            var nested = FindDescendantByTag(child, tag);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static void RunEdgeOpen(
        Visual visual,
        EdgeClipState state,
        int gen,
        EdgeAnchor edge,
        float cornerRadius,
        float slideDistance,
        int openMs,
        float width,
        float height,
        bool isInterrupt)
    {
        EnsureEdgeClip(visual, state, cornerRadius);
        var geom = state.ClipGeom!;
        visual.Clip = state.Clip;

        if (!isInterrupt)
        {
            var (startOffset, startSize, startTrans) = GetClosedGeometry(edge, width, height, slideDistance);
            geom.Offset = startOffset;
            geom.Size = startSize;
            visual.Opacity = 0f;
            visual.Properties.InsertVector3("Translation", startTrans);
        }

        var geomDur = Motion.ScaledDuration(openMs);
        var opDur = Motion.ScaledDuration(Math.Min(openMs, 155));

        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (state.Gen != gen) return;
            visual.Clip = null;
        };

        CompositionVectorHelper.AnimateVector2(geom, "Size", new Vector2(width, height), geomDur, MotionProfile.CardExpandCurve);
        CompositionVectorHelper.AnimateVector2(geom, "Offset", Vector2.Zero, geomDur, MotionProfile.CardExpandCurve);
        CompositionVectorHelper.AnimateVector3(visual, "Translation", Vector3.Zero, geomDur, MotionProfile.CardExpandCurve);
        CompositionVectorHelper.AnimateScalar(visual, "Opacity", 1f, opDur, MotionProfile.EnterCurve);
        batch.End();
    }

    private static (Vector2 Offset, Vector2 Size, Vector3 Translation) GetClosedGeometry(
        EdgeAnchor edge,
        float width,
        float height,
        float slide)
        => edge switch
        {
            EdgeAnchor.Bottom => (new Vector2(0f, height), new Vector2(width, 0f), new Vector3(0f, slide, 0f)),
            EdgeAnchor.Right => (new Vector2(width, 0f), new Vector2(0f, height), new Vector3(slide, 0f, 0f)),
            _ => (Vector2.Zero, new Vector2(width, 0f), new Vector3(0f, -slide, 0f))
        };

    private static void EnsureEdgeClip(Visual visual, EdgeClipState state, float cornerRadius)
    {
        var compositor = visual.Compositor;
        if (state.Clip is null || state.ClipGeom is null || !ReferenceEquals(state.Compositor, compositor))
        {
            DisposeClip(state);
            state.Compositor = compositor;
            state.ClipGeom = compositor.CreateRoundedRectangleGeometry();
            state.Clip = compositor.CreateGeometricClip(state.ClipGeom);
        }
        state.ClipGeom.CornerRadius = new Vector2(cornerRadius, cornerRadius);
    }

    private static void ResetVisualAndClip(FrameworkElement element, Visual visual, EdgeClipState state)
    {
        visual.Clip = null;
        visual.SafeStopAnimation("Opacity");
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        visual.SafeStopAnimation("Translation");
        visual.Opacity = 1f;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        state.ClipGeom?.SafeStopAnimation("Size");
        state.ClipGeom?.SafeStopAnimation("Offset");
    }

    private static void HookUnloaded(FrameworkElement element, EdgeClipState state)
    {
        if (state.UnloadedHooked) return;
        state.UnloadedHooked = true;
        element.Unloaded += (_, _) =>
        {
            state.Gen++;
            DetachPendingLayout(element, state);
            try { ElementCompositionPreview.GetElementVisual(element).Clip = null; } catch { }
            DisposeClip(state);
        };
    }

    private static void DetachPendingLayout(FrameworkElement element, EdgeClipState state)
    {
        if (state.PendingLayoutHandler is null) return;
        element.LayoutUpdated -= state.PendingLayoutHandler;
        state.PendingLayoutHandler = null;
    }

    private static void DisposeClip(EdgeClipState state)
    {
        try { state.Clip?.Dispose(); } catch { }
        try { state.ClipGeom?.Dispose(); } catch { }
        state.Clip = null;
        state.ClipGeom = null;
        state.Compositor = null;
    }
}
