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

    /// <summary>
    /// 根据跨行位移距离计算侧边栏指示条弹性滑动时长，保证邻近切换灵巧跟手、跨区长距离滑动有充分伸展空间。
    /// </summary>
    public static int ComputeTravelDurationMs(
        float travelDistanceDip,
        MotionQualityLevel quality,
        int baseExpandDurationMs = MotionProfile.NavigationIndicatorExpandDuration)
    {
        var absDist = MathF.Max(0f, travelDistanceDip);
        if (quality == MotionQualityLevel.Light)
        {
            return Math.Clamp((int)MathF.Round(115f + MathF.Min(55f, absDist * 0.14f)), 110, 175);
        }

        return Math.Clamp((int)MathF.Round(baseExpandDurationMs + MathF.Min(85f, absDist * 0.22f)), baseExpandDurationMs, 275);
    }

    /// <summary>
    /// 根据位移距离计算橡皮筋纵横缩放弹性参数：位移越远，中途纵向拉伸越明显，到位后轻微蓄压回弹至 1.0。
    /// </summary>
    public static (float PeakScaleX, float PeakScaleY, float SettleSquashX, float SettleSquashY) ComputeElasticStretchScale(
        float travelDistanceDip,
        MotionQualityLevel quality)
    {
        var absDist = MathF.Max(0f, travelDistanceDip);
        if (quality == MotionQualityLevel.Light)
        {
            var lightPeakY = absDist < 4f
                ? MotionProfile.NavigationIndicatorPeakScaleY
                : MathF.Round(Math.Clamp(1.16f + absDist * 0.0022f, 1.16f, 1.48f), 3);
            return (0.94f, lightPeakY, 1.02f, 0.96f);
        }

        if (absDist < 4f)
        {
            return (MotionProfile.NavigationIndicatorPeakScaleX, MotionProfile.NavigationIndicatorPeakScaleY, 1.04f, 0.95f);
        }

        var factor = Math.Clamp(absDist / 135f, 0.28f, 1.0f);
        var peakScaleY = MathF.Round(1.38f + factor * 1.05f, 3);
        var peakScaleX = MathF.Round(0.90f - factor * 0.06f, 3);
        return (peakScaleX, peakScaleY, 1.08f, 0.88f);
    }
}
