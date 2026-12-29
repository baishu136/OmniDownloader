using System;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>Omni Living Motion 五层视觉运动层级（第 04 节）</summary>
public enum MotionTier
{
    /// <summary>L1 感知反馈（100～200ms）：输入框光晕、局部边框高亮、滑块抓取与轻量鼠标感知</summary>
    L1Awareness = 1,
    /// <summary>L2 结构预动作（180～260ms）：垃圾桶开盖、文件夹掀盖、剪贴板结构预备等</summary>
    L2Anticipation = 2,
    /// <summary>L3 完整功能动作（240～420ms）：复制粘贴、保存、播放/暂停重组、下载、开关与复选框</summary>
    L3Action = 3,
    /// <summary>L4 关联视觉编排（350～650ms）：删卡消解、列表补位、排序、筛选、内容迁移、文件导入</summary>
    L4Choreography = 4,
    /// <summary>L5 容器与导航过渡：侧边栏两阶段展开、双端点滑块、Android 菜单移植、双层页面切换</summary>
    L5Navigation = 5
}

/// <summary>交互语义运动阶段（第 05 节）</summary>
public enum SemanticMotionPhase
{
    Resting = 0,
    Awareness = 1,
    Anticipation = 2,
    Action = 3,
    Coordination = 4,
    Settlement = 5
}

/// <summary>动画降级与性能等级（第 20.5 节：完整 / 轻量 / 关闭）</summary>
public enum MotionQualityLevel
{
    Full = 0,
    Light = 1,
    Off = 2
}

/// <summary>不可变三次贝塞尔曲线控制点描述（x1, y1, x2, y2）</summary>
public readonly record struct MotionBezier(float X1, float Y1, float X2, float Y2);

/// <summary>
/// 语义化动效时间预算、参数令牌与曲线定义中心（独立于显示器刷新率）：
/// 保留原有底盘材质兼容令牌，并集中定义 Omni Living Motion 全套确认参数与非线性缓动函数。
/// </summary>
public static class MotionProfile
{
    // === 保留底层材质切换与微状态兼容预算 ===
    public const int Feedback = 80;
    public const int PressRelease = 95;
    public const int State = 100;
    public const int Micro = 120;
    public const int NavIndicator = 140;
    public const int DropdownClose = 100;
    public const int DropdownOpen = 145;
    public const int TooltipIn = 120;
    public const int TooltipEnterDuration = 160;
    public const int TooltipOut = 100;
    public const int NoticeEnterDuration = 240;
    public const int NoticeExitDuration = 160;
    public const int MiniPlaybackEnterDuration = 240;
    public const int MiniPlaybackExitDuration = 150;
    public const int Transient = 140;
    public const int Panel = 190;
    public const int Page = 180;
    public const int PageExit = 135;
    public const int Layout = 200;
    public const int Dialog = 190;
    // 背景材质切换：110ms 不透明桥接覆盖 + 240ms 自然缓出揭幕。
    public const int Backdrop = 350;
    public const int BackdropCover = 110;
    public const int BackdropSurface = Backdrop - BackdropCover;
    public const int SplashEntry = 160;
    public const int SplashTravel = 280;
    public const int Startup = 220;
    // 开屏「通透玻璃 · 呼吸舒展」纯 GPU 编排（0-220 / 190-430 / 240-580ms 三段交叠）
    public const int SplashIconInDuration = 220;
    public const int SplashIconOutDelay = 190;
    public const int SplashIconOutDuration = 200;
    public const int SplashIconTimelineDuration = 390;
    public const int SplashTitleDelay = 190;
    public const int SplashTitleDuration = 300;
    public const int SplashNavDelay = 190;
    public const int SplashNavDuration = 350;
    public const int SplashBodyDelay = 240;
    public const int SplashBodyDuration = 340;
    public const int SplashInterruptIconFadeMs = 90;
    public const int SplashInterruptSettleMs = 130;
    public const int SplashWatchdogMs = 1200;
    public const float EntryDistance = 12;

    /// <summary>材质和微状态的通用限幅；窗口与关联编排使用各自的时间预算。</summary>
    public static int Bounded(int milliseconds) => Math.Clamp(milliseconds, 60, 420);

    // === Living Motion 导航背景（第 06 / 17 节确认参数） ===
    public const float NavigationHoverScale = 0.95f;
    public const float NavigationSelectedScale = 1.00f;
    public const int NavigationHoverDuration = 260;
    public const int NavigationSelectDuration = 150;
    public const int NavigationHoverExitDuration = 90;
    public const int NavigationDeselectDuration = 90;
    public const int NavigationDeselectToHoverDuration = 90;

