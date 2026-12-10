using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

public static partial class Motion
{
    private static readonly ConditionalWeakTable<UIElement, ExpandMotionState> ExpandStates = new();

    /// <summary>
    /// 可展开明细卡片区域驱动（FLIP + 全 GPU 合成）：
    /// 展开时先让容器进入布局（不阻塞式 UpdateLayout），在 LayoutUpdated（渲染前）拿到真实高度后，
    /// 用 GPU InsetClip 底边内缩 + Opacity + 轻位移一次性揭示；同时为下方卡片写入 -H 补偿并动画回 0，
    /// 外层 ItemsRepeater 通过 FLIP 记录/回放可见卡片位置消除瞬移。任意进度可反向打断。
    /// </summary>
    internal static void AnimateExpandedContainer(UIElement element, bool expanded)
        => ExpandStates.GetValue(element, static el => new ExpandMotionState(el)).SetExpanded(expanded);

    internal static void SettleExpandedContainer(UIElement element, bool visible)
    {
        if (ExpandStates.TryGetValue(element, out var state))
        {
            state.SetImmediate(visible);
        }
        else if (element is FrameworkElement fe)
        {
            fe.ClearValue(FrameworkElement.MaxHeightProperty);
            fe.ClearValue(UIElement.ClipProperty);
        }
    }

    private sealed class ExpandMotionState : ILivingMotionParticipant
    {
        private const int MaxShiftTargets = 64;
        private const int MaxShiftDepth = 6;
        private const int FallbackStartTickMs = 48;

        private readonly UIElement _element;
        private readonly FrameworkElement? _fe;
        private readonly Visual _visual;
        private readonly List<UIElement> _shiftElements = new();
        private readonly List<Visual> _shiftVisuals = new();

        private InsetClip? _clip;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private Dictionary<object, double> _beforeTopY = new(ReferenceEqualityComparer.Instance);
        private ItemsRepeater? _outerRepeater;
        private DispatcherQueueTimer? _fallbackTimer;
        private bool _targetExpanded;
        private bool _animating;
        private bool _pendingStart;
        private bool _pendingExpand;
        private bool _pendingLight;
        private bool _layoutHooked;
        private long _gen;

        public bool IsAnimating => _animating;

        public ExpandMotionState(UIElement element)
        {
            _element = element;
            _fe = element as FrameworkElement;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            _visual = ElementCompositionPreview.GetElementVisual(element);
            if (_fe is not null) _fe.Unloaded += OnUnloaded;
        }

        public void SetExpanded(bool expanded)
        {
            _targetExpanded = expanded;
            if (_fe is null || !_fe.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                SetImmediate(expanded);
                return;
            }

            if (Targets.TryGetValue(_element, out var oldTarget)) oldTarget.SetImmediateVisibility(expanded);

            var isLight = QualityLevel == MotionQualityLevel.Light;
            if (expanded) BeginExpand(isLight);
            else BeginCollapse(isLight);
        }

        public void SettleImmediate() => SetImmediate(_targetExpanded);

        public void SetImmediate(bool visible)
        {
            _targetExpanded = visible;
            _gen++;
            _animating = false;
            CancelPending();
            CancelBatch();
            ResetShiftVisuals();

            if (_fe is not null)
            {
                _fe.ClearValue(FrameworkElement.MaxHeightProperty);
                _fe.ClearValue(UIElement.ClipProperty);
            }

            _element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
                if (_clip is not null) { _clip.StopAnimation("BottomInset"); _clip.BottomInset = 0f; }
                _visual.Clip = null;
                _visual.Opacity = visible ? 1f : 0f;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                _visual.Scale = Vector3.One;
            }
            catch { }
        }

        private void BeginExpand(bool isLight)
        {
            var wasVisible = _element.Visibility == Visibility.Visible;
            if (!_animating && wasVisible && _fe!.ActualHeight > 0.5)
            {
                // 已处于完整展开态：只做可读态归位
                _visual.Clip = null;
                return;
            }

            CancelPending();
            _beforeTopY = CaptureOuterTopY();
            _outerRepeater = FindOuterRepeater();

            _fe!.ClearValue(FrameworkElement.MaxHeightProperty);
            if (!wasVisible) _element.Visibility = Visibility.Visible;

            // 布局尚未落定前先完全裁掉并置透明，防止露出半排版的中间态
            var height = _fe.ActualHeight > 0.5 ? _fe.ActualHeight : 0.0;
            PrepareHiddenState(height);

            _pendingStart = true;
            _pendingExpand = true;
            _pendingLight = isLight;
            HookLayoutStart();
        }

