using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 打开文件夹图标（第 12.8 节）：
public sealed class SemanticFolderIcon : SemanticIconBase
{
    private readonly Visual _innerPaperVisual;
    private readonly Visual _frontFlapVisual;

    public SemanticFolderIcon()
    {
        var back = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (2.2, 6.2), (2.2, 3.6), (2.9, 2.9), (6.0, 2.9), (7.3, 4.4),
            (13.1, 4.4), (13.8, 5.1), (13.8, 6.2))));

        var innerPaper = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (4.2, 6.6), (4.2, 5.2), (11.8, 5.2), (11.8, 6.6))), strokeThickness: 0.95);

        var frontFlap = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2.2, 6.4), (13.8, 6.4), (13.8, 12.5), (13.1, 13.2), (2.9, 13.2), (2.2, 12.5))));

        IconCanvas.Children.Add(back);
        IconCanvas.Children.Add(innerPaper);
        IconCanvas.Children.Add(frontFlap);

        _innerPaperVisual = PrepareMotionVisual(innerPaper, 8.0, 6.0);
        _innerPaperVisual.Opacity = 0f;
        _frontFlapVisual = PrepareMotionVisual(frontFlap, 8.0, 13.2);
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
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, MotionProfile.SemanticHoverInDuration);
            AnimateVisualScale(_frontFlapVisual, new Vector3(1.0f, 0.88f, 1f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_frontFlapVisual, new Vector3(0f, 0.35f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualOpacity(_innerPaperVisual, 0.85f, MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_innerPaperVisual, new Vector3(0f, -0.35f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
            AnimateVisualScale(_frontFlapVisual, Vector3.One, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_frontFlapVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualOpacity(_innerPaperVisual, 0f, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_innerPaperVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 270);
        var restScale = IsHostHovered ? new Vector3(1f, 0.88f, 1f) : Vector3.One;
        var restPaperY = IsHostHovered ? -0.35f : 0f;
        CompositionVectorHelper.AnimateVector3Pulse(_frontFlapVisual, "Scale", new Vector3(1f, 0.80f, 1f), restScale, 110, 150, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        CompositionVectorHelper.AnimateVector3Pulse(_innerPaperVisual, "Translation", new Vector3(0f, -1.25f, 0f), new Vector3(0f, restPaperY, 0f), 120, 150, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 270);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_frontFlapVisual);
        ResetMotionVisual(_innerPaperVisual, opacity: 0f);
    }
}

/// <summary>
/// 文件导入 / 附件图标（第 12.9 节）：回形针内外环层次微抬表现抓取导入意图。?/// </summary>
public sealed class SemanticAttachIcon : SemanticIconBase
{
    private readonly Visual _outerClipVisual;
    private readonly Visual _innerCurlVisual;

    public SemanticAttachIcon()
    {
        var outer = CreateStrokePath(MakeGeometry(
            MakeArcFigure(11.6, 5.0, 6.3, 3.5, 3.6, 3.6, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise),
            MakeLine(6.3, 3.5, 3.3, 8.7),
            MakeArcFigure(3.3, 8.7, 9.1, 12.3, 3.3, 3.3, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise),
            MakeLine(9.1, 12.3, 12.9, 6.0)));

        var inner = CreateStrokePath(MakeGeometry(
            MakeLine(10.9, 6.0, 7.6, 11.2),
            MakeArcFigure(7.6, 11.2, 5.5, 9.8, 1.5, 1.5),
            MakeLine(5.5, 9.8, 8.4, 5.0)), strokeThickness: 0.95);

        IconCanvas.Children.Add(outer);
        IconCanvas.Children.Add(inner);

        _outerClipVisual = PrepareMotionVisual(outer, 8.0, 8.0);
        _innerCurlVisual = PrepareMotionVisual(inner, 8.0, 8.0);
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
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, MotionProfile.SemanticHoverInDuration);
            AnimateVisualTranslation(_outerClipVisual, new Vector3(-0.35f, -0.65f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_innerCurlVisual, new Vector3(0.30f, -0.35f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
            AnimateVisualTranslation(_outerClipVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_innerCurlVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 240);
        CompositionVectorHelper.AnimateVector3Pulse(
            _innerCurlVisual,
            "Translation",
            new Vector3(0f, 0.90f, 0f),
            IsHostHovered ? new Vector3(0.30f, -0.35f, 0f) : Vector3.Zero,
            110,
            130,
            MotionProfile.EnterCurve,
            MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 240);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_outerClipVisual);
        ResetMotionVisual(_innerCurlVisual);
    }
}

/// <summary>
/// 漏斗筛选图标（第 12.15 节）：悬停内部过滤线条向中心自然聚拢。
public sealed class SemanticFilterIcon : SemanticIconBase
{
    private readonly Visual _topBarVisual;
    private readonly Visual _midBarVisual;

    public SemanticFilterIcon()
    {
        var funnel = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2.4, 3.2), (13.6, 3.2), (9.5, 8.2), (9.5, 13.0), (6.5, 11.7), (6.5, 8.2))));

        var topBar = CreateStrokePath(MakeGeometry(MakeLine(5.5, 5.1, 10.5, 5.1)), strokeThickness: 0.95);
        var midBar = CreateStrokePath(MakeGeometry(MakeLine(6.5, 6.9, 9.5, 6.9)), strokeThickness: 0.95);

        IconCanvas.Children.Add(funnel);
        IconCanvas.Children.Add(topBar);
        IconCanvas.Children.Add(midBar);

        _topBarVisual = PrepareMotionVisual(topBar, 8.0, 5.1);
        _topBarVisual.Opacity = 0.60f;
        _midBarVisual = PrepareMotionVisual(midBar, 8.0, 6.9);
        _midBarVisual.Opacity = 0.60f;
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
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, MotionProfile.SemanticHoverInDuration);
            AnimateVisualScale(_topBarVisual, new Vector3(0.72f, 1f, 1f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualScale(_midBarVisual, new Vector3(0.68f, 1f, 1f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualOpacity(_topBarVisual, 0.95f, MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualOpacity(_midBarVisual, 0.95f, MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
            AnimateVisualScale(_topBarVisual, Vector3.One, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualScale(_midBarVisual, Vector3.One, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualOpacity(_topBarVisual, 0.60f, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualOpacity(_midBarVisual, 0.60f, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 220);
        CompositionVectorHelper.AnimateVector3Pulse(_midBarVisual, "Translation", new Vector3(0f, 0.85f, 0f), Vector3.Zero, 100, 120, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 220);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_topBarVisual, opacity: 0.60f);
        ResetMotionVisual(_midBarVisual, opacity: 0.60f);
    }
}

/// <summary>
/// 方向指示箭头（第 12.13 / 12.16 节）：悬停向开启方向前探 2 DIP，展开时围绕中心顺滑翻转 180°。
public sealed class SemanticChevronIcon : SemanticIconBase
{
    public static readonly DependencyProperty DirectionProperty = DependencyProperty.Register(
        nameof(Direction), typeof(string), typeof(SemanticChevronIcon), new PropertyMetadata("Down", OnPropertyChanged));

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded), typeof(bool), typeof(SemanticChevronIcon), new PropertyMetadata(false, OnPropertyChanged));

    public string Direction
    {
        get => (string)GetValue(DirectionProperty);
        set => SetValue(DirectionProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    private readonly Visual _chevronVisual;

    public SemanticChevronIcon()
    {
        var chevron = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (4.2, 6.2), (8.0, 10.0), (11.8, 6.2))));
        IconCanvas.Children.Add(chevron);
        _chevronVisual = PrepareMotionVisual(chevron, 8.0, 8.0);
        ApplyState(animated: false);
    }

    private static void OnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticChevronIcon self) self.ApplyState(animated: true, isHoverTransition: false);
    }

    private float BaseRotation() => Direction?.ToLowerInvariant() switch
    {
        "right" => -90f,
        "left" => 90f,
        "up" => 180f,
        _ => 0f
    };

    private Vector3 HoverOffset() => Direction?.ToLowerInvariant() switch
    {
        "right" => new Vector3(2.0f, 0f, 0f),
        "left" => new Vector3(-2.0f, 0f, 0f),
        "up" => new Vector3(0f, -2.0f, 0f),
        _ => new Vector3(0f, 2.0f, 0f)
    };

    internal void SetExternalHover(bool hovered) => ApplyState(animated: true, forcedHover: hovered, isHoverTransition: true);

    private void ApplyState(bool animated, bool? forcedHover = null, bool isHoverTransition = false)
    {
        var hovered = forcedHover ?? IsHostHovered;
        var targetRot = BaseRotation() + (IsExpanded ? 180f : 0f);
        var targetOffset = hovered ? HoverOffset() : Vector3.Zero;

        if (!animated || !ShouldAnimateSemantic)
        {
            _chevronVisual.StopAnimation("RotationAngleInDegrees");
            _chevronVisual.StopAnimation("Translation");
            _chevronVisual.RotationAngleInDegrees = targetRot;
            _chevronVisual.Properties.InsertVector3("Translation", targetOffset);
            return;
        }

        var moveDur = isHoverTransition
            ? (hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration)
            : 200;
        var curve = (!isHoverTransition || hovered) ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var rotDur = isHoverTransition ? moveDur : 220;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, Math.Max(moveDur, rotDur));
        AnimateVisualRotation(_chevronVisual, targetRot, rotDur, curve);
        AnimateVisualTranslation(_chevronVisual, targetOffset, moveDur, curve);
        ScheduleSettlementMark(gen, Math.Max(moveDur, rotDur));
    }

    protected override void OnHostHoverChanged(bool hovered) => ApplyState(animated: true, forcedHover: hovered, isHoverTransition: true);
    protected override void OnSettleImmediate() => ApplyState(animated: false, forcedHover: false);
}

/// <summary>
/// 排序 / 优先级调整图标（第 12.14 节）：支持双箭头对向错位及单向上下移动语义。
public sealed class SemanticSortIcon : SemanticIconBase
{
    public static readonly DependencyProperty SortDirectionProperty = DependencyProperty.Register(
        nameof(SortDirection), typeof(string), typeof(SemanticSortIcon), new PropertyMetadata("Dual", OnDirectionChanged));

    public string SortDirection
    {
        get => (string)GetValue(SortDirectionProperty);
        set => SetValue(SortDirectionProperty, value);
    }

    private readonly Microsoft.UI.Xaml.Shapes.Path _upArrowPath;
    private readonly Microsoft.UI.Xaml.Shapes.Path _downArrowPath;
    private readonly Visual _upVisual;
    private readonly Visual _downVisual;

    public SemanticSortIcon()
    {
        _upArrowPath = CreateStrokePath(MakeGeometry(
            MakeLine(5.4, 12.9, 5.4, 3.1),
            MakePolyline(false, false, (3.1, 5.5), (5.4, 3.0), (7.7, 5.5))));

        _downArrowPath = CreateStrokePath(MakeGeometry(
            MakeLine(10.6, 3.1, 10.6, 12.9),
            MakePolyline(false, false, (8.3, 10.5), (10.6, 13.0), (12.9, 10.5))));

        IconCanvas.Children.Add(_upArrowPath);
        IconCanvas.Children.Add(_downArrowPath);

        _upVisual = PrepareMotionVisual(_upArrowPath, 5.4, 8.0);
        _downVisual = PrepareMotionVisual(_downArrowPath, 10.6, 8.0);
        ApplyGeometry();
    }

    private static void OnDirectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticSortIcon self) self.ApplyGeometry();
    }

    private void ApplyGeometry()
    {
        var mode = SortDirection?.ToLowerInvariant();
        if (mode == "up")
        {
            _upArrowPath.Visibility = Visibility.Visible;
            _downArrowPath.Visibility = Visibility.Collapsed;
            _upVisual.Properties.InsertVector3("Translation", new Vector3(2.6f, 0f, 0f));
        }
        else if (mode == "down")
        {
            _upArrowPath.Visibility = Visibility.Collapsed;
            _downArrowPath.Visibility = Visibility.Visible;
            _downVisual.Properties.InsertVector3("Translation", new Vector3(-2.6f, 0f, 0f));
        }
        else
        {
            _upArrowPath.Visibility = Visibility.Visible;
            _downArrowPath.Visibility = Visibility.Visible;
            _upVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            _downVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private float BaseX(bool up) => SortDirection?.ToLowerInvariant() switch
    {
        "up" => up ? 2.6f : 0f,
        "down" => up ? 0f : -2.6f,
        _ => 0f
    };

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var delta = hovered ? 1.15f : 0f;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        if (_upArrowPath.Visibility == Visibility.Visible)
            AnimateVisualTranslation(_upVisual, new Vector3(BaseX(true), -delta, 0f), duration, curve);
        if (_downArrowPath.Visibility == Visibility.Visible)
            AnimateVisualTranslation(_downVisual, new Vector3(BaseX(false), delta, 0f), duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 240);
        if (_upArrowPath.Visibility == Visibility.Visible)
        {
            CompositionVectorHelper.AnimateVector3Pulse(_upVisual, "Translation", new Vector3(BaseX(true), -2.0f, 0f), new Vector3(BaseX(true), IsHostHovered ? -1.15f : 0f, 0f), 110, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        }
        if (_downArrowPath.Visibility == Visibility.Visible)
        {
            CompositionVectorHelper.AnimateVector3Pulse(_downVisual, "Translation", new Vector3(BaseX(false), 2.0f, 0f), new Vector3(BaseX(false), IsHostHovered ? 1.15f : 0f, 0f), 110, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        }
        ScheduleSettlementMark(gen, 240);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_upVisual);
        ResetMotionVisual(_downVisual);
        ApplyGeometry();
    }
}

/// <summary>三点更多菜单触发图标（第 12.12 节）：悬停向两侧舒展，点击错峰回应菜单开启。?/summary>
public sealed class SemanticMoreIcon : SemanticIconBase
{
    private readonly Visual _leftDot;
    private readonly Visual _midDot;
    private readonly Visual _rightDot;

    public SemanticMoreIcon()
    {
        var l = CreateFillPath(MakeRoundedRectGeometry(3.0, 7.2, 1.6, 1.6, 0.8));
        var m = CreateFillPath(MakeRoundedRectGeometry(7.2, 7.2, 1.6, 1.6, 0.8));
        var r = CreateFillPath(MakeRoundedRectGeometry(11.4, 7.2, 1.6, 1.6, 0.8));

        IconCanvas.Children.Add(l);
        IconCanvas.Children.Add(m);
        IconCanvas.Children.Add(r);

        _leftDot = PrepareMotionVisual(l, 3.8, 8.0);
        _midDot = PrepareMotionVisual(m, 8.0, 8.0);
        _rightDot = PrepareMotionVisual(r, 12.2, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var spread = hovered ? 0.85f : 0f;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_leftDot, new Vector3(-spread, 0f, 0f), duration, curve);
        AnimateVisualTranslation(_rightDot, new Vector3(spread, 0f, 0f), duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 310);
        var spread = IsHostHovered ? 0.85f : 0f;
        CompositionVectorHelper.AnimateVector3Pulse(_leftDot, "Translation", new Vector3(-spread, -0.8f, 0f), new Vector3(-spread, 0f, 0f), 110, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        CompositionVectorHelper.AnimateVector3Pulse(_midDot, "Translation", new Vector3(0f, -0.8f, 0f), Vector3.Zero, 110, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve, delayMs: 35);
        CompositionVectorHelper.AnimateVector3Pulse(_rightDot, "Translation", new Vector3(spread, -0.8f, 0f), new Vector3(spread, 0f, 0f), 110, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve, delayMs: 70);
        ScheduleSettlementMark(gen, 310);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_leftDot);
        ResetMotionVisual(_midDot);
        ResetMotionVisual(_rightDot);
    }
}

/// <summary>链接复制双环互锁图标。?/summary>
public sealed class SemanticLinkIcon : SemanticIconBase
{
    private readonly Visual _leftVisual;
    private readonly Visual _rightVisual;

    public SemanticLinkIcon()
    {
        var left = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (6.7, 10.8), (4.8, 12.7), (2.7, 10.6), (4.6, 8.7), (6.4, 7.0), (8.2, 8.8))));

        var right = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (9.3, 5.2), (11.2, 3.3), (13.3, 5.4), (11.4, 7.3), (9.6, 9.0), (7.8, 7.2))));

        IconCanvas.Children.Add(left);
        IconCanvas.Children.Add(right);

        _leftVisual = PrepareMotionVisual(left, 5.6, 9.8);
        _rightVisual = PrepareMotionVisual(right, 10.4, 6.2);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var d = hovered ? 0.55f : 0f;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_leftVisual, new Vector3(-d, d, 0f), duration, curve);
        AnimateVisualTranslation(_rightVisual, new Vector3(d, -d, 0f), duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 240);
        var restOffset = IsHostHovered ? 0.55f : 0f;
        CompositionVectorHelper.AnimateVector3Pulse(_leftVisual, "Translation", new Vector3(0.4f, -0.4f, 0f), new Vector3(-restOffset, restOffset, 0f), 100, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        CompositionVectorHelper.AnimateVector3Pulse(_rightVisual, "Translation", new Vector3(-0.4f, 0.4f, 0f), new Vector3(restOffset, -restOffset, 0f), 100, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 240);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_leftVisual);
        ResetMotionVisual(_rightVisual);
    }
}

