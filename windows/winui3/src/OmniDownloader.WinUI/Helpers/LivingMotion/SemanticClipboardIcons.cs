using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 剪贴板粘贴图标（第 12.1 节 & 第 12.3 节）：
public sealed class SemanticClipboardPasteIcon : SemanticIconBase
{
    public static readonly DependencyProperty IsDownloadVariantProperty = DependencyProperty.Register(
        nameof(IsDownloadVariant),
        typeof(bool),
        typeof(SemanticClipboardPasteIcon),
        new PropertyMetadata(false, OnVariantChanged));

    public bool IsDownloadVariant
    {
        get => (bool)GetValue(IsDownloadVariantProperty);
        set => SetValue(IsDownloadVariantProperty, value);
    }

    private readonly Visual _clipVisual;
    private readonly Visual _paperVisual;
    private readonly Microsoft.UI.Xaml.Shapes.Path _downloadArrowPath;
    private readonly Visual _downloadArrowVisual;

    public SemanticClipboardPasteIcon()
    {
        var boardPath = CreateStrokePath(MakeGeometry(
            MakePolyline(false, false,
                (5.4, 3.2), (3.8, 3.2), (3.2, 3.8), (3.2, 13.0), (3.8, 13.7),
                (12.2, 13.7), (12.8, 13.0), (12.8, 3.8), (12.2, 3.2), (10.6, 3.2))));

        var clipPath = CreateStrokePath(MakeGeometry(
            MakePolyline(true, false, (5.5, 2.5), (10.5, 2.5), (10.5, 4.4), (5.5, 4.4)),
            MakeArcFigure(6.7, 2.5, 9.3, 2.5, 1.3, 1.2)));

        var paperPath = CreateStrokePath(MakeGeometry(
            MakePolyline(false, false, (5.6, 6.2), (10.4, 6.2), (10.4, 11.7), (5.6, 11.7), (5.6, 6.2)),
            MakeLine(6.8, 8.2, 9.2, 8.2),
            MakeLine(6.8, 10.0, 8.6, 10.0)), strokeThickness: 0.95);

        _downloadArrowPath = CreateStrokePath(MakeGeometry(
            MakeLine(11.6, 9.2, 11.6, 13.4),
            MakePolyline(false, false, (10.1, 11.9), (11.6, 13.5), (13.1, 11.9))), strokeThickness: 0.98);
        _downloadArrowPath.Visibility = Visibility.Collapsed;

        IconCanvas.Children.Add(boardPath);
        IconCanvas.Children.Add(paperPath);
        IconCanvas.Children.Add(clipPath);
        IconCanvas.Children.Add(_downloadArrowPath);

        _clipVisual = PrepareMotionVisual(clipPath, 8.0, 3.2);
        _paperVisual = PrepareMotionVisual(paperPath, 8.0, 9.0);
        _downloadArrowVisual = PrepareMotionVisual(_downloadArrowPath, 11.6, 11.6);
    }

