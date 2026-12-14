using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 音轨与字幕开关图标（[CC] 轮廓框，用于极简无界视频播放器快捷切换音轨/字幕）。
/// </summary>
public sealed class SemanticTracksIcon : SemanticIconBase
{
    private readonly Visual _frameVisual;

    public SemanticTracksIcon()
    {
        var frame = CreateStrokePath(MakeRoundedRectGeometry(1.7, 3.3, 12.6, 9.4, 2.0));
        var leftC = CreateStrokePath(MakeGeometry(
            MakeArcFigure(7.05, 6.25, 7.05, 9.75, 2.1, 1.85, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise)), strokeThickness: 0.95);
        var rightC = CreateStrokePath(MakeGeometry(
            MakeArcFigure(11.65, 6.25, 11.65, 9.75, 2.1, 1.85, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise)), strokeThickness: 0.95);

        IconCanvas.Children.Add(frame);
        IconCanvas.Children.Add(leftC);
        IconCanvas.Children.Add(rightC);
        _frameVisual = PrepareMotionVisual(frame, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualScale(_frameVisual, hovered ? new Vector3(1.06f, 1.06f, 1f) : Vector3.One, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_frameVisual);
}

/// <summary>
/// 播放队列列表图标（3 行条状清单，用于极简无界音频播放器左下角队列入口）。
/// </summary>
public sealed class SemanticQueueListIcon : SemanticIconBase
{
    private readonly Visual _rowsVisual;

    public SemanticQueueListIcon()
    {
        var host = new Canvas { Width = 16, Height = 16 };
        foreach (var y in new[] { 4.3, 8.0, 11.7 })
        {
            host.Children.Add(CreateStrokePath(MakeGeometry(
                MakeLine(2.6, y, 3.05, y),
                MakeLine(5.4, y, 13.4, y))));
        }

        IconCanvas.Children.Add(host);
        _rowsVisual = PrepareMotionVisual(host, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualTranslation(_rowsVisual, hovered ? new Vector3(0.55f, 0f, 0f) : Vector3.Zero, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_rowsVisual);
}

/// <summary>
/// 单图画框视图图标（用于图集查看器左上角「单图 | 网格」分段切换）。
/// </summary>
public sealed class SemanticSingleViewIcon : SemanticIconBase
{
    private readonly Visual _innerVisual;

    public SemanticSingleViewIcon()
    {
        var outer = CreateStrokePath(MakeRoundedRectGeometry(2.2, 2.8, 11.6, 10.4, 1.8));
        var inner = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (4.1, 10.8), (6.7, 7.8), (8.9, 9.8), (10.5, 8.3), (12.0, 10.5))), strokeThickness: 0.95);

        IconCanvas.Children.Add(outer);
        IconCanvas.Children.Add(inner);
        _innerVisual = PrepareMotionVisual(inner, 8.0, 9.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualTranslation(_innerVisual, hovered ? new Vector3(0f, -0.4f, 0f) : Vector3.Zero, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_innerVisual);
}

/// <summary>
/// 四格网格视图图标（用于图集查看器「单图 | 网格」切换图集总览）。
/// </summary>
public sealed class SemanticGridViewIcon : SemanticIconBase
{
    private readonly Visual _gridVisual;

    public SemanticGridViewIcon()
    {
        var host = new Canvas { Width = 16, Height = 16 };
        host.Children.Add(CreateStrokePath(MakeRoundedRectGeometry(2.3, 2.3, 4.7, 4.7, 1.1), strokeThickness: 0.98));
        host.Children.Add(CreateStrokePath(MakeRoundedRectGeometry(9.0, 2.3, 4.7, 4.7, 1.1), strokeThickness: 0.98));
        host.Children.Add(CreateStrokePath(MakeRoundedRectGeometry(2.3, 9.0, 4.7, 4.7, 1.1), strokeThickness: 0.98));
        host.Children.Add(CreateStrokePath(MakeRoundedRectGeometry(9.0, 9.0, 4.7, 4.7, 1.1), strokeThickness: 0.98));

        IconCanvas.Children.Add(host);
        _gridVisual = PrepareMotionVisual(host, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualScale(_gridVisual, hovered ? new Vector3(1.06f, 1.06f, 1f) : Vector3.One, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_gridVisual);
}

/// <summary>
/// 顺时针旋转 90 度图标：悬停轻摆、点击顺滑完成 90 度旋转回弹。
/// </summary>
public sealed class SemanticRotateRightIcon : SemanticIconBase
{
    private readonly Visual _rotorVisual;
    private float _angle;

    public SemanticRotateRightIcon()
    {
        var host = new Canvas { Width = 16, Height = 16 };
        var arc = CreateStrokePath(MakeGeometry(
            MakeArcFigure(11.79, 11.41, 12.02, 4.86, 5.1, 5.1, Microsoft.UI.Xaml.Media.SweepDirection.Clockwise, isLargeArc: true),
            MakePolyline(false, false, (9.55, 5.05), (12.02, 4.86), (12.15, 2.4))));

        host.Children.Add(arc);
        IconCanvas.Children.Add(host);
        _rotorVisual = PrepareMotionVisual(host, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        _angle = hovered ? 18f : 0f;
        AnimateVisualRotation(_rotorVisual, _angle, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 260);
        _angle += 90f;
        AnimateVisualRotation(_rotorVisual, _angle, 240, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 260);
    }

    protected override void OnSettleImmediate()
    {
        _angle = 0f;
        ResetMotionVisual(_rotorVisual);
    }
}

/// <summary>
/// 水平镜像翻转图标：中轴线两侧对称三角，点击呈水平轻压反射。
/// </summary>
public sealed class SemanticFlipHorizontalIcon : SemanticIconBase
{
    private readonly Visual _wingsVisual;

    public SemanticFlipHorizontalIcon()
    {
        var axis = CreateStrokePath(MakeGeometry(
            MakeLine(8.0, 2.3, 8.0, 4.5),
            MakeLine(8.0, 6.8, 8.0, 9.2),
            MakeLine(8.0, 11.5, 8.0, 13.7)), strokeThickness: 0.95);

        var wings = new Canvas { Width = 16, Height = 16 };
        wings.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (5.6, 4.2), (2.1, 8.0), (5.6, 11.8)))));
        wings.Children.Add(CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (10.4, 4.2), (13.9, 8.0), (10.4, 11.8)))));