/// <summary>外部打开 / 小窗切出图标：方框与斜上发射箭头独立运动。?/summary>
public sealed class SemanticExternalOpenIcon : SemanticIconBase
{
    private readonly Visual _arrowVisual;

    public SemanticExternalOpenIcon()
    {
        var box = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (8.2, 3.1), (3.4, 3.1), (2.7, 3.8), (2.7, 12.6), (3.4, 13.3),
            (12.2, 13.3), (12.9, 12.6), (12.9, 7.8))));

        var arrow = CreateStrokePath(MakeGeometry(
            MakeLine(7.6, 8.4, 13.4, 2.6),
            MakePolyline(false, false, (9.4, 2.6), (13.4, 2.6), (13.4, 6.6))));

        IconCanvas.Children.Add(box);
        IconCanvas.Children.Add(arrow);
        _arrowVisual = PrepareMotionVisual(arrow, 10.5, 5.5);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_arrowVisual, hovered ? new Vector3(0.85f, -0.85f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 240);
        CompositionVectorHelper.AnimateVector3Pulse(_arrowVisual, "Translation", new Vector3(1.4f, -1.4f, 0f), IsHostHovered ? new Vector3(0.85f, -0.85f, 0f) : Vector3.Zero, 110, 130, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 240);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_arrowVisual);
}

