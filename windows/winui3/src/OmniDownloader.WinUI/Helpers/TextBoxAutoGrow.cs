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

/// <summary>
/// 多行文本输入自适应高度附加行为：
/// 按实际排版折行动态从 MinLines（默认 2 行）扩展到 MaxLines（如主页 5 行、批量页 10 行），超出上限后转由内部滚动条滚动。
/// </summary>
public static class TextBoxAutoGrow
{
    private static readonly ConditionalWeakTable<TextBox, AutoGrowState> States = new();

    public static readonly DependencyProperty MinLinesProperty = DependencyProperty.RegisterAttached(
        "MinLines",
        typeof(int),
        typeof(TextBoxAutoGrow),
        new PropertyMetadata(2, OnConfigChanged));

    public static readonly DependencyProperty MaxLinesProperty = DependencyProperty.RegisterAttached(
        "MaxLines",
        typeof(int),
        typeof(TextBoxAutoGrow),
        new PropertyMetadata(0, OnConfigChanged));

    public static int GetMinLines(DependencyObject obj) => (int)obj.GetValue(MinLinesProperty);
    public static void SetMinLines(DependencyObject obj, int value) => obj.SetValue(MinLinesProperty, value);

    public static int GetMaxLines(DependencyObject obj) => (int)obj.GetValue(MaxLinesProperty);
    public static void SetMaxLines(DependencyObject obj, int value) => obj.SetValue(MaxLinesProperty, value);