    private static void OnVariantChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticClipboardPasteIcon self)
        {
            self._downloadArrowPath.Visibility = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;
        }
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
            var hoverIn = Motion.ScaledDuration(MotionProfile.SemanticHoverInDuration);
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, hoverIn);
            AnimateVisualTranslation(_clipVisual, new Vector3(0f, -0.90f, 0f), hoverIn, MotionProfile.EnterCurve);
            AnimateVisualRotation(_clipVisual, -3.5f, hoverIn, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_paperVisual, new Vector3(0f, -0.75f, 0f), hoverIn, MotionProfile.EnterCurve);
            if (IsDownloadVariant)
            {
                AnimateVisualTranslation(_downloadArrowVisual, new Vector3(0f, 0.70f, 0f), hoverIn, MotionProfile.EnterCurve);
            }
        }
        else
        {
            var hoverOut = Motion.ScaledDuration(MotionProfile.SemanticHoverOutDuration);
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, hoverOut);
            AnimateVisualTranslation(_clipVisual, Vector3.Zero, hoverOut, MotionProfile.NaturalExitCurve);
            AnimateVisualRotation(_clipVisual, 0f, hoverOut, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_paperVisual, Vector3.Zero, hoverOut, MotionProfile.NaturalExitCurve);
            if (IsDownloadVariant)
            {
                AnimateVisualTranslation(_downloadArrowVisual, Vector3.Zero, hoverOut, MotionProfile.NaturalExitCurve);
            }
            ScheduleSettlementMark(gen, hoverOut);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        TriggerPasteImpulse();
    }

    /// <summary>执行纸张滑入剪贴板、夹头合拢及下载箭头顺落动作。?/summary>
    public void TriggerPasteImpulse()
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        var actionDur = Motion.ScaledDuration(300);
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, actionDur);
        CompositionVectorHelper.AnimateVector3Pulse(
            _paperVisual,
            "Translation",
            new Vector3(0f, 0.95f, 0f),
            new Vector3(0f, IsHostHovered ? -0.50f : 0f, 0f),
            Motion.ScaledDuration(115),
            Motion.ScaledDuration(175),
            MotionProfile.EnterCurve,
            MotionProfile.NaturalExitCurve);
        AnimateVisualTranslation(_clipVisual, new Vector3(0f, IsHostHovered ? -0.55f : 0f, 0f), Motion.ScaledDuration(160), MotionProfile.NaturalExitCurve);
        AnimateVisualRotation(_clipVisual, 0f, Motion.ScaledDuration(160), MotionProfile.NaturalExitCurve);
        if (IsDownloadVariant)
        {
            CompositionVectorHelper.AnimateVector3Pulse(
                _downloadArrowVisual,
                "Translation",
                new Vector3(0f, 1.35f, 0f),
                Vector3.Zero,
                120,
                170,
                MotionProfile.EnterCurve,
                MotionProfile.NaturalExitCurve);
        }
        ScheduleSettlementMark(gen, 300);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_clipVisual);
        ResetMotionVisual(_paperVisual);
        ResetMotionVisual(_downloadArrowVisual);
    }

#if PERFORMANCE_PROBE
    internal void ProbeSetHover(bool hovered) => OnHostHoverChanged(hovered);
    internal void ProbeTriggerAction() => TriggerPasteImpulse();
#endif
}

/// <summary>
/// 首页 / 小窗输入框尾部复合操作图标：在“粘贴”与“清空（X）”之间平滑过渡并保留各自独立结构动作。?/// </summary>
public sealed class SemanticInlineInputActionIcon : SemanticIconBase
{
    public static readonly DependencyProperty HasInputProperty = DependencyProperty.Register(
        nameof(HasInput),
        typeof(bool),
        typeof(SemanticInlineInputActionIcon),
        new PropertyMetadata(false, OnHasInputChanged));

    public bool HasInput
    {
        get => (bool)GetValue(HasInputProperty);
        set => SetValue(HasInputProperty, value);
    }

    private readonly Visual _pasteLayerVisual;
    private readonly Visual _clipVisual;
    private readonly Visual _paperVisual;
    private readonly Visual _clearLayerVisual;
    private readonly Visual _slashAVisual;
    private readonly Visual _slashBVisual;

