using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Controls.Settings;

/// <summary>轻量级自适应换行流式布局面板：当窄窗口可用宽度不足时自动将超宽按钮/标签折行，避免右侧裁剪。</summary>
public sealed partial class WrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing), typeof(double), typeof(WrapPanel),
        new PropertyMetadata(8d, (d, _) => ((WrapPanel)d).InvalidateMeasure()));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing), typeof(double), typeof(WrapPanel),
        new PropertyMetadata(8d, (d, _) => ((WrapPanel)d).InvalidateMeasure()));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        var curX = 0d;
        var curY = 0d;
        var rowHeight = 0d;
        var usedWidth = 0d;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(availableSize.Width, availableSize.Height));
            var desired = child.DesiredSize;
            var need = curX > 0 ? curX + HorizontalSpacing + desired.Width : desired.Width;

            if (curX > 0 && need > maxWidth)
            {
                curY += rowHeight + VerticalSpacing;
                curX = desired.Width;
                rowHeight = desired.Height;
            }
            else
            {
                curX = need;
                rowHeight = Math.Max(rowHeight, desired.Height);
            }
            usedWidth = Math.Max(usedWidth, curX);
        }

        var totalHeight = rowHeight > 0 ? curY + rowHeight : 0d;
        return new Size(Math.Min(usedWidth, availableSize.Width), totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = finalSize.Width > 0 ? finalSize.Width : double.MaxValue;
        var curX = 0d;
        var curY = 0d;
        var rowHeight = 0d;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var desired = child.DesiredSize;
            var startX = curX > 0 ? curX + HorizontalSpacing : 0d;

            if (curX > 0 && startX + desired.Width > maxWidth)
            {
                curY += rowHeight + VerticalSpacing;
                startX = 0d;
                rowHeight = 0d;
            }

            child.Arrange(new Rect(startX, curY, desired.Width, desired.Height));
            curX = startX + desired.Width;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        return finalSize;
    }
}
