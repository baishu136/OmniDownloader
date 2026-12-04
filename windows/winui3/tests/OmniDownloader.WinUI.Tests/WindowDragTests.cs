using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// 窗口拖拽几何、跨显示器/负坐标/异构 DPI 换算与拖拽动画协调器的单元测试。
/// </summary>
public sealed class WindowDragTests
{
    [Fact]
    public void MaximizeDragRestore_HandlesNegativeMonitorCoordsAndCrossDpi()
    {
        // 左侧负坐标 1080p@100% 副屏工作区
        var leftWork = new PixelRect(-1920, 0, 0, 1040);
        // 主屏 2560x1600@175% 上还原记忆尺寸为 1925x1330，拖入副屏 100% DPI 应按比例换算并钳位在工作区内
        var restored = WindowDragGeometry.ComputeMaximizeDragRestoreBounds(
            cursorX: -1880,
            cursorY: 16,
            workArea: leftWork,
            restoredWidth: 1925,
            restoredHeight: 1330,
            minWidth: 600,
            minHeight: 480,
            restoredDpiScale: 1.75,
            targetDpiScale: 1.0);

        Assert.Equal(1100, restored.Width);
        Assert.Equal(760, restored.Height);
        Assert.InRange(restored.X, leftWork.Left, leftWork.Right - restored.Width);
        Assert.InRange(restored.Y, leftWork.Top, leftWork.Bottom - restored.Height);
    }

    [Fact]
    public void MaximizeDragRestore_ClampsExtremeTargetWorkArea()
    {
        var compactWork = new PixelRect(0, 40, 1000, 720);
        var bounds = WindowDragGeometry.ComputeMaximizeDragRestoreBounds(
            cursorX: 990,
            cursorY: 710,
            workArea: compactWork,
            restoredWidth: 1400,
            restoredHeight: 900,
            minWidth: 500,
            minHeight: 400);

        Assert.Equal(1000, bounds.Width);
        Assert.Equal(680, bounds.Height);
        Assert.Equal(0, bounds.X);
        Assert.Equal(40, bounds.Y);
    }

    [Fact]
    public void ClampBoundsToWorkArea_SupportsNegativeSecondaryAndKeepsCaptionVisible()
    {
        var secondaryWork = new PixelRect(-1440, -900, 0, 0);
        var clamped = WindowDragGeometry.ClampBoundsToWorkArea(
            x: -2000,
            y: -980,
            width: 420,
            height: 310,
            workArea: secondaryWork,
            minVisibleWidthPx: 140,
            captionHeightPx: 42);

        Assert.Equal(420, clamped.Width);
        Assert.Equal(310, clamped.Height);
        // 顶部绝不能超出工作区顶边，水平方向至少保留 140px 可拖回区域
        Assert.Equal(-900, clamped.Y);
        Assert.Equal(-1440 - 420 + 140, clamped.X);
    }

    [Fact]
    public void MonitorContainmentAndMaxBounds_WorkAcrossTaskbarAndMonitorEdges()
    {
        var monitor = new PixelRect(-1920, -200, 0, 880);
        var workLeftTaskbar = new PixelRect(-1860, -160, 0, 880);
        var maxInfo = WindowDragGeometry.ComputeMonitorMaxBounds(monitor, workLeftTaskbar);

        Assert.Equal(60, maxInfo.MaxPosX);
        Assert.Equal(40, maxInfo.MaxPosY);
        Assert.Equal(1860, maxInfo.MaxWidth);
        Assert.Equal(1040, maxInfo.MaxHeight);

        var inside = new PixelRect(-1600, 0, -400, 700);
        var crossing = new PixelRect(-100, 0, 300, 700);
        Assert.True(WindowDragGeometry.IsContainedWithinRect(inside, monitor));
        Assert.False(WindowDragGeometry.IsContainedWithinRect(crossing, monitor));
        Assert.True(WindowDragGeometry.IntersectsRect(crossing, monitor));
    }

    [Fact]
    public void MotionCoordinator_DragNeverDisablesGlobalMotionAndCleansUpOnWindowClose()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        var mini = new object();
        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, true);
        coordinator.SetWindowVisibility(mini, true);

        Assert.True(coordinator.SetWindowDragging(main, true));
        Assert.True(coordinator.IsWindowDragging(main));
        Assert.True(coordinator.IsAnyWindowDragging);
        // 拖拽期间绝不可错误禁用全局动效或置为 suppressed
        Assert.True(coordinator.EffectiveEnabled);
        Assert.False(coordinator.IsSuppressed);

        // 主窗口被异常关闭或销毁而未显式退出拖拽时，RemoveWindow 必须自动清空拖拽状态
        coordinator.RemoveWindow(main);
        Assert.False(coordinator.IsWindowDragging(main));
        Assert.False(coordinator.IsAnyWindowDragging);
        Assert.True(coordinator.EffectiveEnabled);

        coordinator.SetWindowDragging(mini, true);
        coordinator.Reset();
        Assert.False(coordinator.IsAnyWindowDragging);
        Assert.False(coordinator.IsWindowDragging(mini));
    }
}