    public SemanticInlineInputActionIcon()
    {
        var pasteLayer = new Canvas { Width = 16, Height = 16 };
        var board = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.4, 3.2), (3.8, 3.2), (3.2, 3.8), (3.2, 13.0), (3.8, 13.7),
            (12.2, 13.7), (12.8, 13.0), (12.8, 3.8), (12.2, 3.2), (10.6, 3.2))));
        var clip = CreateStrokePath(MakeGeometry(
            MakePolyline(true, false, (5.6, 2.5), (10.4, 2.5), (10.4, 4.3), (5.6, 4.3)),
            MakeArcFigure(6.8, 2.5, 9.2, 2.5, 1.2, 1.1)));
        var paper = CreateStrokePath(MakeGeometry(
            MakePolyline(false, false, (5.7, 6.3), (10.3, 6.3), (10.3, 11.7), (5.7, 11.7), (5.7, 6.3)),
            MakeLine(6.9, 8.3, 9.1, 8.3)), strokeThickness: 0.95);

        pasteLayer.Children.Add(board);
        pasteLayer.Children.Add(paper);
        pasteLayer.Children.Add(clip);

        var clearLayer = new Canvas { Width = 16, Height = 16 };
        var slashA = CreateStrokePath(MakeGeometry(MakeLine(4.6, 4.6, 11.4, 11.4)));
        var slashB = CreateStrokePath(MakeGeometry(MakeLine(11.4, 4.6, 4.6, 11.4)));
        clearLayer.Children.Add(slashA);
        clearLayer.Children.Add(slashB);

        IconCanvas.Children.Add(pasteLayer);
        IconCanvas.Children.Add(clearLayer);

        _pasteLayerVisual = PrepareMotionVisual(pasteLayer, 8.0, 8.0);
        _clipVisual = PrepareMotionVisual(clip, 8.0, 3.3);
        _paperVisual = PrepareMotionVisual(paper, 8.0, 9.0);
        _clearLayerVisual = PrepareMotionVisual(clearLayer, 8.0, 8.0);
        _slashAVisual = PrepareMotionVisual(slashA, 8.0, 8.0);
        _slashBVisual = PrepareMotionVisual(slashB, 8.0, 8.0);

        ApplyModeImmediate();
    }

    private static void OnHasInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SemanticInlineInputActionIcon self)
        {
            self.TransitionMode(e.NewValue is true);
        }
    }

    private void ApplyModeImmediate()
    {
        var clear = HasInput;
        _pasteLayerVisual.Opacity = clear ? 0f : 1f;
        _pasteLayerVisual.Scale = clear ? new Vector3(0.86f, 0.86f, 1f) : Vector3.One;
        _clearLayerVisual.Opacity = clear ? 1f : 0f;
        _clearLayerVisual.Scale = clear ? Vector3.One : new Vector3(0.86f, 0.86f, 1f);
    }

    private void TransitionMode(bool clearMode)
    {
        if (!ShouldAnimateSemantic)
        {
            ApplyModeImmediate();
            return;
        }

        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Coordination, 220);
        AnimateVisualOpacity(_pasteLayerVisual, clearMode ? 0f : 1f, 190, MotionProfile.EnterCurve);
        AnimateVisualScale(_pasteLayerVisual, clearMode ? new Vector3(0.84f, 0.84f, 1f) : Vector3.One, 210, MotionProfile.EnterCurve);
        AnimateVisualOpacity(_clearLayerVisual, clearMode ? 1f : 0f, 190, MotionProfile.EnterCurve);
        AnimateVisualScale(_clearLayerVisual, clearMode ? Vector3.One : new Vector3(0.84f, 0.84f, 1f), 210, MotionProfile.EnterCurve);
        ScheduleSettlementMark(gen, 220);
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic)
        {
            OnSettleImmediate();
            return;
        }

        if (!HasInput)
        {
            if (hovered)
            {
                Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, MotionProfile.SemanticHoverInDuration);
                AnimateVisualTranslation(_clipVisual, new Vector3(0f, -0.85f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
                AnimateVisualTranslation(_paperVisual, new Vector3(0f, -0.65f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            }
            else
            {
                var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
                AnimateVisualTranslation(_clipVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
                AnimateVisualTranslation(_paperVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
                ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
            }
            return;
        }

        if (hovered)
        {
            Controller.AdvanceGeneration(SemanticMotionPhase.Anticipation, MotionProfile.SemanticHoverInDuration);
            AnimateVisualRotation(_slashAVisual, 6f, MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualRotation(_slashBVisual, -6f, MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualScale(_clearLayerVisual, new Vector3(0.91f, 0.91f, 1f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
            AnimateVisualRotation(_slashAVisual, 0f, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualRotation(_slashBVisual, 0f, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualScale(_clearLayerVisual, Vector3.One, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 250);
        if (!HasInput)
        {
            CompositionVectorHelper.AnimateVector3Pulse(
                _paperVisual,
                "Translation",
                new Vector3(0f, 0.85f, 0f),
                Vector3.Zero,
                100,
                140,
                MotionProfile.EnterCurve,
                MotionProfile.NaturalExitCurve);
        }
        else
        {
            CompositionVectorHelper.AnimateVector3Pulse(
                _clearLayerVisual,
                "Scale",
                new Vector3(0.76f, 0.76f, 1f),
                Vector3.One,
                110,
                140,
                MotionProfile.EnterCurve,
                MotionProfile.NaturalExitCurve);
        }
        ScheduleSettlementMark(gen, 250);
    }

    protected override void OnSettleImmediate()
    {
        ResetMotionVisual(_clipVisual);
        ResetMotionVisual(_paperVisual);
        ResetMotionVisual(_slashAVisual);
        ResetMotionVisual(_slashBVisual);
        ApplyModeImmediate();
    }
}

/// <summary>
/// 复制功能语义图标（第 12.2 节）：?/// 前后纸片沿对角线分离展现层次结构，点击滑出叠合；真实复制成功时通过局部裁剪顺序绘制克制勾选反馈。?/// </summary>
public sealed class SemanticCopyIcon : SemanticIconBase
{
    private readonly Visual _backSheetVisual;
    private readonly Visual _frontSheetVisual;
    private readonly Visual _frontLinesVisual;
    private readonly Visual _checkGroupVisual;
    private readonly InsetClip? _checkClip;
    private long _resultSeq;

    public SemanticCopyIcon()
    {
        var backSheet = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.6, 4.3), (5.6, 3.1), (6.3, 2.3), (12.5, 2.3), (13.3, 3.1), (13.3, 10.2), (12.5, 11.0), (11.1, 11.0))));

        var frontSheet = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (2.7, 5.8), (3.5, 5.0), (9.9, 5.0), (10.7, 5.8), (10.7, 12.9), (9.9, 13.7), (3.5, 13.7), (2.7, 12.9))));

        var frontLines = CreateStrokePath(MakeGeometry(
            MakeLine(4.5, 8.2, 8.9, 8.2),
            MakeLine(4.5, 10.6, 7.9, 10.6)), strokeThickness: 0.95);

        var checkGroup = new Canvas { Width = 16, Height = 16 };
        var checkPath = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (4.3, 9.5), (6.0, 11.2), (9.3, 7.6))));
        checkGroup.Children.Add(checkPath);

        IconCanvas.Children.Add(backSheet);
        IconCanvas.Children.Add(frontSheet);
        IconCanvas.Children.Add(frontLines);
        IconCanvas.Children.Add(checkGroup);

        _backSheetVisual = PrepareMotionVisual(backSheet, 9.5, 6.7);
        _frontSheetVisual = PrepareMotionVisual(frontSheet, 6.7, 9.4);
        _frontLinesVisual = PrepareMotionVisual(frontLines, 6.7, 9.4);
        _checkGroupVisual = PrepareMotionVisual(checkGroup, 6.8, 9.4);
        _checkGroupVisual.Opacity = 0f;

        try
        {
            _checkClip = _checkGroupVisual.Compositor.CreateInsetClip(0f, 0f, 16f, 0f);
            _checkGroupVisual.Clip = _checkClip;
        }
        catch { }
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
            AnimateVisualTranslation(_backSheetVisual, new Vector3(0.68f, -0.68f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_frontSheetVisual, new Vector3(-0.55f, 0.55f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_frontLinesVisual, new Vector3(-0.55f, 0.55f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
            AnimateVisualTranslation(_backSheetVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_frontSheetVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_frontLinesVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 280);
        var rest = IsHostHovered ? new Vector3(-0.55f, 0.55f, 0f) : Vector3.Zero;
        CompositionVectorHelper.AnimateVector3Pulse(_frontSheetVisual, "Translation", new Vector3(-1.05f, 1.05f, 0f), rest, 110, 170, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        CompositionVectorHelper.AnimateVector3Pulse(_frontLinesVisual, "Translation", new Vector3(-1.05f, 1.05f, 0f), rest, 110, 170, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 290);
    }

    /// <summary>在真实复制完成后展示克制对勾描边绘制与自动归位，失败时不伪造成功状态。?/summary>
    public void NotifyCopyResult(bool success)
    {
        if (!success) return;
        var seq = Interlocked.Increment(ref _resultSeq);
        if (!ShouldAnimateSemantic) return;

        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Coordination, 1120);
        var holdMs = Motion.ScaledDuration(860);
        var checkOutMs = Motion.ScaledDuration(180);
        var linesInMs = Motion.ScaledDuration(200);
        var linesOutMs = Motion.ScaledDuration(110);
        var totalMs = Math.Max(holdMs + checkOutMs, holdMs + linesInMs);
        var checkCompositor = _checkGroupVisual.Compositor;
        var batch = checkCompositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (seq == Volatile.Read(ref _resultSeq)) Controller.MarkSettled(gen);
        };

        using (var linesOp = checkCompositor.CreateScalarKeyFrameAnimation())
        using (var outEase = Motion.CreateBezierEase(checkCompositor, MotionProfile.NaturalExitCurve))
        using (var inEase = Motion.CreateBezierEase(checkCompositor, MotionProfile.EnterCurve))
        {
            linesOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            linesOp.InsertKeyFrame(Math.Clamp(linesOutMs / (float)totalMs, 0.02f, 0.4f), 0.12f, outEase);
            linesOp.InsertKeyFrame(Math.Clamp(holdMs / (float)totalMs, 0.45f, 0.9f), 0.12f);
            linesOp.InsertKeyFrame(1f, 1f, inEase);
            linesOp.Duration = TimeSpan.FromMilliseconds(totalMs);
            linesOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _frontLinesVisual.StartAnimation("Opacity", linesOp);
        }

        using (var checkOp = checkCompositor.CreateScalarKeyFrameAnimation())
        using (var outEase = Motion.CreateBezierEase(checkCompositor, MotionProfile.NaturalExitCurve))
        {
            checkOp.InsertKeyFrame(0f, 1f);
            checkOp.InsertKeyFrame(Math.Clamp(holdMs / (float)totalMs, 0.45f, 0.9f), 1f);
            checkOp.InsertKeyFrame(1f, 0f, outEase);
            checkOp.Duration = TimeSpan.FromMilliseconds(holdMs + checkOutMs);
            checkOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _checkGroupVisual.StartAnimation("Opacity", checkOp);
        }

        if (_checkClip is not null)
        {
            _checkClip.StopAnimation("RightInset");
            _checkClip.RightInset = 12.2f;
            CompositionVectorHelper.AnimateScalar(
                _checkClip,
                "RightInset",
                0f,
                Motion.ScaledDuration(210),
                MotionProfile.EnterCurve,
                delayMs: Motion.ScaledDuration(50));
        }
        batch.End();
    }

    protected override void OnSettleImmediate()
    {
        Interlocked.Increment(ref _resultSeq);
        ResetMotionVisual(_backSheetVisual);
        ResetMotionVisual(_frontSheetVisual);
        ResetMotionVisual(_frontLinesVisual);
        ResetMotionVisual(_checkGroupVisual, opacity: 0f);
        if (_checkClip is not null)
        {
            try
            {
                _checkClip.StopAnimation("RightInset");
                _checkClip.RightInset = 16f;
            }
            catch { }
        }
    }

#if PERFORMANCE_PROBE
    internal void ProbeSetHover(bool hovered) => OnHostHoverChanged(hovered);
    internal void ProbeNotifySuccess() => NotifyCopyResult(true);
#endif
}

/// <summary>
/// 保存软盘图标（第 12.7 节）：?/// 拆分主体外壳、顶部滑动档片与内部数据块；真实保存成功后可展示克制确认反馈。?/// </summary>
public sealed class SemanticSaveIcon : SemanticIconBase
{
    private readonly Visual _shutterVisual;
    private readonly Visual _dataBlockVisual;
    private readonly Visual _checkGroupVisual;
    private readonly InsetClip? _checkClip;
    private long _saveSeq;

    public SemanticSaveIcon()
    {
        var body = CreateStrokePath(MakeGeometry(
            MakePolyline(true, false,
                (2.5, 3.1), (3.1, 2.5), (11.2, 2.5), (13.5, 4.8),
                (13.5, 12.9), (12.9, 13.5), (3.1, 13.5), (2.5, 12.9)),
            MakePolyline(false, false, (4.5, 13.5), (4.5, 8.7), (11.5, 8.7), (11.5, 13.5))));

        var shutter = CreateStrokePath(MakeGeometry(
            MakePolyline(false, false, (4.9, 2.5), (4.9, 5.6), (10.1, 5.6), (10.1, 2.5)),
            MakeLine(8.3, 3.4, 8.3, 4.7)), strokeThickness: 0.98);

        var dataBlock = CreateStrokePath(MakeGeometry(
            MakeLine(5.9, 10.4, 10.1, 10.4),
            MakeLine(5.9, 12.0, 8.9, 12.0)), strokeThickness: 0.95);

        var checkGroup = new Canvas { Width = 16, Height = 16 };
        var check = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.7, 11.1), (7.1, 12.4), (10.3, 9.6))));
        checkGroup.Children.Add(check);

        IconCanvas.Children.Add(body);
        IconCanvas.Children.Add(shutter);
        IconCanvas.Children.Add(dataBlock);
        IconCanvas.Children.Add(checkGroup);

        _shutterVisual = PrepareMotionVisual(shutter, 7.5, 4.0);
        _dataBlockVisual = PrepareMotionVisual(dataBlock, 8.0, 11.2);
        _checkGroupVisual = PrepareMotionVisual(checkGroup, 8.0, 11.0);
        _checkGroupVisual.Opacity = 0f;

        try
        {
            _checkClip = _checkGroupVisual.Compositor.CreateInsetClip(0f, 0f, 16f, 0f);
            _checkGroupVisual.Clip = _checkClip;
        }
        catch { }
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
            AnimateVisualTranslation(_shutterVisual, new Vector3(0.55f, 0f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
            AnimateVisualTranslation(_dataBlockVisual, new Vector3(0f, -0.65f, 0f), MotionProfile.SemanticHoverInDuration, MotionProfile.EnterCurve);
        }
        else
        {
            var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Settlement, MotionProfile.SemanticHoverOutDuration);
            AnimateVisualTranslation(_shutterVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            AnimateVisualTranslation(_dataBlockVisual, Vector3.Zero, MotionProfile.SemanticHoverOutDuration, MotionProfile.NaturalExitCurve);
            ScheduleSettlementMark(gen, MotionProfile.SemanticHoverOutDuration);
        }
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 260);
        CompositionVectorHelper.AnimateVector3Pulse(
            _dataBlockVisual,
            "Translation",
            new Vector3(0f, 0.50f, 0f),
            new Vector3(0f, IsHostHovered ? -0.45f : 0f, 0f),
            110,
            150,
            MotionProfile.EnterCurve,
            MotionProfile.NaturalExitCurve);
        AnimateVisualTranslation(_shutterVisual, Vector3.Zero, 150, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 260);
    }

    /// <summary>在真实保存成功后展示短暂确认勾线并自然恢复静态外观。?/summary>
    public void NotifySaveResult(bool success)
    {
        if (!success) return;
        var seq = Interlocked.Increment(ref _saveSeq);
        if (!ShouldAnimateSemantic) return;

        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Coordination, 1050);
        var holdMs = Motion.ScaledDuration(800);
        var checkOutMs = Motion.ScaledDuration(180);
        var linesInMs = Motion.ScaledDuration(200);
        var linesOutMs = Motion.ScaledDuration(100);
        var totalMs = Math.Max(holdMs + checkOutMs, holdMs + linesInMs);
        var c = _checkGroupVisual.Compositor;
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (seq == Volatile.Read(ref _saveSeq)) Controller.MarkSettled(gen);
        };

        using (var dataOp = c.CreateScalarKeyFrameAnimation())
        using (var outEase = Motion.CreateBezierEase(c, MotionProfile.NaturalExitCurve))
        using (var inEase = Motion.CreateBezierEase(c, MotionProfile.EnterCurve))
        {
            dataOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            dataOp.InsertKeyFrame(Math.Clamp(linesOutMs / (float)totalMs, 0.02f, 0.4f), 0.12f, outEase);
            dataOp.InsertKeyFrame(Math.Clamp(holdMs / (float)totalMs, 0.45f, 0.9f), 0.12f);
            dataOp.InsertKeyFrame(1f, 1f, inEase);
            dataOp.Duration = TimeSpan.FromMilliseconds(totalMs);
            dataOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _dataBlockVisual.StartAnimation("Opacity", dataOp);
        }

        using (var checkOp = c.CreateScalarKeyFrameAnimation())
        using (var outEase = Motion.CreateBezierEase(c, MotionProfile.NaturalExitCurve))
        {
            checkOp.InsertKeyFrame(0f, 1f);
            checkOp.InsertKeyFrame(Math.Clamp(holdMs / (float)totalMs, 0.45f, 0.9f), 1f);
            checkOp.InsertKeyFrame(1f, 0f, outEase);
            checkOp.Duration = TimeSpan.FromMilliseconds(holdMs + checkOutMs);
            checkOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _checkGroupVisual.StartAnimation("Opacity", checkOp);
        }

        if (_checkClip is not null)
        {
            _checkClip.StopAnimation("RightInset");
            _checkClip.RightInset = 11.0f;
            CompositionVectorHelper.AnimateScalar(
                _checkClip,
                "RightInset",
                0f,
                Motion.ScaledDuration(200),
                MotionProfile.EnterCurve,
                delayMs: Motion.ScaledDuration(40));
        }
        batch.End();
    }

    protected override void OnSettleImmediate()
    {
        Interlocked.Increment(ref _saveSeq);
        ResetMotionVisual(_shutterVisual);
        ResetMotionVisual(_dataBlockVisual);
        ResetMotionVisual(_checkGroupVisual, opacity: 0f);
        if (_checkClip is not null)
        {
            try
            {
                _checkClip.StopAnimation("RightInset");
                _checkClip.RightInset = 16f;
            }
            catch { }
        }
    }
}

