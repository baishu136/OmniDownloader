namespace OmniDownloader.WinUI.Core.Services;

public readonly record struct MiniRestorePlan(
    int X,
    int Y,
    int WidthPx,
    int HeightPx,
    bool AutoHeight);

public readonly record struct MiniRectPx(int X, int Y, int WidthPx, int HeightPx);

/// <summary>
/// 迷你窗位置、手动高度与多屏/跨 DPI 工作区钳位计算：
/// - 区分“自动紧凑高度”与“用户手动拖拽高度”，手动高度仅在超出新显示器工作区时按比例钳位，绝不误覆盖；
/// - 忽略最小化哨兵坐标 (-32000, -32000)；
/// - 无论窗口之前在哪块屏幕或缩放倍数下，均按目标屏物理像素工作区安全落位。
/// </summary>
public static class MiniWindowBoundsPolicy
{
    public const int DefaultWidthDip = 460;
    public const int DefaultHeightDip = 126;
    public const int MinWidthDip = 360;
    public const int MinHeightDip = 118;
    public const int MaxWidthDip = 760;

    public static bool HasValidSavedPosition(int? savedX, int? savedY)
        => savedX is { } x && savedY is { } y && x > -30000 && y > -30000;

    public static MiniRestorePlan ComputeRestorePlan(
        int? savedX,
        int? savedY,
        int savedWidthDip,
        int savedHeightDip,
        bool savedHeightManual,
        double scale,
        int workX,
        int workY,
        int workWidthPx,
        int workHeightPx,
        int fallbackX,
        int fallbackY)
    {
        var safeScale = Math.Max(0.5, scale);
        var safeWorkW = Math.Max(1, workWidthPx);
        var safeWorkH = Math.Max(1, workHeightPx);

        var clampedWidthDip = Math.Clamp(
            savedWidthDip >= MinWidthDip ? savedWidthDip : DefaultWidthDip,
            MinWidthDip,
            MaxWidthDip);
        var widthPx = Math.Min((int)Math.Round(clampedWidthDip * safeScale), safeWorkW);
        var minWidthPx = Math.Min((int)Math.Round(MinWidthDip * safeScale), safeWorkW);
        widthPx = Math.Max(minWidthPx, widthPx);

        var useManualHeight = savedHeightManual && savedHeightDip >= MinHeightDip;
        var targetHeightDip = useManualHeight ? savedHeightDip : DefaultHeightDip;
        var minHeightPx = Math.Min((int)Math.Round(MinHeightDip * safeScale), safeWorkH);
        var heightPx = Math.Clamp(
            (int)Math.Round(targetHeightDip * safeScale),
            minHeightPx,
            Math.Max(minHeightPx, safeWorkH));

        var validPos = HasValidSavedPosition(savedX, savedY);
        var rawX = validPos ? savedX!.Value : fallbackX;
        var rawY = validPos ? savedY!.Value : fallbackY;

        var clamped = ClampIntoWorkArea(rawX, rawY, widthPx, heightPx, safeScale, workX, workY, safeWorkW, safeWorkH);
        return new MiniRestorePlan(clamped.X, clamped.Y, clamped.WidthPx, clamped.HeightPx, AutoHeight: !useManualHeight);
    }

    public static MiniRectPx ClampIntoWorkArea(
        int x,
        int y,
        int widthPx,
        int heightPx,
        double scale,
        int workX,
        int workY,
        int workWidthPx,
        int workHeightPx)
    {
        var safeScale = Math.Max(0.5, scale);
        var safeWorkW = Math.Max(1, workWidthPx);
        var safeWorkH = Math.Max(1, workHeightPx);

        var minWidthPx = Math.Min((int)Math.Round(MinWidthDip * safeScale), safeWorkW);
        var minHeightPx = Math.Min((int)Math.Round(MinHeightDip * safeScale), safeWorkH);
        var finalW = Math.Clamp(widthPx, minWidthPx, Math.Max(minWidthPx, safeWorkW));
        var finalH = Math.Clamp(heightPx, minHeightPx, Math.Max(minHeightPx, safeWorkH));
        var finalX = Math.Clamp(x, workX, workX + Math.Max(0, safeWorkW - finalW));
        var finalY = Math.Clamp(y, workY, workY + Math.Max(0, safeWorkH - finalH));
        return new MiniRectPx(finalX, finalY, finalW, finalH);
    }
}
