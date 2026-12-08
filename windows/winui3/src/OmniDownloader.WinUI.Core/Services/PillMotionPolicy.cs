namespace OmniDownloader.WinUI.Core.Services;

public enum PillMoveDisposition
{
    SettleImmediate,
    AlignInFlight,
    AnimateTransition
}

/// <summary>
/// 侧边栏导航选中指示条的纯调度决策：
/// 将“窗口/布局尺寸微调（animate=false 且位于同一行）”与“跨行切换/立即结算”分离，
/// 防止切换动画进行中被 SizeChanged/PaneOpening 误结算打断导致闪烁。
/// </summary>
public static class PillMotionPolicy
{
    public static PillMoveDisposition DecideMove(
        bool hadTarget,
        bool isHidden,
        bool rowChanged,
        bool animate,
        bool motionEnabled,
        bool isWindowDragging,
        bool isAnimatingOrRetiring)
    {
        if (!hadTarget || isHidden)
        {
            return PillMoveDisposition.SettleImmediate;
        }

        if (!rowChanged)
        {
            // 同一行位置微调期间若有动画或退场残影正在播放，仅更新目标平移坐标而不终止进行中动画
            if (isAnimatingOrRetiring && motionEnabled && !isWindowDragging)
            {
                return PillMoveDisposition.AlignInFlight;
            }
            return PillMoveDisposition.SettleImmediate;
        }

        if (!animate || !motionEnabled || isWindowDragging)
        {
            return PillMoveDisposition.SettleImmediate;
        }

        return PillMoveDisposition.AnimateTransition;
    }
}