/// <summary>
/// 复制文件路径矢量图标（16 DIP 画框 / 1.05 DIP 细线描边）：文档边框内嵌路径斜杠与光标底线，真实复制成功时呈现克制对勾。
/// </summary>
public sealed class SemanticCopyPathIcon : SemanticIconBase
{
    private readonly Visual _frameVisual;
    private readonly Visual _pathGlyphVisual;
    private readonly Visual _checkVisual;
    private readonly InsetClip? _checkClip;
    private long _resultSeq;

    public SemanticCopyPathIcon()
    {
        var frame = CreateStrokePath(MakeGeometry(MakePolyline(true, false,
            (3.0, 3.0), (3.8, 2.2), (10.6, 2.2), (13.0, 4.6),
            (13.0, 13.0), (12.2, 13.8), (3.8, 13.8), (3.0, 13.0))));

        var pathGlyph = CreateStrokePath(MakeGeometry(
            MakeLine(5.4, 10.6, 8.2, 5.8),
            MakeLine(8.3, 10.6, 11.0, 10.6)), strokeThickness: 0.98);

        var checkGroup = new Canvas { Width = 16, Height = 16 };
        var checkPath = CreateStrokePath(MakeGeometry(MakePolyline(false, false,
            (5.0, 8.8), (7.1, 10.9), (11.2, 6.4))));
        checkGroup.Children.Add(checkPath);

        IconCanvas.Children.Add(frame);
        IconCanvas.Children.Add(pathGlyph);
        IconCanvas.Children.Add(checkGroup);

        _frameVisual = PrepareMotionVisual(frame, 8.0, 8.0);
        _pathGlyphVisual = PrepareMotionVisual(pathGlyph, 8.2, 8.2);
        _checkVisual = PrepareMotionVisual(checkGroup, 8.0, 8.5);
        _checkVisual.Opacity = 0f;

        try
        {
            _checkClip = _checkVisual.Compositor.CreateInsetClip(0f, 0f, 16f, 0f);
            _checkVisual.Clip = _checkClip;
        }
        catch { }
    }