        private void BeginCollapse(bool isLight)
        {
            if (_element.Visibility != Visibility.Visible)
            {
                SetImmediate(false);
                return;
            }

            CancelPending();
            var height = _fe!.ActualHeight;
            if (height < 1)
            {
                SetImmediate(false);
                return;
            }

            var width = Math.Max(1.0, ResolveAvailableWidth());
            var clip = EnsureClip();
            _visual.Clip = clip;

            if (!_animating)
            {
                try
                {
                    _visual.StopAnimation("Opacity");
                    _visual.StopAnimation("Translation");
                    _visual.StopAnimation("Scale");
                }
                catch { }
                _visual.Opacity = 1f;
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                clip.BottomInset = 0f;
            }

            _beforeTopY = CaptureOuterTopY();
            _outerRepeater = FindOuterRepeater();
            CollectShiftTargets();

            var durationMs = isLight ? MotionProfile.CardCollapseDurationLight : MotionProfile.CardCollapseDuration;
            StartAnimations(expand: false, durationMs, CreateBezierEase(_visual.Compositor, MotionProfile.CardCollapseCurve), width, height);
        }

        /// <summary>展开前置：等待布局自然完成后（LayoutUpdated 或一次 Normal tick）再启动动画。</summary>
        private void HookLayoutStart()
        {
            if (_layoutHooked || _fe is null) return;
            _layoutHooked = true;
            _fe.LayoutUpdated += OnPendingLayoutUpdated;

            _fallbackTimer ??= _fe.DispatcherQueue?.CreateTimer();
            if (_fallbackTimer is not null)
            {
                _fallbackTimer.Stop();
                _fallbackTimer.IsRepeating = false;
                _fallbackTimer.Interval = TimeSpan.FromMilliseconds(FallbackStartTickMs);
                _fallbackTimer.Tick -= OnFallbackTick;
                _fallbackTimer.Tick += OnFallbackTick;
                _fallbackTimer.Start();
            }
        }

        private void OnPendingLayoutUpdated(object? sender, object e)
        {
            if (!_pendingStart) return;
            if (_fe is null || _fe.ActualHeight < 1) return;
            UnhookLayoutStart();
            StartPendingExpand();
        }

        private void OnFallbackTick(DispatcherQueueTimer sender, object args)
        {
            sender.Stop();
            if (!_pendingStart) return;
            UnhookLayoutStart();
            StartPendingExpand();
        }

        private void UnhookLayoutStart()
        {
            if (_layoutHooked && _fe is not null) _fe.LayoutUpdated -= OnPendingLayoutUpdated;
            _layoutHooked = false;
            try { _fallbackTimer?.Stop(); } catch { }
        }

        private void CancelPending()
        {
            _pendingStart = false;
            UnhookLayoutStart();
        }

        private void StartPendingExpand()
        {
            if (!_pendingStart || !_pendingExpand || _fe is null) return;
            _pendingStart = false;
            if (_element.Visibility != Visibility.Visible) return;

            var height = _fe.ActualHeight;
            if (height < 1)
            {
                SetImmediate(true);
                return;
            }

            var width = Math.Max(1.0, ResolveAvailableWidth());
            var clip = EnsureClip();
            _visual.Clip = clip;
            // 布局已经把这批卡片推到位：渲染前补偿回去，再一次性动画舒展
            CollectShiftTargets();
            ApplyExpandShiftCompensation(height);
            AnimateOuterReflow(_pendingLight ? MotionProfile.CardExpandDurationLight : MotionProfile.CardExpandDuration);

            var durationMs = _pendingLight ? MotionProfile.CardExpandDurationLight : MotionProfile.CardExpandDuration;
            StartAnimations(expand: true, durationMs, CreateBezierEase(_visual.Compositor, MotionProfile.EnterCurve), width, height);
            _pendingExpand = false;
        }

