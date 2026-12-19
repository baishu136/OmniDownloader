using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// Input feedback stays inside the existing input bounds. Hover illuminates the
/// whole inner surface; focus retains that light and crossfades a white full ring.
/// Text, selection, IME and the native insertion caret remain owned by TextBox.
/// </summary>
public static class LivingInputBehavior
{
    private static readonly ConditionalWeakTable<TextBox, InputMotionState> States = new();

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(LivingInputBehavior), new PropertyMetadata(false, (d, e) =>
        {
            if (d is not TextBox box) return;
            var state = States.GetValue(box, static b => new InputMotionState(b));
            if (e.NewValue is true) state.Attach();
            else state.Detach();
        }));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    // A field with its own paste/clear command must not expose a second native delete target.
    public static readonly DependencyProperty HasInlineClearProperty = DependencyProperty.RegisterAttached(
        "HasInlineClear", typeof(bool), typeof(LivingInputBehavior), new PropertyMetadata(false, (d, _) =>
        {
            if (d is TextBox box && States.TryGetValue(box, out var state)) state.SyncDeleteButton(false);
        }));
    public static bool GetHasInlineClear(DependencyObject element) => (bool)element.GetValue(HasInlineClearProperty);
    public static void SetHasInlineClear(DependencyObject element, bool value) => element.SetValue(HasInlineClearProperty, value);

    // Kept for existing XAML callers. All input focus now uses the full border.
    public static readonly DependencyProperty UseUnderlineEmphasisProperty = DependencyProperty.RegisterAttached(
        "UseUnderlineEmphasis", typeof(bool), typeof(LivingInputBehavior), new PropertyMetadata(false));
    public static bool GetUseUnderlineEmphasis(DependencyObject element) => (bool)element.GetValue(UseUnderlineEmphasisProperty);
    public static void SetUseUnderlineEmphasis(DependencyObject element, bool value) => element.SetValue(UseUnderlineEmphasisProperty, value);

    internal static void PulseExternalArrival(TextBox box)
    {
        if (States.TryGetValue(box, out var state)) state.PlayArrivalPulse();
    }

#if PERFORMANCE_PROBE
    internal static bool ProbeSimulateHover(TextBox box, bool entered, double x = 48, double y = 20) =>
        States.TryGetValue(box, out var state) && state.ProbeSetHover(entered);
    internal static bool ProbeSimulateFocusClick(TextBox box, double x = 48, double y = 20) =>
        States.TryGetValue(box, out var state) && state.ProbeSetFocus(true);
    internal static void ProbeSetFocus(TextBox box, bool focused)
    {
        if (States.TryGetValue(box, out var state)) state.ProbeSetFocus(focused);
    }
    internal static (bool HasHalo, bool HaloVisible, float HaloOpacity, bool RippleAnimating, bool CaretAnimating, bool UnderlineVisible, string LastCaretInfo) ProbeInspect(TextBox box) =>
        States.TryGetValue(box, out var state) ? state.ProbeInspect() : default;
