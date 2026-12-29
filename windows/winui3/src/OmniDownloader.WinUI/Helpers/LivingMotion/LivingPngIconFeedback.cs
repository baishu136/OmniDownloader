using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 针对用户自定义 PNG 位图按钮的轻量功能语义附加器：
public enum PngSemanticRole
{
    None,
    Retry,
    LocateFolder,
    CopyUrl,
    CopyPath,
    MediaPlay
}

public static class LivingPngIconFeedback
{
    public static readonly DependencyProperty RoleProperty = DependencyProperty.RegisterAttached(
        "Role",
        typeof(PngSemanticRole),
        typeof(LivingPngIconFeedback),
        new PropertyMetadata(PngSemanticRole.None, OnRoleChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(PngHostState),
        typeof(LivingPngIconFeedback),
        new PropertyMetadata(null));

    public static void SetRole(DependencyObject element, PngSemanticRole value) => element.SetValue(RoleProperty, value);
    public static PngSemanticRole GetRole(DependencyObject element) => (PngSemanticRole)element.GetValue(RoleProperty);

    private static void OnRoleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase button) return;
        var role = e.NewValue is PngSemanticRole r ? r : PngSemanticRole.None;
        if (role == PngSemanticRole.None)
        {
            if (button.GetValue(StateProperty) is PngHostState old)
            {
                old.Detach();
                button.ClearValue(StateProperty);
            }
            return;
        }

