using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using Windows.Foundation;

namespace OmniDownloader.WinUI.Helpers;

public static partial class Motion
{
    private static readonly ConditionalWeakTable<UIElement, ExpandMotionState> ExpandStates = new();

    /// <summary>
    /// 可展开明细卡片区域驱动：结合实时布局高度裁剪、微位移与透明度揭示，
    /// 支持在展开/收起任意进度下无跳变反向打断，并在完成后恢复全自适应布局。
    /// </summary>
    internal static void AnimateExpandedContainer(UIElement element, bool expanded)
    {
        var state = ExpandStates.GetValue(element, static el => new ExpandMotionState(el));
        state.SetExpanded(expanded);
    }

    internal static void SettleExpandedContainer(UIElement element, bool visible)
    {
        if (ExpandStates.TryGetValue(element, out var state))
        {
            state.SetImmediate(visible);
        }
        else if (element is FrameworkElement fe)
        {
            fe.ClearValue(FrameworkElement.MaxHeightProperty);
            fe.ClearValue(UIElement.ClipProperty);
        }
    }

    private sealed class ExpandMotionState : ILivingMotionParticipant
    {
        private readonly UIElement _element;
        private readonly FrameworkElement? _fe;
        private readonly Visual _visual;
        private bool _targetExpanded;
        private bool _animating;
        private double _fromHeight;
        private double _toHeight;
        private float _fromOpacity;
        private float _toOpacity;
        private float _fromShiftY;
        private float _toShiftY;
        private float _fromScaleY;
        private float _toScaleY;
        private double _clipWidth = 4096;
        private int _durationMs;
        private long _startTimestamp;
        private MotionBezier _curve;
        private bool _renderingHooked;

        public bool IsAnimating => _animating;

        public ExpandMotionState(UIElement element)
        {
            _element = element;
            _fe = element as FrameworkElement;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            _visual = ElementCompositionPreview.GetElementVisual(element);
            if (_fe is not null)
            {
                _fe.Unloaded += OnUnloaded;
            }
        }

        public void SetExpanded(bool expanded)
        {
            _targetExpanded = expanded;
            if (_fe is null || !_fe.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                SetImmediate(expanded);
                return;
            }

            if (Targets.TryGetValue(_element, out var oldTarget))
            {
                oldTarget.SetImmediateVisibility(expanded);
            }

            var isLight = QualityLevel == MotionQualityLevel.Light;
            if (expanded)
            {
                BeginExpand(isLight);
            }
            else
            {
                BeginCollapse(isLight);
            }
        }

        public void SettleImmediate() => SetImmediate(_targetExpanded);

        public void SetImmediate(bool visible)
        {
            _targetExpanded = visible;
            StopRendering();
            _animating = false;

            if (_fe is not null)
            {
                _fe.ClearValue(FrameworkElement.MaxHeightProperty);
                _fe.ClearValue(UIElement.ClipProperty);
            }

            _element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
                _visual.Opacity = visible ? 1f : 0f;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                _visual.Scale = Vector3.One;
            }
            catch { }
        }

        private void BeginExpand(bool isLight)
        {
            var currentHeight = _element.Visibility == Visibility.Visible && _fe!.ActualHeight > 0.5
                ? _fe.ActualHeight
                : 0.0;
            var currentOpacity = _animating ? _visual.Opacity : (currentHeight > 0.5 ? 1f : 0f);
            var currentShiftY = _animating && _visual.Properties.TryGetVector3("Translation", out var curTr) == CompositionGetValueStatus.Succeeded
                ? curTr.Y
                : -MotionProfile.CardExpandShiftDip;
            var currentScaleY = _animating ? _visual.Scale.Y : (isLight ? 0.99f : 0.965f);

            var availWidth = ResolveAvailableWidth();
            _clipWidth = availWidth < 10000 ? Math.Max(120, availWidth) : 4096;

            _fe!.ClearValue(FrameworkElement.MaxHeightProperty);
            _element.Visibility = Visibility.Visible;
            _fe.Measure(new Size(availWidth, double.PositiveInfinity));
            var targetHeight = Math.Max(currentHeight > 1 ? currentHeight : 16.0, Math.Ceiling(_fe.DesiredSize.Height) + 1.0);

            _fromHeight = currentHeight;
            _toHeight = targetHeight;
            _fromOpacity = currentOpacity;
            _toOpacity = 1f;
            _fromShiftY = currentShiftY;
            _toShiftY = 0f;
            _fromScaleY = currentScaleY;
            _toScaleY = 1f;
            _durationMs = isLight ? 155 : MotionProfile.CardExpandDuration;
            _curve = MotionProfile.EnterCurve;

            _visual.CenterPoint = new Vector3((float)(_clipWidth * 0.5), 0f, 0f);
            ApplyFrame(0.0);
            StartRendering();
        }