    // === Living Motion 侧边栏选中指示条参数（双轴向心缩放展开 + 旧位置收缩退出 + 按压微反馈） ===
    public const float NavigationIndicatorWidthDip = 3.0f;
    public const float NavigationIndicatorHeightDip = 19.2f;
    public const float NavigationIndicatorCornerRadiusDip = 1.5f;
    public const int NavigationIndicatorShrinkDuration = 110;
    public const int NavigationIndicatorExpandDuration = 180;
    public const int NavigationIndicatorPressPulseDuration = 165;
    public const float NavigationIndicatorStartScaleX = 0.36f;
    public const float NavigationIndicatorPeakScaleX = 1.18f;
    public const float NavigationIndicatorPeakScaleY = 1.09f;
    public const float NavigationIndicatorRetireEndScaleX = 0.28f;
    public const float NavigationIndicatorPressScaleX = 1.12f;
    public const float NavigationIndicatorPressScaleY = 0.74f;
    public const int NavigationIndicatorMaxRetiringCount = 2;

    // 按钮三态缩放（命中体积与视觉主体分离）
    public const float ButtonHoverScale = 0.90f;
    public const int ButtonHoverInDuration = 160;
    public const int ButtonHoverOutDuration = 190;
    public const float ButtonClickPeakScale = 1.04f;
    public const int ButtonClickBounceDuration = 220;

    // 通用水平指示滑块（如任务页分段筛选器）：GPU 位移 + 左缘锚定宽度形变
    public const int HorizontalPillSlideDuration = 200;

    // === Living Motion 卡片可展开明细区参数（疾速起动 + 高响应收放 + 全阶段连续打断反向） ===
    public const int CardExpandDuration = 260;
    public const int CardExpandDurationLight = 165;
    public const int CardCollapseDuration = 210;
    public const int CardCollapseDurationLight = 140;
    public const float CardExpandShiftDip = 6.0f;

    // 旧页提前退场，减少两页文字重叠。为合成器在 400 ms 内回写最终态留出余量。
    public const int PageEnterDuration = 300;
    public const int PageEnterDurationLight = 200;
    public const int PageExitDuration = 150;
    public const int PageExitDurationLight = 120;
    public const float PageEnterDistance = 16.0f;  // Full：+direction * 16 DIP → 0
    public const float PageEnterDistanceLight = 10.0f;
    public const float PageExitDistance = 10.0f;   // Full：0 → -direction * 10 DIP
    public const float PageExitDistanceLight = 6.0f;
    public const int PageEnterDelayMs = 20;
    public const int PageStaleExitFadeMs = 110;    // 多余旧页柔和淡出
    public const float PageEnterScale = 0.986f;    // Full：CenterPoint 恒置于页面中心
    public const float PageEnterScaleLight = 0.992f;
    public const float PageExitScale = 0.975f;     // Full：1.0 → 0.975
    public const float PageExitScaleLight = 0.986f;
    public const float PageEnterStartOpacity = 0.15f;
    public const int PageEnterOpacityRevealMs = 100;   // 前 100ms 即到达 1.0，保证首帧可读、无长时间半透明重影
    public const int PageEnterDelay = 0;
    public const int PageTransitionTotalDuration = PageEnterDelayMs + PageEnterDuration;
    public const int PageTransitionOverlap = 0;

    // === Living Motion Android OmniOptionMenu 移植参数（第 09 / 17 节确认参数） ===
    public const int MenuOpenDuration = 260;
    public const int MenuCloseDuration = 200;
    public const float MenuInitialRevealSize = 32.0f;
    public const float MenuContentTravel = 10.0f;
    public const float MenuContentInitialScale = 0.97f;
    public const float MenuDefaultWidth = 208.0f;
    public const float MenuMaxHeight = 480.0f;
    public const float MenuContainerCornerRadius = 20.0f;
    public const float MenuItemCornerRadius = 14.0f;
    public const float MenuItemMinHeight = 44.0f;
    public const float MenuInnerPadding = 8.0f;
    public const float MenuItemSpacing = 2.0f;
    public const float MenuItemHorizontalPadding = 12.0f;
    public const float MenuTriggerGap = 8.0f;
    public const float MenuEdgeMargin = 16.0f;

