using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 阶段二标杆二：独立矢量结构垃圾桶图标（第 11 节）。
/// 包含完全分离的【桶身】、【桶盖 + 提手】结构层：
/// - 静态外观保持克制干净，与侧边栏约 1.05px 细线图标规范严格统一
/// - 悬停时桶盖沿左侧支点向右上方斜开约 25° 并轻抬，持续悬停稳态保持，桶身静止不摇晃
/// - 点击删除后从当前实际视觉状态无跳变接续展开至约 40°
/// - 取消、失败或离开时沿非线性曲线自然合盖复位
/// </summary>
public sealed class SemanticTrashIcon : SemanticIconBase
{
    private readonly Canvas _lidContainer;
    private Visual? _lidVisual;
    private bool _lockedOpenForChoreography;

    public SemanticTrashIcon()
    {
        // 1. 桶身结构（始终锚定静止，绝不随桶盖晃动或整图标倾斜）
        var bodyFig = new PathFigure { StartPoint = new Point(3.6, 5.4), IsClosed = false, IsFilled = false };
        bodyFig.Segments.Add(new LineSegment { Point = new Point(4.45, 13.05) });
        bodyFig.Segments.Add(new ArcSegment
        {
            Point = new Point(5.6, 14.15),
            Size = new Size(1.15, 1.15),
            SweepDirection = SweepDirection.Counterclockwise
        });
        bodyFig.Segments.Add(new LineSegment { Point = new Point(10.4, 14.15) });
        bodyFig.Segments.Add(new ArcSegment
        {
            Point = new Point(11.55, 13.05),
            Size = new Size(1.15, 1.15),
            SweepDirection = SweepDirection.Counterclockwise
        });
        bodyFig.Segments.Add(new LineSegment { Point = new Point(12.4, 5.4) });

        var bodyPath = CreateStrokePath(MakeGeometry(
            bodyFig,
            MakeLine(6.45, 7.25, 6.7, 12.0),
            MakeLine(9.55, 7.25, 9.3, 12.0)));
        IconCanvas.Children.Add(bodyPath);

        // 2. 桶盖 + 提手组合层（同属 16x16 画布坐标系，转轴精准锁在左盖缘 (2.4, 4.9)）
        _lidContainer = new Canvas
        {
            Width = 16,
            Height = 16,
            IsHitTestVisible = false
        };

        var handleFig = new PathFigure { StartPoint = new Point(6.0, 4.85), IsClosed = false, IsFilled = false };
        handleFig.Segments.Add(new LineSegment { Point = new Point(6.0, 3.3) });
        handleFig.Segments.Add(new ArcSegment
        {
            Point = new Point(6.95, 2.35),
            Size = new Size(0.95, 0.95),
            SweepDirection = SweepDirection.Clockwise
        });
        handleFig.Segments.Add(new LineSegment { Point = new Point(9.05, 2.35) });
        handleFig.Segments.Add(new ArcSegment
        {
            Point = new Point(10.0, 3.3),
            Size = new Size(0.95, 0.95),
            SweepDirection = SweepDirection.Clockwise
        });
        handleFig.Segments.Add(new LineSegment { Point = new Point(10.0, 4.85) });

        var lidPath = CreateStrokePath(MakeGeometry(
            MakeLine(2.4, 4.85, 13.6, 4.85),
            handleFig));
        _lidContainer.Children.Add(lidPath);
        IconCanvas.Children.Add(_lidContainer);

        ElementCompositionPreview.SetIsTranslationEnabled(_lidContainer, true);
        _lidVisual = ElementCompositionPreview.GetElementVisual(_lidContainer);
        _lidVisual.CenterPoint = new Vector3(2.4f, 4.85f, 0f);
    }

    protected override void OnIconLoaded()
    {
        EnsureLidVisual();
        if (_lidVisual is not null && !Motion.Enabled)
        {
            ApplyLidStatic(0f, Vector3.Zero);
        }
    }

