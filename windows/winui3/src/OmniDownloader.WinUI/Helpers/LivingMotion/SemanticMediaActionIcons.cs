using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 下载箭头与托盘图标（第 12.4 节）：
public sealed class SemanticDownloadIcon : SemanticIconBase
{
    private readonly Visual _arrowVisual;
    private readonly Visual _trayVisual;

    public SemanticDownloadIcon()
    {
        var arrow = CreateStrokePath(MakeGeometry(
            MakeLine(8.0, 2.3, 8.0, 10.2),
            MakePolyline(false, false, (4.7, 7.0), (8.0, 10.4), (11.3, 7.0))), strokeThickness: 1.5);

        var tray = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (2.5, 10.7), (2.5, 12.8), (3.3, 13.6), (12.7, 13.6), (13.5, 12.8), (13.5, 10.7))), strokeThickness: 1.5);

        IconCanvas.Children.Add(tray);
        IconCanvas.Children.Add(arrow);

        _arrowVisual = PrepareMotionVisual(arrow, 8.0, 6.8);
        _trayVisual = PrepareMotionVisual(tray, 8.0, 12.5);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        if (hovered)
        {
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 200);
            AnimateVisualTranslation(_arrowVisual, new Vector3(0f, 0.90f, 0f), 190, MotionProfile.EnterCurve);
            AnimateVisualScale(_trayVisual, new Vector3(1.05f, 1.0f, 1f), 200, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, 180);
            AnimateVisualTranslation(_arrowVisual, Vector3.Zero, 170, MotionProfile.NaturalExitCurve);
            AnimateVisualScale(_trayVisual, Vector3.One, 180, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, 180);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 310);
        AnimateVisualTranslation(_arrowVisual, new Vector3(0f, 2.05f, 0f), 130, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_arrowVisual, new Vector3(0f, IsHostHovered ? 0.90f : 0f, 0f), 180, MotionProfile.NaturalExitCurve, delayMs: 130);
        AnimateVisualTranslation(_trayVisual, new Vector3(0f, 0.55f, 0f), 120, MotionProfile.EnterCurve, delayMs: 60);
        AnimateVisualTranslation(_trayVisual, Vector3.Zero, 150, MotionProfile.NaturalExitCurve, delayMs: 180);
        ScheduleSettlementMark(gen, 330);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_arrowVisual);
        ResetMotionVisual(_trayVisual);
    }
}

