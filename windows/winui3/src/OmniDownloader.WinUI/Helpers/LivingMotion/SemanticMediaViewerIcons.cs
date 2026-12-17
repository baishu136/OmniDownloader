using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>音轨与字幕开关图标（[CC] 轮廓框与字母分层响应悬停/点按，用于极简无界视频播放器快捷切换音轨/字幕）。</summary>
public sealed class SemanticTracksIcon : SemanticIconBase
{
    private readonly Visual _frameVisual;
    private readonly Visual _ccVisual;

    public SemanticTracksIcon()
    {
        var frame = CreateStrokePath(MakeRoundedRectGeometry(1.7, 3.3, 12.6, 9.4, 2.0));
        var ccHost = new Canvas { Width = 16, Height = 16 };
        var leftC = CreateStrokePath(MakeGeometry(
            MakeArcFigure(7.05, 6.25, 7.05, 9.75, 2.1, 1.85, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise)), strokeThickness: 0.95);
        var rightC = CreateStrokePath(MakeGeometry(
            MakeArcFigure(11.65, 6.25, 11.65, 9.75, 2.1, 1.85, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise)), strokeThickness: 0.95);
        ccHost.Children.Add(leftC);
        ccHost.Children.Add(rightC);

        IconCanvas.Children.Add(frame);
        IconCanvas.Children.Add(ccHost);
        _frameVisual = PrepareMotionVisual(frame, 8.0, 8.0);
        _ccVisual = PrepareMotionVisual(ccHost, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualScale(_frameVisual, hovered ? new Vector3(1.06f, 1.06f, 1f) : Vector3.One, duration, curve);
        AnimateVisualTranslation(_ccVisual, hovered ? new Vector3(0f, -0.35f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 200);
        var restFrame = IsHostHovered ? new Vector3(1.06f, 1.06f, 1f) : Vector3.One;
        SemanticPulseHelper.PulseVector3(_frameVisual, "Scale", new Vector3(0.91f, 0.91f, 1f), restFrame, 190);
        SemanticPulseHelper.PulseVector3(_ccVisual, "Scale", new Vector3(1.09f, 1.09f, 1f), Vector3.One, 200);
        ScheduleSettlementMark(gen, 200);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_frameVisual);
        ResetMotionVisual(_ccVisual);
    }
}

/// <summary>播放队列列表图标（三行条状清单错峰波浪悬停/点按动效，用于极简无界音频播放器左下角队列入口）。</summary>
public sealed class SemanticQueueListIcon : SemanticIconBase
{
    private readonly Visual[] _rowVisuals = new Visual[3];

    public SemanticQueueListIcon()
    {
        var ys = new[] { 4.3, 8.0, 11.7 };
        for (int i = 0; i < ys.Length; i++)
        {
            var y = ys[i];
            var line = CreateStrokePath(MakeGeometry(
                MakeLine(2.6, y, 3.05, y),
                MakeLine(5.4, y, 13.4, y)));
            IconCanvas.Children.Add(line);
            _rowVisuals[i] = PrepareMotionVisual(line, 8.0, y);
        }
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        var offsets = new[] { 0.45f, 0.75f, 1.05f };
        for (int i = 0; i < _rowVisuals.Length; i++)
        {
            var rowMs = hovered ? 155 + i * 20 : 125 + i * 15;
            AnimateVisualTranslation(_rowVisuals[i], hovered ? new Vector3(offsets[i], 0f, 0f) : Vector3.Zero,
                rowMs, curve);
        }
        ScheduleSettlementMark(gen, hovered ? 195 : 155);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 230);
        var durations = new[] { 170, 200, 230 };
        var scales = new[] { 0.90f, 0.92f, 0.94f };
        for (int i = 0; i < _rowVisuals.Length; i++)
        {
            SemanticPulseHelper.PulseVector3(_rowVisuals[i], "Scale", new Vector3(scales[i], scales[i], 1f), Vector3.One, durations[i]);
        }
        ScheduleSettlementMark(gen, 230);
    }

    protected override void OnSettleImmediate()
    {
        foreach (var v in _rowVisuals) ResetMotionVisual(v);
    }
}

/// <summary>媒体语义图标共用的 GPU 脉冲自回弹动画辅助工具。</summary>
internal static class SemanticPulseHelper
{
    /// <summary>对任意合成层 Vector3 属性执行一次先冲击峰值再平滑回落至稳态的零计时器自回弹单动画。</summary>
    internal static void PulseVector3(Visual visual, string propertyName, Vector3 peak, Vector3 rest, int durationMs = 200)
    {
        var bounded = MotionProfile.SemanticBounded(durationMs);
        var toPeakMs = Math.Max(40, (int)Math.Round(bounded * 0.38));
        var toRestMs = Math.Max(40, bounded - toPeakMs);
        CompositionVectorHelper.AnimateVector3Pulse(
            visual,
            propertyName,
            peak,
            rest,
            toPeakMs,
            toRestMs,
            MotionProfile.CardExpandCurve,
            MotionProfile.EnterCurve);
    }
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
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_innerVisual, hovered ? new Vector3(0f, -0.4f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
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
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualScale(_gridVisual, hovered ? new Vector3(1.06f, 1.06f, 1f) : Vector3.One, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_gridVisual);
}

/// <summary>
/// 顺时针旋转 90 度图标：悬停轻摆、点击顺滑完成 90 度旋转回弹。
/// </summary>
public sealed class SemanticRotateRightIcon : SemanticIconBase
{
    private readonly Visual _rotorVisual;
    private float _baseDegrees;
    private CompositionScopedBatch? _turnBatch;
    private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _turnCompleted;
    private long _turnGen;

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
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualRotation(_rotorVisual, _baseDegrees + (hovered ? 18f : 0f), duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        CancelTurnBatch();
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 260);
        _turnGen = gen;
        _baseDegrees += 90f;
        var batch = _rotorVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _turnBatch = batch;
        _turnCompleted = (_, _) =>
        {
            if (_turnGen != gen || !ReferenceEquals(_turnBatch, batch)) return;
            CancelTurnBatch();
            try
            {
                _rotorVisual.StopAnimation("RotationAngleInDegrees");
                _baseDegrees %= 360f;
                _rotorVisual.RotationAngleInDegrees = _baseDegrees + (IsHostHovered ? 18f : 0f);
            }
            catch { }
        };
        batch.Completed += _turnCompleted;
        AnimateVisualRotation(_rotorVisual, _baseDegrees + (IsHostHovered ? 18f : 0f), 240, MotionProfile.EnterCurve);
        batch.End();
        ScheduleSettlementMark(gen, 260);
    }

