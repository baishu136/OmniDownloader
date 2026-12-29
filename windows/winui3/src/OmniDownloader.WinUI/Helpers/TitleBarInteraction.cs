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

    internal enum GlyphTransitionKind
    {
        Fade = 0,
        ThemeRotate = 1,
        PinSettle = 2,
        Pulse = 3
    }

    /// <summary>Changes a theme glyph with optional semantic rotation/settle motion; another request replaces the pending target.</summary>
    internal static void SetThemeGlyph(FontIcon icon, string glyph, GlyphTransitionKind kind = GlyphTransitionKind.Fade) =>
        GlyphStates.GetValue(icon, value => new GlyphState(value)).Set(glyph, kind);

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

    internal static void ResetControls(params ButtonBase?[] controls)
    {
        foreach (var control in controls)
        {
            if (control is not null && PressStates.TryGetValue(control, out var state))
            {
                state.Reset();
            }
        }
    }

    private sealed class PressState : IDisposable
    {
        private readonly ButtonBase _button;
        internal UIElement Icon { get; }
        private Visual? _visual;
        private Visual? _hoverVisual;
        private Visual? _pressedVisual;
        private Border? _hoverSurface;
        private Border? _pressedSurface;
        private bool _subscribed;
        private bool _pointerDown;
        private bool _pointerInside;
        private bool _keyDown;
        private readonly PointerEventHandler _pointerPressedHandler;
        private readonly PointerEventHandler _pointerReleasedHandler;
        private readonly PointerEventHandler _pointerLostHandler;
        private readonly PointerEventHandler _pointerEnteredHandler;
        private readonly PointerEventHandler _pointerExitedHandler;
        private readonly KeyEventHandler _keyDownHandler;
        private readonly KeyEventHandler _keyUpHandler;
        private bool _hovered;
        private bool _pressed;

        internal PressState(ButtonBase button, UIElement icon)
        {
            _button = button;
            Icon = icon;
            _pointerPressedHandler = PointerPressed;
            _pointerReleasedHandler = PointerReleased;
            _pointerLostHandler = PointerLost;
            _pointerEnteredHandler = PointerEntered;
            _pointerExitedHandler = PointerExited;
            _keyDownHandler = KeyDown;
            _keyUpHandler = KeyUp;
            button.Loaded += Loaded;
            button.Unloaded += Unloaded;
            button.IsEnabledChanged += EnabledChanged;
            button.LostFocus += LostFocus;
            button.AddHandler(UIElement.PointerPressedEvent, _pointerPressedHandler, true);
            button.AddHandler(UIElement.PointerReleasedEvent, _pointerReleasedHandler, true);
            button.AddHandler(UIElement.PointerCanceledEvent, _pointerLostHandler, true);
            button.AddHandler(UIElement.PointerCaptureLostEvent, _pointerLostHandler, true);
            button.AddHandler(UIElement.PointerEnteredEvent, _pointerEnteredHandler, true);
            button.AddHandler(UIElement.PointerExitedEvent, _pointerExitedHandler, true);
            button.AddHandler(UIElement.KeyDownEvent, _keyDownHandler, true);
            button.AddHandler(UIElement.KeyUpEvent, _keyUpHandler, true);
            if (button.IsLoaded) Loaded(button, new RoutedEventArgs());
        }

        internal static CompositionEasingFunction CreateTitleBarEase(Compositor compositor) =>
            compositor.CreateCubicBezierEasingFunction(new Vector2(0.12f, 0.92f), new Vector2(0.22f, 1.0f));

        private void EnsureSurfaceVisuals()
        {
            _button.ApplyTemplate();
            if (_hoverSurface is null)
            {
                _hoverSurface = FindDescendantBorder(_button, "HoverSurface");
                if (_hoverSurface is not null)
                {
                    try
                    {
                        _hoverVisual = ElementCompositionPreview.GetElementVisual(_hoverSurface);
                        _hoverVisual.Opacity = _hovered ? 1f : 0f;
                    }
                    catch (Exception error) when (CompositionUnavailable(error)) { _hoverVisual = null; }
                }
            }
            if (_pressedSurface is null)
            {
                _pressedSurface = FindDescendantBorder(_button, "PressedSurface");
                if (_pressedSurface is not null)
                {
                    try
                    {
                        _pressedVisual = ElementCompositionPreview.GetElementVisual(_pressedSurface);
                        _pressedVisual.Opacity = _pressed ? 1f : 0f;
                    }
                    catch (Exception error) when (CompositionUnavailable(error)) { _pressedVisual = null; }
                }
            }
        }

        private static Border? FindDescendantBorder(DependencyObject root, string name)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Border border && string.Equals(border.Name, name, StringComparison.Ordinal))
                {
                    return border;
                }
                var nested = FindDescendantBorder(child, name);
                if (nested is not null) return nested;
            }
            return null;
        }

        private void Loaded(object sender, RoutedEventArgs args)
        {
            Motion.SetPressFeedback(_button, false);
            if (!_subscribed)
            {
                Motion.PreferencesChanged += PreferencesChanged;
                _subscribed = true;
            }
            EnsureSurfaceVisuals();
            UpdateTransitions();
        }

        private void Unloaded(object sender, RoutedEventArgs args)
        {
            if (_subscribed) Motion.PreferencesChanged -= PreferencesChanged;
            _subscribed = false;
            Reset();
            _visual = null;
            _hoverVisual = null;
            _pressedVisual = null;
            _hoverSurface = null;
            _pressedSurface = null;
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
        private void PointerLost(object sender, PointerRoutedEventArgs args) { _pointerDown = false; _pointerInside = false; UpdatePress(); }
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
            EnsureSurfaceVisuals();
            var enabled = _button.IsEnabled;
            var hovered = enabled && _pointerInside;
            var pressed = enabled && (_keyDown || (_pointerDown && _pointerInside));
            if (_hovered != hovered)
            {
                _hovered = hovered;
                AnimateSurfaceOpacity(ref _hoverVisual, hovered ? 1f : 0f, hovered ? "OmniTitleBarHoverEnterDuration" : "OmniTitleBarHoverExitDuration");
            }
            if (_pressed == pressed) return;
            _pressed = pressed;
            AnimateSurfaceOpacity(ref _pressedVisual, pressed ? 1f : 0f, pressed ? "OmniTitleBarPressDuration" : "OmniTitleBarPressExitDuration");

            try
            {
                _visual ??= ElementCompositionPreview.GetElementVisual(Icon);
                if (Icon is FrameworkElement element)
                {
                    var w = element.ActualWidth > 0 ? (float)element.ActualWidth : 16f;
                    var h = element.ActualHeight > 0 ? (float)element.ActualHeight : 16f;
                    _visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
                }
                var scale = pressed && Resource(_button, "OmniTitleBarPressedScale") is double configured ? (float)configured : 1f;
                var duration = Duration(_button, pressed ? "OmniTitleBarPressDuration" : "OmniTitleBarPressExitDuration");
                if (!_button.IsLoaded || !Motion.Enabled || duration <= TimeSpan.Zero)
                {
                    _visual.StopAnimation("Scale");
                    _visual.Scale = Vector3.One;
                    return;
                }
                using var animation = _visual.Compositor.CreateVector3KeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                using var ease = CreateTitleBarEase(_visual.Compositor);
                animation.InsertKeyFrame(1, new Vector3(scale, scale, 1f), ease);
                animation.Duration = duration;
                animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Scale", animation);
            }
            catch (Exception error) when (CompositionUnavailable(error)) { _visual = null; }
        }

        private void AnimateSurfaceOpacity(ref Visual? visual, float targetOpacity, string durationKey)
        {
            if (visual is null) return;
            try
            {
                var duration = Duration(_button, durationKey);
                if (!_button.IsLoaded || !Motion.Enabled || duration <= TimeSpan.Zero)
                {
                    visual.StopAnimation("Opacity");
                    visual.Opacity = targetOpacity;
                    return;
                }
                using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                using var ease = CreateTitleBarEase(visual.Compositor);
                animation.InsertKeyFrame(1, targetOpacity, ease);
                animation.Duration = duration;
                animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Opacity", animation);
            }
            catch (Exception error) when (CompositionUnavailable(error)) { visual = null; }
        }

        internal void Reset()
        {
            _pointerDown = _pointerInside = _keyDown = _hovered = _pressed = false;
            try
            {
                if (_hoverVisual is not null)
                {
                    _hoverVisual.StopAnimation("Opacity");
                    _hoverVisual.Opacity = 0f;
                }
                if (_pressedVisual is not null)
                {
                    _pressedVisual.StopAnimation("Opacity");
                    _pressedVisual.Opacity = 0f;
                }
            }
            catch (Exception error) when (CompositionUnavailable(error))
            {
                _hoverVisual = null;
                _pressedVisual = null;
            }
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
            _button.RemoveHandler(UIElement.PointerPressedEvent, _pointerPressedHandler);
            _button.RemoveHandler(UIElement.PointerReleasedEvent, _pointerReleasedHandler);
            _button.RemoveHandler(UIElement.PointerCanceledEvent, _pointerLostHandler);
            _button.RemoveHandler(UIElement.PointerCaptureLostEvent, _pointerLostHandler);
            _button.RemoveHandler(UIElement.PointerEnteredEvent, _pointerEnteredHandler);
            _button.RemoveHandler(UIElement.PointerExitedEvent, _pointerExitedHandler);
            _button.RemoveHandler(UIElement.KeyDownEvent, _keyDownHandler);
            _button.RemoveHandler(UIElement.KeyUpEvent, _keyUpHandler);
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

        internal void Set(string glyph, GlyphTransitionKind kind)
        {
            if (_target == glyph) return;
            _target = glyph;
            CancelBatch();
            var rawDuration = Duration(_icon, "OmniTitleBarGlyphSwitchDuration");
            var scaledMs = Motion.ScaledDuration((int)Math.Max(1, Math.Round(rawDuration.TotalMilliseconds)));
            var duration = rawDuration <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Max(1, scaledMs));
            if (!_icon.IsLoaded || !Motion.Enabled || Motion.QualityLevel == OmniDownloader.WinUI.Core.Services.MotionQualityLevel.Off || duration <= TimeSpan.Zero)
            {
                Settle();
                return;
            }
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(_icon, true);
                _visual ??= ElementCompositionPreview.GetElementVisual(_icon);
                RefreshCenterPoint();
                var version = _version;
                if (kind == GlyphTransitionKind.Pulse)
                {
                    _icon.Glyph = _target;
                    PlayPulse(duration);
                    return;
                }
                if (kind == GlyphTransitionKind.PinSettle)
                {
                    _icon.Glyph = _target;
                    PlayPinSettle(duration);
                    return;
                }
                var rotate = kind == GlyphTransitionKind.ThemeRotate;
                if (_icon.Glyph == _target) { Fade(1, duration, version, null, rotate ? 0f : null, rotate ? 1f : null); return; }
                var half = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, duration.Ticks / 2));
                Fade(0, half, version, () =>
                {
                    _icon.Glyph = _target;
                    if (_visual is not null && rotate)
                    {
                        _visual.RotationAngleInDegrees = -35f;
                        _visual.Scale = new Vector3(0.76f, 0.76f, 1f);
                    }
                    Fade(1, half, version, null, rotate ? 0f : null, rotate ? 1f : null);
                }, rotate ? 35f : null, rotate ? 0.76f : null);
            }
            catch (Exception error) when (CompositionUnavailable(error)) { Settle(); }
        }

        private void RefreshCenterPoint()
        {
            if (_visual is null) return;
            var w = _icon.ActualWidth > 0 ? (float)_icon.ActualWidth : 16f;
            var h = _icon.ActualHeight > 0 ? (float)_icon.ActualHeight : 16f;
            _visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
        }

        private void PlayPinSettle(TimeSpan duration)
        {
            if (_visual is null) return;
            var v = _visual;
            var c = v.Compositor;
            var durMs = Math.Max(1, (int)Math.Round(duration.TotalMilliseconds));
            using var ease = PressState.CreateTitleBarEase(c);
            v.StopAnimation("RotationAngleInDegrees");
            v.StopAnimation("Translation");
            v.RotationAngleInDegrees = -18f;
            v.Properties.InsertVector3("Translation", new Vector3(0f, 1.5f, 0f));

            using var rot = c.CreateScalarKeyFrameAnimation();
            rot.InsertExpressionKeyFrame(0f, "this.StartingValue");
            rot.InsertKeyFrame(1f, 0f, ease);
            rot.Duration = TimeSpan.FromMilliseconds(durMs);
            rot.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("RotationAngleInDegrees", rot);

            using var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
            tr.InsertKeyFrame(1f, Vector3.Zero, ease);
            tr.Duration = TimeSpan.FromMilliseconds(durMs);
            tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Translation", tr);
        }

        private void PlayPulse(TimeSpan duration)
        {
            if (_visual is null) return;
            var v = _visual;
            var c = v.Compositor;
            var durMs = Math.Max(80, (int)Math.Round(duration.TotalMilliseconds));
            using var ease = PressState.CreateTitleBarEase(c);
            v.StopAnimation("Scale");
            using var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
            sc.InsertKeyFrame(0.45f, new Vector3(0.84f, 0.84f, 1f), ease);
            sc.InsertKeyFrame(1f, Vector3.One, ease);
            sc.Duration = TimeSpan.FromMilliseconds(durMs);
            sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            v.StartAnimation("Scale", sc);
        }

        private void Fade(float opacity, TimeSpan duration, int version, Action? next, float? targetRotation = null, float? targetScale = null)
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
                        visual.StopAnimation("RotationAngleInDegrees");
                        visual.StopAnimation("Scale");
                        visual.Opacity = 1;
                        visual.RotationAngleInDegrees = 0f;
                        visual.Scale = Vector3.One;
                    }
                }
                catch (Exception error) when (CompositionUnavailable(error)) { Settle(); }
            };
            batch.Completed += _completed;
            using var ease = PressState.CreateTitleBarEase(visual.Compositor);
            using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
            animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            animation.InsertKeyFrame(1, opacity, ease);
            animation.Duration = duration;
            animation.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            visual.StartAnimation("Opacity", animation);
            if (targetRotation is { } rotDeg)
            {
                using var rot = visual.Compositor.CreateScalarKeyFrameAnimation();
                rot.InsertExpressionKeyFrame(0f, "this.StartingValue");
                rot.InsertKeyFrame(1f, rotDeg, ease);
                rot.Duration = duration;
                rot.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("RotationAngleInDegrees", rot);
            }
            if (targetScale is { } s)
            {
                using var sc = visual.Compositor.CreateVector3KeyFrameAnimation();
                sc.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sc.InsertKeyFrame(1f, new Vector3(s, s, 1f), ease);
                sc.Duration = duration;
                sc.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Scale", sc);
            }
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
            try
            {
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("RotationAngleInDegrees");
                _visual.StopAnimation("Scale");
                _visual.StopAnimation("Translation");
                _visual.Opacity = 1;
                _visual.RotationAngleInDegrees = 0f;
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch (Exception error) when (CompositionUnavailable(error)) { _visual = null; }
        }
    }
}
