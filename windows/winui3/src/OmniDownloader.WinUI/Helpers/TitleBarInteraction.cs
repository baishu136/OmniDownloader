using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>Small, window-owned title bar feedback; native caption buttons are deliberately excluded.</summary>
internal static class TitleBarInteraction
{
    private static readonly ConditionalWeakTable<ButtonBase, PressState> PressStates = new();
    private static readonly ConditionalWeakTable<FontIcon, GlyphState> GlyphStates = new();

    /// <summary>Applies press feedback to the icon, keeping the button hit target and focus visual stationary.</summary>
    internal static void SetPressTarget(ButtonBase button, UIElement? icon)
    {
        if (PressStates.TryGetValue(button, out var previous))
        {
            if (ReferenceEquals(previous.Icon, icon)) return;
            previous.Dispose();
            PressStates.Remove(button);
        }
        Motion.SetPressFeedback(button, false);
        if (icon is not null) PressStates.Add(button, new PressState(button, icon));
    }

    /// <summary>Changes a theme glyph between two brief fades; another request replaces the pending target.</summary>
    internal static void SetThemeGlyph(FontIcon icon, string glyph) =>
        GlyphStates.GetValue(icon, value => new GlyphState(value)).Set(glyph);

    private static object? Resource(FrameworkElement element, string key)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement owner && owner.Resources.TryGetValue(key, out var value)) return value;
        }
        return Application.Current.Resources.TryGetValue(key, out var appValue) ? appValue : null;
    }

    // Missing tokens safely disable the optional motion instead of introducing a second source of timing constants.
    private static TimeSpan Duration(FrameworkElement element, string key) => Resource(element, key) switch
    {
        Microsoft.UI.Xaml.Duration value when value.HasTimeSpan => value.TimeSpan,
        TimeSpan value => value,
        _ => TimeSpan.Zero
    };

    private static bool CompositionUnavailable(Exception error) => error is COMException or InvalidOperationException;

    private sealed class PressState : IDisposable
    {
        private readonly ButtonBase _button;
        internal UIElement Icon { get; }
        private Visual? _visual;
        private bool _subscribed;
        private bool _pointerDown;
        private bool _pointerInside;
        private bool _keyDown;
        private bool _pressed;

        internal PressState(ButtonBase button, UIElement icon)
        {
            _button = button;
            Icon = icon;
            button.Loaded += Loaded;
            button.Unloaded += Unloaded;
            button.IsEnabledChanged += EnabledChanged;
            button.LostFocus += LostFocus;
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PointerPressed), true);
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PointerReleased), true);
            button.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(PointerReleased), true);
            button.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(PointerReleased), true);
            button.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(PointerEntered), true);
            button.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(PointerExited), true);
            button.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(KeyDown), true);
            button.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(KeyUp), true);
            if (button.IsLoaded) Loaded(button, new RoutedEventArgs());
        }

        private void Loaded(object sender, RoutedEventArgs args)
        {
            Motion.SetPressFeedback(_button, false);
            if (!_subscribed)
            {
                Motion.PreferencesChanged += PreferencesChanged;
                _subscribed = true;
            }
            UpdateTransitions();
        }

        private void Unloaded(object sender, RoutedEventArgs args)
        {
            if (_subscribed) Motion.PreferencesChanged -= PreferencesChanged;
            _subscribed = false;
            Reset();
            _visual = null;
        }

        private void PreferencesChanged()
        {
            if (!_button.DispatcherQueue.HasThreadAccess)
            {
                _button.DispatcherQueue.TryEnqueue(PreferencesChanged);
                return;
            }
            if (!_subscribed) return;
            UpdateTransitions();
            if (!Motion.Enabled) Reset();
        }

        private void UpdateTransitions()
        {
            _button.ApplyTemplate();
            if (VisualTreeHelper.GetChildrenCount(_button) == 0 || VisualTreeHelper.GetChild(_button, 0) is not FrameworkElement root) return;
            var enabled = Motion.Enabled;
            foreach (var group in VisualStateManager.GetVisualStateGroups(root))
            {
                foreach (var transition in group.Transitions)
                {
                    var key = transition.To?.EndsWith("Pressed", StringComparison.Ordinal) == true
                        ? "OmniTitleBarPressDuration" : "OmniTitleBarHoverDuration";
                    transition.GeneratedDuration = new Microsoft.UI.Xaml.Duration(enabled ? Duration(_button, key) : TimeSpan.Zero);
                }
                if (!enabled && group.CurrentState is { } current)
                {
                    // Cancel an in-flight generated hover transition when the system disables animations.
                    var target = current.Name;
                    VisualStateManager.GoToState(_button, "Normal", false);
                    VisualStateManager.GoToState(_button, target, false);
                }
            }
        }

        private void PointerPressed(object sender, PointerRoutedEventArgs args)
        {
            if (!_button.IsEnabled) return;
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && !args.GetCurrentPoint(_button).Properties.IsLeftButtonPressed) return;
            _pointerDown = _pointerInside = true;
            UpdatePress();
        }

        private void PointerReleased(object sender, PointerRoutedEventArgs args) { _pointerDown = false; UpdatePress(); }
        private void PointerEntered(object sender, PointerRoutedEventArgs args) { _pointerInside = true; UpdatePress(); }
        private void PointerExited(object sender, PointerRoutedEventArgs args) { _pointerInside = false; UpdatePress(); }

        private void KeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key is not (VirtualKey.Space or VirtualKey.Enter) || !_button.IsEnabled) return;
            _keyDown = true;
            UpdatePress();
        }

        private void KeyUp(object sender, KeyRoutedEventArgs args)
        {
            if (args.Key is not (VirtualKey.Space or VirtualKey.Enter)) return;
            _keyDown = false;
            UpdatePress();
        }

        private void LostFocus(object sender, RoutedEventArgs args) => Reset();
        private void EnabledChanged(object sender, DependencyPropertyChangedEventArgs args) { if (!_button.IsEnabled) Reset(); }

        private void UpdatePress()
        {
            var pressed = _button.IsEnabled && (_keyDown || (_pointerDown && _pointerInside));
            if (_pressed == pressed) return;
            _pressed = pressed;
            try
            {
                _visual ??= ElementCompositionPreview.GetElementVisual(Icon);
                if (Icon is FrameworkElement element)
                    _visual.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
                var scale = pressed && Resource(_button, "OmniTitleBarPressedScale") is double configured ? (float)configured : 1f;
                var duration = Duration(_button, "OmniTitleBarPressDuration");
                if (!_button.IsLoaded || !Motion.Enabled || duration <= TimeSpan.Zero)
                {
                    _visual.StopAnimation("Scale");
                    _visual.Scale = Vector3.One;
                    return;
                }
                using var animation = _visual.Compositor.CreateVector3KeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                using var ease = Motion.Ease(_visual.Compositor);
                animation.InsertKeyFrame(1, new Vector3(scale), ease);
                animation.Duration = duration;
                animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Scale", animation);
            }
            catch (Exception error) when (CompositionUnavailable(error)) { _visual = null; }
        }

        private void Reset()
        {
            _pointerDown = _pointerInside = _keyDown = _pressed = false;
            if (_visual is null) return;
            try { _visual.StopAnimation("Scale"); _visual.Scale = Vector3.One; }
            catch (Exception error) when (CompositionUnavailable(error)) { _visual = null; }
        }

        public void Dispose()
        {
            Unloaded(_button, new RoutedEventArgs());
            _button.Loaded -= Loaded;
            _button.Unloaded -= Unloaded;
            _button.IsEnabledChanged -= EnabledChanged;
            _button.LostFocus -= LostFocus;
            _button.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PointerPressed));
            _button.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PointerReleased));
            _button.RemoveHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(PointerReleased));
            _button.RemoveHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(PointerReleased));
            _button.RemoveHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(PointerEntered));
            _button.RemoveHandler(UIElement.PointerExitedEvent, new PointerEventHandler(PointerExited));
            _button.RemoveHandler(UIElement.KeyDownEvent, new KeyEventHandler(KeyDown));
            _button.RemoveHandler(UIElement.KeyUpEvent, new KeyEventHandler(KeyUp));
        }
    }

    private sealed class GlyphState
    {
        private readonly FontIcon _icon;
        private Visual? _visual;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completed;
        private string _target;
        private int _version;
        private bool _subscribed;

        internal GlyphState(FontIcon icon)
        {
            _icon = icon;
            _target = icon.Glyph;
            icon.Loaded += Loaded;
            icon.Unloaded += Unloaded;
            if (icon.IsLoaded) Loaded(icon, new RoutedEventArgs());
        }

        private void Loaded(object sender, RoutedEventArgs args)
        {
            if (_subscribed) return;
            Motion.PreferencesChanged += PreferencesChanged;
            _subscribed = true;
        }

        private void Unloaded(object sender, RoutedEventArgs args)
        {
            if (_subscribed) Motion.PreferencesChanged -= PreferencesChanged;
            _subscribed = false;
            Settle();
            _visual = null;
        }

        private void PreferencesChanged()
        {
            if (!_icon.DispatcherQueue.HasThreadAccess)
            {
                _icon.DispatcherQueue.TryEnqueue(PreferencesChanged);
                return;
            }
            if (_subscribed && !Motion.Enabled) Settle();
        }

        internal void Set(string glyph)
        {
            if (_target == glyph) return;
            _target = glyph;
            CancelBatch();
            var duration = Duration(_icon, "OmniTitleBarHoverDuration");
            if (!_icon.IsLoaded || !Motion.Enabled || duration <= TimeSpan.Zero) { Settle(); return; }
            try
            {
                _visual ??= ElementCompositionPreview.GetElementVisual(_icon);
                var version = _version;
                // Reversing to the currently displayed glyph simply restores opacity.
                if (_icon.Glyph == _target) { Fade(1, duration, version, null); return; }
                var half = TimeSpan.FromTicks(duration.Ticks / 2);
                Fade(0, half, version, () =>
                {
                    _icon.Glyph = _target;
                    Fade(1, half, version, null);
                });
            }
            catch (Exception error) when (CompositionUnavailable(error)) { Settle(); }
        }

        private void Fade(float opacity, TimeSpan duration, int version, Action? next)
        {
            if (_visual is null || version != _version) return;
            var visual = _visual;
            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            _completed = (_, _) =>
            {
                if (version != _version || !ReferenceEquals(_batch, batch)) return;
                ReleaseBatch();
                try
                {
                    if (next is not null) next();
                    else
                    {
                        visual.StopAnimation("Opacity");
                        visual.Opacity = 1;
                    }
                }
                catch (Exception error) when (CompositionUnavailable(error)) { Settle(); }
            };
            batch.Completed += _completed;
            using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            using var ease = Motion.Ease(visual.Compositor);
            animation.InsertKeyFrame(1, opacity, ease);
            animation.Duration = duration;
            animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            visual.StartAnimation("Opacity", animation);
            batch.End();
        }

        private void ReleaseBatch()
        {
            var batch = _batch;
            var completed = _completed;
            _batch = null;
            _completed = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch (Exception error) when (CompositionUnavailable(error)) { /* The window compositor can close before completion is delivered. */ }
        }

        private void CancelBatch() { _version++; ReleaseBatch(); }

        private void Settle()
        {
            CancelBatch();
            _icon.Glyph = _target;
            if (_visual is null) return;
            try { _visual.StopAnimation("Opacity"); _visual.Opacity = 1; }
            catch (Exception error) when (CompositionUnavailable(error)) { _visual = null; }
        }
    }
}