    // === Living Motion 功能交互与状态型控件参数（第 10~17 节） ===
    public const int InputHoverDuration = 180;
    public const int InputFocusBorderDuration = 100;
    public const int InputLightExpansionDuration = 320;
    public const int InputDecorativeCaretDuration = 220;
    public const float InputHoverHaloRadiusDip = 68.0f; // 建议 48~72 DIP 之间取柔和无边界光学半径
    public const float InputCaretJumpOffsetDip = 10.0f;  // 从下方 8~12 DIP 处跃出

    // 单卡删除：由慢到快缩小 + 内容快速淡出至 40% 彻底清空 + 同刻触发残存卡片平滑补位
    public const int DeleteCardExitDuration = 180;
    public const int DeleteCardExitDurationLight = 130;
    public const int DeleteCardContentFadeDuration = 140;
    public const int DeleteCardContentFadeDurationLight = 100;
    public const int DeleteReflowDelay = 80;
    public const int DeleteReflowDelayLight = 55;
    public const int DeleteReflowDuration = 280;
    public const int DeleteReflowDurationLight = 195;

    // 内置媒体播放器与图片查看器「三层异步容器变形（Three-Phase Container Transform）」参数
    // 保留完整封面，由合成层按每一时刻的窗口比例裁切，避免先裁成方形再回到横向卡片。
    public static (double Width, double Height) MediaCoverExtent(double width, double height, int pixelsX, int pixelsY)
    {
        if (pixelsX <= 0 || pixelsY <= 0) return (width, height);
        var fit = Math.Min(width / pixelsX, height / pixelsY);
        return (Math.Max(1, pixelsX * fit), Math.Max(1, pixelsY * fit));
    }

    /// <summary>
    /// 计算音频大封面在舞台最大包围框内的自然等比尺寸，允许横图、竖图、窄幅等不规则比例完整呈现而不强制裁切为正方形。
    /// </summary>
    public static (double Width, double Height) MediaAudioCoverSize(
        int pixelsX,
        int pixelsY,
        double maxStageWidth = 260.0,
        double maxStageHeight = 216.0,
        double fallbackSquare = 212.0)
    {
        if (maxStageWidth <= 0 || maxStageHeight <= 0)
        {
            var side = Math.Max(48.0, fallbackSquare);
            return (side, side);
        }
        if (pixelsX <= 0 || pixelsY <= 0)
        {
            var side = Math.Clamp(fallbackSquare, 48.0, Math.Min(maxStageWidth, maxStageHeight));
            return (side, side);
        }

        var fit = Math.Min(maxStageWidth / pixelsX, maxStageHeight / pixelsY);
        var w = Math.Clamp(pixelsX * fit, Math.Min(48.0, maxStageWidth), maxStageWidth);
        var h = Math.Clamp(pixelsY * fit, Math.Min(48.0, maxStageHeight), maxStageHeight);
        return (w, h);
    }

    public const int MediaMorphEnterDuration = 350;
    public const int MediaMorphEnterDurationLight = 240;
    public const int MediaMorphEnterControlsTailDuration = 0;
    public const int MediaMorphEnterControlsTailDurationLight = 0;
    public const float MediaMorphEnterMediaRevealEndRatio = 0.34f;
    public const float MediaMorphEnterPlayRevealRatio = 0.34f;
    public const float MediaMorphEnterPlaybackTriggerRatio = 0.32f;
    public const float MediaMorphOutlineEnterFadeRatio = 0.45f;
    public const float MediaMorphEnterHeroCrossfadeStartRatio = 0.60f;
    public const float MediaMorphEnterHeroCrossfadeEndRatio = 0.89f;
    public const float MediaMorphExitLandingRatio = 0.84f;
    public const int MediaMorphExitDuration = 310;
    public const int MediaMorphExitDurationLight = 210;
    public const float MediaMorphExitChromeFadeRatio = 0.30f;
    public const float MediaMorphExitMediaFadeEndRatio = 0.84f;
    public const float MediaMorphExitBackdropRevealStartRatio = 0.20f;
    public const float MediaMorphExitBackdropRevealEndRatio = 0.78f;
    public const float MediaMorphExitBackgroundFadeStartRatio = 0.40f;
    public const float MediaMorphBackgroundScrimOpacity = 0.18f;