        Motion.SetSemanticControl(button, true);
        if (button.GetValue(StateProperty) is PngHostState state)
        {
            state.UpdateRole(role);
        }
        else
        {
            var created = new PngHostState(button, role);
            button.SetValue(StateProperty, created);
            created.Attach();
        }
    }

    private sealed class PngHostState
    {
        private readonly ButtonBase _button;
        private PngSemanticRole _role;
        private readonly PointerEventHandler _enteredHandler;
        private readonly PointerEventHandler _exitedHandler;
        private readonly RoutedEventHandler _clickHandler;
        private Visual? _iconVisual;
        private BitmapIcon? _iconElement;
        private CompositionScopedBatch? _retryBatch;
        private Windows.Foundation.TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _retryBatchCompleted;
        private int _retrySeq;
        private float _retryDegrees;
        private bool _hovered;

        public PngHostState(ButtonBase button, PngSemanticRole role)
        {
            _button = button;
            _role = role;
            _enteredHandler = (_, _) => HandleHover(true);
            _exitedHandler = (_, _) => HandleHover(false);
            _clickHandler = (_, _) => HandleClick();
        }

        public void UpdateRole(PngSemanticRole role) => _role = role;

        public void Attach()
        {
            _button.AddHandler(UIElement.PointerEnteredEvent, _enteredHandler, true);
            _button.AddHandler(UIElement.PointerExitedEvent, _exitedHandler, true);
            _button.AddHandler(UIElement.PointerCaptureLostEvent, _exitedHandler, true);
            _button.Click += _clickHandler;
            _button.Unloaded += OnUnloaded;
            _button.IsEnabledChanged += OnEnabledChanged;
        }

        public void Detach()
        {
            _button.RemoveHandler(UIElement.PointerEnteredEvent, _enteredHandler);
            _button.RemoveHandler(UIElement.PointerExitedEvent, _exitedHandler);
            _button.RemoveHandler(UIElement.PointerCaptureLostEvent, _exitedHandler);
            _button.Click -= _clickHandler;
            _button.Unloaded -= OnUnloaded;
            _button.IsEnabledChanged -= OnEnabledChanged;
            _retrySeq++;
            CancelRetryBatch();
            SettleImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _hovered = false;
            SettleImmediate();
        }

        private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false)
            {
                _hovered = false;
                SettleImmediate();
            }
        }

        private Visual? EnsureIconVisual()
        {
            var iconEl = _iconElement;
            if (iconEl is null || !iconEl.IsLoaded)
            {
                iconEl = FindBitmapIcon(_button);
                if (iconEl is null) return null;
                _iconElement = iconEl;
                ElementCompositionPreview.SetIsTranslationEnabled(iconEl, true);
                _iconVisual = ElementCompositionPreview.GetElementVisual(iconEl);
            }

            if (_iconVisual is null) return null;
            var w = iconEl.ActualWidth > 0 ? iconEl.ActualWidth : (iconEl.Width > 0 ? iconEl.Width : 14);
            var h = iconEl.ActualHeight > 0 ? iconEl.ActualHeight : (iconEl.Height > 0 ? iconEl.Height : 14);
            _iconVisual.CenterPoint = new Vector3((float)(w * 0.5), (float)(h * 0.5), 0f);
            return _iconVisual;
        }

        private void HandleHover(bool hovered)
        {
            _hovered = hovered;
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_button.IsEnabled)
            {
                SettleImmediate();
                return;
            }
            var v = EnsureIconVisual();
            if (v is null) return;

            var duration = Motion.ScaledDuration(hovered ? MotionProfile.SemanticHoverInDuration : MotionProfile.SemanticHoverOutDuration);
            var curve = hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve;
            switch (_role)
            {
                case PngSemanticRole.Retry:
                    _retryDegrees = MathF.Floor(_retryDegrees / 360f) * 360f + (hovered ? 38f : 0f);
                    CompositionVectorHelper.AnimateScalar(v, "RotationAngleInDegrees", _retryDegrees, duration, curve);
                    break;
                case PngSemanticRole.LocateFolder:
                    CompositionVectorHelper.AnimateVector3(v, "Translation", hovered ? new Vector3(0f, -0.85f, 0f) : Vector3.Zero, duration, curve);
                    break;
                case PngSemanticRole.CopyUrl:
                    CompositionVectorHelper.AnimateVector3(v, "Translation", hovered ? new Vector3(0.65f, -0.65f, 0f) : Vector3.Zero, duration, curve);
                    break;
                case PngSemanticRole.CopyPath:
                    CompositionVectorHelper.AnimateVector3(v, "Translation", hovered ? new Vector3(-0.55f, 0.55f, 0f) : Vector3.Zero, duration, curve);
                    break;
                case PngSemanticRole.MediaPlay:
                    CompositionVectorHelper.AnimateVector3(v, "Translation", hovered ? new Vector3(1.1f, 0f, 0f) : Vector3.Zero, duration, curve);
                    break;
            }
        }

        private void HandleClick()
        {
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !_button.IsEnabled) return;
            var v = EnsureIconVisual();
            if (v is null) return;
            var iw = _button.ActualWidth > 1 ? (float)_button.ActualWidth : 16f;
            var ih = _button.ActualHeight > 1 ? (float)_button.ActualHeight : 16f;
            v.CenterPoint = new Vector3(iw * 0.5f, ih * 0.5f, 0f);
            // 按压瞬时叠加 140ms 中心微压回弹，与角色语义动作同帧播放。
            CompositionVectorHelper.AnimateVector3Pulse(
                v,
                "Scale",
                new Vector3(0.90f, 0.90f, 1f),
                Vector3.One,
                Motion.ScaledDuration(MotionProfile.PngIconPressBounceDuration / 2),
                Motion.ScaledDuration(MotionProfile.PngIconPressBounceDuration / 2),
                MotionProfile.EnterCurve,
                MotionProfile.NaturalExitCurve);

            switch (_role)
            {
                case PngSemanticRole.Retry:
                    CancelRetryBatch();
                    var seq = ++_retrySeq;
                    var baseTurn = MathF.Floor(_retryDegrees / 360f) * 360f + 360f;
                    _retryDegrees = baseTurn + (_hovered ? 38f : 0f);
                    var batch = v.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                    _retryBatch = batch;
                    _retryBatchCompleted = (_, _) =>
                    {
                        if (seq != _retrySeq || !ReferenceEquals(_retryBatch, batch)) return;
                        CancelRetryBatch();
                        try
                        {
                            v.StopAnimation("RotationAngleInDegrees");
                            _retryDegrees %= 360f;
                            v.RotationAngleInDegrees = _retryDegrees;
                        }
                        catch { }
                    };
                    batch.Completed += _retryBatchCompleted;
                    CompositionVectorHelper.AnimateScalar(v, "RotationAngleInDegrees", _retryDegrees, Motion.ScaledDuration(MotionProfile.RefreshIconDuration), MotionProfile.EnterCurve);
                    batch.End();
                    break;
                case PngSemanticRole.LocateFolder:
                    CompositionVectorHelper.AnimateVector3Pulse(v, "Translation", new Vector3(0f, 0.45f, 0f), _hovered ? new Vector3(0f, -0.85f, 0f) : Vector3.Zero, Motion.ScaledDuration(95), Motion.ScaledDuration(125), MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
                    break;
                case PngSemanticRole.CopyUrl:
                    CompositionVectorHelper.AnimateVector3Pulse(v, "Translation", new Vector3(1.1f, -1.1f, 0f), _hovered ? new Vector3(0.65f, -0.65f, 0f) : Vector3.Zero, Motion.ScaledDuration(95), Motion.ScaledDuration(125), MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
                    break;
                case PngSemanticRole.CopyPath:
                    CompositionVectorHelper.AnimateVector3Pulse(v, "Translation", new Vector3(-0.95f, 0.95f, 0f), _hovered ? new Vector3(-0.55f, 0.55f, 0f) : Vector3.Zero, Motion.ScaledDuration(95), Motion.ScaledDuration(125), MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
                    break;
                case PngSemanticRole.MediaPlay:
                    CompositionVectorHelper.AnimateVector3Pulse(v, "Translation", new Vector3(1.75f, 0f, 0f), _hovered ? new Vector3(1.1f, 0f, 0f) : Vector3.Zero, Motion.ScaledDuration(95), Motion.ScaledDuration(125), MotionProfile.EnterCurve, MotionProfile.NaturalExitCurve);
                    break;
            }
        }

        private void CancelRetryBatch()
        {
            var batch = _retryBatch;
            var completed = _retryBatchCompleted;
            _retryBatch = null;
            _retryBatchCompleted = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        private void SettleImmediate()
        {
            _retrySeq++;
            CancelRetryBatch();
            _retryDegrees = 0f;
            if (_iconVisual is null) return;
            try
            {
                _iconVisual.StopAnimation("RotationAngleInDegrees");
                _iconVisual.StopAnimation("Translation");
                _iconVisual.RotationAngleInDegrees = 0f;
                _iconVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }
        }

        private static BitmapIcon? FindBitmapIcon(DependencyObject root)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is BitmapIcon bmp) return bmp;
                var nested = FindBitmapIcon(child);
                if (nested is not null) return nested;
            }
            return null;
        }
    }
}