    protected override void OnHostHoverChanged(bool hovered)
    {
        if (!ShouldAnimateSemantic) { OnSettleImmediate(); return; }
        var duration = hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration;
        var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
        var gen = Controller.AdvanceGeneration(hovered ? SemanticMotionPhase.Anticipation : SemanticMotionPhase.Settlement, duration);
        AnimateVisualTranslation(_pathGlyphVisual, hovered ? new Vector3(0.45f, -0.35f, 0f) : Vector3.Zero, duration, curve);
        if (!hovered) ScheduleSettlementMark(gen, duration);
    }

    protected override void OnHostPressed()
    {
        if (!ShouldAnimateSemantic) return;
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Action, 240);
        CompositionVectorHelper.AnimateVector3Pulse(_frameVisual, "Translation", new Vector3(0f, 0.45f, 0f), Vector3.Zero, 100, 140, MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
        ScheduleSettlementMark(gen, 240);
    }

    /// <summary>在真实路径文本写入剪贴板成功后展示克制确认勾线并自然恢复静态外观。</summary>
    public void NotifyCopyResult(bool success)
    {
        if (!success) return;
        var seq = Interlocked.Increment(ref _resultSeq);
        if (!ShouldAnimateSemantic) return;

        var holdMs = Motion.ScaledDuration(820);
        var checkOutMs = Motion.ScaledDuration(180);
        var glyphInMs = Motion.ScaledDuration(200);
        var glyphOutMs = Motion.ScaledDuration(100);
        var totalMs = Math.Max(holdMs + checkOutMs, holdMs + glyphInMs);
        var gen = Controller.AdvanceGeneration(SemanticMotionPhase.Coordination, totalMs);
        var c = _checkVisual.Compositor;
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (seq == Volatile.Read(ref _resultSeq)) Controller.MarkSettled(gen);
        };

