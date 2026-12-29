using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

public static partial class Motion
{
    private static readonly ConditionalWeakTable<ScrollViewer, AutoHideScrollBarState> AutoHideScrollBarStates = new();

    /// <summary>启用后，垂直滚动条在指针未靠近边缘或未拖拽时保持隐藏，靠近时平滑浮现，离开后柔和淡出。</summary>
    public static readonly DependencyProperty AutoHideScrollBarProperty = DependencyProperty.RegisterAttached(
        "AutoHideScrollBar",
        typeof(bool),
        typeof(Motion),
        new PropertyMetadata(false, (d, e) =>
        {
            if (d is not ScrollViewer viewer) return;
            if (e?.NewValue is true) AutoHideScrollBarStates.GetValue(viewer, static v => new AutoHideScrollBarState(v)).Attach();
            else if (AutoHideScrollBarStates.TryGetValue(viewer, out var state)) state?.Detach();
        }));

    public static bool GetAutoHideScrollBar(DependencyObject element) => (bool)element.GetValue(AutoHideScrollBarProperty);
    public static void SetAutoHideScrollBar(DependencyObject element, bool value) => element.SetValue(AutoHideScrollBarProperty, value);

    /// <summary>为 true 时将自动显隐触发边缘切换为窗口左侧（适合左侧栏垂直滚动条），默认仍为右侧边缘。</summary>
    public static readonly DependencyProperty AutoHideScrollBarOnLeftProperty = DependencyProperty.RegisterAttached(
        "AutoHideScrollBarOnLeft",
        typeof(bool),
        typeof(Motion),
        new PropertyMetadata(false, (d, e) =>
        {
            if (d is ScrollViewer viewer && AutoHideScrollBarStates.TryGetValue(viewer, out var state))
                state?.SetRevealOnLeft(e?.NewValue is true);
        }));

    public static bool GetAutoHideScrollBarOnLeft(DependencyObject element) => (bool)element.GetValue(AutoHideScrollBarOnLeftProperty);
    public static void SetAutoHideScrollBarOnLeft(DependencyObject element, bool value) => element.SetValue(AutoHideScrollBarOnLeftProperty, value);

    private sealed class AutoHideScrollBarState
    {
        private const double RevealDistanceDip = 44.0;
        private const double HideHysteresisDistanceDip = 58.0;
        private const int HideDebounceMs = 200;

        private readonly ScrollViewer _viewer;
        private readonly PointerEventHandler _viewerPointerMovedHandler;
        private readonly PointerEventHandler _viewerPointerEnteredHandler;
        private readonly PointerEventHandler _viewerPointerExitedHandler;
        private readonly PointerEventHandler _barPointerEnteredHandler;
        private readonly PointerEventHandler _barPointerExitedHandler;
        private readonly PointerEventHandler _barPointerPressedHandler;
        private readonly PointerEventHandler _barPointerReleasedHandler;
        private readonly PointerEventHandler _barPointerCaptureLostHandler;

        private ScrollBar? _verticalBar;
        private UIElement? _barContentRoot;
        private DispatcherQueueTimer? _hideTimer;
        private bool _attached;
        private bool _layoutHooked;
        private bool _barLayoutHooked;
        private bool _overBar;
        private bool _nearRightEdge;
        private bool _isThumbDragging;
        private bool _isVisible;
        private bool _revealOnLeft;
        private int _animGeneration;

        public AutoHideScrollBarState(ScrollViewer viewer)
        {
            _viewer = viewer;
            _revealOnLeft = GetAutoHideScrollBarOnLeft(viewer);
            _viewerPointerMovedHandler = OnViewerPointerMoved;
            _viewerPointerEnteredHandler = OnViewerPointerEntered;
            _viewerPointerExitedHandler = OnViewerPointerExited;
            _barPointerEnteredHandler = OnBarPointerEntered;
            _barPointerExitedHandler = OnBarPointerExited;
            _barPointerPressedHandler = OnBarPointerPressed;
            _barPointerReleasedHandler = OnBarPointerReleased;
            _barPointerCaptureLostHandler = OnBarPointerCaptureLost;
        }