        private void PrepareHiddenState(double height)
        {
            var clip = EnsureClip();
            _visual.Clip = clip;
            try
            {
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
            }
            catch { }
            _visual.Opacity = 0f;
            _visual.Scale = Vector3.One;
            _visual.Properties.InsertVector3("Translation", new Vector3(0f, -MotionProfile.CardExpandShiftDip, 0f));
            clip.StopAnimation("BottomInset");
            clip.BottomInset = (float)Math.Max(1.0, height > 0.5 ? height : 4096.0);
        }

        private InsetClip EnsureClip()
        {
            if (_clip is not null) return _clip;
            _clip = _visual.Compositor.CreateInsetClip();
            _clip.LeftInset = 0f;
            _clip.RightInset = 0f;
            _clip.TopInset = 0f;
            _clip.BottomInset = 0f;
            return _clip;
        }

        private ItemsRepeater? FindOuterRepeater()
        {
            DependencyObject? node = _element;
            for (var depth = 0; depth < 12 && node is not null; depth++)
            {
                if (node is ItemsRepeater repeater) return repeater;
                DependencyObject? parent;
                try { parent = VisualTreeHelper.GetParent(node); }
                catch { parent = null; }
                parent ??= (node as FrameworkElement)?.Parent;
                node = parent;
            }
            return null;
        }

        private Dictionary<object, double> CaptureOuterTopY()
        {
            var repeater = _outerRepeater ?? FindOuterRepeater();
            return repeater is null ? new Dictionary<object, double>(ReferenceEqualityComparer.Instance)
                                    : LinkedMotionCoordinator.CaptureVisibleItemsTopY(repeater, repeater);
        }

        private void AnimateOuterReflow(int durationMs)
        {
            var repeater = _outerRepeater;
            var before = _beforeTopY;
            _beforeTopY = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
            _outerRepeater = null;
            if (repeater is not null && before.Count > 0)
            {
                LinkedMotionCoordinator.AnimateRepeaterReflow(repeater, repeater, before, 0, durationMs);
            }
        }