/// <summary>
/// 播放 / 暂停连续轮廓重组图标（第 12.5 节）：
public sealed class SemanticPlayPauseIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(SemanticPlayPauseIcon),
        new PropertyMetadata(false, OnIsPlayingChanged));

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    private readonly Visual _leftBarVisual;
    private readonly Visual _upperLegVisual;
    private readonly Visual _lowerLegVisual;

    public SemanticPlayPauseIcon()
    {
        var leftBar = CreateStrokePath(MakeGeometry(MakeLine(0.0, -4.9, 0.0, 4.9)));
        var upperLeg = CreateStrokePath(MakeGeometry(MakeLine(0.0, -4.72, 0.0, 4.72)));
        var lowerLeg = CreateStrokePath(MakeGeometry(MakeLine(0.0, -4.72, 0.0, 4.72)));

        IconCanvas.Children.Add(leftBar);
        IconCanvas.Children.Add(upperLeg);
        IconCanvas.Children.Add(lowerLeg);

        _leftBarVisual = PrepareMotionVisual(leftBar, 0.0, 0.0);
        _upperLegVisual = PrepareMotionVisual(upperLeg, 0.0, 0.0);
        _lowerLegVisual = PrepareMotionVisual(lowerLeg, 0.0, 0.0);

        ApplyStateImmediate();
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticPlayPauseIcon self)
        {
            self.ApplyState(animated: true);
        }
    }

    private void ApplyStateImmediate() => ApplyTargetValues(hovered: false, animated: false);

    private void ApplyState(bool animated) => ApplyTargetValues(hovered: IsHostHovered, animated: animated);

    private void ApplyTargetValues(bool hovered, bool animated)
    {
        var playing = IsPlaying;
        Vector3 leftPos, upperPos, lowerPos, legScale;
        float upperRot, lowerRot;

        if (!playing)
        {
            var hoverPush = hovered ? 0.55f : 0f;
            var tipScale = hovered ? 1.03f : 1.0f;
            leftPos = new Vector3(4.55f + hoverPush * 0.35f, 8.0f, 0f);
            upperPos = new Vector3(8.55f + hoverPush, 5.5f, 0f);
            lowerPos = new Vector3(8.55f + hoverPush, 10.5f, 0f);
            upperRot = -58f;
            lowerRot = 58f;
            legScale = new Vector3(1.0f, tipScale, 1.0f);
        }
        else
        {
            var spread = hovered ? 0.42f : 0f;
            leftPos = new Vector3(5.2f - spread, 8.0f, 0f);
            upperPos = new Vector3(10.8f + spread, 5.5f, 0f);
            lowerPos = new Vector3(10.8f + spread, 10.5f, 0f);
            upperRot = 0f;
            lowerRot = 0f;
            legScale = new Vector3(1.0f, 0.525f, 1.0f);
        }

        if (!animated || !ShouldAnimateSemantic)
        {
            _leftBarVisual.StopAnimation("Translation");
            _upperLegVisual.StopAnimation("Translation");
            _lowerLegVisual.StopAnimation("Translation");
            _upperLegVisual.StopAnimation("RotationAngleInDegrees");
            _lowerLegVisual.StopAnimation("RotationAngleInDegrees");
            _upperLegVisual.StopAnimation("Scale");
            _lowerLegVisual.StopAnimation("Scale");
            _leftBarVisual.Properties.InsertVector3("Translation", leftPos);
            _upperLegVisual.Properties.InsertVector3("Translation", upperPos);
            _lowerLegVisual.Properties.InsertVector3("Translation", lowerPos);
            _upperLegVisual.RotationAngleInDegrees = upperRot;
            _lowerLegVisual.RotationAngleInDegrees = lowerRot;
            _upperLegVisual.Scale = legScale;
            _lowerLegVisual.Scale = legScale;
            return;
        }

        const int duration = 260;
        var curve = MotionProfile.EnterCurve;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, duration);
        AnimateVisualTranslation(_leftBarVisual, leftPos, duration, curve);
        AnimateVisualTranslation(_upperLegVisual, upperPos, duration, curve);
        AnimateVisualTranslation(_lowerLegVisual, lowerPos, duration, curve);
        AnimateVisualRotation(_upperLegVisual, upperRot, duration, curve);
        AnimateVisualRotation(_lowerLegVisual, lowerRot, duration, curve);
        AnimateVisualScale(_upperLegVisual, legScale, duration, curve);
        AnimateVisualScale(_lowerLegVisual, legScale, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            ApplyTargetValues(false, false);
            return;
        }
        ApplyTargetValues(hovered, animated: true);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 160);
        AnimateVisualScale(_leftBarVisual, new Vector3(1f, 0.94f, 1f), 90, MotionProfile.EnterCurve);
        AnimateVisualScale(_leftBarVisual, Vector3.One, 110, MotionProfile.NaturalExitCurve, delayMs: 90);
        ScheduleSettlementMark(gen, 200);
    }

    protected override void OnSettleImmediate() => ApplyTargetValues(false, false);

#if PERFORMANCE_PROBE
    internal void ProbeSetHover(bool hovered) => OnHostHoverChanged(hovered);
    internal void ProbeTogglePlaying() => IsPlaying = !IsPlaying;
#endif
}

/// <summary>
/// 环形刷新图标（第 12.6 节）：
public sealed class SemanticRefreshIcon : SemanticIconBase
{
    private readonly Visual _rotorVisual;
    private readonly Visual _upperArcVisual;
    private readonly Visual _lowerArcVisual;
    private float _logicalDegrees;