        public void Attach()
        {
            if (_attached) return;
            _attached = true;
            _viewer.Loaded += OnViewerLoaded;
            _viewer.Unloaded += OnViewerUnloaded;
            _viewer.SizeChanged += OnViewerSizeChanged;
            _viewer.ViewChanged += OnViewerViewChanged;
            _viewer.AddHandler(UIElement.PointerMovedEvent, _viewerPointerMovedHandler, true);
            _viewer.AddHandler(UIElement.PointerEnteredEvent, _viewerPointerEnteredHandler, true);
            _viewer.AddHandler(UIElement.PointerExitedEvent, _viewerPointerExitedHandler, true);
            if (_viewer.IsLoaded)
            {
                EnsureScrollBarBound();
            }
        }

        public void Detach()
        {
            if (!_attached) return;
            _attached = false;
            StopHideTimer();
            _viewer.Loaded -= OnViewerLoaded;
            _viewer.Unloaded -= OnViewerUnloaded;
            _viewer.SizeChanged -= OnViewerSizeChanged;
            _viewer.ViewChanged -= OnViewerViewChanged;
            _viewer.RemoveHandler(UIElement.PointerMovedEvent, _viewerPointerMovedHandler);
            _viewer.RemoveHandler(UIElement.PointerEnteredEvent, _viewerPointerEnteredHandler);
            _viewer.RemoveHandler(UIElement.PointerExitedEvent, _viewerPointerExitedHandler);
            UnhookViewerLayout();
            DetachScrollBar();
        }

        private void OnViewerLoaded(object sender, RoutedEventArgs e)
        {
            EnsureScrollBarBound();
        }

        private void OnViewerUnloaded(object sender, RoutedEventArgs e)
        {
            StopHideTimer();
            _isThumbDragging = false;
            _overBar = false;
            _nearRightEdge = false;
            ApplyOpacityImmediate(0f);
            _isVisible = false;
            UnhookViewerLayout();
            // 模板可能在卸载/重载后重建 ScrollBar；释放旧引用，重新加载时重新绑定。
            DetachScrollBar(restoreVisible: false);
        }