        private void BeginCollapse(bool isLight)
        {
            if (_element.Visibility != Visibility.Visible || _fe is null || _fe.ActualHeight <= 0.5)
            {
                SetImmediate(false);
                return;
            }

            var currentHeight = _fe.ActualHeight;
            var currentOpacity = _visual.Opacity;
            var currentShiftY = _visual.Properties.TryGetVector3("Translation", out var curTr) == CompositionGetValueStatus.Succeeded
                ? curTr.Y
                : 0f;
            var currentScaleY = _visual.Scale.Y;
            _clipWidth = _fe.ActualWidth > 1 ? _fe.ActualWidth : 4096;

            _fromHeight = currentHeight;
            _toHeight = 0.0;
            _fromOpacity = currentOpacity > 0.01f ? currentOpacity : 1f;
            _toOpacity = 0f;
            _fromShiftY = currentShiftY;
            _toShiftY = isLight ? -4f : -MotionProfile.CardExpandShiftDip;
            _fromScaleY = currentScaleY > 0.5f ? currentScaleY : 1f;
            _toScaleY = isLight ? 0.99f : 0.97f;
            _durationMs = isLight ? 130 : MotionProfile.CardCollapseDuration;
            _curve = MotionProfile.NaturalExitCurve;

            _visual.CenterPoint = new Vector3((float)(_clipWidth * 0.5), 0f, 0f);
            ApplyFrame(0.0);
            StartRendering();
        }

        private double ResolveAvailableWidth()
        {
            if (_fe is null) return double.PositiveInfinity;
            if (_fe.ActualWidth > 4) return _fe.ActualWidth;
            if (VisualTreeHelper.GetParent(_fe) is FrameworkElement parent && parent.ActualWidth > 12)
            {
                var pad = 0.0;
                if (parent is StackPanel sp) pad = sp.Padding.Left + sp.Padding.Right;
                else if (parent is Border b) pad = b.Padding.Left + b.Padding.Right + b.BorderThickness.Left + b.BorderThickness.Right;
                var margin = _fe.Margin.Left + _fe.Margin.Right;
                return Math.Max(80.0, parent.ActualWidth - pad - margin);
            }
            return double.PositiveInfinity;
        }

        private void StartRendering()
        {
            _startTimestamp = Stopwatch.GetTimestamp();
            _animating = true;
            RegisterLivingParticipant(this);
            if (!_renderingHooked)
            {
                _renderingHooked = true;
                CompositionTarget.Rendering += OnCompositionRendering;
            }
        }

        private void StopRendering()
        {
            if (_renderingHooked)
            {
                _renderingHooked = false;
                CompositionTarget.Rendering -= OnCompositionRendering;
            }
        }

        private void OnCompositionRendering(object? sender, object e)
        {
            if (!_animating || _fe is null || !_fe.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                SetImmediate(_targetExpanded);
                return;
            }

            var elapsedMs = Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds;
            var rawProgress = _durationMs > 0 ? Math.Clamp(elapsedMs / _durationMs, 0.0, 1.0) : 1.0;
            if (rawProgress >= 1.0)
            {
                SetImmediate(_targetExpanded);
                return;
            }

            var eased = MotionProfile.EvaluateCubicBezier(_curve, rawProgress);
            ApplyFrame(eased);
        }

        private void ApplyFrame(double easedProgress)
        {
            if (_fe is null) return;
            var t = Math.Clamp(easedProgress, 0.0, 1.0);
            var h = Math.Max(0.0, _fromHeight + (_toHeight - _fromHeight) * t);
            _fe.MaxHeight = h;

            var w = _fe.ActualWidth > 4 ? _fe.ActualWidth : _clipWidth;
            _fe.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, Math.Max(1.0, w), Math.Max(0.5, h))
            };

            // 展开时透明度在前 72% 先明晰到位，避免末尾半透明拖尾；收起时平稳退隐
            var opProgress = _targetExpanded
                ? Math.Clamp(t / 0.72, 0.0, 1.0)
                : Math.Clamp(t / 0.85, 0.0, 1.0);
            _visual.Opacity = (float)(_fromOpacity + (_toOpacity - _fromOpacity) * opProgress);

            var shiftY = (float)(_fromShiftY + (_toShiftY - _fromShiftY) * t);
            _visual.Properties.InsertVector3("Translation", new Vector3(0f, shiftY, 0f));

            var scaleY = (float)Math.Clamp(_fromScaleY + (_toScaleY - _fromScaleY) * t, 0.90, 1.0);
            var scaleX = (float)Math.Clamp(0.992f + 0.008f * (scaleY - 0.96f) / 0.04f, 0.99f, 1.0);
            _visual.Scale = new Vector3(scaleX, scaleY, 1f);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => SetImmediate(_targetExpanded);
    }
}
