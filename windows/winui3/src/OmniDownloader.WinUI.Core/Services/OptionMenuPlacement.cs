using System;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>锚点或面板在 DIP 窗口坐标系下的矩形边界</summary>
public readonly record struct MenuRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(0.0, Right - Left);
    public double Height => Math.Max(0.0, Bottom - Top);
}

/// <summary>面板或窗口可用区域的 DIP 尺寸</summary>
public readonly record struct MenuSize(double Width, double Height);

/// <summary>定位计算结果：菜单左上角坐标及是否向上翻转展开</summary>
public readonly record struct OptionMenuPosition(double Left, double Top, bool OpensAbove);

/// <summary>动态圆角裁剪展开几何快照（复现 Android MenuRevealShape）</summary>
public readonly record struct MenuRevealGeometry(double Top, double Width, double Height, double CornerRadius);

/// <summary>
/// 移植 Android OmniOptionMenu.OptionMenuPlacement 与 MenuRevealShape 几何计算：
/// 负责默认右侧对齐向下展开、底部空间不足时自动向上翻转、窗口安全边距钳位与 32 DIP 起始动态圆角裁切。
/// </summary>
public static class OptionMenuPlacement
{
    public static OptionMenuPosition Position(
        MenuRect anchor,
        MenuSize window,
        MenuSize panel,
        double margin = MotionProfile.MenuEdgeMargin,
        double gap = MotionProfile.MenuTriggerGap)
    {
        var below = window.Height - margin - anchor.Bottom - gap;
        var above = anchor.Top - margin - gap;
        var opensAbove = below < panel.Height && above > below;

        var maxLeft = Math.Max(margin, window.Width - margin - panel.Width);
        var left = Math.Clamp(anchor.Right - panel.Width, margin, maxLeft);

        var preferredTop = opensAbove ? anchor.Top - panel.Height - gap : anchor.Bottom + gap;
        var maxTop = Math.Max(margin, window.Height - margin - panel.Height);
        var top = Math.Clamp(preferredTop, margin, maxTop);

        return new OptionMenuPosition(left, top, opensAbove);
    }

    public static MenuRevealGeometry ComputeRevealGeometry(
        double progress,
        double panelWidth,
        double panelHeight,
        bool opensAbove,
        double restingSize = MotionProfile.MenuInitialRevealSize,
        double targetRadius = MotionProfile.MenuContainerCornerRadius)
    {
        var w = Math.Max(1.0, panelWidth);
        var h = Math.Max(1.0, panelHeight);
        var seedW = Math.Min(restingSize, w);
        var seedH = Math.Min(restingSize, h);

        var rw = Math.Clamp(seedW + (w - seedW) * progress, seedW, w);
        var rh = Math.Clamp(seedH + (h - seedH) * progress, seedH, h);
        var top = opensAbove ? Math.Max(0.0, h - rh) : 0.0;
        var r = Math.Min(targetRadius, Math.Min(rw, rh) * 0.5);
        return new MenuRevealGeometry(top, rw, rh, r);
    }
}