        private void OnViewerSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_verticalBar is null) EnsureScrollBarBound();
        }

        private void OnViewerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            if (!_attached || !_viewer.IsLoaded || _viewer.ScrollableHeight <= 0.5) return;
            SetShown(true);
            if (!_overBar && !_nearRightEdge && !_isThumbDragging)
            {
                ScheduleHide(MotionProfile.ScrollBarScrollHideDebounceMs);
            }
            else
            {
                StopHideTimer();
            }
        }

        private void OnViewerLayoutUpdated(object? sender, object e)
        {
            if (!_attached)
            {
                UnhookViewerLayout();
                return;
            }
            EnsureScrollBarBound();
        }

        private void UnhookViewerLayout()
        {
            if (!_layoutHooked) return;
            _layoutHooked = false;
            _viewer.LayoutUpdated -= OnViewerLayoutUpdated;
        }

        private void EnsureScrollBarBound()
        {
            if (!_attached) return;
            if (_verticalBar is not null && !_verticalBar.IsLoaded)
            {
                DetachScrollBar(restoreVisible: false);
            }
            if (_verticalBar is null)
            {
                // 内容未溢出时无需逐帧遍历视觉树查找滚动条，待出现可滚动范围后再绑定
                if (_viewer.ScrollableHeight <= 0.5)
                {
                    if (!_layoutHooked)
                    {
                        _layoutHooked = true;
                        _viewer.LayoutUpdated += OnViewerLayoutUpdated;
                    }
                    return;
                }
                var found = FindVerticalScrollBar(_viewer);
                if (found is null)
                {
                    if (!_layoutHooked)
                    {
                        _layoutHooked = true;
                        _viewer.LayoutUpdated += OnViewerLayoutUpdated;
                    }
                    return;
                }
                UnhookViewerLayout();
                AttachScrollBar(found);
            }
            else
            {
                EnsureBarContentRoot();
            }
        }

        private void AttachScrollBar(ScrollBar bar)
        {
            _verticalBar = bar;
            bar.AddHandler(UIElement.PointerEnteredEvent, _barPointerEnteredHandler, true);
            bar.AddHandler(UIElement.PointerExitedEvent, _barPointerExitedHandler, true);
            bar.AddHandler(UIElement.PointerPressedEvent, _barPointerPressedHandler, true);
            bar.AddHandler(UIElement.PointerReleasedEvent, _barPointerReleasedHandler, true);
            bar.AddHandler(UIElement.PointerCaptureLostEvent, _barPointerCaptureLostHandler, true);
            EnsureBarContentRoot();
        }

        private void DetachScrollBar(bool restoreVisible = true)
        {
            if (_verticalBar is null) return;
            UnhookBarLayout();
            _verticalBar.RemoveHandler(UIElement.PointerEnteredEvent, _barPointerEnteredHandler);
            _verticalBar.RemoveHandler(UIElement.PointerExitedEvent, _barPointerExitedHandler);
            _verticalBar.RemoveHandler(UIElement.PointerPressedEvent, _barPointerPressedHandler);
            _verticalBar.RemoveHandler(UIElement.PointerReleasedEvent, _barPointerReleasedHandler);
            _verticalBar.RemoveHandler(UIElement.PointerCaptureLostEvent, _barPointerCaptureLostHandler);
            if (restoreVisible) ApplyOpacityImmediate(1f);
            _barContentRoot = null;
            _verticalBar = null;
        }

        private void EnsureBarContentRoot()
        {
            if (_verticalBar is null || _barContentRoot is not null) return;
            if (VisualTreeHelper.GetChildrenCount(_verticalBar) > 0 &&
                VisualTreeHelper.GetChild(_verticalBar, 0) is UIElement root)
            {
                UnhookBarLayout();
                _barContentRoot = root;
                ApplyOpacityImmediate(_isVisible ? 1f : 0f);
                return;
            }
            if (!_barLayoutHooked)
            {
                _barLayoutHooked = true;
                _verticalBar.LayoutUpdated += OnBarLayoutUpdated;
            }
        }

        private void OnBarLayoutUpdated(object? sender, object e)
        {
            if (!_attached || _verticalBar is null)
            {
                UnhookBarLayout();
                return;
            }
            EnsureBarContentRoot();
        }

        private void UnhookBarLayout()
        {
            if (!_barLayoutHooked || _verticalBar is null) return;
            _barLayoutHooked = false;
            _verticalBar.LayoutUpdated -= OnBarLayoutUpdated;
        }

        private void OnViewerPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            EvaluatePointerProximity(e);
        }

        private void OnViewerPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            EvaluatePointerProximity(e);
        }

        private void OnViewerPointerExited(object sender, PointerRoutedEventArgs e)
        {
            _nearRightEdge = false;
            if (!_overBar && !_isThumbDragging)
            {
                ScheduleHide();
            }
        }

        private void OnBarPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _overBar = true;
            StopHideTimer();
            SetShown(true);
        }

        private void OnBarPointerExited(object sender, PointerRoutedEventArgs e)
        {
            _overBar = false;
            if (!_isThumbDragging && !_nearRightEdge)
            {
                ScheduleHide();
            }
        }

        private void OnBarPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _isThumbDragging = true;
            StopHideTimer();
            SetShown(true);
        }

        private void OnBarPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _isThumbDragging = false;
            if (!_overBar && !_nearRightEdge)
            {
                ScheduleHide();
            }
        }

        private void OnBarPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _isThumbDragging = false;
            if (!_overBar && !_nearRightEdge)
            {
                ScheduleHide();
            }
        }

        public void SetRevealOnLeft(bool value)
        {
            if (_revealOnLeft == value) return;
            _revealOnLeft = value;
            _nearRightEdge = false;
            if (_isVisible && !_overBar && !_isThumbDragging && _attached) ScheduleHide();
        }

        private void EvaluatePointerProximity(PointerRoutedEventArgs e)
        {
            if (!_attached || _viewer.ActualWidth <= 0) return;
            var pt = e.GetCurrentPoint(_viewer);
            var threshold = _isVisible ? HideHysteresisDistanceDip : RevealDistanceDip;
            var inBoundsY = pt.Position.Y >= -4 && pt.Position.Y <= _viewer.ActualHeight + 4;
            // 左侧栏模式：滚动条服务于整个窗口左侧区域，指针位于侧栏内任意位置即视为接近窗口左侧并显示；
            // 右侧内容滚动条继续使用原有的右缘距离阈值。
            var nearHorizontal = _revealOnLeft
                ? pt.Position.X >= -4 && pt.Position.X <= _viewer.ActualWidth + 4
                : (_viewer.ActualWidth - pt.Position.X) <= threshold;
            _nearRightEdge = inBoundsY && nearHorizontal;

            if (_nearRightEdge || _overBar || _isThumbDragging)
            {
                StopHideTimer();
                SetShown(true);
            }
            else if (_isVisible)
            {
                ScheduleHide();
            }
        }

        private void ScheduleHide(int debounceMs = HideDebounceMs)
        {
            if (!_attached || !_isVisible) return;
            _hideTimer ??= CreateHideTimer();
            _hideTimer.Stop();
            _hideTimer.Interval = TimeSpan.FromMilliseconds(debounceMs);
            _hideTimer.Start();
        }

        private DispatcherQueueTimer CreateHideTimer()
        {
            var timer = _viewer.DispatcherQueue.CreateTimer();
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                if (!_attached || _overBar || _nearRightEdge || _isThumbDragging) return;
                SetShown(false);
            };
            return timer;
        }

        private void StopHideTimer()
        {
            _hideTimer?.Stop();
        }

        private void SetShown(bool show)
        {
            if (!_attached) return;
            if (_verticalBar is null || _barContentRoot is null) EnsureScrollBarBound();
            if (show)
            {
                try { VisualStateManager.GoToState(_viewer, "MouseIndicator", true); } catch { }
                if (_verticalBar is not null)
                {
                    try { VisualStateManager.GoToState(_verticalBar, "MouseIndicator", true); } catch { }
                }
            }

            if (_isVisible == show) return;
            _isVisible = show;
            AnimateOpacity(show ? 1f : 0f, show ? MotionProfile.ScrollBarRevealDuration : MotionProfile.ScrollBarHideDuration, show);
        }

        private void ApplyOpacityImmediate(float opacity)
        {
            if (_barContentRoot is null) return;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(_barContentRoot);
                visual.StopAnimation("Opacity");
                visual.Opacity = opacity;
            }
            catch
            {
                _barContentRoot.Opacity = opacity;
            }
        }

        private void AnimateOpacity(float targetOpacity, int baseDurationMs, bool entering)
        {
            if (_barContentRoot is null) return;
            var gen = ++_animGeneration;
            if (!Enabled || QualityLevel == MotionQualityLevel.Off || IsAnyWindowDragging)
            {
                ApplyOpacityImmediate(targetOpacity);
                return;
            }

            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(_barContentRoot);
                var compositor = visual.Compositor;
                var duration = ScaledDuration(baseDurationMs);
                using var ease = entering
                    ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f))
                    : compositor.CreateCubicBezierEasingFunction(new Vector2(0.35f, 0.0f), new Vector2(0.85f, 1.0f));
                using var anim = compositor.CreateScalarKeyFrameAnimation();
                anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                anim.InsertKeyFrame(1f, targetOpacity, ease);
                anim.Duration = TimeSpan.FromMilliseconds(Math.Max(1, duration));
                anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                visual.StartAnimation("Opacity", anim);
                batch.End();
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (_attached && gen == _animGeneration)
                    {
                        ApplyOpacityImmediate(targetOpacity);
                    }
                };
            }
            catch
            {
                ApplyOpacityImmediate(targetOpacity);
            }
        }

        private static ScrollBar? FindVerticalScrollBar(DependencyObject root)
        {
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (cur is ScrollBar bar &&
                    (bar.Orientation == Orientation.Vertical || string.Equals(bar.Name, "VerticalScrollBar", StringComparison.Ordinal)))
                {
                    return bar;
                }
                var count = VisualTreeHelper.GetChildrenCount(cur);
                for (var i = 0; i < count; i++)
                {
                    queue.Enqueue(VisualTreeHelper.GetChild(cur, i));
                }
            }
            return null;
        }
    }
}
