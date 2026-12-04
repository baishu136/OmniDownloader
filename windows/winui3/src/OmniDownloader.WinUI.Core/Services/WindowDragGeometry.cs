namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 纯托管矩形结构体，用于多显示器、负坐标及跨 DPI 窗口拖拽与最大化/还原几何计算。
/// </summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// 纯托管边界（X, Y, Width, Height），与 AppWindow RectInt32 一一对应。
/// </summary>
public readonly record struct PixelBounds(int X, int Y, int Width, int Height);

/// <summary>
/// 多显示器、非等比 DPI 与负坐标体系下的窗口拖拽/吸附/最大化还原几何纯函数集合：
/// 无 WinRT/HWND 依赖，可在 Core 层稳定覆盖单元测试。
/// </summary>
public static class WindowDragGeometry
{
    /// <summary>
    /// 判断窗口矩形是否完全位于指定显示器矩形内部（用于纯位置移动期间免重扫显示拓扑）。
    /// </summary>
    public static bool IsContainedWithinRect(PixelRect client, PixelRect container)
    {
        if (client.IsEmpty || container.IsEmpty) return false;
        return client.Left >= container.Left
            && client.Top >= container.Top
            && client.Right <= container.Right
            && client.Bottom <= container.Bottom;
    }

    /// <summary>
    /// 判断窗口客户区与显示器矩形是否存在交集。
    /// </summary>
    public static bool IntersectsRect(PixelRect a, PixelRect b)
    {
        if (a.IsEmpty || b.IsEmpty) return false;
        return a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
    }

    /// <summary>
    /// 根据所在显示器物理矩形与工作区矩形计算 Win32 MINMAXINFO 的 MaxPosition 与 MaxSize（支持负坐标副屏）。
    /// </summary>
    public static (int MaxPosX, int MaxPosY, int MaxWidth, int MaxHeight) ComputeMonitorMaxBounds(
        PixelRect monitorBounds,
        PixelRect workAreaBounds)
    {
        var maxPosX = workAreaBounds.Left - monitorBounds.Left;
        var maxPosY = workAreaBounds.Top - monitorBounds.Top;
        var maxWidth = Math.Max(320, workAreaBounds.Width);
        var maxHeight = Math.Max(240, workAreaBounds.Height);
        return (maxPosX, maxPosY, maxWidth, maxHeight);
    }

    /// <summary>
    /// 计算最大化状态下拖拽标题栏还原后的窗口位置与尺寸：
    /// 支持负坐标副屏、超宽屏比例钳位及跨 DPI 缩放修正，确保还原后标题栏紧贴鼠标且窗口不溢出当前工作区。
    /// </summary>
    public static PixelBounds ComputeMaximizeDragRestoreBounds(
        int cursorX,
        int cursorY,
        PixelRect workArea,
        int restoredWidth,
        int restoredHeight,
        int minWidth = 360,
        int minHeight = 280,
        double restoredDpiScale = 1.0,
        double targetDpiScale = 1.0,
        int captionOffsetPx = 18)
    {
        var safeWorkW = Math.Max(minWidth, workArea.Width);
        var safeWorkH = Math.Max(minHeight, workArea.Height);
        var scaleRatio = (restoredDpiScale > 0.1 && targetDpiScale > 0.1)
            ? targetDpiScale / restoredDpiScale
            : 1.0;

        var scaledW = (int)Math.Round(Math.Max(minWidth, restoredWidth) * scaleRatio);
        var scaledH = (int)Math.Round(Math.Max(minHeight, restoredHeight) * scaleRatio);
        var targetW = Math.Clamp(scaledW, Math.Min(minWidth, safeWorkW), safeWorkW);
        var targetH = Math.Clamp(scaledH, Math.Min(minHeight, safeWorkH), safeWorkH);

        var ratio = Math.Clamp((cursorX - workArea.Left) / (double)Math.Max(1, safeWorkW), 0.12, 0.88);
        var rawX = cursorX - (int)Math.Round(targetW * ratio);
        var rawY = cursorY - Math.Clamp(captionOffsetPx, 8, Math.Max(8, targetH / 4));

        var maxLeft = workArea.Right - targetW;
        var maxTop = workArea.Bottom - targetH;
        var x = maxLeft >= workArea.Left ? Math.Clamp(rawX, workArea.Left, maxLeft) : workArea.Left;
        var y = maxTop >= workArea.Top ? Math.Clamp(rawY, workArea.Top, maxTop) : workArea.Top;
        return new PixelBounds(x, y, targetW, targetH);
    }

    /// <summary>
    /// 将任意窗口边界钳位到工作区安全范围内（支持左/上方负坐标副屏与小窗模式），保留最少可见标题栏长度防止飞出屏幕。
    /// </summary>
    public static PixelBounds ClampBoundsToWorkArea(
        int x,
        int y,
        int width,
        int height,
        PixelRect workArea,
        int minVisibleWidthPx = 160,
        int captionHeightPx = 42)
    {
        var w = Math.Clamp(width, 200, Math.Max(200, workArea.Width));
        var h = Math.Clamp(height, 200, Math.Max(200, workArea.Height));
        var minVisibleX = Math.Min(w, Math.Max(48, minVisibleWidthPx));
        var minVisibleY = Math.Min(h, Math.Max(32, captionHeightPx));

        var minX = workArea.Left - w + minVisibleX;
        var maxX = workArea.Right - minVisibleX;
        var clampedX = Math.Clamp(x, Math.Min(minX, maxX), Math.Max(minX, maxX));

        // 顶部永不允许超出工作区上缘，避免标题栏被拖出屏幕顶端无法拖回
        var minY = workArea.Top;
        var maxY = Math.Max(workArea.Top, workArea.Bottom - minVisibleY);
        var clampedY = Math.Clamp(y, minY, maxY);

        return new PixelBounds(clampedX, clampedY, w, h);
    }
}