#endif

    private sealed class InputMotionState
    {
        private readonly TextBox _box;
        private readonly SemanticMotionController _controller;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private readonly PointerEventHandler _pressedHandler;
        // Keep the visible ring independent from resource lookup failures and
        // accent brush mutation; only accessibility changes its requested ink.
        private readonly SolidColorBrush _focusInk = new(Microsoft.UI.Colors.White);
        private bool _attached;
        private bool _hovered;
        private bool _focused;
        private Border? _highlight;
        private Border? _focusBorder;
        private Border? _arrivalRing;
        private Button? _deleteButton;
        private Visual? _highlightVisual;
        private Visual? _focusVisual;
        private Visual? _arrivalRingVisual;
        private Visual? _deleteVisual;
        private long _readOnlyToken;
        private bool _shouldShowDelete;
        private int _deleteGen;
        private CompositionScopedBatch? _deleteBatch;
        private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _deleteCompleted;

        internal InputMotionState(TextBox box)
        {
            _box = box;
            _controller = new SemanticMotionController(box, () => RefreshFeedback(animate: false));
            _enteredHandler = (_, _) => SetHover(true);
            _exitedHandler = (_, _) => SetHover(false);
            _pressedHandler = (_, _) =>
            {
                if (!_box.IsEnabled) return;
                // Retain the light immediately on click; GotFocus/LostFocus owns its lifetime.
                _focused = true;
                RefreshFeedback(animate: true);
            };
        }

        internal void Attach()
        {
            if (_attached) return;
            _attached = true;
            _controller.Attach();
            _box.Loaded += OnLoaded;
            _box.Unloaded += OnUnloaded;
            _box.ActualThemeChanged += OnThemeChanged;
            _box.IsEnabledChanged += OnEnabledChanged;
            _box.GotFocus += OnGotFocus;
            _box.LostFocus += OnLostFocus;
            _box.TextChanged += OnTextChanged;
            _readOnlyToken = _box.RegisterPropertyChangedCallback(TextBox.IsReadOnlyProperty, OnReadOnlyChanged);
            _box.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _box.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _box.AddHandler(UIElement.PointerCaptureLostEvent, _exitedHandler, true);
            _box.AddHandler(UIElement.PointerCanceledEvent, _exitedHandler, true);
            _box.AddHandler(UIElement.PointerPressedEvent, _pressedHandler, true);
            if (_box.IsLoaded)
            {
                GlassEnvironment.Changed += OnEnvironmentChanged;
                _focused = _box.FocusState != FocusState.Unfocused;
                InitializeVisuals();
                RefreshFeedback(animate: false);
                SyncDeleteButton(animate: false);
            }
        }

        internal void Detach()
        {
            if (!_attached) return;
            _attached = false;
            _box.Loaded -= OnLoaded;
            _box.Unloaded -= OnUnloaded;
            _box.ActualThemeChanged -= OnThemeChanged;
            _box.IsEnabledChanged -= OnEnabledChanged;
            _box.GotFocus -= OnGotFocus;
            _box.LostFocus -= OnLostFocus;
            _box.TextChanged -= OnTextChanged;
            if (_readOnlyToken != 0)
            {
                try { _box.UnregisterPropertyChangedCallback(TextBox.IsReadOnlyProperty, _readOnlyToken); } catch { }
                _readOnlyToken = 0;
            }
            CancelDeleteBatch();
            _box.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _box.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerCaptureLostEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            GlassEnvironment.Changed -= OnEnvironmentChanged;
            _hovered = _focused = false;
            _controller.Detach();
            RefreshFeedback(animate: false);
            SyncDeleteButton(animate: false);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            GlassEnvironment.Changed -= OnEnvironmentChanged;
            GlassEnvironment.Changed += OnEnvironmentChanged;
            _focused = _box.FocusState != FocusState.Unfocused;
            InitializeVisuals();
            RefreshFeedback(animate: false);
            SyncDeleteButton(animate: false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            GlassEnvironment.Changed -= OnEnvironmentChanged;
            _hovered = _focused = false;
            CancelDeleteBatch();
            RefreshFeedback(animate: false);
            SyncDeleteButton(animate: false);
            _highlight = _focusBorder = _arrivalRing = null;
            _deleteButton = null;
            _highlightVisual = _focusVisual = _arrivalRingVisual = _deleteVisual = null;
        }

        private void InitializeVisuals()
        {
            if (_highlight is not null && _focusBorder is not null && _arrivalRing is not null) return;
            _box.ApplyTemplate();
            _highlight ??= FindDescendantByName(_box, "InputInnerHighlight") as Border;
            _focusBorder ??= FindDescendantByName(_box, "StaticFocusBorder") as Border;
            _arrivalRing ??= FindDescendantByName(_box, "ArrivalRing") as Border;
            _deleteButton ??= FindDescendantByName(_box, "DeleteButton") as Button;
            if (_highlight is not null) _highlightVisual ??= ElementCompositionPreview.GetElementVisual(_highlight);
            if (_focusBorder is not null) _focusVisual ??= ElementCompositionPreview.GetElementVisual(_focusBorder);
            if (_arrivalRing is not null) _arrivalRingVisual ??= ElementCompositionPreview.GetElementVisual(_arrivalRing);
            if (_deleteButton is not null) _deleteVisual ??= ElementCompositionPreview.GetElementVisual(_deleteButton);
        }

        private void SetHover(bool hovered)
        {
            _hovered = hovered && _box.IsEnabled;
            _controller.UpdatePointerFlags(hovered: _hovered);
            RefreshFeedback(animate: true);
        }

        private void OnGotFocus(object sender, RoutedEventArgs e)
        {
            _focused = true;
            _controller.UpdatePointerFlags(focused: true);
            RefreshFeedback(animate: true);
            SyncDeleteButton(animate: true);
        }

        private void OnLostFocus(object sender, RoutedEventArgs e)
        {
            _focused = false;
            _controller.UpdatePointerFlags(focused: false);
            RefreshFeedback(animate: true);
            SyncDeleteButton(animate: true);
        }

        private void OnTextChanged(object sender, TextChangedEventArgs e) => SyncDeleteButton(animate: true);
        private void OnReadOnlyChanged(DependencyObject sender, DependencyProperty dp) => SyncDeleteButton(animate: true);

        private void OnThemeChanged(FrameworkElement sender, object args) => RefreshFeedback(animate: false);
        private void OnEnvironmentChanged() => RefreshFeedback(animate: false);
        private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false) _hovered = _focused = false;
            RefreshFeedback(animate: false);
            SyncDeleteButton(animate: false);
        }

        internal void PlayArrivalPulse()
        {
            if (_box.IsLoaded) InitializeVisuals();
            if (_arrivalRingVisual is null || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_box.IsLoaded)
            {
                return;
            }
            try
            {
                if (_arrivalRing is not null && WindowMaterialPalette.ResolveThemeBrush(_box, "AccentFillColorDefaultBrush") is SolidColorBrush accent)
                {
                    _arrivalRing.BorderBrush = accent;
                }
                var compositor = _arrivalRingVisual.Compositor;
                using var op = compositor.CreateScalarKeyFrameAnimation();
                using var enterEase = Motion.Ease(compositor);
                using var exitEase = Motion.NaturalExitEase(compositor);
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(90f / 330f, 0.85f, enterEase);
                op.InsertKeyFrame(1f, 0f, exitEase);
                op.Duration = TimeSpan.FromMilliseconds(330);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _arrivalRingVisual.StartAnimation("Opacity", op);
                _controller.AdvanceGeneration(SemanticMotionPhase.Awareness, 330);
            }
            catch { }
        }

        internal void SyncDeleteButton(bool animate)
        {
            if (_deleteButton is null && _box.IsLoaded) InitializeVisuals();
            if (_deleteButton is null || _deleteVisual is null) return;

            var shouldShow = !GetHasInlineClear(_box) && _box.IsLoaded && _box.IsEnabled && !_box.IsReadOnly && _focused && !string.IsNullOrEmpty(_box.Text);
            if (shouldShow == _shouldShowDelete && ((_deleteButton.Visibility == Visibility.Visible) == shouldShow)) return;
            _shouldShowDelete = shouldShow;

            CancelDeleteBatch();
            var gen = ++_deleteGen;
            var w = _deleteButton.ActualWidth > 0 ? (float)_deleteButton.ActualWidth : 30f;
            var h = _deleteButton.ActualHeight > 0 ? (float)_deleteButton.ActualHeight : 30f;
            _deleteVisual.CenterPoint = new System.Numerics.Vector3(w * 0.5f, h * 0.5f, 0f);

            if (!animate || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_box.IsLoaded)
            {
                try
                {
                    _deleteVisual.StopAnimation("Opacity");
                    _deleteVisual.StopAnimation("Scale");
                    _deleteVisual.Scale = System.Numerics.Vector3.One;
                    _deleteVisual.Opacity = shouldShow ? 1f : 0f;
                    _deleteButton.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
                }
                catch { }
                return;
            }

            try
            {
                var compositor = _deleteVisual.Compositor;
                if (shouldShow)
                {
                    var fromHidden = _deleteButton.Visibility != Visibility.Visible;
                    _deleteButton.Visibility = Visibility.Visible;
                    if (fromHidden)
                    {
                        _deleteVisual.StopAnimation("Opacity");
                        _deleteVisual.StopAnimation("Scale");
                        _deleteVisual.Opacity = 0f;
                        _deleteVisual.Scale = new System.Numerics.Vector3(0.86f, 0.86f, 1f);
                    }
                    using var ease = Motion.Ease(compositor);
                    using var op = compositor.CreateScalarKeyFrameAnimation();
                    op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    op.InsertKeyFrame(1f, 1f, ease);
                    op.Duration = TimeSpan.FromMilliseconds(160);
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _deleteVisual.StartAnimation("Opacity", op);

                    using var sc = compositor.CreateVector3KeyFrameAnimation();
                    sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    sc.InsertKeyFrame(1f, System.Numerics.Vector3.One, ease);
                    sc.Duration = TimeSpan.FromMilliseconds(160);
                    sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _deleteVisual.StartAnimation("Scale", sc);
                }
                else
                {
                    if (_deleteButton.Visibility != Visibility.Visible) return;
                    var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    _deleteBatch = batch;
                    _deleteCompleted = (_, _) =>
                    {
                        if (gen != _deleteGen || !ReferenceEquals(_deleteBatch, batch)) return;
                        CancelDeleteBatch();
                        try
                        {
                            if (!_shouldShowDelete)
                            {
                                _deleteButton.Visibility = Visibility.Collapsed;
                                _deleteVisual.Scale = System.Numerics.Vector3.One;
                                _deleteVisual.Opacity = 0f;
                            }
                        }
                        catch { }
                    };
                    batch.Completed += _deleteCompleted;

                    using var ease = Motion.CreateBezierEase(compositor, MotionProfile.FadeOutCurve);
                    using var op = compositor.CreateScalarKeyFrameAnimation();
                    op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    op.InsertKeyFrame(1f, 0f, ease);
                    op.Duration = TimeSpan.FromMilliseconds(110);
                    op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _deleteVisual.StartAnimation("Opacity", op);

                    using var sc = compositor.CreateVector3KeyFrameAnimation();
                    sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    sc.InsertKeyFrame(1f, new System.Numerics.Vector3(0.88f, 0.88f, 1f), ease);
                    sc.Duration = TimeSpan.FromMilliseconds(110);
                    sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    _deleteVisual.StartAnimation("Scale", sc);

                    batch.End();
                }
            }
            catch { }
        }

        private void CancelDeleteBatch()
        {
            var batch = _deleteBatch;
            var completed = _deleteCompleted;
            _deleteBatch = null;
            _deleteCompleted = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        internal void RefreshFeedback(bool animate)
        {
            if (_box.IsLoaded) InitializeVisuals();
            var enabled = _box.IsEnabled && _box.IsLoaded;
            var active = enabled && (_hovered || _focused);
            // Accessibility uses the system ink and skips decorative lighting.
            var highContrast = GlassEnvironment.HighContrast;
            if (_focusBorder is not null)
            {
                _focusInk.Color = highContrast ? GlassEnvironment.Foreground : Microsoft.UI.Colors.White;
                if (!ReferenceEquals(_focusBorder.BorderBrush, _focusInk)) _focusBorder.BorderBrush = _focusInk;
                _focusBorder.BorderThickness = new Thickness(highContrast ? 2 : 1.5);
            }
            var smooth = animate && !highContrast && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
            SetOpacity(_highlightVisual, active && !highContrast ? 1f : 0f, smooth);
            SetOpacity(_focusVisual, enabled && _focused ? 1f : 0f, smooth);
            if (smooth) _controller.AdvanceGeneration(active ? SemanticMotionPhase.Awareness : SemanticMotionPhase.Settlement, MotionProfile.InputHoverDuration);
        }

        private static void SetOpacity(Visual? visual, float value, bool animate)
        {
            if (visual is null) return;
            if (animate)
            {
                CompositionVectorHelper.AnimateScalar(visual, "Opacity", value,
                    MotionProfile.InputHoverDuration, value > 0 ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve);
            }
            else
            {
                visual.StopAnimation("Opacity");
                visual.Opacity = value;
            }
        }

        private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
        {
            if (root is FrameworkElement fe && fe.Name == name) return fe;
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                if (FindDescendantByName(VisualTreeHelper.GetChild(root, i), name) is { } found) return found;
            }
            return null;
        }

#if PERFORMANCE_PROBE
        internal bool ProbeSetHover(bool hovered)
        {
            SetHover(hovered);
            return _highlightVisual is not null;
        }
        internal bool ProbeSetFocus(bool focused)
        {
            _focused = focused;
            _controller.UpdatePointerFlags(focused: focused);
            RefreshFeedback(animate: true);
            return _focusVisual is not null;
        }
        internal (bool HasHalo, bool HaloVisible, float HaloOpacity, bool RippleAnimating, bool CaretAnimating, bool UnderlineVisible, string LastCaretInfo) ProbeInspect() =>
            (_highlightVisual is not null, _highlightVisual is { Opacity: > 0.01f }, _highlightVisual?.Opacity ?? 0f,
                false, false, false, "native-caret; uniform-inner-highlight");
#endif
    }
}
