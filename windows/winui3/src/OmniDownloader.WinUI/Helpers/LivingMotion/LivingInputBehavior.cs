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
internal static class LivingInputBehavior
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

    // Kept for existing XAML callers. All input focus now uses the full border.
    public static readonly DependencyProperty UseUnderlineEmphasisProperty = DependencyProperty.RegisterAttached(
        "UseUnderlineEmphasis", typeof(bool), typeof(LivingInputBehavior), new PropertyMetadata(false));
    public static bool GetUseUnderlineEmphasis(DependencyObject element) => (bool)element.GetValue(UseUnderlineEmphasisProperty);
    public static void SetUseUnderlineEmphasis(DependencyObject element, bool value) => element.SetValue(UseUnderlineEmphasisProperty, value);

    internal static void PulseExternalArrival(TextBox box)
    {
        if (States.TryGetValue(box, out var state)) state.RefreshFeedback(animate: true);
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
        private Visual? _highlightVisual;
        private Visual? _focusVisual;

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
            _box.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _box.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerCaptureLostEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerCanceledEvent, _exitedHandler);
            _box.RemoveHandler(UIElement.PointerPressedEvent, _pressedHandler);
            GlassEnvironment.Changed -= OnEnvironmentChanged;
            _hovered = _focused = false;
            _controller.Detach();
            RefreshFeedback(animate: false);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            GlassEnvironment.Changed -= OnEnvironmentChanged;
            GlassEnvironment.Changed += OnEnvironmentChanged;
            _focused = _box.FocusState != FocusState.Unfocused;
            InitializeVisuals();
            RefreshFeedback(animate: false);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            GlassEnvironment.Changed -= OnEnvironmentChanged;
            _hovered = _focused = false;
            RefreshFeedback(animate: false);
            _highlight = _focusBorder = null;
            _highlightVisual = _focusVisual = null;
        }

        private void InitializeVisuals()
        {
            if (_highlight is not null && _focusBorder is not null) return;
            _box.ApplyTemplate();
            _highlight = FindDescendantByName(_box, "InputInnerHighlight") as Border;
            _focusBorder = FindDescendantByName(_box, "StaticFocusBorder") as Border;
            if (_highlight is not null) _highlightVisual = ElementCompositionPreview.GetElementVisual(_highlight);
            if (_focusBorder is not null) _focusVisual = ElementCompositionPreview.GetElementVisual(_focusBorder);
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
        }

        private void OnLostFocus(object sender, RoutedEventArgs e)
        {
            _focused = false;
            _controller.UpdatePointerFlags(focused: false);
            RefreshFeedback(animate: true);
        }

        private void OnThemeChanged(FrameworkElement sender, object args) => RefreshFeedback(animate: false);
        private void OnEnvironmentChanged() => RefreshFeedback(animate: false);
        private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false) _hovered = _focused = false;
            RefreshFeedback(animate: false);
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
