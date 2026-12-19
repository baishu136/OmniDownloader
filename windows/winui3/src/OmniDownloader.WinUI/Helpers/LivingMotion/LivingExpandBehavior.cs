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
#if PERFORMANCE_PROBE
    internal static bool SimulateLostExpandCompletion { get; set; }
#endif
    private static readonly ConditionalWeakTable<UIElement, ExpandMotionState> ExpandStates = new();

    /// <summary>
    /// 可展开明细卡片区域驱动（FLIP + 全 GPU 合成）：
    /// 展开时先让容器进入布局（不阻塞式 UpdateLayout），在 LayoutUpdated（渲染前）拿到真实高度后，
    /// 用 GPU InsetClip 底边内缩 + Opacity + 轻位移一次性揭示；同时为下方卡片写入 -H 补偿并动画回 0，
    /// 外框与已实现的列表项共用一批合成动画。任意进度可反向打断。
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

    public static readonly DependencyProperty KeepScrollPositionProperty = DependencyProperty.RegisterAttached(
        "KeepScrollPosition", typeof(bool), typeof(Motion), new PropertyMetadata(false));

    public static bool GetKeepScrollPosition(DependencyObject target) => (bool)target.GetValue(KeepScrollPositionProperty);
    public static void SetKeepScrollPosition(DependencyObject target, bool value) => target.SetValue(KeepScrollPositionProperty, value);

    // 收起底部卡片时，ScrollViewer 会立即把偏移限制到缩短后的范围。
    // 仅在需要时保留当前视口下沿，回滚时释放，不发起 ChangeView 与用户争抢滚动。
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollReserve> ScrollReserves = new();

    internal static void ReleaseScrollReserve(ScrollViewer viewer)
    {
        if (ScrollReserves.TryGetValue(viewer, out var reserve)) reserve.Release();
    }

    private static void PreserveScrollPosition(FrameworkElement body)
    {
        if (!GetKeepScrollPosition(body) || !body.IsLoaded || body.ActualHeight < 1) return;
        for (var parent = VisualTreeHelper.GetParent(body); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer viewer) continue;
            if (viewer.VerticalOffset < 1 || viewer.ViewportHeight < 1 || viewer.Content is not FrameworkElement content) return;
            var margin = content.Margin.Top + content.Margin.Bottom;
            var loss = body.ActualHeight + body.Margin.Top + body.Margin.Bottom;
            if (body.Parent is StackPanel stack) loss += stack.Spacing;
            var end = viewer.VerticalOffset + viewer.ViewportHeight;
            if (viewer.ExtentHeight - loss > end + 1) return;
            // 超长合集从屏幕外折叠时，至少保留一段真实内容，避免整屏空白。
            var visible = Math.Min(96, viewer.ViewportHeight / 3);
            var limit = viewer.ExtentHeight - loss + viewer.ViewportHeight - visible;
            var floor = Math.Min(end, limit) - margin;
            if (floor <= 0) return;
            if (!ScrollReserves.TryGetValue(viewer, out var reserve))
            {
                if (content.ReadLocalValue(FrameworkElement.MinHeightProperty) != DependencyProperty.UnsetValue ||
                    content.MinHeight > 0) return;
                reserve = new ScrollReserve(viewer, content);
                ScrollReserves.Add(viewer, reserve);
            }
            content.MinHeight = floor;
            return;
        }
    }

    private sealed class ScrollReserve
    {
        private readonly ScrollViewer _viewer;
        private readonly FrameworkElement _content;

        internal ScrollReserve(ScrollViewer viewer, FrameworkElement content)
        {
            _viewer = viewer;
            _content = content;
            viewer.ViewChanged += OnViewChanged;
            viewer.SizeChanged += OnSizeChanged;
            viewer.Unloaded += OnUnloaded;
            content.SizeChanged += OnSizeChanged;
        }

        private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
        {
            if (args.IsIntermediate) return;
            var floor = _viewer.VerticalOffset + _viewer.ViewportHeight - _content.Margin.Top - _content.Margin.Bottom;
            if (_viewer.VerticalOffset < 1 || _content.ActualHeight > _content.MinHeight + 1) Release();
            else if (floor < _content.MinHeight - 1) _content.MinHeight = Math.Max(0, floor);
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (ReferenceEquals(sender, _viewer) || _content.ActualHeight > _content.MinHeight + 1) Release();
        }

        private void OnUnloaded(object sender, RoutedEventArgs args) => Release();

        internal void Release()
        {
            if (!ScrollReserves.Remove(_viewer)) return;
            _viewer.ViewChanged -= OnViewChanged;
            _viewer.SizeChanged -= OnSizeChanged;
            _viewer.Unloaded -= OnUnloaded;
            _content.SizeChanged -= OnSizeChanged;
            _content.ClearValue(FrameworkElement.MinHeightProperty);
        }
    }

    private sealed class ExpandMotionState : ILivingMotionParticipant
    {
        private const int MaxShiftTargets = 64;
        private const int MaxShiftDepth = 14;
        private const int FallbackStartTickMs = 22;
        private const int CompletionGraceMs = 180;

        private readonly UIElement _element;
        private readonly FrameworkElement? _fe;
        private readonly Visual _visual;
        private readonly List<UIElement> _shiftElements = new();
        private readonly List<Visual> _shiftVisuals = new();

        private InsetClip? _clip;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private Visual? _plate;
        private InsetClip? _plateClip;
        private bool _awaitingLayout;
        private float _travel;
        private DispatcherQueueTimer? _fallbackTimer;
        private TypedEventHandler<DispatcherQueueTimer, object>? _fallbackTickHandler;
        private DispatcherQueueTimer? _collapseTimer;
        private TypedEventHandler<DispatcherQueueTimer, object>? _collapseTickHandler;
        private bool _targetExpanded;
        private bool _animating;
        private bool _pendingStart;
        private bool _pendingExpand;
        private bool _pendingLight;
        private bool _layoutHooked;
        private bool _collapseHooked;
        private long _gen;
        private long _animStartTimestamp;
        private int _animTotalDurationMs;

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
            if ((_animating || _pendingStart) && expanded == _targetExpanded) return;
            _targetExpanded = expanded;
            if (_fe is null || !_fe.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                SetImmediate(expanded);
                return;
            }

            var isLight = QualityLevel == MotionQualityLevel.Light;

            // 若正处于“收起末尾等待列表真正塌缩”窗口期被用户立刻打断为展开：
            if (_awaitingLayout)
            {
                if (expanded && _fe.ActualHeight > 0.5 && _shiftVisuals.Count > 0)
                {
                    // 布局尚未回收卡片高度：原地恢复可见并用当前残留补偿直接反向撑开，零顿挫。
                    CancelCollapseLayoutWait();
                    _element.Visibility = Visibility.Visible;
                    var clip = EnsureClip();
                    _visual.Clip = clip;
                    if (_plate is not null && _plateClip is null)
                    {
                        _plateClip = _plate.Compositor.CreateInsetClip();
                        _plateClip.BottomInset = _travel;
                        _plate.Clip = _plateClip;
                    }
                    StartAnimations(true, isLight, _fe.ActualHeight);
                    return;
                }
                CompleteLayout();
            }

            // 若正处于动画进行中（展开中被打断收起 / 收起中被打断展开）：
            // 直接基于 Compositor 当前 live 属性值（this.StartingValue）反向接管，彻底消除跳变。
            if (_animating)
            {
                CancelBatch();
                var liveHeight = _fe.ActualHeight > 0.5 ? _fe.ActualHeight : Math.Max(1.0, _travel);
                StartAnimations(expanded, isLight, liveHeight, wasAnimating: true);
                return;
            }

            // 若展开首帧正在等待布局测量时被立即点回收起：
            if (_pendingStart && !expanded)
            {
                CancelPending();
                _pendingExpand = false;
                if (_fe.ActualHeight > 1.0)
                {
                    CollectShiftTargets();
                    StartAnimations(false, isLight, _fe.ActualHeight);
                }
                else
                {
                    SetImmediate(false);
                }
                return;
            }

            if (expanded) BeginExpand(isLight);
            else BeginCollapse(isLight);
        }

        public void SettleImmediate() => SetImmediate(_targetExpanded);

        public void SetImmediate(bool visible)
        {
            _targetExpanded = visible;
            _gen++;
            _animating = false;
            CompleteLayout();
            CancelPending();
            CancelBatch();
            ResetShiftVisuals();

            if (_fe is not null)
            {
                _fe.ClearValue(FrameworkElement.MaxHeightProperty);
                _fe.ClearValue(UIElement.ClipProperty);
            }

            if (!visible && _fe is not null && _element.Visibility == Visibility.Visible) PreserveScrollPosition(_fe);
            _element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
                if (_clip is not null) { _clip.StopAnimation("BottomInset"); _clip.BottomInset = 0f; }
                _visual.Clip = null;
                _visual.Opacity = 1f;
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

            CollectShiftTargets();

            StartAnimations(false, isLight, height);
        }

        /// <summary>展开前置：高优先级调度配合 LayoutUpdated 零冗余延迟启动动画。</summary>
        private void HookLayoutStart()
        {
            if (_layoutHooked || _fe is null) return;
            _layoutHooked = true;
            _fe.LayoutUpdated += OnPendingLayoutUpdated;

            _fe.DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (!_pendingStart || _fe is null || _fe.ActualHeight < 1) return;
                UnhookLayoutStart();
                StartPendingExpand();
            });

            ArmFallback(FallbackStartTickMs);
        }

        private void ArmFallback(int delayMs)
        {
            if (_fallbackTimer is null && _fe?.DispatcherQueue is { } queue)
            {
                _fallbackTimer = queue.CreateTimer();
                _fallbackTimer.IsRepeating = false;
                _fallbackTickHandler = OnFallbackTick;
                _fallbackTimer.Tick += _fallbackTickHandler;
            }
            if (_fallbackTimer is not null)
            {
                _fallbackTimer.Stop();
                _fallbackTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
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
            if (_animating)
            {
                // 切出窗口、图形设备重置时合成批次可能不再回调。只结算本次动画，
                // 避免旧计时器把刚刚反向的动画提前截断。
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_animStartTimestamp).TotalMilliseconds;
                var remaining = _animTotalDurationMs + CompletionGraceMs - elapsed;
                if (remaining > 1) ArmFallback((int)Math.Ceiling(remaining));
                else
                {
                    UiHangWatchdog.Record("expand-timeout", _targetExpanded ? "open" : "close");
                    SetImmediate(_targetExpanded);
                }
                return;
            }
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

            var clip = EnsureClip();
            _visual.Clip = clip;
            // 布局已经把这批卡片推到位：渲染前补偿回去，再一次性动画舒展
            CollectShiftTargets();
            clip.BottomInset = (float)height;
            if (_plateClip is not null) _plateClip.BottomInset = _travel;
            ApplyExpandShiftCompensation(_travel);
            StartAnimations(true, _pendingLight, height);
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

        private void CollectShiftTargets()
        {
            ResetShiftVisuals();
            _travel = (float)(_fe!.ActualHeight + _fe.Margin.Top + _fe.Margin.Bottom);
            FrameworkElement child = _fe;
            for (var depth = 0; depth < MaxShiftDepth; depth++)
            {
                if (VisualTreeHelper.GetParent(child) is not FrameworkElement parent ||
                    parent is ScrollViewer or Page) break;
                if (parent is ItemsRepeater repeater)
                {
                    for (int i = 0, count = VisualTreeHelper.GetChildrenCount(repeater);
                         i < count && _shiftElements.Count < MaxShiftTargets; i++)
                    {
                        if (VisualTreeHelper.GetChild(repeater, i) is FrameworkElement row &&
                            row.Visibility == Visibility.Visible && row.IsLoaded &&
                            row.ActualOffset.Y > child.ActualOffset.Y && repeater.GetElementIndex(row) >= 0)
                            _shiftElements.Add(row);
                    }
                    break;
                }
                if (parent is Panel panel)
                {
                    if (depth == 0 && panel is StackPanel { Orientation: Orientation.Vertical } stack &&
                        stack.Children.Any(sibling => sibling != child && sibling.Visibility == Visibility.Visible))
                        _travel += (float)stack.Spacing;
                    foreach (var sibling in panel.Children)
                    {
                        if (_shiftElements.Count >= MaxShiftTargets) break;
                        if (sibling != child && sibling is FrameworkElement row && row.Visibility == Visibility.Visible &&
                            row.ActualOffset.Y >= child.ActualOffset.Y + child.ActualHeight - 0.5)
                            _shiftElements.Add(row);
                    }
                }
                if (_plate is null && parent is Border)
                {
                    var plate = ElementCompositionPreview.GetElementVisual(parent);
                    if (plate.Clip is null)
                    {
                        _plate = plate;
                        _plateClip = plate.Compositor.CreateInsetClip();
                        plate.Clip = _plateClip;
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

        private void StartAnimations(bool expand, bool light, double height, bool wasAnimating = false)
        {
            var baseDurationMs = expand
                ? (light ? MotionProfile.CardExpandDurationLight : MotionProfile.CardExpandDuration)
                : (light ? MotionProfile.CardCollapseDurationLight : MotionProfile.CardCollapseDuration);
            var durationMs = baseDurationMs;
            if (wasAnimating && _animTotalDurationMs > 0)
            {
                var elapsedFraction = Math.Clamp(
                    System.Diagnostics.Stopwatch.GetElapsedTime(_animStartTimestamp).TotalMilliseconds / _animTotalDurationMs,
                    0.0,
                    1.0);
                durationMs = Math.Max(40, (int)Math.Round(baseDurationMs * Math.Clamp(elapsedFraction, 0.45, 1.0)));
            }
            _animStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _animTotalDurationMs = durationMs;

            using var ease = CreateBezierEase(_visual.Compositor,
                expand ? MotionProfile.CardExpandCurve : MotionProfile.CardCollapseCurve);
            using var fadeOutEase = CreateBezierEase(_visual.Compositor, MotionProfile.FadeOutCurve);
            var compositor = _visual.Compositor;
            var clip = _clip ?? EnsureClip();
            var duration = TimeSpan.FromMilliseconds(Math.Max(40, durationMs));
            var gen = ++_gen;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            var completion = new TypedEventHandler<object, CompositionBatchCompletedEventArgs>((_, _) => OnBatchCompleted(gen, expand));
            _completion = completion;
#if PERFORMANCE_PROBE
            if (!SimulateLostExpandCompletion)
#endif
                batch.Completed += completion;

            _animating = true;
            RegisterLivingParticipant(this);

            // 1) GPU InsetClip：展开 height → 0（260ms），收起 0 → height（210ms），零离屏几何开销
            {
                using var inset = compositor.CreateScalarKeyFrameAnimation();
                inset.InsertExpressionKeyFrame(0f, "this.StartingValue");
                inset.InsertKeyFrame(1f, expand ? 0f : (float)height, ease);
                inset.Duration = duration;
                inset.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                clip.StartAnimation("BottomInset", inset);
            }

            if (_plateClip is not null)
            {
                using var plate = compositor.CreateScalarKeyFrameAnimation();
                plate.InsertExpressionKeyFrame(0f, "this.StartingValue");
                plate.InsertKeyFrame(1f, expand ? 0f : _travel, ease);
                plate.Duration = duration;
                plate.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _plateClip.StartAnimation("BottomInset", plate);
            }

            // 2) 解耦透明度：展开延迟 30ms 后在 120ms 满显；收起前 95ms 快速清空，避免裁剪露半行残字
            {
                var scaleRatio = Math.Clamp(durationMs / (double)Math.Max(1, baseDurationMs), 0.45, 1.0);
                var opDelayMs = expand && !wasAnimating ? (light ? 20 : 30) : 0;
                var opDurMs = expand
                    ? Math.Max(40, Math.Min(durationMs - opDelayMs, (int)Math.Round((light ? 90 : 120) * scaleRatio)))
                    : Math.Max(40, Math.Min(durationMs, (int)Math.Round((light ? 70 : 95) * scaleRatio)));
                using var opacity = compositor.CreateScalarKeyFrameAnimation();
                opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opacity.InsertKeyFrame(1f, expand ? 1f : 0f, expand ? ease : fadeOutEase);
                opacity.Duration = TimeSpan.FromMilliseconds(opDurMs);
                if (opDelayMs > 0)
                {
                    opacity.DelayTime = TimeSpan.FromMilliseconds(opDelayMs);
                    opacity.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                }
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
            var siblingTarget = new Vector3(0f, expand ? 0f : -_travel, 0f);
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
            if (_animating && gen == _gen) ArmFallback(durationMs + CompletionGraceMs);
        }

        private void OnBatchCompleted(long gen, bool expand)
        {
            if (gen != _gen) return;
            _fallbackTimer?.Stop();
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

            // Retain the final compensation until XAML has moved the rows.
            _awaitingLayout = true;
            if (!_collapseHooked && _fe is not null)
            {
                _collapseHooked = true;
                _fe.LayoutUpdated += OnCollapsedLayout;
            }
            if (_collapseTimer is null && _fe?.DispatcherQueue is { } queue)
            {
                _collapseTimer = queue.CreateTimer();
                _collapseTimer.IsRepeating = false;
                _collapseTickHandler = OnCollapsedTimeout;
                _collapseTimer.Tick += _collapseTickHandler;
            }
            if (_collapseTimer is not null)
            {
                _collapseTimer.Stop();
                _collapseTimer.Interval = TimeSpan.FromMilliseconds(FallbackStartTickMs);
                _collapseTimer.Start();
            }
            if (_fe is not null) PreserveScrollPosition(_fe);
            _element.Visibility = Visibility.Collapsed;
        }

        private void OnCollapsedLayout(object? sender, object args) => CompleteLayout();
        private void OnCollapsedTimeout(DispatcherQueueTimer sender, object args) => CompleteLayout();

        private void CancelCollapseLayoutWait()
        {
            _awaitingLayout = false;
            if (_collapseHooked && _fe is not null)
            {
                _fe.LayoutUpdated -= OnCollapsedLayout;
                _collapseHooked = false;
            }
            try { _collapseTimer?.Stop(); } catch { }
        }

        private void CompleteLayout()
        {
            if (!_awaitingLayout && !_collapseHooked) return;
            CancelCollapseLayoutWait();
            _visual.Clip = null;
            _visual.Opacity = 1f;
            _visual.Properties.InsertVector3("Translation", Vector3.Zero);
            ResetShiftVisuals();
        }

        private void ResetShiftVisuals()
        {
            if (_plate is not null && ReferenceEquals(_plate.Clip, _plateClip)) _plate.Clip = null;
            _plateClip?.Dispose();
            _plateClip = null;
            _plate = null;
            foreach (var visual in _shiftVisuals)
            {
                try
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
            }
            _shiftVisuals.Clear();
            _shiftElements.Clear();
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

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_fe?.IsLoaded != true) SetImmediate(_targetExpanded);
        }
    }
}