/// <summary>批量多选列表图标。?/summary>
public sealed class SemanticMultiSelectIcon : SemanticIconBase
{
    private readonly Visual _ticksVisual;

    public SemanticMultiSelectIcon()
    {
        var bars = CreateStrokePath(MakeGeometry(
            MakeLine(7.2, 4.4, 13.4, 4.4),
            MakeLine(7.2, 8.0, 13.4, 8.0),
            MakeLine(7.2, 11.6, 13.4, 11.6)));

        var ticks = CreateStrokePath(MakeGeometry(
            MakePolyline(false, false, (2.4, 4.4), (3.4, 5.4), (5.2, 3.4)),
            MakePolyline(false, false, (2.4, 8.0), (3.4, 9.0), (5.2, 7.0)),
            MakePolyline(false, false, (2.4, 11.6), (3.4, 12.6), (5.2, 10.6))), strokeThickness: 0.98);

        IconCanvas.Children.Add(bars);
        IconCanvas.Children.Add(ticks);
        _ticksVisual = PrepareMotionVisual(ticks, 3.8, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_ticksVisual, hovered ? new Vector3(0.45f, 0f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 210);
        CompositionVectorHelper.AnimateVector3Pulse(_ticksVisual, "Scale", new Vector3(1.10f, 1.10f, 1f), Vector3.One, 100, 110, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 210);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_ticksVisual);
}

/// <summary>窗口全屏四角切换图标。?/summary>
public sealed class SemanticFullscreenIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsFullscreenProperty = DependencyProperty.Register(
        nameof(IsFullscreen), typeof(bool), typeof(SemanticFullscreenIcon), new PropertyMetadata(false, OnChanged));