        using (var glyphOp = c.CreateScalarKeyFrameAnimation())
        using (var outEase = Motion.CreateBezierEase(c, MotionProfile.NaturalExitCurve))
        using (var inEase = Motion.CreateBezierEase(c, MotionProfile.EnterCurve))
        {
            glyphOp.InsertExpressionKeyFrame(0f, "this.StartingValue");
            glyphOp.InsertKeyFrame(Math.Clamp(glyphOutMs / (float)totalMs, 0.02f, 0.4f), 0.12f, outEase);
            glyphOp.InsertKeyFrame(Math.Clamp(holdMs / (float)totalMs, 0.45f, 0.9f), 0.12f);
            glyphOp.InsertKeyFrame(1f, 1f, inEase);
            glyphOp.Duration = TimeSpan.FromMilliseconds(totalMs);
            glyphOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _pathGlyphVisual.StartAnimation("Opacity", glyphOp);
        }

        using (var checkOp = c.CreateScalarKeyFrameAnimation())
        using (var outEase = Motion.CreateBezierEase(c, MotionProfile.NaturalExitCurve))
        {
            checkOp.InsertKeyFrame(0f, 1f);
            checkOp.InsertKeyFrame(Math.Clamp(holdMs / (float)totalMs, 0.45f, 0.9f), 1f);
            checkOp.InsertKeyFrame(1f, 0f, outEase);
            checkOp.Duration = TimeSpan.FromMilliseconds(holdMs + checkOutMs);
            checkOp.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            _checkVisual.StartAnimation("Opacity", checkOp);
        }

        if (_checkClip is not null)
        {
            _checkClip.StopAnimation("RightInset");
            _checkClip.RightInset = 12f;
            CompositionVectorHelper.AnimateScalar(
                _checkClip,
                "RightInset",
                0f,
                Motion.ScaledDuration(200),
                MotionProfile.EnterCurve,
                delayMs: Motion.ScaledDuration(40));
        }
        batch.End();
    }

    protected override void OnSettleImmediate()
    {
        Interlocked.Increment(ref _resultSeq);
        ResetMotionVisual(_frameVisual);
        ResetMotionVisual(_pathGlyphVisual);
        ResetMotionVisual(_checkVisual, opacity: 0f);
        if (_checkClip is not null)
        {
            try
            {
                _checkClip.StopAnimation("RightInset");
                _checkClip.RightInset = 16f;
            }
            catch { }
        }
    }
}