        IconCanvas.Children.Add(axis);
        IconCanvas.Children.Add(wings);
        _wingsVisual = PrepareMotionVisual(wings, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualScale(_wingsVisual, hovered ? new Vector3(1.07f, 1.0f, 1f) : Vector3.One, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_wingsVisual);
}

/// <summary>
/// 棋盘格画布背景切换图标：外框与交错实心小方格组合。
/// </summary>
public sealed class SemanticCheckerboardIcon : SemanticIconBase
{
    private readonly Visual _tilesVisual;

    public SemanticCheckerboardIcon()
    {
        var frame = CreateStrokePath(MakeRoundedRectGeometry(2.3, 2.3, 11.4, 11.4, 1.7));
        var tiles = new Canvas { Width = 16, Height = 16 };
        tiles.Children.Add(CreateStrokePath(MakeGeometry(
            MakeLine(6.2, 2.7, 6.2, 13.3),
            MakeLine(9.8, 2.7, 9.8, 13.3),
            MakeLine(2.7, 6.2, 13.3, 6.2),
            MakeLine(2.7, 9.8, 13.3, 9.8)), strokeThickness: 0.78));
        foreach (var (x, y, w, h) in new[] { (6.2, 2.7, 3.6, 3.5), (2.7, 6.2, 3.5, 3.6), (9.8, 6.2, 3.5, 3.6), (6.2, 9.8, 3.6, 3.5) })
        {
            var cell = CreateFillPath(MakeRoundedRectGeometry(x, y, w, h, 0.1));
            cell.Opacity = 0.28;
            tiles.Children.Add(cell);
        }

        IconCanvas.Children.Add(tiles);
        IconCanvas.Children.Add(frame);
        _tilesVisual = PrepareMotionVisual(tiles, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualOpacity(_tilesVisual, hovered ? 0.8f : 1f, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_tilesVisual);
}

/// <summary>
/// 协同边栏折叠/展开图标：矩形容器配右侧分隔线。
/// </summary>
public sealed class SemanticSidebarIcon : SemanticIconBase
{
    private readonly Visual _dividerVisual;

    public SemanticSidebarIcon()
    {
        var frame = CreateStrokePath(MakeRoundedRectGeometry(2.0, 3.0, 12.0, 10.0, 1.7));
        var divider = CreateStrokePath(MakeGeometry(
            MakeLine(10.1, 3.1, 10.1, 12.9),
            MakeLine(11.2, 6.0, 12.5, 6.0),
            MakeLine(11.2, 8.2, 12.5, 8.2)), strokeThickness: 0.95);

        IconCanvas.Children.Add(frame);
        IconCanvas.Children.Add(divider);
        _dividerVisual = PrepareMotionVisual(divider, 10.5, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualTranslation(_dividerVisual, hovered ? new Vector3(-0.45f, 0f, 0f) : Vector3.Zero, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_dividerVisual);
}
