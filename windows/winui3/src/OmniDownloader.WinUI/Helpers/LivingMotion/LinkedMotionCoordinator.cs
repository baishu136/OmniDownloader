using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 关联视觉动作描述契约：显式声明 Source、Target、Trigger、Commit、VisualProxy 与 Cleanup。
/// </summary>
internal interface ILinkedChoreographySession : ILivingMotionParticipant
{
    object Source { get; }
    object? Target { get; }
    void Cleanup();
}

/// <summary>
/// 跨控件关联视觉编排协调中心（第 14 节）：
/// 统一协调删除按钮→卡片消解→纸团投递→列表 FLIP 补位、粘贴→输入框、下载→任务卡、
/// 解析→结果区、排序/筛选→卡片重排与文件导入→目标区的空间连续性动画，
/// 严格隔离真实业务生命周期与临时视觉代理生命周期。
/// </summary>
internal static class LinkedMotionCoordinator
{
    private static readonly ConditionalWeakTable<XamlRoot, Canvas> OverlayHosts = new();
    private static readonly ConditionalWeakTable<FrameworkElement, Action> CleanupHooks = new();
    private static readonly object SessionGate = new();
    private static readonly List<WeakReference<ILinkedChoreographySession>> ActiveSessions = new();
    private static long _globalSequence;