    public bool IsFullscreen
    {
        get => (bool)GetValue(IsFullscreenProperty);
        set => SetValue(IsFullscreenProperty, value);
    }

    private readonly Visual _tl, _tr, _bl, _br;

    public SemanticFullscreenIcon()
    {
        var p1 = CreateStrokePath(MakeGeometry(MakePolyline(false, false, (2.8, 6.0), (2.8, 2.8), (6.0, 2.8))));
        var p2 = CreateStrokePath(MakeGeometry(MakePolyline(false, false, (10.0, 2.8), (13.2, 2.8), (13.2, 6.0))));
        var p3 = CreateStrokePath(MakeGeometry(MakePolyline(false, false, (2.8, 10.0), (2.8, 13.2), (6.0, 13.2))));
        var p4 = CreateStrokePath(MakeGeometry(MakePolyline(false, false, (10.0, 13.2), (13.2, 13.2), (13.2, 10.0))));

        IconCanvas.Children.Add(p1);
        IconCanvas.Children.Add(p2);
        IconCanvas.Children.Add(p3);
        IconCanvas.Children.Add(p4);

        _tl = PrepareMotionVisual(p1, 4.4, 4.4);
        _tr = PrepareMotionVisual(p2, 11.6, 4.4);
        _bl = PrepareMotionVisual(p3, 4.4, 11.6);
        _br = PrepareMotionVisual(p4, 11.6, 11.6);
        ApplyState(false);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticFullscreenIcon self) self.ApplyState(true, isHoverTransition: false);
    }

    private void ApplyState(bool animated, bool isHoverTransition = false)
    {
        var fs = IsFullscreen;
        var hovered = IsHostHovered;
        var outDelta = fs ? (hovered ? 0.35f : 0f) : (hovered ? 0.75f : 0f);
        var rot = fs ? 180f : 0f;

        if (!animated || !ShouldAnimateSemantic)
        {
            _tl.StopAnimation("RotationAngleInDegrees"); _tl.RotationAngleInDegrees = rot;
            _tr.StopAnimation("RotationAngleInDegrees"); _tr.RotationAngleInDegrees = rot;
            _bl.StopAnimation("RotationAngleInDegrees"); _bl.RotationAngleInDegrees = rot;
            _br.StopAnimation("RotationAngleInDegrees"); _br.RotationAngleInDegrees = rot;
            _tl.Properties.InsertVector3("Translation", Vector3.Zero);
            _tr.Properties.InsertVector3("Translation", Vector3.Zero);
            _bl.Properties.InsertVector3("Translation", Vector3.Zero);
            _br.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        var transDur = isHoverTransition
            ? (hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration)
            : 180;
        var transCurve = (!isHoverTransition || hovered) ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var rotDur = isHoverTransition ? transDur : 210;
        var maxDur = Math.Max(transDur, rotDur);
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, maxDur);
        AnimateVisualRotation(_tl, rot, rotDur, transCurve);
        AnimateVisualRotation(_tr, rot, rotDur, transCurve);
        AnimateVisualRotation(_bl, rot, rotDur, transCurve);
        AnimateVisualRotation(_br, rot, rotDur, transCurve);
        AnimateVisualTranslation(_tl, new Vector3(-outDelta, -outDelta, 0f), transDur, transCurve);
        AnimateVisualTranslation(_tr, new Vector3(outDelta, -outDelta, 0f), transDur, transCurve);
        AnimateVisualTranslation(_bl, new Vector3(-outDelta, outDelta, 0f), transDur, transCurve);
        AnimateVisualTranslation(_br, new Vector3(outDelta, outDelta, 0f), transDur, transCurve);
        ScheduleSettlementMark(gen, maxDur);
    }

    protected override void OnHostHoverChanged(bool hovered) => ApplyState(true, isHoverTransition: true);

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var fs = IsFullscreen;
        var restDelta = fs ? (IsHostHovered ? 0.35f : 0f) : (IsHostHovered ? 0.75f : 0f);
        var peakDelta = fs ? -0.55f : 1.35f;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 200);
        SemanticPulseHelper.PulseVector3(_tl, "Translation", new Vector3(-peakDelta, -peakDelta, 0f), new Vector3(-restDelta, -restDelta, 0f), 190);
        SemanticPulseHelper.PulseVector3(_tr, "Translation", new Vector3(peakDelta, -peakDelta, 0f), new Vector3(restDelta, -restDelta, 0f), 190);
        SemanticPulseHelper.PulseVector3(_bl, "Translation", new Vector3(-peakDelta, peakDelta, 0f), new Vector3(-restDelta, restDelta, 0f), 190);
        SemanticPulseHelper.PulseVector3(_br, "Translation", new Vector3(peakDelta, peakDelta, 0f), new Vector3(restDelta, restDelta, 0f), 190);
        ScheduleSettlementMark(gen, 200);
    }

    protected override void OnSettleImmediate() => ApplyState(false);
}