        /// <summary>收集会被明细区高度变化推挤的所有可见兄弟项（卡内 + 列表中位于其后的卡片，逐层向上）。</summary>
        private void CollectShiftTargets()
        {
            ResetShiftVisuals();
            _shiftElements.Clear();
            _shiftVisuals.Clear();

            DependencyObject? child = _element;
            for (var depth = 0; depth < MaxShiftDepth && child is not null; depth++)
            {
                DependencyObject? parent;
                try { parent = VisualTreeHelper.GetParent(child); }
                catch { parent = null; }
                if (parent is null) break;

                if (parent is Panel panel && child is UIElement current)
                {
                    var index = panel.Children.IndexOf(current);
                    if (index >= 0)
                    {
                        for (var i = index + 1; i < panel.Children.Count && _shiftElements.Count < MaxShiftTargets; i++)
                        {
                            if (panel.Children[i] is UIElement sibling && sibling.Visibility == Visibility.Visible)
                            {
                                _shiftElements.Add(sibling);
                            }
                        }
                    }
                }
                child = parent;
            }

            foreach (var element in _shiftElements)
            {
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                    _shiftVisuals.Add(ElementCompositionPreview.GetElementVisual(element));
                }
                catch { }
            }
        }

        private void ApplyExpandShiftCompensation(double height)
        {
            var offset = new Vector3(0f, -(float)height, 0f);
            foreach (var visual in _shiftVisuals)
            {
                try
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", offset);
                }
                catch { }
            }
        }

        private void StartAnimations(bool expand, int durationMs, CompositionEasingFunction ease, double width, double height)
        {
            var compositor = _visual.Compositor;
            var clip = _clip ?? EnsureClip();
            var duration = TimeSpan.FromMilliseconds(Math.Max(40, durationMs));
            var gen = ++_gen;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            var completion = new TypedEventHandler<object, CompositionBatchCompletedEventArgs>((_, _) => OnBatchCompleted(gen, expand));
            _completion = completion;
            batch.Completed += completion;

            _animating = true;
            RegisterLivingParticipant(this);

            // 1) GPU InsetClip：展开 height → 0，收起 0 → height（零离屏几何开销）
            {
                using var inset = compositor.CreateScalarKeyFrameAnimation();
                inset.InsertExpressionKeyFrame(0f, "this.StartingValue");
                inset.InsertKeyFrame(1f, expand ? 0f : (float)height, ease);
                inset.Duration = duration;
                inset.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                clip.StartAnimation("BottomInset", inset);
            }

            // 2) 透明度与纵向位移
            {
                using var opacity = compositor.CreateScalarKeyFrameAnimation();
                opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opacity.InsertKeyFrame(1f, expand ? 1f : 0f, ease);
                opacity.Duration = duration;
                opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Opacity", opacity);
            }
            {
                using var translation = compositor.CreateVector3KeyFrameAnimation();
                translation.InsertExpressionKeyFrame(0f, "this.StartingValue");
                translation.InsertKeyFrame(
                    1f,
                    expand ? Vector3.Zero : new Vector3(0f, -MotionProfile.CardExpandShiftDip * 0.75f, 0f),
                    ease);
                translation.Duration = duration;
                translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Translation", translation);
            }

            // 3) 下方兄弟项让位
            var siblingTarget = new Vector3(0f, expand ? 0f : -(float)height, 0f);
            foreach (var visual in _shiftVisuals)
            {
                using var sibling = compositor.CreateVector3KeyFrameAnimation();
                sibling.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sibling.InsertKeyFrame(1f, siblingTarget, ease);
                sibling.Duration = duration;
                sibling.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Translation", sibling);
            }

            batch.End();
        }

        private void OnBatchCompleted(long gen, bool expand)
        {
            if (gen != _gen) return;
            _animating = false;
            CancelBatch();

            if (expand)
            {
                try
                {
                    _visual.Clip = null;
                    _visual.Opacity = 1f;
                    _visual.Scale = Vector3.One;
                    _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
                ResetShiftVisuals();
                return;
            }

            // 收起完成：布局折叠与位移归零在同一帧完成（FLIP）
            _element.Visibility = Visibility.Collapsed;
            var reflowBefore = _beforeTopY;
            try
            {
                _visual.Clip = null;
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
                _visual.Opacity = 1f;
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }
            ResetShiftVisuals();
            // 收起期间下方卡片已与裁剪同帧同步上提：不再叠加第二次 FLIP，避免两段粘滞/回弹
            if (_shiftVisuals.Count == 0) AnimateCollapseReflow(reflowBefore);
        }

        private void AnimateCollapseReflow(Dictionary<object, double> beforeTopY)
        {
            if (beforeTopY.Count == 0) return;
            var repeater = _outerRepeater;
            _outerRepeater = null;
            _beforeTopY = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
            if (repeater is null) return;
            // 收起后卡片整体上移：用同一份快照回放 FLIP，避免瞬移
            var after = LinkedMotionCoordinator.CaptureVisibleItemsTopY(repeater, repeater);
            if (after.Count == 0) return;
            LinkedMotionCoordinator.AnimateRepeaterReflow(
                repeater,
                repeater,
                beforeTopY,
                MotionProfile.DeleteListReflowDelay,
                MotionProfile.CardCollapseDuration);
        }

        private void ResetShiftVisuals()
        {
            foreach (var visual in _shiftVisuals)
            {
                try
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
            }
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var completion = _completion;
            _batch = null;
            _completion = null;
            if (batch is null) return;
            try
            {
                if (completion is not null) batch.Completed -= completion;
                batch.Dispose();
            }
            catch { }
        }

        private double ResolveAvailableWidth()
        {
            if (_fe is null) return 960.0;
            if (_fe.ActualWidth > 4) return _fe.ActualWidth;
            if (VisualTreeHelper.GetParent(_fe) is FrameworkElement parent && parent.ActualWidth > 12)
            {
                var pad = 0.0;
                if (parent is StackPanel sp) pad = sp.Padding.Left + sp.Padding.Right;
                else if (parent is Border b) pad = b.Padding.Left + b.Padding.Right + b.BorderThickness.Left + b.BorderThickness.Right;
                var margin = _fe.Margin.Left + _fe.Margin.Right;
                return Math.Max(80.0, parent.ActualWidth - pad - margin);
            }
            return 960.0;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => SetImmediate(_targetExpanded);
    }
}
