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
    /// 可展开明细卡片区域驱动（FLIP + 全 GPU 合成）：
    /// 展开时一次性完成布局（不再逐帧改 MaxHeight），随后由合成层裁剪揭示 + 透明度/位移接管，
    /// 并同步让下方兄弟项从「已下移」位置平滑回到原位；收起时先保持布局高度，动画结束后才真正折叠。
    /// 任意进度都可反向打断，裁剪/位移/透明度均以 this.StartingValue 从实时帧接续。
    /// </summary>
    internal static void AnimateExpandedContainer(UIElement element, bool expanded)
        => ExpandStates.GetValue(element, static el => new ExpandMotionState(el)).SetExpanded(expanded);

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
        private const int MaxShiftTargets = 64;
        private const int MaxShiftDepth = 6;

        private readonly UIElement _element;
        private readonly FrameworkElement? _fe;
        private readonly Visual _visual;
        private readonly List<UIElement> _shiftElements = new();
        private readonly List<Visual> _shiftVisuals = new();

        private CompositionRoundedRectangleGeometry? _clipGeometry;
        private CompositionGeometricClip? _clip;
        private CompositionScopedBatch? _batch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completion;
        private bool _targetExpanded;
        private bool _animating;
        private long _gen;

        public bool IsAnimating => _animating;

        public ExpandMotionState(UIElement element)
        {
            _element = element;
            _fe = element as FrameworkElement;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            _visual = ElementCompositionPreview.GetElementVisual(element);
            if (_fe is not null) _fe.Unloaded += OnUnloaded;
        }

        public void SetExpanded(bool expanded)
        {
            _targetExpanded = expanded;
            if (_fe is null || !_fe.IsLoaded || !Enabled || QualityLevel == MotionQualityLevel.Off)
            {
                SetImmediate(expanded);
                return;
            }

            if (Targets.TryGetValue(_element, out var oldTarget)) oldTarget.SetImmediateVisibility(expanded);

            if (expanded) BeginExpand(QualityLevel == MotionQualityLevel.Light);
            else BeginCollapse(QualityLevel == MotionQualityLevel.Light);
        }

        public void SettleImmediate() => SetImmediate(_targetExpanded);

        public void SetImmediate(bool visible)
        {
            _targetExpanded = visible;
            _gen++;
            _animating = false;
            CancelBatch();
            ResetShiftVisuals();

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
                _visual.Clip = null;
                _visual.Opacity = visible ? 1f : 0f;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                _visual.Scale = Vector3.One;
            }
            catch { }
        }

        private void BeginExpand(bool isLight)
        {
            var wasVisible = _element.Visibility == Visibility.Visible;
            if (!wasVisible && _animating) wasVisible = true;
            if (!_animating && wasVisible && _fe!.ActualHeight > 0.5)
            {
                // 已处于完整展开态：只做可读态归位，不重新揭示
                _visual.Clip = null;
                return;
            }

            _fe!.ClearValue(FrameworkElement.MaxHeightProperty);
            if (!wasVisible) _element.Visibility = Visibility.Visible;
            // 唯一一次布局：此后高度完全由合成层裁剪/位移负责，不再逐帧触发 Measure/Arrange
            try { _fe.UpdateLayout(); } catch { }

            var height = _fe.ActualHeight;
            if (height < 1)
            {
                SetImmediate(true);
                return;
            }

            var width = Math.Max(1.0, _fe.ActualWidth > 4 ? _fe.ActualWidth : ResolveAvailableWidth());
            var geometry = EnsureClipGeometry();
            if (!_animating)
            {
                // 规范起点（中途接管时保留实时值，由 this.StartingValue 接续）
                try
                {
                    _visual.StopAnimation("Opacity");
                    _visual.StopAnimation("Translation");
                    _visual.StopAnimation("Scale");
                }
                catch { }
                _visual.Opacity = 0f;
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", new Vector3(0f, -MotionProfile.CardExpandShiftDip, 0f));
                geometry.Size = new Vector2((float)width, 0f);
            }

            CollectShiftTargets();
            ApplyExpandShiftCompensation(height);

            var durationMs = isLight ? MotionProfile.CardExpandDurationLight : MotionProfile.CardExpandDuration;
            StartAnimations(expand: true, durationMs, CreateBezierEase(_visual.Compositor, MotionProfile.EnterCurve), width, height);
        }

        private void BeginCollapse(bool isLight)
        {
            if (_element.Visibility != Visibility.Visible)
            {
                SetImmediate(false);
                return;
            }

            var height = _fe!.ActualHeight;
            if (height < 1)
            {
                SetImmediate(false);
                return;
            }

            var width = Math.Max(1.0, _fe.ActualWidth > 4 ? _fe.ActualWidth : ResolveAvailableWidth());
            var geometry = EnsureClipGeometry();
            if (!_animating)
            {
                // 从完整可读态开始收起
                try
                {
                    _visual.StopAnimation("Opacity");
                    _visual.StopAnimation("Translation");
                    _visual.StopAnimation("Scale");
                }
                catch { }
                _visual.Opacity = 1f;
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                geometry.Size = new Vector2((float)width, (float)height);
            }

            CollectShiftTargets();

            var durationMs = isLight ? MotionProfile.CardCollapseDurationLight : MotionProfile.CardCollapseDuration;
            StartAnimations(expand: false, durationMs, CreateBezierEase(_visual.Compositor, MotionProfile.NaturalExitCurve), width, height);
        }

        /// <summary>准备（并复用）圆角几何裁剪对象，返回几何体供 GPU 动画驱动 Size。</summary>
        private CompositionRoundedRectangleGeometry EnsureClipGeometry()
        {
            if (_clipGeometry is null || _clip is null)
            {
                var compositor = _visual.Compositor;
                _clipGeometry = compositor.CreateRoundedRectangleGeometry();
                _clipGeometry.CornerRadius = Vector2.Zero;
                _clip = compositor.CreateGeometricClip(_clipGeometry);
            }
            _visual.Clip = _clip;
            return _clipGeometry;
        }

        /// <summary>收集会被明细区高度变化推挤的所有可见兄弟项（卡内 + 列表中位于其后的卡片，逐层向上）。</summary>
        private void CollectShiftTargets()
        {
            ResetShiftVisuals();
            _shiftElements.Clear();
            _shiftVisuals.Clear();

            DependencyObject? child = _element;
            for (var depth = 0; depth < MaxShiftDepth && child is not null; depth++)
            {
                DependencyObject? parent;
                try { parent = VisualTreeHelper.GetParent(child); }
                catch { parent = null; }
                if (parent is null) break;

                if (parent is Panel panel && child is UIElement current)
                {
                    var index = panel.Children.IndexOf(current);
                    if (index >= 0)
                    {
                        for (var i = index + 1; i < panel.Children.Count && _shiftElements.Count < MaxShiftTargets; i++)
                        {
                            if (panel.Children[i] is UIElement sibling && sibling.Visibility == Visibility.Visible)
                            {
                                _shiftElements.Add(sibling);
                            }
                        }
                    }
                }
                child = parent;
            }

            foreach (var element in _shiftElements)
            {
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                    _shiftVisuals.Add(ElementCompositionPreview.GetElementVisual(element));
                }
                catch { }
            }
        }

        /// <summary>展开瞬间抵消布局一次性下移的距离：同帧写入基值，随后动画从 -H 回到 0，不会渲染出跳变。</summary>
        private void ApplyExpandShiftCompensation(double height)
        {
            var offset = new Vector3(0f, -(float)height, 0f);
            foreach (var visual in _shiftVisuals)
            {
                try
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", offset);
                }
                catch { }
            }
        }

        private void StartAnimations(bool expand, int durationMs, CompositionEasingFunction ease, double width, double height)
        {
            var compositor = _visual.Compositor;
            var geometry = _clipGeometry!;
            var duration = TimeSpan.FromMilliseconds(Math.Max(40, durationMs));
            var gen = ++_gen;

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _batch = batch;
            var completion = new TypedEventHandler<object, CompositionBatchCompletedEventArgs>((_, _) => OnBatchCompleted(gen, expand));
            _completion = completion;
            batch.Completed += completion;

            _animating = true;
            RegisterLivingParticipant(this);

            // 1) 明细区圆角几何裁剪：GPU 逐帧驱动，UI 线程不再改布局
            using (var size = compositor.CreateVector2KeyFrameAnimation())
            {
                size.InsertExpressionKeyFrame(0f, "this.StartingValue");
                size.InsertKeyFrame(1f, new Vector2((float)width, expand ? (float)height : 0f), ease);
                size.Duration = duration;
                size.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                geometry.StartAnimation("Size", size);
            }

            // 2) 明细区透明度与纵向位移
            using (var opacity = compositor.CreateScalarKeyFrameAnimation())
            {
                opacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opacity.InsertKeyFrame(1f, expand ? 1f : 0f, ease);
                opacity.Duration = duration;
                opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Opacity", opacity);
            }

            using (var translation = compositor.CreateVector3KeyFrameAnimation())
            {
                translation.InsertExpressionKeyFrame(0f, "this.StartingValue");
                translation.InsertKeyFrame(
                    1f,
                    expand ? Vector3.Zero : new Vector3(0f, -MotionProfile.CardExpandShiftDip * 0.75f, 0f),
                    ease);
                translation.Duration = duration;
                translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _visual.StartAnimation("Translation", translation);
            }

            // 3) 下方兄弟项让位：展开 -H → 0（滑落归位），收起 0 → -H（同步上提）
            var siblingTarget = new Vector3(0f, expand ? 0f : -(float)height, 0f);
            foreach (var visual in _shiftVisuals)
            {
                using var sibling = compositor.CreateVector3KeyFrameAnimation();
                sibling.InsertExpressionKeyFrame(0f, "this.StartingValue");
                sibling.InsertKeyFrame(1f, siblingTarget, ease);
                sibling.Duration = duration;
                sibling.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Translation", sibling);
            }

            batch.End();
        }

        private void OnBatchCompleted(long gen, bool expand)
        {
            if (gen != _gen) return;
            _animating = false;
            CancelBatch();

            if (expand)
            {
                try
                {
                    _visual.Clip = null;
                    _visual.Opacity = 1f;
                    _visual.Scale = Vector3.One;
                    _visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
                ResetShiftVisuals();
                return;
            }

            // 收起完成：布局折叠与位移归零在同一帧完成，视觉位置保持不变（FLIP）
            _element.Visibility = Visibility.Collapsed;
            try
            {
                _visual.Clip = null;
                _visual.StopAnimation("Opacity");
                _visual.StopAnimation("Translation");
                _visual.StopAnimation("Scale");
                _visual.Opacity = 1f;
                _visual.Scale = Vector3.One;
                _visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }
            ResetShiftVisuals();
        }

        private void ResetShiftVisuals()
        {
            foreach (var visual in _shiftVisuals)
            {
                try
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
            }
        }

        private void CancelBatch()
        {
            var batch = _batch;
            var completion = _completion;
            _batch = null;
            _completion = null;
            if (batch is null) return;
            try
            {
                if (completion is not null) batch.Completed -= completion;
                batch.Dispose();
            }
            catch { }
        }

        private double ResolveAvailableWidth()
        {
            if (_fe is null) return 960.0;
            if (_fe.ActualWidth > 4) return _fe.ActualWidth;
            if (VisualTreeHelper.GetParent(_fe) is FrameworkElement parent && parent.ActualWidth > 12)
            {
                var pad = 0.0;
                if (parent is StackPanel sp) pad = sp.Padding.Left + sp.Padding.Right;
                else if (parent is Border b) pad = b.Padding.Left + b.Padding.Right + b.BorderThickness.Left + b.BorderThickness.Right;
                var margin = _fe.Margin.Left + _fe.Margin.Right;
                return Math.Max(80.0, parent.ActualWidth - pad - margin);
            }
            return 960.0;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => SetImmediate(_targetExpanded);
    }
}