/// <summary>图钉置顶图标：倾斜准备待命，置顶时竖直扎下咬合。?/summary>
public sealed class SemanticPinIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsPinnedProperty = DependencyProperty.Register(
        nameof(IsPinned), typeof(bool), typeof(SemanticPinIcon), new PropertyMetadata(false, OnPinnedChanged));

    public bool IsPinned
    {
        get => (bool)GetValue(IsPinnedProperty);
        set => SetValue(IsPinnedProperty, value);
    }

    private readonly Visual _pinVisual;

    public SemanticPinIcon()
    {
        var pinGroup = CreateStrokePath(MakeGeometry(
            MakePolyline(true, false, (5.5, 3.0), (10.5, 3.0), (9.8, 6.2), (11.5, 8.2), (4.5, 8.2), (6.2, 6.2)),
            MakeLine(8.0, 8.2, 8.0, 13.4)));

        IconCanvas.Children.Add(pinGroup);
        _pinVisual = PrepareMotionVisual(pinGroup, 8.0, 8.2);
        ApplyPinState(false);
    }

    private static void OnPinnedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticPinIcon self) self.ApplyPinState(true, isHoverTransition: false);
    }

    private void ApplyPinState(bool animated, bool isHoverTransition = false)
    {
        var pinned = IsPinned;
        var hovered = IsHostHovered;
        var targetRot = pinned ? 0f : (hovered ? -20f : -36f);
        var targetPos = pinned ? new Vector3(0f, hovered ? 0.5f : 0.9f, 0f) : Vector3.Zero;

        if (!animated || !ShouldAnimateSemantic)
        {
            _pinVisual.StopAnimation("RotationAngleInDegrees");
            _pinVisual.StopAnimation("Translation");
            _pinVisual.RotationAngleInDegrees = targetRot;
            _pinVisual.Properties.InsertVector3("Translation", targetPos);
            return;
        }

        var duration = isHoverTransition
            ? (hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration)
            : 210;
        var curve = (!isHoverTransition || hovered) ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, duration);
        AnimateVisualRotation(_pinVisual, targetRot, duration, curve);
        AnimateVisualTranslation(_pinVisual, targetPos, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostHoverChanged(bool hovered) => ApplyPinState(true, isHoverTransition: true);
    protected override void OnSettleImmediate() => ApplyPinState(false);
}