    /// <summary>将主窗口工作区的非拦截叠加层注册为视觉代理容器，并挂载内置裁切防止代理穿出工作区边界</summary>
    public static void RegisterOverlayHost(FrameworkElement root, Canvas overlayCanvas)
    {
        if (root is null || overlayCanvas is null) return;
        overlayCanvas.IsHitTestVisible = false;

        void ApplyOverlayClip()
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(overlayCanvas);
                visual.Clip ??= visual.Compositor.CreateInsetClip(0f, 0f, 0f, 0f);
            }
            catch { }
        }

        void Bind()
        {
            ApplyOverlayClip();
            if (root.XamlRoot is { } xr)
            {
                OverlayHosts.Remove(xr);
                OverlayHosts.Add(xr, overlayCanvas);
            }
        }

        if (root.IsLoaded) Bind();
        if (!CleanupHooks.TryGetValue(root, out _))
        {
            void OnLoaded(object s, RoutedEventArgs e) => Bind();
            void OnUnloaded(object s, RoutedEventArgs e) => SettleForRoot(overlayCanvas);
            CleanupHooks.Add(root, () =>
            {
                root.Loaded -= OnLoaded;
                root.Unloaded -= OnUnloaded;
                SettleForRoot(overlayCanvas);
            });
            root.Loaded += OnLoaded;
            root.Unloaded += OnUnloaded;
        }
    }

    public static Canvas? ResolveOverlayHost(UIElement? anyElement)
    {
        if (anyElement?.XamlRoot is not { } xr) return null;
        return OverlayHosts.TryGetValue(xr, out var canvas) ? canvas : null;
    }

    public static long NextSequence() => Interlocked.Increment(ref _globalSequence);

    public static void RegisterSession(ILinkedChoreographySession session)
    {
        lock (SessionGate)
        {
            ActiveSessions.RemoveAll(w => !w.TryGetTarget(out var s) || !s.IsAnimating);
            ActiveSessions.Add(new(session));
        }
        Motion.RegisterLivingParticipant(session);
    }

    /// <summary>当窗口切换页面或动效关闭时立即清理过期临时视觉代理</summary>
    public static void SettleAll()
    {
        ILinkedChoreographySession[] snapshot;
        lock (SessionGate)
        {
            snapshot = ActiveSessions.Select(w => w.TryGetTarget(out var s) ? s : null)
                .OfType<ILinkedChoreographySession>()
                .ToArray();
            ActiveSessions.Clear();
        }
        foreach (var session in snapshot)
        {
            try { session.SettleImmediate(); }
            catch { }
        }
    }

    private static void SettleForRoot(Canvas overlayCanvas)
    {
        SettleAll();
        try { overlayCanvas.Children.Clear(); }
        catch { }
    }

    /// <summary>校验来源控件与目标区域是否位于同一可视窗口视口内，防止强行跨视野飞行</summary>
    public static bool AreInSameVisibleViewport(FrameworkElement? source, FrameworkElement? target, out Rect sourceBounds, out Rect targetBounds)
    {
        sourceBounds = Rect.Empty;
        targetBounds = Rect.Empty;
        if (source is null || target is null || !source.IsLoaded || !target.IsLoaded ||
            source.XamlRoot is null || !ReferenceEquals(source.XamlRoot, target.XamlRoot))
        {
            return false;
        }

        try
        {
            var rootSize = source.XamlRoot.Size;
            var sOrigin = source.TransformToVisual(null).TransformPoint(new Point(0, 0));
            var tOrigin = target.TransformToVisual(null).TransformPoint(new Point(0, 0));
            sourceBounds = new Rect(sOrigin.X, sOrigin.Y, source.ActualWidth, source.ActualHeight);
            targetBounds = new Rect(tOrigin.X, tOrigin.Y, target.ActualWidth, target.ActualHeight);

            var viewport = new Rect(0, 0, rootSize.Width, rootSize.Height);
            return Intersects(viewport, sourceBounds) && Intersects(viewport, targetBounds);
        }
        catch
        {
            return false;
        }
    }

    private static bool Intersects(Rect a, Rect b)
        => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    /// <summary>
    /// 在单次列表数据变更（删除、筛选、排序）之前记录当前已实现可视子项的纵向位置，
    /// 配合 AnimateRepeaterReflow 实现纯合成器 FLIP 补位，绝不重建/缩放/重淡入残存卡片。
    /// </summary>
    public static Dictionary<object, double> CaptureVisibleItemsTopY(ItemsRepeater? repeater, UIElement? referenceRoot)
    {
        var result = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
        if (repeater is null || !repeater.IsLoaded) return result;
        var itemsSource = repeater.ItemsSource as System.Collections.IList;
        if (itemsSource is null || itemsSource.Count == 0) return result;

        var childrenCount = VisualTreeHelper.GetChildrenCount(repeater);
        for (var i = 0; i < childrenCount; i++)
        {
            if (VisualTreeHelper.GetChild(repeater, i) is not FrameworkElement child || !child.IsLoaded) continue;
            var idx = repeater.GetElementIndex(child);
            if (idx < 0 || idx >= itemsSource.Count) continue;
            var item = itemsSource[idx];
            if (item is null) continue;
            try
            {
                var pt = child.TransformToVisual(referenceRoot).TransformPoint(new Point(0, 0));
                if (!double.IsNaN(pt.Y)) result[item] = pt.Y;
            }
            catch { }
        }
        return result;
    }

    /// <summary>
    /// 在数据更新与一次布局后，对新位置发生实际变化的可见卡片注入瞬时合成偏移并平顺过渡至 0 DIP。
    /// 保持卡片原始大小、清晰度与虚拟化状态。
    /// </summary>
    public static int AnimateRepeaterReflow(
        ItemsRepeater? repeater,
        UIElement? referenceRoot,
        IReadOnlyDictionary<object, double> beforeYMap,
        int delayMs,
        int durationMs)
    {
        if (repeater is null || !repeater.IsLoaded || beforeYMap.Count == 0 || !Motion.Enabled) return 0;
        if (Motion.QualityLevel == MotionQualityLevel.Off) return 0;
        if (repeater.ItemsSource is not System.Collections.IList itemsSource) return 0;

        var childrenCount = VisualTreeHelper.GetChildrenCount(repeater);
        var moved = 0;
        var entered = 0;
        for (var i = 0; i < childrenCount && moved < 28; i++)
        {
            if (VisualTreeHelper.GetChild(repeater, i) is not FrameworkElement child || !child.IsLoaded) continue;
            var idx = repeater.GetElementIndex(child);
            if (idx < 0 || idx >= itemsSource.Count) continue;
            var item = itemsSource[idx];
            if (item is null) continue;

            if (!beforeYMap.TryGetValue(item, out var oldY))
            {
                // 删除后新挤入视口的新现身卡片：叠加 180ms 淡入 + 6 DIP 轻量上浮与级联错峰
                var newDelayMs = delayMs + Math.Min(moved + entered, 5) * 16;
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(child, true);
                    var nv = ElementCompositionPreview.GetElementVisual(child);
                    nv.StopAnimation("Translation");
                    nv.StopAnimation("Opacity");
                    nv.Opacity = 0f;
                    nv.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));

                    var nc = nv.Compositor;
                    using var enterEase = Motion.CreateBezierEase(nc, MotionProfile.EnterCurve);
                    using var op = nc.CreateScalarKeyFrameAnimation();
                    op.InsertKeyFrame(0f, 0f);
                    op.InsertKeyFrame(1f, 1f, enterEase);
                    op.Duration = TimeSpan.FromMilliseconds(180);
                    if (newDelayMs > 0)
                    {
                        op.DelayTime = TimeSpan.FromMilliseconds(newDelayMs);
                        op.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
                    }
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    nv.StartAnimation("Opacity", op);

                    using var tr = nc.CreateVector3KeyFrameAnimation();
                    tr.InsertKeyFrame(0f, new Vector3(0f, 6f, 0f));
                    tr.InsertKeyFrame(1f, Vector3.Zero, enterEase);
                    tr.Duration = TimeSpan.FromMilliseconds(180);
                    if (newDelayMs > 0)
                    {
                        tr.DelayTime = TimeSpan.FromMilliseconds(newDelayMs);
                        tr.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
                    }
                    tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    nv.StartAnimation("Translation", tr);
                    entered++;
                }
                catch { }
                continue;
            }

            try
            {
                var newPt = child.TransformToVisual(referenceRoot).TransformPoint(new Point(0, 0));
                var deltaY = (float)(oldY - newPt.Y);
                if (MathF.Abs(deltaY) < 1.5f || MathF.Abs(deltaY) > 1200f) continue;

                ElementCompositionPreview.SetIsTranslationEnabled(child, true);
                var v = ElementCompositionPreview.GetElementVisual(child);
                v.StopAnimation("Translation");
                var baseY = v.Properties.TryGetVector3("Translation", out var existing) == Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded
                    ? existing.Y
                    : 0f;
                var startY = baseY + deltaY;
                v.Properties.InsertVector3("Translation", new Vector3(0f, startY, 0f));

                var compositor = v.Compositor;
                var itemDelayMs = delayMs + Math.Min(moved, 5) * 16;
                using var reflowEase = Motion.CreateBezierEase(compositor, new MotionBezier(0.14f, 0.96f, 0.24f, 1.00f));
                using var anim = compositor.CreateVector3KeyFrameAnimation();
                anim.InsertKeyFrame(0f, new Vector3(0f, startY, 0f));
                anim.InsertKeyFrame(1f, Vector3.Zero, reflowEase);
                anim.Duration = TimeSpan.FromMilliseconds(MotionProfile.SemanticBounded(durationMs));
                if (itemDelayMs > 0)
                {
                    anim.DelayTime = TimeSpan.FromMilliseconds(itemDelayMs);
                    anim.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
                }
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                v.StartAnimation("Translation", anim);
                moved++;
            }
            catch { }
        }
        return moved;
    }

    /// <summary>向目标控件触发局部柔和到达高亮（用于粘贴 → 输入框、导入 → 列表区等关联提示）</summary>
    public static void PulseTargetArrival(FrameworkElement? target, string? sourceLabel = null)
    {
        if (target is null || !target.IsLoaded || !Motion.Enabled) return;
        if (Motion.QualityLevel == MotionQualityLevel.Off) return;
        Motion.TriggerLocalArrivalPulse(target);
    }

    /// <summary>
    /// 解析按钮 → 结果区域关联展开：若锚点与目标位于同一可视区域，执行带因果方向（18 → 0 DIP）的柔和展开；
    /// 否则退化为克制的局部显现。
    /// </summary>
    public static void RevealLinkedResult(FrameworkElement? sourceAnchor, FrameworkElement? resultTarget)
    {
        if (resultTarget is null || !resultTarget.IsLoaded) return;
        var localLink = AreInSameVisibleViewport(sourceAnchor, resultTarget, out _, out _);
        // The shared target owns both properties, cancellation and Unloaded /
        // reduced-motion cleanup. Keep results readable and clickable from the
        // first frame; a replacement result continues the current entrance.
        Motion.Arrive(resultTarget,
            Motion.QualityLevel == MotionQualityLevel.Light ? MotionProfile.Transient : MotionProfile.Panel,
            y: localLink && Motion.IsFullMotion ? 8 : 4, initialOpacity: .72f);
    }

    /// <summary>
    /// 在可见列表顶部新加入条目的局部视觉呼应（如下载提交 → 最近任务卡、TXT 导入 → 草稿行），
    /// 绝不执行跨屏飞行动画；总交错时长封顶 260ms。
    /// </summary>
    public static void PulseNewTopItems(ItemsRepeater? repeater, int maxCount = 6, int stepDelayMs = 24)
    {
        if (repeater is null || !repeater.IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
        var count = VisualTreeHelper.GetChildrenCount(repeater);
        var animated = 0;
        var cap = Math.Clamp(maxCount, 1, 8);
        var boundedStep = Math.Clamp(stepDelayMs, 8, 32);
        var itemDur = Math.Clamp(260 - Math.Min(cap - 1, 7) * boundedStep, 100, 240);
        for (var i = 0; i < count && animated < cap; i++)
        {
            if (VisualTreeHelper.GetChild(repeater, i) is not FrameworkElement child || !child.IsLoaded) continue;
            var idx = repeater.GetElementIndex(child);
            if (idx < 0 || idx >= cap) continue;

            Motion.AnimateStaggeredItemEntrance(child, animated, shiftY: 10f, durationMs: itemDur, stepDelayMs: boundedStep);
            animated++;
        }
    }
}
