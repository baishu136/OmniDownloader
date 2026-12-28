using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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

    private void NamingCandidateChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DefaultNamingFieldItemVm field } && _draggedField is null && _pointerField is null)
            NamingVm.AddCandidate(field.Key);
    }

    private void NamingCandidate_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is Border { Tag: DefaultNamingFieldItemVm field } && _draggedField is null && _pointerField is null)
        {
            e.Handled = true;
            NamingVm.AddCandidate(field.Key);
        }
    }

    private void NamingField_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: DefaultNamingFieldItemVm field }) return;
        _draggedField = field;
        args.Data.Properties["NamingField"] = field.Key;
        args.Data.RequestedOperation = DataPackageOperation.Move;
        sender.Opacity = 0.4;
    }

    private void NamingField_DropCompleted(UIElement sender, DropCompletedEventArgs args)
    {
        sender.Opacity = 1;
        _draggedField = null;
        ResetNamingTarget();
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
        card.CenterPoint = new Vector3((float)(card.ActualWidth / 2.0), (float)(card.ActualHeight / 2.0), 0);
        _dragShadow ??= new ThemeShadow();
        card.Shadow = _dragShadow;
        card.TranslationTransition = null;
        card.ScaleTransition = Motion.Enabled
            ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(120)) }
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
            NamingCandidateZone.BorderBrush = overCand ? NamingInsertionLine.Background : null;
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
        Motion.Enabled ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(fullMs)) } : null;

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