    private void CancelTurnBatch()
    {
        var batch = _turnBatch;
        var completed = _turnCompleted;
        _turnBatch = null;
        _turnCompleted = null;
        if (batch is null) return;
        try
        {
            if (completed is not null) batch.Completed -= completed;
            batch.Dispose();
        }
        catch { }
    }

    protected override void OnSettleImmediate()
    {
        _turnGen++;
        CancelTurnBatch();
        _baseDegrees = 0f;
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
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualScale(_wingsVisual, hovered ? new Vector3(1.07f, 1.0f, 1f) : Vector3.One, duration, curve);
        ScheduleSettlementMark(gen, duration);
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
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualOpacity(_tilesVisual, hovered ? 0.8f : 1f, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_tilesVisual);
}

/// <summary>
/// 协同边栏折叠/展开图标：矩形容器配右侧分隔线，支持 IsOpen 状态驱动分隔线收放编码。
/// </summary>
public sealed class SemanticSidebarIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(SemanticSidebarIcon),
        new PropertyMetadata(true, OnIsOpenChanged));

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    private readonly Visual _dividerVisual;
    private readonly Visual _linesVisual;

    public SemanticSidebarIcon()
    {
        var frame = CreateStrokePath(MakeRoundedRectGeometry(2.0, 3.0, 12.0, 10.0, 1.7));
        var divider = CreateStrokePath(MakeGeometry(MakeLine(10.1, 3.1, 10.1, 12.9)), strokeThickness: 0.95);
        var lines = CreateStrokePath(MakeGeometry(
            MakeLine(11.3, 6.0, 12.5, 6.0),
            MakeLine(11.3, 8.2, 12.5, 8.2)), strokeThickness: 0.95);

        IconCanvas.Children.Add(frame);
        IconCanvas.Children.Add(divider);
        IconCanvas.Children.Add(lines);
        _dividerVisual = PrepareMotionVisual(divider, 10.1, 8.0);
        _linesVisual = PrepareMotionVisual(lines, 11.9, 7.1);
        ApplyOpenState(animated: false);
    }

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticSidebarIcon icon && e.OldValue is bool oldVal && e.NewValue is bool newVal && oldVal != newVal)
        {
            icon.ApplyOpenState(animated: true);
        }
    }

    private void ApplyOpenState(bool animated)
    {
        var open = IsOpen;
        var hovered = IsHostHovered;
        var divX = open ? (hovered ? -0.45f : 0f) : (hovered ? 1.85f : 2.35f);
        var divOpacity = open ? 1f : 0.62f;
        var linesOpacity = open ? 1f : 0f;
        var linesScale = open ? Vector3.One : new Vector3(0.35f, 1f, 1f);
        var linesShift = open ? new Vector3(hovered ? -0.35f : 0f, 0f, 0f) : new Vector3(1.5f, 0f, 0f);

        if (!animated || !ShouldAnimateSemantic)
        {
            _dividerVisual.StopAnimation("Translation");
            _dividerVisual.StopAnimation("Opacity");
            _dividerVisual.Properties.InsertVector3("Translation", new Vector3(divX, 0f, 0f));
            _dividerVisual.Opacity = divOpacity;

            _linesVisual.StopAnimation("Opacity");
            _linesVisual.StopAnimation("Scale");
            _linesVisual.StopAnimation("Translation");
            _linesVisual.Opacity = linesOpacity;
            _linesVisual.Scale = linesScale;
            _linesVisual.Properties.InsertVector3("Translation", linesShift);
            return;
        }

        var duration = open ? Motion.ScaledDuration(200) : Motion.ScaledDuration(150);
        var curve = open ? MotionProfile.EnterCurve : MotionProfile.FadeOutCurve;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, duration);
        AnimateVisualTranslation(_dividerVisual, new Vector3(divX, 0f, 0f), duration, curve);
        AnimateVisualOpacity(_dividerVisual, divOpacity, duration, curve);
        AnimateVisualOpacity(_linesVisual, linesOpacity, open ? duration : Math.Max(90, duration - 30), curve);
        AnimateVisualScale(_linesVisual, linesScale, duration, curve);
        AnimateVisualTranslation(_linesVisual, linesShift, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        var open = IsOpen;
        var divX = open ? (hovered ? -0.45f : 0f) : (hovered ? 1.85f : 2.35f);
        AnimateVisualTranslation(_dividerVisual, new Vector3(divX, 0f, 0f), duration, curve);
        if (open)
        {
            AnimateVisualTranslation(_linesVisual, hovered ? new Vector3(-0.35f, 0f, 0f) : Vector3.Zero, duration, curve);
        }
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnSettleImmediate() => ApplyOpenState(animated: false);
}