/// <summary>看图器缩放图标：带加号或减号的放大镜结构。?/summary>
public sealed class SemanticZoomIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsZoomInProperty = DependencyProperty.Register(
        nameof(IsZoomIn), typeof(bool), typeof(SemanticZoomIcon), new PropertyMetadata(true, OnChanged));

    public bool IsZoomIn
    {
        get => (bool)GetValue(IsZoomInProperty);
        set => SetValue(IsZoomInProperty, value);
    }

    private readonly Visual _lensVisual;
    private readonly Microsoft.UI.Xaml.Shapes.Path _vertBar;
    private readonly Visual _symbolVisual;

    public SemanticZoomIcon()
    {
        var lens = CreateStrokePath(MakeGeometry(
            MakeArcFigure(2.5, 6.9, 11.3, 6.9, 4.4, 4.4),
            MakeArcFigure(11.3, 6.9, 2.5, 6.9, 4.4, 4.4)));
        var handle = CreateStrokePath(MakeGeometry(MakeLine(10.1, 10.1, 13.7, 13.7)));

        var symbolGroup = new Canvas { Width = 16, Height = 16 };
        var horiz = CreateStrokePath(MakeGeometry(MakeLine(5.0, 6.9, 8.8, 6.9)), strokeThickness: 0.95);
        _vertBar = CreateStrokePath(MakeGeometry(MakeLine(6.9, 5.0, 6.9, 8.8)), strokeThickness: 0.95);
        symbolGroup.Children.Add(horiz);
        symbolGroup.Children.Add(_vertBar);

        IconCanvas.Children.Add(handle);
        IconCanvas.Children.Add(lens);
        IconCanvas.Children.Add(symbolGroup);

        _lensVisual = PrepareMotionVisual(lens, 6.9, 6.9);
        _symbolVisual = PrepareMotionVisual(symbolGroup, 6.9, 6.9);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticZoomIcon self)
        {
            self._vertBar.Visibility = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var scale = hovered ? (IsZoomIn ? 1.12f : 0.90f) : 1f;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualScale(_symbolVisual, new Vector3(scale, scale, 1f), duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 205);
        var pulse = IsZoomIn ? 1.10f : 0.92f;
        CompositionVectorHelper.AnimateVector3Pulse(_lensVisual, "Scale", new Vector3(pulse, pulse, 1f), Vector3.One, 95, 110, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 210);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_lensVisual);
        ResetMotionVisual(_symbolVisual);
    }
}

