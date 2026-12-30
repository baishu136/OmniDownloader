using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 带实测高度记忆与回收滞回缓冲的纵向虚拟化布局。
/// 修复 WinUI 3 内置 StackLayout 在变高列表滚动边界上因“实测高度与均值估算高度偏差”
/// 反复实现/回收同一项导致的 0x802B0014 LayoutCycleException 永久卡死问题。
/// </summary>
public sealed class StableStackLayout : VirtualizingLayout
{
    // GetItemAt marshals through WinRT for every offscreen row during each layout.
    internal IReadOnlyList<object>? ManagedItems { get; set; }
#if PERFORMANCE_PROBE
    internal Action<Rect, int, double>? SampleMeasure;
#endif

    private const double DefaultEstimatedHeight = 112.0;
    private const double RecycleHysteresisDip = 280.0;
    private const double InitialViewportFallbackHeight = 960.0;

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing),
        typeof(double),
        typeof(StableStackLayout),
        new PropertyMetadata(0.0, OnSpacingChanged));

    /// <summary>相邻列表项之间的纵向间距（DIP）。</summary>
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private static void OnSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StableStackLayout layout
            && e?.OldValue is double oldVal
            && e?.NewValue is double newVal
            && Math.Abs(oldVal - newVal) >= 0.001)
        {
            layout.InvalidateMeasure();
        }
    }

    protected override void InitializeForContextCore(VirtualizingLayoutContext context)
    {
        base.InitializeForContextCore(context);
        context.LayoutState = new LayoutSessionState();
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        if (context.LayoutState is LayoutSessionState state)
        {
            state.ResetAll();
        }
        context.LayoutState = null;
        base.UninitializeForContextCore(context);
    }

    protected override void OnItemsChangedCore(
        VirtualizingLayoutContext context,
        object source,
        NotifyCollectionChangedEventArgs args)
    {
        if (context.LayoutState is LayoutSessionState state)
        {
            state.ApplyCollectionChange(args);
        }
        base.OnItemsChangedCore(context, source, args);
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        var state = context.LayoutState as LayoutSessionState ?? new LayoutSessionState();
        context.LayoutState = state;

        var itemCount = context.ItemCount;
        if (itemCount <= 0)
        {
            state.RealizedIndices.Clear();
            state.ArrangeSlots.Clear();
            return new Size(double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width, 0.0);
        }

        var rect = context.RealizationRect;
#if PERFORMANCE_PROBE
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        double realizeTop;
        double realizeBottom;
        if (double.IsInfinity(rect.Height) || double.IsInfinity(rect.Y))
        {
            realizeTop = double.NegativeInfinity;
            realizeBottom = double.PositiveInfinity;
        }
        else if (rect.Width <= 0.0 && rect.Height <= 0.0)
        {
            // 首次 EffectiveViewport 尚未到达时先实现首屏范围，避免空白首帧。
            realizeTop = 0.0;
            realizeBottom = InitialViewportFallbackHeight;
        }
        else
        {
            realizeTop = rect.Top;
            realizeBottom = rect.Bottom;
        }

        var keepTop = double.IsInfinity(realizeTop) ? double.NegativeInfinity : realizeTop - RecycleHysteresisDip;
        var keepBottom = double.IsInfinity(realizeBottom) ? double.PositiveInfinity : realizeBottom + RecycleHysteresisDip;
        var anchorIndex = context.RecommendedAnchorIndex;
        var spacing = Math.Max(0.0, Spacing);
        var childConstraint = new Size(availableSize.Width, double.PositiveInfinity);

        var items = ManagedItems?.Count == itemCount ? ManagedItems : null;
        var nextRealized = state.SpareIndices;
        nextRealized.Clear();
        state.ArrangeSlots.Clear();

        double y = 0.0;
        double maxChildWidth = 0.0;

        for (var i = 0; i < itemCount; i++)
        {
            var item = items is not null ? items[i] : context.GetItemAt(i);
            var estimatedHeight = state.GetEstimatedHeight(item);
            var yTop = y;
            var yBottom = yTop + estimatedHeight;

            var inRealizeWindow = yBottom >= realizeTop && yTop <= realizeBottom;
            var inKeepWindow = state.RealizedIndices.Contains(i) && yBottom >= keepTop && yTop <= keepBottom;
            var isAnchor = i == anchorIndex;

            double itemHeight;
            if (inRealizeWindow || inKeepWindow || isAnchor)
            {
                var element = context.GetOrCreateElementAt(i, ElementRealizationOptions.None);
                element.Measure(childConstraint);
                itemHeight = element.DesiredSize.Height;
                if (!double.IsNaN(element.DesiredSize.Width) && !double.IsInfinity(element.DesiredSize.Width))
                {
                    maxChildWidth = Math.Max(maxChildWidth, element.DesiredSize.Width);
                }

                state.RecordMeasuredHeight(item, itemHeight);
                nextRealized.Add(i);
                state.ArrangeSlots.Add(new ArrangeSlot(element, yTop, itemHeight));
            }
            else
            {
                itemHeight = estimatedHeight;
            }

            y = yTop + itemHeight;
            if (i + 1 < itemCount)
            {
                y += spacing;
            }
        }

        state.SpareIndices = state.RealizedIndices;
        state.RealizedIndices = nextRealized;
#if PERFORMANCE_PROBE
        SampleMeasure?.Invoke(rect, nextRealized.Count, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
#endif
        var finalWidth = double.IsInfinity(availableSize.Width) ? maxChildWidth : availableSize.Width;
        return new Size(finalWidth, y);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        if (context.LayoutState is LayoutSessionState state)
        {
            foreach (var slot in state.ArrangeSlots)
            {
                slot.Element.Arrange(new Rect(0.0, slot.Top, finalSize.Width, slot.Height));
            }
        }
        return finalSize;
    }

    private readonly record struct ArrangeSlot(UIElement Element, double Top, double Height);

    private sealed class CachedHeightBox
    {
        public double Height;
    }

    private sealed class LayoutSessionState
    {
        private readonly ConditionalWeakTable<object, CachedHeightBox> _heightByItem = new();
        private double _averageHeight = DefaultEstimatedHeight;
        private int _sampleCount;

        public HashSet<int> SpareIndices { get; set; } = new();
        public HashSet<int> RealizedIndices { get; set; } = new();
        public List<ArrangeSlot> ArrangeSlots { get; } = new();

        public double GetEstimatedHeight(object? item)
        {
            if (item is not null && _heightByItem.TryGetValue(item, out var cached) && cached.Height > 0.0)
            {
                return cached.Height;
            }
            return _averageHeight;
        }

        public void RecordMeasuredHeight(object? item, double height)
        {
            if (double.IsNaN(height) || double.IsInfinity(height) || height <= 0.0)
            {
                return;
            }

            if (item is not null)
            {
                var box = _heightByItem.GetOrCreateValue(item);
                box.Height = height;
            }

            _sampleCount = Math.Min(_sampleCount + 1, 32);
            _averageHeight += (height - _averageHeight) / _sampleCount;
        }

        public void ApplyCollectionChange(NotifyCollectionChangedEventArgs args)
        {
            ArrangeSlots.Clear();

            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Add:
                {
                    var count = args.NewItems?.Count ?? 1;
                    if (args.NewStartingIndex < 0)
                    {
                        RealizedIndices.Clear();
                        return;
                    }
                    var shifted = new HashSet<int>(RealizedIndices.Count);
                    foreach (var idx in RealizedIndices)
                    {
                        shifted.Add(idx >= args.NewStartingIndex ? idx + count : idx);
                    }
                    RealizedIndices = shifted;
                    break;
                }

                case NotifyCollectionChangedAction.Remove:
                {
                    var count = args.OldItems?.Count ?? 1;
                    if (args.OldStartingIndex < 0)
                    {
                        RealizedIndices.Clear();
                        return;
                    }
                    var start = args.OldStartingIndex;
                    var end = start + count;
                    var shifted = new HashSet<int>(RealizedIndices.Count);
                    foreach (var idx in RealizedIndices)
                    {
                        if (idx < start) shifted.Add(idx);
                        else if (idx >= end) shifted.Add(idx - count);
                    }
                    RealizedIndices = shifted;
                    break;
                }

                case NotifyCollectionChangedAction.Replace:
                {
                    if (args.OldItems is not null)
                    {
                        foreach (var oldItem in args.OldItems)
                        {
                            if (oldItem is not null) _heightByItem.Remove(oldItem);
                        }
                    }
                    break;
                }

                case NotifyCollectionChangedAction.Move:
                case NotifyCollectionChangedAction.Reset:
                    RealizedIndices.Clear();
                    break;
            }
        }

        public void ResetAll()
        {
            RealizedIndices.Clear();
            ArrangeSlots.Clear();
            _heightByItem.Clear();
            _averageHeight = DefaultEstimatedHeight;
            _sampleCount = 0;
        }
    }
}