    private Visual EnsureLidVisual()
    {
        if (_lidVisual is null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(_lidContainer, true);
            _lidVisual = ElementCompositionPreview.GetElementVisual(_lidContainer);
        }
        _lidVisual.CenterPoint = new Vector3(2.4f, 4.85f, 0f);
        return _lidVisual;
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (_lockedOpenForChoreography) return;
        if (hovered)
        {
            AnimateLid(
                targetAngleDeg: -MotionProfile.DeleteHoverLidAngle,
                targetOffset: new Vector3(0.32f, -MotionProfile.DeleteHoverLidLiftDip, 0f),
                durationMs: MotionProfile.DeleteHoverDuration,
                curve: MotionProfile.EnterCurve,
                phase: SemanticMotionPhase.Anticipation);
        }
        else
        {
            AnimateLid(
                targetAngleDeg: 0f,
                targetOffset: Vector3.Zero,
                durationMs: MotionProfile.NavigationHoverExitDuration,
                curve: MotionProfile.NaturalExitCurve,
                phase: SemanticMotionPhase.Settlement);
        }
    }

    protected override void OnHostPressed()
    {
        if (_lockedOpenForChoreography) return;
        // 即使未等待悬停结束也可即时由当前进度进一步张开至 40°
        AnimateLid(
            targetAngleDeg: -MotionProfile.DeleteActionLidAngle,
            targetOffset: new Vector3(0.48f, -1.05f, 0f),
            durationMs: MotionProfile.DeleteActionLidOpenDuration,
            curve: MotionProfile.EnterCurve,
            phase: SemanticMotionPhase.Action);
    }

    protected override void OnHostReleased()
    {
        if (_lockedOpenForChoreography) return;
        // 弹窗或释放后的恢复交给具体动作决定；若未进入删除锁定期且鼠标已移出则合盖
        if (IsHostHovered)
        {
            AnimateLid(
                targetAngleDeg: -MotionProfile.DeleteHoverLidAngle,
                targetOffset: new Vector3(0.32f, -MotionProfile.DeleteHoverLidLiftDip, 0f),
                durationMs: MotionProfile.DeleteHoverDuration,
                curve: MotionProfile.EnterCurve,
                phase: SemanticMotionPhase.Anticipation);
        }
        else
        {
            CloseLid();
        }
    }

    /// <summary>外部编排层接管：直接置入 40° 张开或自 40° 自然合拢</summary>
    public void SetImmediateOpenForProxy(float angleDeg, Vector3 offset)
    {
        _lockedOpenForChoreography = true;
        EnsureLidVisual();
        ApplyLidStatic(-MathF.Abs(angleDeg), offset);
    }

    public void OpenWideForDelete()
    {
        _lockedOpenForChoreography = true;
        AnimateLid(
            targetAngleDeg: -MotionProfile.DeleteActionLidAngle,
            targetOffset: new Vector3(0.48f, -1.05f, 0f),
            durationMs: MotionProfile.DeleteActionLidOpenDuration,
            curve: MotionProfile.EnterCurve,
            phase: SemanticMotionPhase.Action);
    }

    public void ResetToResting(bool animate = true)
    {
        if (animate)
        {
            CloseLid();
            return;
        }
        _lockedOpenForChoreography = false;
        EnsureLidVisual();
        ApplyLidStatic(0f, Vector3.Zero);
    }

    public void CloseLid(int durationMs = MotionProfile.DeleteLidCloseDuration, int delayMs = 0)
    {
        _lockedOpenForChoreography = false;
        AnimateLid(
            targetAngleDeg: 0f,
            targetOffset: Vector3.Zero,
            durationMs: durationMs,
            curve: MotionProfile.MenuCloseCurve,
            phase: SemanticMotionPhase.Settlement,
            delayMs: delayMs);
    }

