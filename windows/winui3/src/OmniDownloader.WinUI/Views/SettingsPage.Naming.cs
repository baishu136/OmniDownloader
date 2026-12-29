using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;

namespace OmniDownloader.WinUI.Views;

public sealed partial class SettingsPage
{
    private const double NamingDragThreshold = 4.0;
    private static readonly SolidColorBrush LightDragBg = new(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkDragBg = new(Color.FromArgb(0xFF, 0x25, 0x28, 0x2E));
    private static readonly SolidColorBrush LightDragBorder = new(Color.FromArgb(0x2E, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush DarkDragBorder = new(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));

    private DefaultNamingFieldItemVm? _draggedField;
    private int _insertionSlot = -1;

    private Border? _pointerCard;
    private FrameworkElement? _pointerContainer;
    private DefaultNamingFieldItemVm? _pointerField;
    private Brush? _pointerOrigBg;
    private Brush? _pointerOrigBorder;
    private int _pointerOrigIndex = -1;
    private int _pointerTargetIndex = -1;
    private double _pointerStartY;
    private double _pointerOrigTop;
    private double _pointerRowHeight;
    private double _pointerRowStride;
    private double[] _pointerRowMids = [];
    private bool _pointerDragging;
    private bool _pointerOverCandidate;
    private bool _pointerSettling;
    private long _settleVersion;
    private ThemeShadow? _dragShadow;

    private DefaultNamingFieldItemVm? _candField;
    private FrameworkElement? _candChipHost;
    private UIElement? _candChipButton;
    private Border? _candProxy;
    private FontIcon? _candProxyHandle;
    private TextBlock? _candProxyLabel;
    private StackPanel? _candProxyActions;
    private Point _candPressInOverlay;
    private Rect _candStartRect;
    private double _candAnchorX;
    private double _candAnchorY;
    private double _candLabelStartLeft;
    private double _candOrderOriginX;
    private double _candOrderOriginY;
    private double _candActiveCardW;
    private double _candActiveCardH;
    private double _candRowStride;
    private bool _candDragging;
    private bool _candMorphed;
    private bool _candSettling;
    private bool _candRenderHooked;
    private int _candSlot = -1;
    private Point _candPointerInOverlay;
    private float _candMorphProgress;
    private float _candMorphStart;
    private float _candMorphTarget;
    private long _candMorphStartTicks;
    private double _candMorphDurationMs;
    private Point _candSettleFrom;
    private Point _candSettleTo;
    private bool _candSettleCommit;
    private int _candSettleSlot = -1;
    private long _candSettleStartTicks;
    private double _candSettleDurationMs;
    private long _candVersion;

    private void NamingCandidateChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DefaultNamingFieldItemVm field } && _draggedField is null && _pointerField is null && _candField is null)
            NamingVm.AddCandidate(field.Key);
    }

    private void NamingCandidate_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerSettling || _candSettling || sender is not Border { Tag: DefaultNamingFieldItemVm field } hitBorder) return;
        if (FindName(nameof(NamingDragOverlay)) is not Canvas overlay) return;
        var pt = e.GetCurrentPoint(overlay);
        if (pt.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed) return;

        var host = VisualTreeHelper.GetParent(hitBorder) as FrameworkElement ?? hitBorder;
        var chipPos = host.TransformToVisual(overlay).TransformPoint(new Point());
        var startRect = new Rect(chipPos.X, chipPos.Y, Math.Max(host.ActualWidth, 40), Math.Max(host.ActualHeight, 28));

        _candField = field;
        _candChipHost = host;
        _candChipButton = host is Grid g && g.Children.Count > 0 ? g.Children[0] : null;
        _candPressInOverlay = pt.Position;
        _candPointerInOverlay = pt.Position;
        _candStartRect = startRect;
        _candAnchorX = Math.Clamp(pt.Position.X - startRect.X, 0, startRect.Width);
        _candAnchorY = Math.Clamp(pt.Position.Y - startRect.Y, 0, startRect.Height);
        _candDragging = false;
        _candMorphed = false;
        _candSlot = -1;

        hitBorder.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void BeginCandidateProxyDrag()
    {
        if (_candField is not { } field || FindName(nameof(NamingDragOverlay)) is not Canvas overlay) return;
        _candDragging = true;
        Interlocked.Increment(ref _candVersion);

        var zoneRef = NamingOrder.ActualHeight > 0 ? (FrameworkElement)NamingOrder : NamingOrderZone;
        var orderOrigin = zoneRef.TransformToVisual(overlay).TransformPoint(new Point());
        _candOrderOriginX = orderOrigin.X;
        _candOrderOriginY = orderOrigin.Y;
        _candActiveCardW = Math.Max(zoneRef.ActualWidth, _candStartRect.Width);
        if (NamingOrder.ContainerFromIndex(0) is FrameworkElement firstRow && firstRow.ActualHeight > 8)
        {
            _candRowStride = firstRow.ActualHeight;
            _candActiveCardH = Math.Max(firstRow.ActualHeight - 8, 34);
        }
        else
        {
            _candRowStride = 44;
            _candActiveCardH = 38;
        }

        var isDark = ActualTheme == ElementTheme.Dark;
        var fgBrush = (NamingDefaultBodyGrid.Resources.TryGetValue("TextFillColorSecondaryBrush", out var rb) ? rb : null) as Brush
                      ?? (Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out var ab) ? ab : null) as Brush;
        var handle = new FontIcon
        {
            Glyph = "\uE76F",
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Opacity = 0
        };
        if (fgBrush is not null) handle.Foreground = fgBrush;
        var label = new TextBlock
        {
            Text = field.Label,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _candLabelStartLeft = Math.Max(8, (_candStartRect.Width - label.DesiredSize.Width) * 0.5);
        label.Margin = new Thickness(_candLabelStartLeft, 0, 0, 0);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Opacity = 0,
            Children =
            {
                new Border { Width = 24, Height = 24, Child = new FontIcon { Glyph = "\uE70E", FontSize = 11 } },
                new Border { Width = 24, Height = 24, Child = new FontIcon { Glyph = "\uE70D", FontSize = 11 } },
                new Border { Width = 24, Height = 24, Child = new FontIcon { Glyph = "\uE711", FontSize = 11 } }
            }
        };

        var grid = new Grid();
        grid.Children.Add(handle);
        grid.Children.Add(label);
        grid.Children.Add(actions);

        _dragShadow ??= new ThemeShadow();
        var proxy = new Border
        {
            Width = _candStartRect.Width,
            Height = _candStartRect.Height,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = isDark ? DarkDragBg : LightDragBg,
            BorderBrush = isDark ? DarkDragBorder : LightDragBorder,
            Shadow = _dragShadow,
            Child = grid,
            IsHitTestVisible = false,
            Translation = new Vector3(0, 0, 20f)
        };

        _candProxy = proxy;
        _candProxyHandle = handle;
        _candProxyLabel = label;
        _candProxyActions = actions;
        _candMorphProgress = 0f;
        _candMorphStart = 0f;
        _candMorphTarget = 0f;

        overlay.Children.Clear();
        overlay.Children.Add(proxy);
        ApplyCandidateProxyVisual(0f, _candStartRect.X, _candStartRect.Y);

        if (_candChipButton is not null)
        {
            if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
            {
                var bv = ElementCompositionPreview.GetElementVisual(_candChipButton);
                CompositionVectorHelper.AnimateScalar(bv, "Opacity", 0.3f, Motion.ScaledDuration(MotionProfile.NamingDragFadeDuration), MotionProfile.FadeOutCurve);
            }
            else
            {
                _candChipButton.Opacity = 0.3;
            }
        }
    }

    private void NamingCandidate_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_candField is null || _candSettling) return;
        if (FindName(nameof(NamingDragOverlay)) is not Canvas overlay) return;
        var pt = e.GetCurrentPoint(overlay).Position;
        _candPointerInOverlay = pt;

        if (!_candDragging)
        {
            var dx = pt.X - _candPressInOverlay.X;
            var dy = pt.Y - _candPressInOverlay.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < NamingDragThreshold) return;
            BeginCandidateProxyDrag();
        }

        // 进入已选区底部下方 28px 时触发形变为完整卡片；向下退出至 48px 时平滑缩回芯片（迟滞防抖）
        var pointerYInOrder = NamingOrder.ActualHeight > 0
            ? e.GetCurrentPoint(NamingOrder).Position.Y
            : e.GetCurrentPoint(NamingOrderZone).Position.Y;
        var enterThreshold = NamingOrder.ActualHeight > 0 ? NamingOrder.ActualHeight + 28.0 : NamingOrderZone.ActualHeight + 24.0;
        var exitThreshold = enterThreshold + 20.0;
        var wantMorph = _candMorphed ? pointerYInOrder <= exitThreshold : pointerYInOrder <= enterThreshold;

        if (wantMorph != _candMorphed)
        {
            _candMorphed = wantMorph;
            StartCandidateMorph(wantMorph ? 1f : 0f);
            if (!wantMorph)
            {
                _candSlot = -1;
                ShowNamingGap(-1);
            }
        }

        if (_candMorphed)
        {
            var slot = NamingSlotFromY(pointerYInOrder);
            if (slot != _candSlot)
            {
                _candSlot = slot;
                ShowNamingGap(slot);
            }
        }

        if (!_candRenderHooked)
        {
            var pos = ComputeCandidateProxyTargetPosition(_candMorphProgress);
            ApplyCandidateProxyVisual(_candMorphProgress, pos.X, pos.Y);
        }
        e.Handled = true;
    }

    private int NamingSlotFromY(double yInOrder)
    {
        for (var i = 0; i < NamingVm.ActiveFields.Count; i++)
        {
            if (NamingOrder.ContainerFromIndex(i) is not FrameworkElement row) continue;
            var top = row.TransformToVisual(NamingOrder).TransformPoint(new Point()).Y;
            if (yInOrder < top + row.ActualHeight * 0.5) return i;
        }
        return NamingVm.ActiveFields.Count;
    }

    private Point ComputeCandidateProxyTargetPosition(float t)
    {
        var chipLeft = _candPointerInOverlay.X - _candAnchorX;
        var chipTop = _candPointerInOverlay.Y - _candAnchorY;
        var cardLeft = _candOrderOriginX;
        var cardTop = _candPointerInOverlay.Y - _candActiveCardH * 0.5;
        return new Point(chipLeft + (cardLeft - chipLeft) * t, chipTop + (cardTop - chipTop) * t);
    }

    private void StartCandidateMorph(float target)
    {
        _candMorphStart = _candMorphProgress;
        _candMorphTarget = target;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            _candMorphProgress = target;
            var pos = ComputeCandidateProxyTargetPosition(target);
            ApplyCandidateProxyVisual(target, pos.X, pos.Y);
            return;
        }
        _candMorphStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _candMorphDurationMs = Math.Max(80, Motion.ScaledDuration(190));
        EnsureCandidateRenderHook();
    }

    private void ApplyCandidateProxyVisual(float t, double left, double top)
    {
        if (_candProxy is not { } proxy) return;
        var clamped = Math.Clamp(t, 0f, 1f);
        var w = _candStartRect.Width + (_candActiveCardW - _candStartRect.Width) * clamped;
        var h = _candStartRect.Height + (_candActiveCardH - _candStartRect.Height) * clamped;
        proxy.Width = Math.Max(16, w);
        proxy.Height = Math.Max(16, h);
        proxy.CornerRadius = new CornerRadius(6 + clamped);
        Canvas.SetLeft(proxy, left);
        Canvas.SetTop(proxy, top);

        if (_candProxyHandle is not null)
        {
            _candProxyHandle.Opacity = Math.Clamp((clamped - 0.15f) / 0.7f, 0f, 1f);
            _candProxyHandle.Translation = new Vector3((1f - clamped) * -6f, 0, 0);
        }
        if (_candProxyLabel is not null)
        {
            _candProxyLabel.FontSize = 13 + clamped;
            var marginLeft = _candLabelStartLeft + (34.0 - _candLabelStartLeft) * clamped;
            var rightPad = 6.0 + 78.0 * clamped;
            _candProxyLabel.Margin = new Thickness(marginLeft, 0, rightPad, 0);
        }
        if (_candProxyActions is not null)
        {
            _candProxyActions.Opacity = Math.Clamp((clamped - 0.25f) / 0.75f, 0f, 1f);
            _candProxyActions.Translation = new Vector3((1f - clamped) * 8f, 0, 0);
        }
    }

    private void NamingCandidate_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_candField is null || _candSettling) return;
        if (sender is UIElement ui) ui.ReleasePointerCapture(e.Pointer);
        FinishCandidateDrag(commit: true);
        e.Handled = true;
    }

    private void NamingCandidate_PointerCanceled(object sender, PointerRoutedEventArgs e) =>
        FinishCandidateDrag(commit: false);

    private void NamingCandidate_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_candField is not null && !_candSettling) FinishCandidateDrag(commit: true);
    }

    private void FinishCandidateDrag(bool commit)
    {
        if (_candField is not { } field) return;
        if (!_candDragging)
        {
            _candField = null;
            _candChipHost = null;
            _candChipButton = null;
            if (commit) NamingVm.AddCandidate(field.Key);
            return;
        }

        var doCommit = commit && _candMorphed;
        var slot = Math.Clamp(_candSlot < 0 ? NamingVm.ActiveFields.Count : _candSlot, 0, NamingVm.ActiveFields.Count);
        var fromPos = _candProxy is not null
            ? new Point(Canvas.GetLeft(_candProxy), Canvas.GetTop(_candProxy))
            : ComputeCandidateProxyTargetPosition(_candMorphProgress);
        var toPos = doCommit
            ? new Point(_candOrderOriginX, _candOrderOriginY + slot * _candRowStride + 4.0)
            : new Point(_candStartRect.X, _candStartRect.Y);

        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || _candProxy is null)
        {
            CommitCandidateDragEnd(field, doCommit, slot);
            return;
        }

        _candSettling = true;
        _candSettleCommit = doCommit;
        _candSettleSlot = slot;
        _candSettleFrom = fromPos;
        _candSettleTo = toPos;
        _candMorphStart = _candMorphProgress;
        _candMorphTarget = doCommit ? 1f : 0f;
        _candSettleStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _candSettleDurationMs = Math.Max(90, Motion.ScaledDuration(doCommit ? 170 : 150));
        EnsureCandidateRenderHook();
    }

    private void EnsureCandidateRenderHook()
    {
        if (_candRenderHooked) return;
        _candRenderHooked = true;
        CompositionTarget.Rendering += CandidateDrag_Rendering;
    }

    private void UnhookCandidateRenderHook()
    {
        if (!_candRenderHooked) return;
        _candRenderHooked = false;
        CompositionTarget.Rendering -= CandidateDrag_Rendering;
    }

    private void CandidateDrag_Rendering(object? sender, object e)
    {
        if (_candProxy is null || _candField is not { } field)
        {
            CleanupCandidateDragOverlay();
            return;
        }

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_candSettling)
        {
            var elapsedMs = (now - _candSettleStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var raw = Math.Clamp(elapsedMs / _candSettleDurationMs, 0.0, 1.0);
            var eased = (float)(1.0 - Math.Pow(1.0 - raw, 3.0));
            _candMorphProgress = _candMorphStart + (_candMorphTarget - _candMorphStart) * eased;
            var x = _candSettleFrom.X + (_candSettleTo.X - _candSettleFrom.X) * eased;
            var y = _candSettleFrom.Y + (_candSettleTo.Y - _candSettleFrom.Y) * eased;
            ApplyCandidateProxyVisual(_candMorphProgress, x, y);
            if (raw >= 1.0)
            {
                CommitCandidateDragEnd(field, _candSettleCommit, _candSettleSlot);
            }
            return;
        }

        var morphElapsedMs = (now - _candMorphStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var mRaw = Math.Clamp(morphElapsedMs / _candMorphDurationMs, 0.0, 1.0);
        var mEased = (float)(1.0 - Math.Pow(1.0 - mRaw, 3.0));
        _candMorphProgress = _candMorphStart + (_candMorphTarget - _candMorphStart) * mEased;
        var pos = ComputeCandidateProxyTargetPosition(_candMorphProgress);
        ApplyCandidateProxyVisual(_candMorphProgress, pos.X, pos.Y);
        if (mRaw >= 1.0)
        {
            UnhookCandidateRenderHook();
        }
    }

    private void CommitCandidateDragEnd(DefaultNamingFieldItemVm field, bool commit, int slot)
    {
        var btn = _candChipButton;
        UnhookCandidateRenderHook();
        if (FindName(nameof(NamingDragOverlay)) is Canvas overlay) overlay.Children.Clear();
        _candProxy = null;
        _candProxyHandle = null;
        _candProxyLabel = null;
        _candProxyActions = null;
        _candField = null;
        _candChipHost = null;
        _candChipButton = null;
        _candDragging = false;
        _candMorphed = false;
        _candSettling = false;
        _candSlot = -1;

        if (btn is not null)
        {
            var bv = ElementCompositionPreview.GetElementVisual(btn);
            bv.StopAnimation("Opacity");
            bv.Opacity = 1f;
            btn.Opacity = 1;
        }

        if (commit)
        {
            // 落盘瞬间短暂关闭 RepositionThemeTransition 并清理让位偏移，避免与无缝代理重合后再跳帧
            var savedTransitions = NamingOrder.ItemContainerTransitions;
            NamingOrder.ItemContainerTransitions = null;
            ShowNamingGap(-1);
            ClearAllCardTransforms();
            NamingVm.PlaceField(field, slot);
            DispatcherQueue?.TryEnqueue(() => NamingOrder.ItemContainerTransitions = savedTransitions);
        }
        else
        {
            ShowNamingGap(-1);
        }
    }

    private void CleanupCandidateDragOverlay()
    {
        Interlocked.Increment(ref _candVersion);
        UnhookCandidateRenderHook();
        if (_candChipButton is not null)
        {
            var bv = ElementCompositionPreview.GetElementVisual(_candChipButton);
            bv.StopAnimation("Opacity");
            bv.Opacity = 1f;
            _candChipButton.Opacity = 1;
        }
        if (FindName(nameof(NamingDragOverlay)) is Canvas overlay) overlay.Children.Clear();
        _candProxy = null;
        _candProxyHandle = null;
        _candProxyLabel = null;
        _candProxyActions = null;
        _candField = null;
        _candChipHost = null;
        _candChipButton = null;
        _candDragging = false;
        _candMorphed = false;
        _candSettling = false;
        _candSlot = -1;
        if (_pointerField is null) ShowNamingGap(-1);
    }

    private static bool IsInsideButton(DependencyObject? src, DependencyObject stopAt)
    {
        var cur = src;
        while (cur is not null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void NamingActiveCard_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerSettling || sender is not Border { Tag: DefaultNamingFieldItemVm field } card) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject, card)) return;
        var pt = e.GetCurrentPoint(NamingOrder);
        if (pt.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed) return;

        var origIdx = NamingVm.ActiveFields.IndexOf(field);
        if (origIdx < 0) return;
        if (NamingOrder.ContainerFromIndex(origIdx) is not FrameworkElement container) return;

        // 仅在按下瞬间采样未偏移容器的几何中线，拖动全程不改集合以免破坏 PointerCapture
        var count = NamingVm.ActiveFields.Count;
        var tops = new double[count];
        var mids = new double[count];
        var heights = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (NamingOrder.ContainerFromIndex(i) is not FrameworkElement row) continue;
            tops[i] = row.TransformToVisual(NamingOrder).TransformPoint(new Point()).Y;
            heights[i] = row.ActualHeight;
            mids[i] = tops[i] + heights[i] / 2.0;
        }
        var stride = count > 1 && origIdx < count - 1
            ? tops[origIdx + 1] - tops[origIdx]
            : (count > 1 ? tops[origIdx] - tops[origIdx - 1] : Math.Max(heights[origIdx], 42.0));

        _pointerCard = card;
        _pointerContainer = container;
        _pointerField = field;
        _pointerOrigBg = card.Background;
        _pointerOrigBorder = card.BorderBrush;
        _pointerOrigIndex = origIdx;
        _pointerTargetIndex = origIdx;
        _pointerStartY = pt.Position.Y;
        _pointerOrigTop = tops[origIdx];
        _pointerRowHeight = heights[origIdx];
        _pointerRowStride = Math.Max(stride, 36.0);
        _pointerRowMids = mids;
        _pointerDragging = false;
        _pointerOverCandidate = false;

        card.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void BeginPointerLift()
    {
        if (_pointerCard is not { } card || _pointerContainer is not { } container) return;
        _pointerDragging = true;
        Interlocked.Increment(ref _settleVersion);

        Canvas.SetZIndex(container, 100);
        var isDark = ActualTheme == ElementTheme.Dark;
        card.Background = isDark ? DarkDragBg : LightDragBg;
        card.BorderBrush = isDark ? DarkDragBorder : LightDragBorder;
        card.CenterPoint = new Vector3((float)card.ActualWidth * 0.5f, (float)card.ActualHeight * 0.5f, 0f);
        _dragShadow ??= new ThemeShadow();
        card.Shadow = _dragShadow;
        card.TranslationTransition = null;
        card.ScaleTransition = Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off
            ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(MotionProfile.NamingDragFadeDuration)) }
            : null;
        card.Scale = new Vector3(1.012f, 1.012f, 1f);
        NamingInsertionLine.Visibility = Visibility.Collapsed;
    }

    private void NamingActiveCard_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerCard is not { } card || _pointerField is null) return;
        var posInOrder = e.GetCurrentPoint(NamingOrder).Position;
        var deltaY = posInOrder.Y - _pointerStartY;
        if (!_pointerDragging)
        {
            if (Math.Abs(deltaY) < NamingDragThreshold) return;
            BeginPointerLift();
        }

        var minDelta = -_pointerOrigTop - 8.0;
        var posInCand = e.GetCurrentPoint(NamingCandidateZone).Position;
        var overCand = posInCand.Y >= -6.0 &&
                       posInCand.Y <= NamingCandidateZone.ActualHeight + 24.0 &&
                       posInCand.X >= -24.0 &&
                       posInCand.X <= NamingCandidateZone.ActualWidth + 24.0;
        var maxDelta = Math.Max(0, NamingOrder.ActualHeight + NamingCandidateZone.ActualHeight - _pointerOrigTop);
        var clampedDelta = Math.Clamp(deltaY, minDelta, maxDelta);
        card.Translation = new Vector3(0, (float)clampedDelta, 20f);

        if (overCand != _pointerOverCandidate)
        {
            _pointerOverCandidate = overCand;
            card.CenterPoint = new Vector3((float)card.ActualWidth * 0.5f, (float)card.ActualHeight * 0.5f, 0f);
            card.Scale = overCand ? new Vector3(0.95f, 0.95f, 1f) : new Vector3(1.012f, 1.012f, 1f);
            if (Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
            {
                var targetColor = (NamingInsertionLine.Background as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.DodgerBlue;
                if (NamingCandidateZone.BorderBrush is not SolidColorBrush zoneBrush)
                {
                    zoneBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, targetColor.R, targetColor.G, targetColor.B));
                    NamingCandidateZone.BorderBrush = zoneBrush;
                }
                Motion.AnimateColor(
                    zoneBrush,
                    overCand ? targetColor : Windows.UI.Color.FromArgb(0, targetColor.R, targetColor.G, targetColor.B),
                    animate: true,
                    duration: Motion.ScaledDuration(MotionProfile.NamingCandidateBorderDuration));
            }
            else
            {
                NamingCandidateZone.BorderBrush = overCand ? NamingInsertionLine.Background : null;
            }
        }

        if (overCand)
        {
            ShiftSiblingsForRemoval(_pointerOrigIndex);
            _pointerTargetIndex = _pointerOrigIndex;
        }
        else
        {
            var draggedCenter = _pointerOrigTop + _pointerRowHeight / 2.0 + clampedDelta;
            var target = _pointerOrigIndex;
            for (var i = 0; i < _pointerRowMids.Length; i++)
            {
                if (i < _pointerOrigIndex && draggedCenter < _pointerRowMids[i] && i < target) target = i;
                else if (i > _pointerOrigIndex && draggedCenter > _pointerRowMids[i] && i > target) target = i;
            }
            if (target != _pointerTargetIndex)
            {
                _pointerTargetIndex = target;
                ShiftSiblingsForTarget(_pointerOrigIndex, target);
            }
            else if (ShiftSiblingsNeededAfterCandidateExit())
            {
                ShiftSiblingsForTarget(_pointerOrigIndex, target);
            }
        }
        e.Handled = true;
    }

    private bool _candidateExitNeedsRefresh;

    private bool ShiftSiblingsNeededAfterCandidateExit()
    {
        if (!_candidateExitNeedsRefresh) return false;
        _candidateExitNeedsRefresh = false;
        return true;
    }

    private Vector3Transition? MakeReorderTransition(int fullMs = 175) =>
        Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off
            ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(fullMs)) }
            : null;

    private UIElement? GetActiveCard(int index)
    {
        if (NamingOrder.ContainerFromIndex(index) is not DependencyObject container ||
            VisualTreeHelper.GetChildrenCount(container) == 0) return null;
        return VisualTreeHelper.GetChild(container, 0) as UIElement;
    }

    private void ShiftSiblingsForRemoval(int origIdx)
    {
        _candidateExitNeedsRefresh = true;
        var shift = -(float)_pointerRowStride;
        var transition = MakeReorderTransition();
        for (var i = 0; i < NamingVm.ActiveFields.Count; i++)
        {
            if (i == origIdx || GetActiveCard(i) is not { } sibling) continue;
            sibling.TranslationTransition = transition;
            sibling.Translation = new Vector3(0, i > origIdx ? shift : 0, 0);
        }
    }

    private void ShiftSiblingsForTarget(int origIdx, int targetIdx)
    {
        var stride = (float)_pointerRowStride;
        var transition = MakeReorderTransition();
        for (var i = 0; i < NamingVm.ActiveFields.Count; i++)
        {
            if (i == origIdx || GetActiveCard(i) is not { } sibling) continue;
            var offset = 0f;
            if (targetIdx > origIdx && i > origIdx && i <= targetIdx) offset = -stride;
            else if (targetIdx < origIdx && i >= targetIdx && i < origIdx) offset = stride;
            sibling.TranslationTransition = transition;
            sibling.Translation = new Vector3(0, offset, 0);
        }
    }

    private void NamingActiveCard_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerCard is not { } card) return;
        card.ReleasePointerCapture(e.Pointer);
        FinishPointerDrag(commit: true);
        e.Handled = true;
    }

    private void NamingActiveCard_PointerCanceled(object sender, PointerRoutedEventArgs e) =>
        FinishPointerDrag(commit: false);

    private void NamingActiveCard_PointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        FinishPointerDrag(commit: true);

    private async void FinishPointerDrag(bool commit)
    {
        if (_pointerCard is not { } card || _pointerField is not { } field) return;
        var container = _pointerContainer;
        var origBg = _pointerOrigBg;
        var origBorder = _pointerOrigBorder;
        var origIdx = _pointerOrigIndex;
        var targetIdx = commit ? _pointerTargetIndex : origIdx;
        var remove = commit && _pointerDragging && _pointerOverCandidate;
        var wasDragging = _pointerDragging;
        var stride = (float)_pointerRowStride;

        _pointerCard = null;
        _pointerContainer = null;
        _pointerField = null;
        _pointerOrigBg = null;
        _pointerOrigBorder = null;
        _pointerDragging = false;
        _pointerOverCandidate = false;
        _candidateExitNeedsRefresh = false;
        NamingCandidateZone.BorderBrush = null;

        if (!wasDragging) return;

        if (remove)
        {
            RestoreCardAppearance(card, container, origBg, origBorder);
            ClearAllCardTransforms();
            NamingVm.RemoveActive(field.Key);
            return;
        }

        var slot = targetIdx > origIdx ? targetIdx + 1 : targetIdx;
        var snapY = (targetIdx - origIdx) * stride;
        var version = Interlocked.Increment(ref _settleVersion);

        if (Motion.Enabled)
        {
            _pointerSettling = true;
            var settleMs = Motion.ScaledDuration(170);
            var transition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(settleMs) };
            card.TranslationTransition = transition;
            card.ScaleTransition = transition;
            card.Translation = new Vector3(0, snapY, 0);
            card.Scale = Vector3.One;
            card.Background = origBg;
            card.BorderBrush = origBorder;

            await Task.Delay(settleMs + 16);
            if (version != Volatile.Read(ref _settleVersion)) return;
            _pointerSettling = false;
        }

        RestoreCardAppearance(card, container, origBg, origBorder);
        // 落盘前短暂关闭 RepositionThemeTransition，避免已完成平移动画的卡片再跳一次
        var savedTransitions = NamingOrder.ItemContainerTransitions;
        NamingOrder.ItemContainerTransitions = null;
        ClearAllCardTransforms();
        if (targetIdx != origIdx)
            NamingVm.PlaceField(field, slot);
        DispatcherQueue?.TryEnqueue(() => NamingOrder.ItemContainerTransitions = savedTransitions);
    }

    private static void RestoreCardAppearance(Border card, FrameworkElement? container, Brush? origBg, Brush? origBorder)
    {
        if (container is not null) Canvas.SetZIndex(container, 0);
        card.Shadow = null;
        card.ScaleTransition = null;
        card.Scale = Vector3.One;
        card.Background = origBg;
        card.BorderBrush = origBorder;
    }

    private void ClearAllCardTransforms()
    {
        for (var i = 0; i < NamingVm.ActiveFields.Count; i++)
        {
            if (GetActiveCard(i) is not { } card) continue;
            card.TranslationTransition = null;
            card.Translation = Vector3.Zero;
        }
    }

    private bool AcceptNamingField(DragEventArgs e, bool onlyActive = false)
    {
        if (_draggedField is not { } field || (onlyActive && !field.IsEnabled) ||
            !e.DataView.Properties.TryGetValue("NamingField", out var key) || !Equals(key, field.Key)) return false;
        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;
        return true;
    }

    private (int Slot, float Top) NamingSlot(DragEventArgs e)
    {
        // Hit test the unshifted containers. Only the card inside each container animates.
        var y = e.GetPosition(NamingOrder).Y;
        var bottom = 0d;
        for (var i = 0; i < NamingVm.ActiveFields.Count; i++)
        {
            if (NamingOrder.ContainerFromIndex(i) is not FrameworkElement row) continue;
            var top = row.TransformToVisual(NamingOrder).TransformPoint(new Point()).Y;
            if (y < top + row.ActualHeight / 2) return (i, (float)top);
            bottom = top + row.ActualHeight;
        }
        return (NamingVm.ActiveFields.Count, (float)bottom);
    }

    private void ShowNamingGap(int slot)
    {
        if (_insertionSlot == slot) return;
        _insertionSlot = slot;
        var gapStride = NamingOrder.ContainerFromIndex(0) is FrameworkElement first ? (float)first.ActualHeight : 44f;
        var transition = MakeReorderTransition();
        for (var i = 0; i < NamingVm.ActiveFields.Count; i++)
        {
            if (GetActiveCard(i) is not { } card) continue;
            card.TranslationTransition = transition;
            card.Translation = new Vector3(0, slot >= 0 && i >= slot ? gapStride : 0, 0);
        }
    }

    private void NamingOrder_DragOver(object sender, DragEventArgs e)
    {
        if (!AcceptNamingField(e)) return;
        e.DragUIOverride.IsCaptionVisible = false;
        var (slot, _) = NamingSlot(e);
        if (_insertionSlot == slot) return;
        ShowNamingGap(slot);
        NamingInsertionLine.Visibility = Visibility.Collapsed;
    }

    private void NamingOrder_Drop(object sender, DragEventArgs e)
    {
        if (!AcceptNamingField(e) || _draggedField is not { } field) return;
        var (slot, _) = NamingSlot(e);
        ResetNamingTarget();
        _draggedField = null;
        var savedTransitions = NamingOrder.ItemContainerTransitions;
        NamingOrder.ItemContainerTransitions = null;
        NamingVm.PlaceField(field, slot);
        DispatcherQueue?.TryEnqueue(() => NamingOrder.ItemContainerTransitions = savedTransitions);
    }

    private void NamingCandidateZone_DragOver(object sender, DragEventArgs e)
    {
        if (!AcceptNamingField(e, onlyActive: true)) return;
        e.DragUIOverride.IsCaptionVisible = false;
        NamingCandidateZone.BorderBrush = NamingInsertionLine.Background;
    }

    private void NamingCandidateZone_Drop(object sender, DragEventArgs e)
    {
        if (!AcceptNamingField(e, onlyActive: true) || _draggedField is not { } field) return;
        ResetNamingTarget();
        _draggedField = null;
        NamingVm.RemoveActive(field.Key);
    }

    private void NamingZone_DragLeave(object sender, DragEventArgs e)
    {
        if (_pointerField is null) ResetNamingTarget();
    }

    private void ResetNamingTarget()
    {
        ShowNamingGap(-1);
        NamingInsertionLine.Visibility = Visibility.Collapsed;
        NamingCandidateZone.BorderBrush = null;
    }
}