    public const int DeleteHoverDuration = 220;
    public const float DeleteHoverLidAngle = 25.0f;
    public const float DeleteHoverLidLiftDip = 0.72f;
    public const int DeleteActionLidOpenDuration = 90;
    public const float DeleteActionLidAngle = 42.0f;
    public const int DeleteCardShrinkDelay = 35;
    public const int DeleteCardShrinkDuration = 230;      // 35~265ms
    public const int DeletePaperBallDelay = 75;
    public const int DeletePaperBallDuration = 235;       // 75~310ms（平滑弧线入桶）
    public const int DeleteLidCloseDelay = 240;
    public const int DeleteLidCloseDuration = 110;        // 240~350ms
    public const int DeleteListReflowDelay = 155;
    public const int DeleteListReflowDuration = 255;      // 155~410ms（与卡片收敛自然衔接，无僵持等待）
    public const int CardRemovalChoreographyDuration = 360;

    public const int ToggleSwitchDuration = 240;
    public const int CheckBoxDuration = 240;
    public const int RadioButtonDuration = 220;
    public const int SliderGrabDuration = 150;
    public const float SliderMaxScale = 1.12f;
    public const int RefreshIconDuration = 420;
    public const int ActionIconHoverDuration = 200;
    public const int ActionIconExecuteDuration = 300;
    public const int SemanticHoverInDuration = 180;
    public const int SemanticHoverOutDuration = 145;

    // === 动效内核与全局调度令牌 ===
    public const double LightDurationScale = 0.68;
    public const int WindowResizeDuration = 240;
    public const int WindowResizeMinStepPx = 2;
    public const int WindowResizeThrottleMs = 10;
    public const int TooltipExitDuration = 90;
    public const int ProgressStateTransitionDuration = 140;
    public const double ProgressMinDeltaFraction = 0.004;
    public const int ProgressThrottleMs = 55;
    public const int InfoBarOpenDuration = 220;
    public const int InfoBarCloseDuration = 170;
    public const int InfoBarOpacityDuration = 150;
    public const int ScrollBarRevealDuration = 140;
    public const int ScrollBarHideDuration = 180;
    public const int ScrollBarScrollHideDebounceMs = 650;
    public const int AutoGrowFlipDuration = 180;
    public const int InputArrivalPulseDuration = 330;
    public const int InputDeleteShowDuration = 160;
    public const int InputDeleteHideDuration = 110;
    public const int MenuItemHoverDuration = 110;
    public const int NoticeRefreshPulseDuration = 160;
    public const int MiniWindowEnterDuration = 180;
    public const int MiniStatusSwapDuration = 160;
    public const int OnboardingStaggerStepMs = 35;
    public const int OnboardingStaggerCapMs = 260;
    public const int FormatTileSelectionDuration = 160;
    public const int FormatTileBadgeExitDuration = 110;
    public const int FormatTilePressDuration = 110;
    public const int FormatModeSwitchDuration = 180;
    public const int FormatPanelFlipDuration = 180;
    public const int SizeBadgeDuration = 160;
    public const int CatalogSearchDebounceMs = 90;
    public const int DeleteIpcWaitBreathingThresholdMs = 120;
    public const int DeleteFailureShakeDuration = 160;
    public const int MultiSelectExitCheckDuration = 110;
    public const int TaskFilterSwitchDuration = 130;
    public const int TaskCompletedFadeDuration = 140;
    public const int DraftRemoveExitDuration = 120;
    public const int DraftImportStaggerStepMs = 22;
    public const int DraftImportStaggerCapMs = 260;
    public const int MediaBackdropFadeDuration = 480;
    public const int MediaControlPressDuration = 90;
    public const int MediaControlHoverInDuration = 160;
    public const int MediaControlHoverOutDuration = 185;
    public const int MediaPulseDuration = 220;
    public const int MediaSwapOutDuration = 120;
    public const int MediaSwapInDuration = 240;
    public const int MediaBubbleFollowDuration = 45;
    public const int MediaBubblePopDuration = 140;
    public const int MediaTracksRevealDuration = 160;
    public const int GalleryRotateDuration = 260;
    public const int GalleryFilmstripEnterDuration = 230;
    public const int GalleryFilmstripExitDuration = 170;
    public const int GalleryFilmstripIndicatorDuration = 180;
    public const int GalleryHudExitDuration = 140;
    public const int ImageViewerSlideDuration = 180;
    public const int SkeletonPulseDuration = 1100;
    public const int OptionMenuHighlightSlideDuration = 120;
    public const int CookieModeHeightDuration = 200;
    public const int QrOverlaySwapDuration = 140;
    public const int QrConfirmDuration = 220;
    public const int WebLoadProgressFadeDuration = 160;
    public const int ValidationShakeDuration = 180;
    public const int SettingsSearchCrossfadeDuration = 160;
    public const int SettingsHighlightPulseDuration = 1150;
    public const int NamingDragFadeDuration = 120;
    public const int NamingCandidateBorderDuration = 140;
    public const int PngIconPressBounceDuration = 140;