/// <summary>上一集 / 下一集曲目跳转图标。</summary>
public sealed class SemanticSkipTrackIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsNextProperty = DependencyProperty.Register(
        nameof(IsNext), typeof(bool), typeof(SemanticSkipTrackIcon), new PropertyMetadata(true, OnChanged));

    public bool IsNext
    {
        get => (bool)GetValue(IsNextProperty);
        set => SetValue(IsNextProperty, value);
    }

    private readonly Visual _rootVisual;
    private readonly Visual _triVisual;

    public SemanticSkipTrackIcon()
    {
        var root = new Canvas { Width = 16, Height = 16 };
        var bar = CreateStrokePath(MakeGeometry(MakeLine(12.2, 3.3, 12.2, 12.7)));
        var tri = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (3.6, 3.6), (10.0, 8.0), (3.6, 12.4))));

        root.Children.Add(tri);
        root.Children.Add(bar);
        IconCanvas.Children.Add(root);

        _rootVisual = PrepareMotionVisual(root, 8.0, 8.0);
        _triVisual = PrepareMotionVisual(tri, 6.8, 8.0);
        ApplyOrientation();
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticSkipTrackIcon self) self.ApplyOrientation();
    }

    private void ApplyOrientation()
    {
        _rootVisual.Scale = IsNext ? Vector3.One : new Vector3(-1f, 1f, 1f);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_triVisual, hovered ? new Vector3(0.95f, 0f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 215);
        CompositionVectorHelper.AnimateVector3Pulse(_triVisual, "Translation", new Vector3(1.5f, 0f, 0f), IsHostHovered ? new Vector3(0.95f, 0f, 0f) : Vector3.Zero, 95, 120, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 220);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_triVisual);
        ApplyOrientation();
    }
}

/// <summary>新建规则（+）图标：纵横线条分离响应点击。</summary>
public sealed class SemanticPlusAddIcon : SemanticIconBase
{
    private readonly Visual _crossVisual;

    public SemanticPlusAddIcon()
    {
        var cross = CreateStrokePath(MakeGeometry(
            MakeLine(8.0, 2.45, 8.0, 13.55),
            MakeLine(2.45, 8.0, 13.55, 8.0)));
        IconCanvas.Children.Add(cross);
        _crossVisual = PrepareMotionVisual(cross, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, 190);
        AnimateVisualRotation(_crossVisual, hovered ? 18f : 0f, 190, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 190);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 230);
        AnimateVisualRotation(_crossVisual, IsHostHovered ? 90f : 90f, 220, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 230);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_crossVisual);
}

/// <summary>导出规则与文件分享箭头图标。?/summary>
public sealed class SemanticExportIcon : SemanticIconBase
{
    private readonly Visual _arrowVisual;

    public SemanticExportIcon()
    {
        var tray = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (2.8, 9.6), (2.8, 12.8), (3.5, 13.5), (12.5, 13.5), (13.2, 12.8), (13.2, 9.6))));
        var arrow = CreateStrokePath(MakeGeometry(
            MakeLine(8.0, 10.6, 8.0, 2.6),
            MakePolyline(false, false, (5.0, 5.6), (8.0, 2.5), (11.0, 5.6))));

        IconCanvas.Children.Add(tray);
        IconCanvas.Children.Add(arrow);
        _arrowVisual = PrepareMotionVisual(arrow, 8.0, 6.5);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_arrowVisual, hovered ? new Vector3(0f, -0.85f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 220);
        CompositionVectorHelper.AnimateVector3Pulse(_arrowVisual, "Translation", new Vector3(0f, -1.6f, 0f), IsHostHovered ? new Vector3(0f, -0.85f, 0f) : Vector3.Zero, 100, 120, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 220);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_arrowVisual);
}