    private void AnimateLid(
        float targetAngleDeg,
        Vector3 targetOffset,
        int durationMs,
        MotionBezier curve,
        SemanticMotionPhase phase,
        int delayMs = 0)
    {
        var v = EnsureLidVisual();
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !IsLoaded)
        {
            ApplyLidStatic(targetAngleDeg, targetOffset);
            return;
        }

        var effAngle = Motion.QualityLevel == MotionQualityLevel.Light ? targetAngleDeg * 0.8f : targetAngleDeg;
        var effOffset = Motion.QualityLevel == MotionQualityLevel.Light ? targetOffset * 0.7f : targetOffset;

        var gen = Controller.AdvanceGeneration(phase, durationMs + delayMs);
        CompositionVectorHelper.AnimateScalar(v, "RotationAngleInDegrees", effAngle, durationMs, curve, delayMs);
        CompositionVectorHelper.AnimateVector3(v, "Translation", effOffset, durationMs, curve, delayMs);
        ScheduleSettlementMark(gen, durationMs + delayMs);
    }

    private void ApplyLidStatic(float angleDeg, Vector3 offset)
    {
        if (_lidVisual is null) return;
        try
        {
            _lidVisual.StopAnimation("RotationAngleInDegrees");
            _lidVisual.StopAnimation("Translation");
            _lidVisual.RotationAngleInDegrees = angleDeg;
            _lidVisual.Properties.InsertVector3("Translation", offset);
        }
        catch { }
    }

    protected override void OnSettleImmediate()
    {
        _lockedOpenForChoreography = false;
        ApplyLidStatic(0f, Vector3.Zero);
    }

#if PERFORMANCE_PROBE
    internal void ProbeSetHover(bool hovered) => OnHostHoverChanged(hovered);
#endif

    /// <summary>创建简洁、低饱和、与图标线宽一致的临时矢量纸团元素（16×16 对齐）</summary>
    public static FrameworkElement CreateVectorPaperBall(Brush strokeBrush, Brush fillBrush)
    {
        var canvas = new Canvas
        {
            Width = 18,
            Height = 18,
            IsHitTestVisible = false
        };

        // 柔和多边形微折皱纸团轮廓（极简克制，绝无卡通反光或夸张特效）
        var outer = new PathFigure { StartPoint = new Point(5.2, 4.3), IsClosed = true, IsFilled = true };
        outer.Segments.Add(new LineSegment { Point = new Point(9.4, 2.8) });
        outer.Segments.Add(new LineSegment { Point = new Point(13.6, 5.1) });
        outer.Segments.Add(new LineSegment { Point = new Point(14.5, 9.8) });
        outer.Segments.Add(new LineSegment { Point = new Point(11.4, 14.0) });
        outer.Segments.Add(new LineSegment { Point = new Point(6.1, 14.3) });
        outer.Segments.Add(new LineSegment { Point = new Point(3.1, 10.6) });
        outer.Segments.Add(new LineSegment { Point = new Point(3.8, 6.4) });

        var fold1 = new PathFigure { StartPoint = new Point(5.4, 7.6), IsClosed = false, IsFilled = false };
        fold1.Segments.Add(new LineSegment { Point = new Point(8.8, 9.2) });
        fold1.Segments.Add(new LineSegment { Point = new Point(12.2, 7.4) });

        var fold2 = new PathFigure { StartPoint = new Point(8.8, 9.2), IsClosed = false, IsFilled = false };
        fold2.Segments.Add(new LineSegment { Point = new Point(7.6, 12.6) });

        var ballShape = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = MakeGeometry(outer),
            Fill = fillBrush,
            Stroke = strokeBrush,
            StrokeThickness = 1.05,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };

        var creaseShape = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = MakeGeometry(fold1, fold2),
            Stroke = strokeBrush,
            StrokeThickness = 0.90,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };

        canvas.Children.Add(ballShape);
        canvas.Children.Add(creaseShape);
        return canvas;
    }
}