    /// <summary>连点 90° 旋转时估算当前剩余角并叠加新步进，防止硬重置跳角。</summary>
    public static float AccumulateInterruptibleRotationDeg(
        double elapsedMs,
        int lastDurationMs,
        float lastStartDeg,
        float stepDeg = -90f,
        MotionBezier? curve = null)
    {
        var rem = 0f;
        if (lastDurationMs > 0 && elapsedMs >= 0 && elapsedMs < lastDurationMs)
        {
            var progress = Math.Clamp(elapsedMs / lastDurationMs, 0.0, 1.0);
            var eased = EvaluateCubicBezier(curve ?? EnterCurve, progress);
            rem = (float)(lastStartDeg * (1.0 - eased));
        }
        return Math.Clamp(rem + stepDeg, -270f, 270f);
    }

    /// <summary>按动效档位缩放时长：Off 返回 0，Light 按统一倍率缩放并至少保留 1ms。</summary>
    public static int ScaleDuration(int fullMs, MotionQualityLevel level)
    {
        if (fullMs <= 0 || level == MotionQualityLevel.Off) return 0;
        return level == MotionQualityLevel.Light
            ? Math.Max(1, (int)Math.Round(fullMs * LightDurationScale))
            : fullMs;
    }

    /// <summary>高刷显示器窗口高度动画步进节流：尾帧必达终值，中间帧同时满足最小像素步进与合并间隔。</summary>
    public static bool ShouldApplyWindowResizeStep(
        int currentHeight,
        int lastHeight,
        int targetHeight,
        double elapsedSinceLastResizeMs,
        int minStepPx = WindowResizeMinStepPx,
        double throttleMs = WindowResizeThrottleMs)
    {
        if (currentHeight == lastHeight) return false;
        if (currentHeight == targetHeight) return true;
        return Math.Abs(currentHeight - lastHeight) >= Math.Max(1, minStepPx)
            && elapsedSinceLastResizeMs >= Math.Max(0.0, throttleMs);
    }