    private static void OnConfigChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box) return;
        var minLines = GetMinLines(box);
        var maxLines = GetMaxLines(box);
        if (maxLines <= 0)
        {
            if (States.TryGetValue(box, out var oldState))
            {
                oldState.Dispose();
                States.Remove(box);
            }
            return;
        }

        var state = States.GetValue(box, b => new AutoGrowState(b));
        state.Configure(minLines, maxLines);
    }

    private sealed class AutoGrowState : IDisposable
    {
        private readonly TextBox _box;
        private readonly TextBlock _probe = new() { TextWrapping = TextWrapping.Wrap };
        private ScrollViewer? _contentScroller;
        private double _lastWrapWidth = -1;
        private double _lastFontSize = -1;
        private double _singleLineHeight = 20;
        private double _twoLineHeight = 40;
        private int _minLines = 2;
        private int _maxLines = 5;
        private bool _updating;
        private bool _disposed;
        private Visual? _boxVisual;
        private InsetClip? _boxClip;
        private CompositionScopedBatch? _flipBatch;
        private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _flipCompleted;
        private readonly List<UIElement> _animatedSiblings = new();
        private double _settledTargetHeight = -1;
        private int _flipGen;

        internal AutoGrowState(TextBox box)
        {
            _box = box;
            _box.Loaded += OnLoaded;
            _box.Unloaded += OnUnloaded;
            _box.TextChanged += OnTextChanged;
            _box.SizeChanged += OnBoxSizeChanged;
            if (_box.IsLoaded) AttachScroller();
        }

        internal void Configure(int minLines, int maxLines)
        {
            _minLines = Math.Max(1, minLines);
            _maxLines = Math.Max(_minLines, maxLines);
            UpdateMetricsAndHeight(force: true);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AttachScroller();
            UpdateMetricsAndHeight(force: true);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            SettleFlipImmediate();
            DetachScroller();
        }

        private void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateMetricsAndHeight(force: false);
        }

        private void OnBoxSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 仅当横向可用宽度变化（窗口缩放等）时重新计算折行高度，避免高度变化触发自激循环
            var width = ResolveWrapWidth();
            if (Math.Abs(width - _lastWrapWidth) > 0.5)
            {
                UpdateMetricsAndHeight(force: true);
            }
        }

        private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e)
        {
            var width = ResolveWrapWidth();
            if (Math.Abs(width - _lastWrapWidth) > 0.5)
            {
                UpdateMetricsAndHeight(force: true);
            }
        }

        private void AttachScroller()
        {
            if (_contentScroller is not null) return;
            _box.ApplyTemplate();
            _contentScroller = FindDescendant<ScrollViewer>(_box, "ContentElement");
            if (_contentScroller is not null)
            {
                _contentScroller.SizeChanged += OnScrollerSizeChanged;
            }
        }

        private void DetachScroller()
        {
            if (_contentScroller is null) return;
            _contentScroller.SizeChanged -= OnScrollerSizeChanged;
            _contentScroller = null;
        }

        private double ResolveWrapWidth()
        {
            if (_contentScroller is { ViewportWidth: > 16 } scroller)
            {
                // Keep exact editable content width excluding horizontal padding of ContentElement
                var scPad = scroller.Padding;
                return Math.Max(24.0, scroller.ViewportWidth - scPad.Left - scPad.Right);
            }
            var p = _box.Padding;
            var b = _box.BorderThickness;
            return Math.Max(24.0, _box.ActualWidth - p.Left - p.Right - b.Left - b.Right);
        }

        private void SyncProbeTypography()
        {
            var fontSize = _box.FontSize > 0 ? _box.FontSize : 14;
            _probe.FontFamily = _box.FontFamily;
            _probe.FontSize = fontSize;
            _probe.FontWeight = _box.FontWeight;
            _probe.FontStyle = _box.FontStyle;
            _probe.CharacterSpacing = _box.CharacterSpacing;

            if (Math.Abs(fontSize - _lastFontSize) > 0.05)
            {
                _lastFontSize = fontSize;
                _probe.Text = "Ag";
                _probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _singleLineHeight = Math.Max(12.0, _probe.DesiredSize.Height);

                _probe.Text = "Ag\nAg\nAg\nAg\nAg\nAg\nAg\nAg\nAg\nAg";
                _probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var tenLineStep = (_probe.DesiredSize.Height - _singleLineHeight) / 9.0;
                _twoLineHeight = _singleLineHeight + Math.Max(_singleLineHeight * 0.85, tenLineStep);
            }
        }

        private void UpdateMetricsAndHeight(bool force)
        {
            if (_disposed || _updating) return;
            _updating = true;
            try
            {
                SyncProbeTypography();
                var wrapWidth = _box.ActualWidth > 0 ? ResolveWrapWidth() : 0;
                if (wrapWidth > 0) _lastWrapWidth = wrapWidth;

                var normalized = InputAutoGrowLogic.NormalizeForMeasurement(_box.Text);
                double measuredContentH;
                if (string.IsNullOrEmpty(normalized) || wrapWidth <= 0)
                {
                    measuredContentH = 0;
                }
                else
                {
                    _probe.Text = normalized;
                    _probe.Measure(new Size(wrapWidth, double.PositiveInfinity));
                    measuredContentH = _probe.DesiredSize.Height;
                }

                // 4 DIP 补偿 TextControl 内部字符行基线与光标边距，避免未超限时提前出现 1px 滚动条
                var verticalChrome = _box.Padding.Top + _box.Padding.Bottom
                    + _box.BorderThickness.Top + _box.BorderThickness.Bottom + 4.0;
                var (targetH, minH, maxH, _) = InputAutoGrowLogic.ComputeHeights(
                    _singleLineHeight,
                    _twoLineHeight,
                    measuredContentH,
                    verticalChrome,
                    _minLines,
                    _maxLines);

                var currentLayoutH = !double.IsNaN(_box.Height) && _box.Height > 0 ? _box.Height : _box.ActualHeight;
                var prevTargetH = _settledTargetHeight > 0 ? _settledTargetHeight : currentLayoutH;
                if (double.IsNaN(_box.MinHeight) || Math.Abs(_box.MinHeight - minH) > 0.5) _box.MinHeight = minH;
                if (double.IsNaN(_box.MaxHeight) || Math.Abs(_box.MaxHeight - maxH) > 0.5) _box.MaxHeight = maxH;
                var heightChanged = double.IsNaN(_box.Height) || Math.Abs(prevTargetH - targetH) > 0.5;
                if (force || heightChanged)
                {
                    _settledTargetHeight = targetH;
                    var deltaH = targetH - prevTargetH;
                    var canAnimate = !force && currentLayoutH > 0 && Math.Abs(deltaH) > 0.5
                        && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off && _box.IsLoaded;
                    if (!canAnimate)
                    {
                        SettleFlipImmediate();
                        _box.Height = targetH;
                    }
                    else
                    {
                        PlayHeightFlip((float)currentLayoutH, (float)targetH);
                    }
                }
            }
            finally
            {
                _updating = false;
            }
        }

        private void PlayHeightFlip(float currentLayoutH, float targetH)
        {
            try
            {
                var siblings = CollectFollowingVerticalSiblings();
                _boxVisual ??= ElementCompositionPreview.GetElementVisual(_box);
                var compositor = _boxVisual.Compositor;
                _boxClip ??= compositor.CreateInsetClip(0f, 0f, 0f, 0f);
                _boxVisual.Clip = _boxClip;

                // 收缩时先保留布局高度并通过 BottomInset 与兄弟位移同步收拢，结束后再提交 targetH，
                // 保持“可视底边 = 布局底边 - BottomInset”在任意连击打断下连续。
                float layoutDelta;
                float clipTarget;
                float siblingTargetY;
                if (targetH >= currentLayoutH)
                {
                    layoutDelta = targetH - currentLayoutH;
                    _box.Height = targetH;
                    clipTarget = 0f;
                    siblingTargetY = 0f;
                }
                else
                {
                    layoutDelta = 0f;
                    clipTarget = currentLayoutH - targetH;
                    siblingTargetY = -clipTarget;
                }

                CancelFlipBatch();
                var gen = ++_flipGen;
                var durationMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.AutoGrowFlipDuration));
                var duration = TimeSpan.FromMilliseconds(durationMs);
                using var ease = Motion.CreateBezierEase(compositor, targetH >= currentLayoutH ? MotionProfile.CardExpandCurve : MotionProfile.CardCollapseCurve);

                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _flipBatch = batch;
                _flipCompleted = (_, _) =>
                {
                    if (gen != _flipGen || !ReferenceEquals(_flipBatch, batch)) return;
                    SettleFlipImmediate();
                };
                batch.Completed += _flipCompleted;

                _boxClip.StopAnimation("BottomInset");
                if (layoutDelta > 0f)
                {
                    _boxClip.BottomInset += layoutDelta;
                }
                using var clipAnim = compositor.CreateScalarKeyFrameAnimation();
                clipAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                clipAnim.InsertKeyFrame(1f, clipTarget, ease);
                clipAnim.Duration = duration;
                clipAnim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                _boxClip.StartAnimation("BottomInset", clipAnim);

                _animatedSiblings.Clear();
                foreach (var sibling in siblings)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(sibling, true);
                    var sv = ElementCompositionPreview.GetElementVisual(sibling);
                    sv.StopAnimation("Translation");
                    var existing = sv.Properties.TryGetVector3("Translation", out var cur) == CompositionGetValueStatus.Succeeded
                        ? cur
                        : Vector3.Zero;
                    if (layoutDelta > 0f)
                    {
                        sv.Properties.InsertVector3("Translation", new Vector3(existing.X, existing.Y - layoutDelta, existing.Z));
                    }

                    using var tr = compositor.CreateVector3KeyFrameAnimation();
                    tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                    tr.InsertKeyFrame(1f, new Vector3(0f, siblingTargetY, 0f), ease);
                    tr.Duration = duration;
                    tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    sv.StartAnimation("Translation", tr);
                    _animatedSiblings.Add(sibling);
                }

                batch.End();
            }
            catch { SettleFlipImmediate(); }
        }

        private List<UIElement> CollectFollowingVerticalSiblings()
        {
            var result = new List<UIElement>();
            var seen = new HashSet<UIElement>();
            DependencyObject? current = _box;
            var depth = 0;
            while (current is not null && depth++ < 6)
            {
                DependencyObject? parent = null;
                try { parent = VisualTreeHelper.GetParent(current); } catch { }
                if (parent is StackPanel stack && stack.Orientation == Orientation.Vertical)
                {
                    var idx = stack.Children.IndexOf(current as UIElement);
                    if (idx >= 0)
                    {
                        for (int i = idx + 1; i < stack.Children.Count; i++)
                        {
                            var child = stack.Children[i];
                            if (child.Visibility == Visibility.Visible && seen.Add(child))
                            {
                                result.Add(child);
                            }
                        }
                    }
                }
                current = parent;
            }
            return result;
        }

        private void CancelFlipBatch()
        {
            var batch = _flipBatch;
            var completed = _flipCompleted;
            _flipBatch = null;
            _flipCompleted = null;
            if (batch is null) return;
            try
            {
                if (completed is not null) batch.Completed -= completed;
                batch.Dispose();
            }
            catch { }
        }

        private void SettleFlipImmediate()
        {
            _flipGen++;
            CancelFlipBatch();
            if (_settledTargetHeight > 0 && (double.IsNaN(_box.Height) || Math.Abs(_box.Height - _settledTargetHeight) > 0.5))
            {
                var wasUpdating = _updating;
                _updating = true;
                try { _box.Height = _settledTargetHeight; }
                finally { _updating = wasUpdating; }
            }
            if (_boxClip is not null)
            {
                try
                {
                    _boxClip.StopAnimation("BottomInset");
                    _boxClip.BottomInset = 0f;
                }
                catch { }
            }
            foreach (var sibling in _animatedSiblings)
            {
                try
                {
                    var sv = ElementCompositionPreview.GetElementVisual(sibling);
                    sv.StopAnimation("Translation");
                    sv.Properties.InsertVector3("Translation", Vector3.Zero);
                }
                catch { }
            }
            _animatedSiblings.Clear();
        }

        private static T? FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T target && string.Equals(target.Name, name, StringComparison.Ordinal)) return target;
                var nested = FindDescendant<T>(child, name);
                if (nested is not null) return nested;
            }
            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _box.Loaded -= OnLoaded;
            _box.Unloaded -= OnUnloaded;
            _box.TextChanged -= OnTextChanged;
            _box.SizeChanged -= OnBoxSizeChanged;
            DetachScroller();
        }
    }
}