/// <summary>JSON 代码切换尖括号图标（&lt; / &gt; 左右微展）。?/summary>
public sealed class SemanticCodeJsonIcon : SemanticIconBase
{
    private readonly Visual _leftVisual;
    private readonly Visual _rightVisual;

    public SemanticCodeJsonIcon()
    {
        var left = CreateStrokePath(MakeGeometry(MakePolyline(false, false, (5.6, 4.4), (2.2, 8.0), (5.6, 11.6))));
        var right = CreateStrokePath(MakeGeometry(MakePolyline(false, false, (10.4, 4.4), (13.8, 8.0), (10.4, 11.6))));
        var slash = CreateStrokePath(MakeGeometry(MakeLine(9.1, 3.6, 6.9, 12.4)), strokeThickness: 0.95);

        IconCanvas.Children.Add(left);
        IconCanvas.Children.Add(slash);
        IconCanvas.Children.Add(right);

        _leftVisual = PrepareMotionVisual(left, 3.9, 8.0);
        _rightVisual = PrepareMotionVisual(right, 12.1, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var spread = hovered ? 0.65f : 0f;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_leftVisual, new Vector3(-spread, 0f, 0f), duration, curve);
        AnimateVisualTranslation(_rightVisual, new Vector3(spread, 0f, 0f), duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_leftVisual);
        ResetMotionVisual(_rightVisual);
    }
}

/// <summary>对勾确认图标：利用 GPU 局部裁剪实现从左向右上逐段绘制。</summary>
public sealed class SemanticConfirmCheckIcon : SemanticIconBase
{
    private readonly Visual _checkVisual;
    private readonly InsetClip? _clip;

    public SemanticConfirmCheckIcon()
    {
        var checkHost = new Canvas { Width = 16, Height = 16 };
        var check = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (2.8, 8.3), (6.4, 11.8), (13.2, 4.6))));
        checkHost.Children.Add(check);
        IconCanvas.Children.Add(checkHost);
        _checkVisual = PrepareMotionVisual(checkHost, 8.0, 8.0);
        try
        {
            _clip = _checkVisual.Compositor.CreateInsetClip(0f, 0f, 0f, 0f);
            _checkVisual.Clip = _clip;
        }
        catch { }
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualScale(_checkVisual, hovered ? new Vector3(1.07f, 1.07f, 1f) : Vector3.One, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic || _clip is null) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 230);
        _clip.StopAnimation("RightInset");
        _clip.RightInset = 13.5f;
        CompositionVectorHelper.AnimateScalar(_clip, "RightInset", 0f, 210, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 230);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_checkVisual);
        if (_clip is not null)
        {
            try
            {
                _clip.StopAnimation("RightInset");
                _clip.RightInset = 0f;
            }
            catch { }
        }
    }
}

/// <summary>图文画框图标：悬停山峰剪影与日光轻柔视差轻移。?/summary>
public sealed class SemanticImageGalleryIcon : SemanticIconBase
{
    private readonly Visual _mountainVisual;

    public SemanticImageGalleryIcon()
    {
        var frame = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2.4, 3.6), (3.1, 2.9), (12.9, 2.9), (13.6, 3.6),
            (13.6, 12.4), (12.9, 13.1), (3.1, 13.1), (2.4, 12.4))));
        var mtn = CreateStrokePath(MakeGeometry(
            MakePolyline(false, false, (3.2, 11.4), (6.5, 7.6), (9.5, 10.6), (11.1, 9.1), (12.8, 11.2)),
            MakeArcFigure(10.0, 5.7, 11.4, 5.7, 0.7, 0.7),
            MakeArcFigure(11.4, 5.7, 10.0, 5.7, 0.7, 0.7)), strokeThickness: 0.95);

        IconCanvas.Children.Add(frame);
        IconCanvas.Children.Add(mtn);
        _mountainVisual = PrepareMotionVisual(mtn, 8.0, 9.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_mountainVisual, hovered ? new Vector3(0f, -0.55f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_mountainVisual);
}

/// <summary>左向返回箭头图标：悬停向左轻探表达回退意图。?/summary>
public sealed class SemanticBackArrowIcon : SemanticIconBase
{
    private readonly Visual _arrowVisual;

    public SemanticBackArrowIcon()
    {
        var arrow = CreateStrokePath(MakeGeometry(
            MakeLine(13.55, 8.0, 2.65, 8.0),
            MakePolyline(false, false, (7.0, 3.55), (2.55, 8.0), (7.0, 12.45))));
        IconCanvas.Children.Add(arrow);
        _arrowVisual = PrepareMotionVisual(arrow, 8.0, 8.0);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_arrowVisual, hovered ? new Vector3(-1.35f, 0f, 0f) : Vector3.Zero, duration, curve);
        ScheduleSettlementMark(gen, duration);
    }

    protected override void OnSettleImmediate() => ResetMotionVisual(_arrowVisual);
}