    public SemanticRefreshIcon()
    {
        var rotor = new Canvas { Width = 16, Height = 16 };
        var upperArc = CreateStrokePath(MakeGeometry(
            MakeArcFigure(3.2, 6.4, 12.8, 6.4, 5.1, 5.1, Microsoft.UI.Xaml.Media.SweepDirection.Clockwise),
            MakePolyline(false, false, (10.5, 6.5), (12.9, 6.6), (13.1, 4.2))), strokeThickness: 1.5);

        var lowerArc = CreateStrokePath(MakeGeometry(
            MakeArcFigure(12.8, 9.6, 3.2, 9.6, 5.1, 5.1, Microsoft.UI.Xaml.Media.SweepDirection.Clockwise),
            MakePolyline(false, false, (5.5, 9.5), (3.1, 9.4), (2.9, 11.8))), strokeThickness: 1.5);

        rotor.Children.Add(upperArc);
        rotor.Children.Add(lowerArc);
        IconCanvas.Children.Add(rotor);

        _rotorVisual = PrepareMotionVisual(rotor, 8.0, 8.0);
        _upperArcVisual = PrepareMotionVisual(upperArc, 8.0, 5.5);
        _lowerArcVisual = PrepareMotionVisual(lowerArc, 8.0, 10.5);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        if (hovered)
        {
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 210);
            _logicalDegrees = 38f;
            AnimateVisualRotation(_rotorVisual, _logicalDegrees, 210, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_upperArcVisual, new Vector3(0f, -0.35f, 0f), 190, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_lowerArcVisual, new Vector3(0f, 0.35f, 0f), 190, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, 200);
            _logicalDegrees = 0f;
            AnimateVisualRotation(_rotorVisual, 0f, 190, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_upperArcVisual, Vector3.Zero, 180, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_lowerArcVisual, Vector3.Zero, 180, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, 200);
        }
    }

    protected override void OnHostPressed() => TriggerRefreshTurn();

    /// <summary>由外部非 Button 封面容器联动悬停预览状态。</summary>
    public void SetExternalHover(bool hovered) => SetExternalPointerHover(hovered);

    /// <summary>从当前角度顺滑完成一次 420ms 完整加速减速旋转并收束回稳定态。</summary>
    public void TriggerRefreshTurn()
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        var dur = MotionProfile.RefreshIconDuration;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, dur);
        var restTarget = IsHostHovered ? 38f : 0f;
        _logicalDegrees = restTarget + 360f;
        AnimateVisualRotation(_rotorVisual, _logicalDegrees, dur, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_upperArcVisual, new Vector3(0f, -0.45f, 0f), 140, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_lowerArcVisual, new Vector3(0f, 0.45f, 0f), 140, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_upperArcVisual, Vector3.Zero, 220, MotionProfile.NaturalExitCurve, delayMs: 140);
        AnimateVisualTranslation(_lowerArcVisual, Vector3.Zero, 220, MotionProfile.NaturalExitCurve, delayMs: 140);
        ScheduleSettlementMark(gen, dur + 20);
    }

    protected override void OnSettleImmediate()
    {
        _logicalDegrees = 0f;
        ResetMotionVisual(_rotorVisual);
        ResetMotionVisual(_upperArcVisual);
        ResetMotionVisual(_lowerArcVisual);
    }

#if PERFORMANCE_PROBE
    internal void ProbeSetHover(bool hovered) => OnHostHoverChanged(hovered);
    internal void ProbeTriggerAction() => TriggerRefreshTurn();
#endif
}

/// <summary>
/// 放大镜解析图标（第 12.10 节）：
public sealed class SemanticAnalyzeIcon : SemanticIconBase
{
    private readonly Visual _lensVisual;
    private readonly Visual _glintVisual;
    private readonly Visual _handleVisual;

    public SemanticAnalyzeIcon()
    {
        var lens = CreateStrokePath(MakeGeometry(
            MakeArcFigure(2.5, 6.9, 11.3, 6.9, 4.4, 4.4),
            MakeArcFigure(11.3, 6.9, 2.5, 6.9, 4.4, 4.4)));

        var glint = CreateStrokePath(MakeGeometry(
            MakeArcFigure(4.5, 6.0, 7.6, 4.3, 2.5, 2.5)), strokeThickness: 1.15);

        var handle = CreateStrokePath(MakeGeometry(MakeLine(10.1, 10.1, 13.7, 13.7)));

        IconCanvas.Children.Add(handle);
        IconCanvas.Children.Add(lens);
        IconCanvas.Children.Add(glint);

        _lensVisual = PrepareMotionVisual(lens, 6.9, 6.9);
        _glintVisual = PrepareMotionVisual(glint, 6.9, 6.9);
        _glintVisual.Opacity = 0.28f;
        _handleVisual = PrepareMotionVisual(handle, 11.9, 11.9);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        if (hovered)
        {
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 200);
            AnimateVisualScale(_lensVisual, new Vector3(1.07f, 1.07f, 1f), 200, MotionProfile.EnterCurve);
            AnimateVisualOpacity(_glintVisual, 0.85f, 180, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_handleVisual, new Vector3(0.32f, 0.32f, 0f), 190, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, 180);
            AnimateVisualScale(_lensVisual, Vector3.One, 180, MotionProfile.NaturalExitCurve);
            AnimateVisualOpacity(_glintVisual, 0.28f, 170, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_handleVisual, Vector3.Zero, 170, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, 180);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 260);
        AnimateVisualTranslation(_lensVisual, new Vector3(-0.65f, -0.45f, 0f), 100, MotionProfile.EnterCurve);
        AnimateVisualTranslation(_lensVisual, new Vector3(0.55f, 0.15f, 0f), 85, MotionProfile.EnterCurve, delayMs: 100);
        AnimateVisualTranslation(_lensVisual, Vector3.Zero, 95, MotionProfile.NaturalExitCurve, delayMs: 185);
        ScheduleSettlementMark(gen, 280);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_lensVisual);
        ResetMotionVisual(_glintVisual, opacity: 0.28f);
        ResetMotionVisual(_handleVisual);
    }
}