    /// <summary>在线性光空间（gamma 2.2）与预乘 Alpha 下插值 ARGB 颜色，消除主题切换中段发灰与透明黑边。</summary>
    public static (byte A, byte R, byte G, byte B) InterpolateColorLinear(
        byte a1, byte r1, byte g1, byte b1,
        byte a2, byte r2, byte g2, byte b2,
        double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        if (k <= 0.0) return (a1, r1, g1, b1);
        if (k >= 1.0) return (a2, r2, g2, b2);

        const double gamma = 2.2;
        const double invGamma = 1.0 / gamma;

        var fa1 = a1 / 255.0;
        var fa2 = a2 / 255.0;
        var fa = fa1 + (fa2 - fa1) * k;
        if (fa <= 1e-6) return (0, 0, 0, 0);

        static double LerpPreMul(byte c1, double aStart, byte c2, double aEnd, double alphaOut, double ratio)
        {
            var l1 = Math.Pow(c1 / 255.0, gamma) * aStart;
            var l2 = Math.Pow(c2 / 255.0, gamma) * aEnd;
            var unpremul = Math.Clamp((l1 + (l2 - l1) * ratio) / alphaOut, 0.0, 1.0);
            return Math.Pow(unpremul, invGamma) * 255.0;
        }

        return (
            (byte)Math.Clamp(Math.Round(fa * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round(LerpPreMul(r1, fa1, r2, fa2, fa, k)), 0, 255),
            (byte)Math.Clamp(Math.Round(LerpPreMul(g1, fa1, g2, fa2, fa, k)), 0, 255),
            (byte)Math.Clamp(Math.Round(LerpPreMul(b1, fa1, b2, fa2, fa, k)), 0, 255));
    }

    // === 第 16 节核心非线性运动曲线 ===
    public static readonly MotionBezier EnterCurve = new(0.16f, 1.0f, 0.30f, 1.0f);
    public static readonly MotionBezier TogglePreStretchCurve = new(0.14f, 0.88f, 0.28f, 1.0f);
    public static readonly MotionBezier FadeOutCurve = new(0.35f, 0.0f, 0.85f, 1.0f);
    public static readonly MotionBezier SmoothProgressCurve = new(0.20f, 0.85f, 0.35f, 1.0f);
    public static readonly MotionBezier NaturalExitCurve = new(0.40f, 0.0f, 0.60f, 1.0f);
    public static readonly MotionBezier PageExitCurve = new(0.40f, 0.0f, 0.80f, 1.0f);
    // 切页接管：入场长尾缓出，退场柔顺淡出（方案一「柔光顺流」，全程无缩放）
    public static readonly MotionBezier PageHandoverEnterCurve = new(0.16f, 1.00f, 0.30f, 1.00f);
    public static readonly MotionBezier PageHandoverExitCurve = new(0.25f, 0.10f, 0.25f, 1.00f);
    // 卡片收起：疾启缓停，配合下方卡片同帧同步上提；卡片展开：极快起动强响应
    public static readonly MotionBezier CardExpandCurve = new(0.14f, 1.00f, 0.24f, 1.00f);
    public static readonly MotionBezier CardCollapseCurve = new(0.18f, 0.94f, 0.26f, 1.00f);
    public static readonly MotionBezier MediaMorphEnterCurve = new(0.24f, 0.54f, 0.24f, 1.00f);
    public static readonly MotionBezier MediaMorphExitCurve = new(0.32f, 0.20f, 0.20f, 1.00f);
    public static readonly MotionBezier DeleteAccelerateCurve = new(0.55f, 0.00f, 0.90f, 0.45f);
    public static readonly MotionBezier MenuOpenCurve = new(0.16f, 1.0f, 0.30f, 1.0f);
    public static readonly MotionBezier MenuCloseCurve = new(0.22f, 1.0f, 0.36f, 1.0f);

    /// <summary>语义动效安全上限：保留 L4/L5 完整时长（如 430ms 入场、470ms 总过渡、610ms 删卡编排），仅拦截明显异常超长动画</summary>
    public static int SemanticBounded(int milliseconds) => Math.Clamp(milliseconds, 40, 1200);

    /// <summary>将持久化配置文本解析为动效等级枚举，未知值安全回退至 Full</summary>
    public static MotionQualityLevel NormalizeQualityLevel(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "light" or "lite" => MotionQualityLevel.Light,
        "off" or "none" or "disabled" => MotionQualityLevel.Off,
        _ => MotionQualityLevel.Full
    };

    /// <summary>将动效等级枚举序列化为稳定配置字符串</summary>
    public static string SerializeQualityLevel(MotionQualityLevel level) => level switch
    {
        MotionQualityLevel.Light => "light",
        MotionQualityLevel.Off => "off",
        _ => "full"
    };

    /// <summary>
    /// 使用二分/牛顿混合求根在 CPU 侧精确求值三次贝塞尔进度，支持 Y 轴轻微过冲（如 Android MenuOpenCurve y1=1.25）。
    /// 供动态裁剪动画、端点物理几何插值与核心单元测试统一使用。
    /// </summary>
    public static double EvaluateCubicBezier(MotionBezier curve, double progress)
    {
        if (progress <= 0.0) return 0.0;
        if (progress >= 1.0) return 1.0;

        static double Sample(double a1, double a2, double u) =>
            ((1.0 - 3.0 * a2 + 3.0 * a1) * u + (3.0 * a2 - 6.0 * a1)) * u * u + 3.0 * a1 * u;

        static double Slope(double a1, double a2, double u) =>
            3.0 * (1.0 - 3.0 * a2 + 3.0 * a1) * u * u + 2.0 * (3.0 * a2 - 6.0 * a1) * u + 3.0 * a1;

        var u = progress;
        for (var i = 0; i < 6; i++)
        {
            var err = Sample(curve.X1, curve.X2, u) - progress;
            var d = Slope(curve.X1, curve.X2, u);
            if (Math.Abs(err) < 1e-6) return Sample(curve.Y1, curve.Y2, u);
            if (Math.Abs(d) < 1e-6) break;
            u = Math.Clamp(u - err / d, 0.0, 1.0);
        }

        double lo = 0.0, hi = 1.0;
        u = progress;
        for (var i = 0; i < 16; i++)
        {
            var x = Sample(curve.X1, curve.X2, u);
            if (Math.Abs(x - progress) < 1e-6) break;
            if (x < progress) lo = u; else hi = u;
            u = 0.5 * (lo + hi);
        }
        return Sample(curve.Y1, curve.Y2, u);
    }
}
