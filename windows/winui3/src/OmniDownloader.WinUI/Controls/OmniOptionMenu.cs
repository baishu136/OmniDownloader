using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace OmniDownloader.WinUI.Controls;

public enum OptionMenuState
{
    Closed = 0,
    Opening = 1,
    Opened = 2,
    Closing = 3
}

public sealed record OmniOptionMenuItem(
    string Label,
    Action? OnClick,
    bool? Selected = null,
    bool IsEnabled = true,
    bool DeferActionUntilClosed = false,
    string? Glyph = null,
    Func<FrameworkElement>? IconFactory = null);

/// <summary>
/// 第 09 节：忠实移植 Android OmniOptionMenu 的桌面锚定式菜单组件。
/// - 四态生命周期 Closed / Opening / Opened / Closing，关闭时先禁用二次选择、播完 250ms 完整收起后才卸载 Popup
/// - 严格复现 350ms CubicBezier(0.34,1.25,0.64,1) 展开、250ms CubicBezier(0.22,1,0.36,1) 收起、
///   32x32 DIP 起始动态圆角裁切（min(20, min(W,H)/2)）与内容区 40*(1-p) 位移 / 0.97+0.03p 缩放
/// - 完整支持 Esc、方向键上下、Enter、外部点击柔顺关闭、锚点卸载安全清场与三档降级策略
/// </summary>
internal sealed class OmniOptionMenu : ILivingMotionParticipant
{
    private static readonly SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    private readonly List<Button> _itemButtons = new();
    private Popup? _popup;
    private Border? _panel;
    private ScrollViewer? _scrollViewer;
    private Grid? _itemsContainer;
    private Border? _hoverPill;
    private StackPanel? _itemsHost;
    private bool _hoverPillPlaced;
    private FrameworkElement? _anchor;
    private XamlRoot? _xamlRoot;
    private UIElement? _outsideInputRoot;
    private PointerEventHandler? _outsidePointerHandler;

    private CompositionPropertySet? _propSet;
    private CompositionRoundedRectangleGeometry? _clipGeo;
    private ExpressionAnimation? _clipSizeExpr;
    private ExpressionAnimation? _clipOffsetExpr;
    private ExpressionAnimation? _clipRadiusExpr;
    private ExpressionAnimation? _contentOpExpr;
    private ExpressionAnimation? _contentTransExpr;
    private ExpressionAnimation? _contentScaleExpr;

    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _batchCompleted;
    private Action? _pendingAfterClose;
    private int _lifecycleGen;
    private double _panelW = MotionProfile.MenuDefaultWidth;
    private double _panelH = 120;
    private bool _opensAbove;
    private bool _isClosingStarted;

    public OptionMenuState State { get; private set; } = OptionMenuState.Closed;
    public bool IsOpen => State != OptionMenuState.Closed;
    public bool IsAnimating => State is OptionMenuState.Opening or OptionMenuState.Closing && _activeBatch is not null;

    public void ShowAt(FrameworkElement anchor, IReadOnlyList<OmniOptionMenuItem> items)
    {
        if (anchor is null || items is null || items.Count == 0 || !anchor.IsLoaded || anchor.XamlRoot is null)
        {
            return;
        }

        ForceImmediateClose();
        _anchor = anchor;
        _xamlRoot = anchor.XamlRoot;
        _anchor.Unloaded += OnAnchorUnloaded;
        _xamlRoot.Changed += OnXamlRootChanged;
        _isClosingStarted = false;
        _pendingAfterClose = null;
        _lifecycleGen++;

        BuildVisualTree(anchor, items);
        if (_popup is null || _panel is null || _scrollViewer is null) return;

        var rootSize = _xamlRoot.Size;
        var availW = Math.Max(32.0, rootSize.Width - MotionProfile.MenuEdgeMargin * 2.0);
        var availH = Math.Max(32.0, rootSize.Height - MotionProfile.MenuEdgeMargin * 2.0);
        var maxH = Math.Min(MotionProfile.MenuMaxHeight, availH);

        _panel.MaxWidth = availW;
        _panel.MaxHeight = maxH;
        _scrollViewer.MaxHeight = Math.Max(32.0, maxH - MotionProfile.MenuInnerPadding * 2.0);
        // 在挂载 Popup 前，先触发每个条目 Button 模板并测量内容行真实自然宽度，保证长选项（如多语言）自适应宽而不截断
        var naturalMaxRowW = 0.0;
        foreach (var btn in _itemButtons)
        {
            btn.ApplyTemplate();
            if (btn.Content is UIElement rowEl)
            {
                rowEl.Measure(new Size(Math.Min(360.0, availW), 200.0));
                naturalMaxRowW = Math.Max(naturalMaxRowW, rowEl.DesiredSize.Width);
            }
        }
        _panel.Measure(new Size(availW, maxH));

        var desiredPanelW = Math.Max(_panel.DesiredSize.Width, naturalMaxRowW + MotionProfile.MenuInnerPadding * 2.0 + 4.0);
        _panelW = Math.Clamp(
            Math.Max(MotionProfile.MenuDefaultWidth, desiredPanelW),
            Math.Min(MotionProfile.MenuDefaultWidth, availW),
            Math.Min(Math.Max(MotionProfile.MenuDefaultWidth, 360.0), availW));
        _panel.Width = _panelW;
        _panel.Measure(new Size(_panelW, maxH));
        _panelH = Math.Clamp(_panel.DesiredSize.Height, 44.0, maxH);
        _panel.Height = _panelH;

        var rootVisual = _xamlRoot.Content;
        var pt = rootVisual is not null
            ? anchor.TransformToVisual(rootVisual).TransformPoint(new Point(0, 0))
            : new Point(MotionProfile.MenuEdgeMargin, MotionProfile.MenuEdgeMargin);

        var pos = OptionMenuPlacement.Position(
            new MenuRect(pt.X, pt.Y, pt.X + anchor.ActualWidth, pt.Y + anchor.ActualHeight),
            new MenuSize(rootSize.Width, rootSize.Height),
            new MenuSize(_panelW, _panelH),
            MotionProfile.MenuEdgeMargin,
            MotionProfile.MenuTriggerGap);

        _opensAbove = pos.OpensAbove;
        _popup.HorizontalOffset = pos.Left;
        _popup.VerticalOffset = pos.Top;
        _popup.XamlRoot = _xamlRoot;
        _popup.RequestedTheme = anchor.ActualTheme;
        State = OptionMenuState.Opening;
        _popup.IsOpen = true;
        WindowMaterialPalette.ApplyPopupSurface(_panel, anchor);

        Motion.RegisterLivingParticipant(this);
        HookOutsidePointerDismiss();
        StartOpenReveal();

        // 首项自动接收键盘焦点，保证键盘无障碍可用
        var focusGeneration = _lifecycleGen;
        anchor.DispatcherQueue?.TryEnqueue(() =>
        {
            if (focusGeneration != _lifecycleGen || State is OptionMenuState.Closed or OptionMenuState.Closing) return;
            var focusTarget = _itemButtons.FirstOrDefault(b => b.IsEnabled);
            focusTarget?.Focus(FocusState.Programmatic);
        });
    }

    public void Dismiss() => BeginClose(null, deferActionUntilClosed: false);

    public void SettleImmediate() => ForceImmediateClose();

    private void BuildVisualTree(FrameworkElement anchor, IReadOnlyList<OmniOptionMenuItem> items)
    {
        _itemButtons.Clear();

        var isDark = anchor.ActualTheme == ElementTheme.Dark;
        var fgBrush = WindowMaterialPalette.ResolveThemeBrush(anchor, "TextFillColorPrimaryBrush")
            ?? new SolidColorBrush(isDark ? Color.FromArgb(255, 242, 242, 242) : Color.FromArgb(255, 23, 25, 28));
        var hoverBrush = WindowMaterialPalette.ResolveThemeBrush(anchor, "SubtleFillColorSecondaryBrush")
            ?? new SolidColorBrush(isDark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(12, 0, 0, 0));
        var pressedBrush = new SolidColorBrush(isDark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0));

        _itemsHost = new StackPanel
        {
            Spacing = MotionProfile.MenuItemSpacing,
            Orientation = Orientation.Vertical
        };
        _hoverPill = new Border
        {
            Background = hoverBrush,
            CornerRadius = new CornerRadius(MotionProfile.MenuItemCornerRadius),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Height = MotionProfile.MenuItemMinHeight,
            IsHitTestVisible = false,
            Opacity = 0
        };
        _hoverPillPlaced = false;

        foreach (var item in items)
        {
            var btn = CreateMenuItemButton(item, fgBrush, hoverBrush, pressedBrush);
            _itemButtons.Add(btn);
            _itemsHost.Children.Add(btn);
        }

        _itemsContainer = new Grid();
        _itemsContainer.Children.Add(_hoverPill);
        _itemsContainer.Children.Add(_itemsHost);
        _itemsContainer.PointerExited += (_, _) => HideHoverPill();

        _scrollViewer = new ScrollViewer
        {
            Content = _itemsContainer,
            VerticalScrollBarVisibility = GlassEnvironment.HighContrast ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            ZoomMode = ZoomMode.Disabled
        };

        var borderBrush = GlassEnvironment.HighContrast
            ? new SolidColorBrush(GlassEnvironment.Foreground)
            : (WindowMaterialPalette.ResolveThemeBrush(anchor, "OmniCardBorderBrush")
                ?? new SolidColorBrush(isDark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(20, 0, 0, 0)));

        _panel = new Border
        {
            Background = WindowMaterialPalette.ResolveThemeBrush(anchor, "ComboBoxDropDownBackground")
                ?? new SolidColorBrush(WindowMaterialPalette.ToUiColor(MaterialPaletteSpec.Resolve(EffectiveBackdropKind.Solid, isDark, false).PopupSurface)),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(MotionProfile.MenuContainerCornerRadius),
            Padding = new Thickness(MotionProfile.MenuInnerPadding),
            Child = _scrollViewer
        };

        // 通过根层指针拦截处理外部点击，使关闭走 200ms 柔顺 BeginClose() 而不是 IsLightDismiss 硬切闪隐
        _panel.KeyDown += OnMenuKeyDown;
        _popup = new Popup
        {
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true,
            Child = _panel
        };
        _popup.Closed += OnPopupClosed;
    }

    private Button CreateMenuItemButton(
        OmniOptionMenuItem item,
        Brush fgBrush,
        Brush hoverBrush,
        Brush pressedBrush)
    {
        var rowGrid = new Grid { ColumnSpacing = 10 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (item.IconFactory is not null)
        {
            var iconEl = item.IconFactory();
            Grid.SetColumn(iconEl, 0);
            rowGrid.Children.Add(iconEl);
        }
        else if (!string.IsNullOrEmpty(item.Glyph))
        {
            var icon = new FontIcon
            {
                Glyph = item.Glyph,
                FontSize = 14,
                Foreground = fgBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            rowGrid.Children.Add(icon);
        }

        var text = new TextBlock
        {
            Text = item.Label,
            FontSize = 14,
            Foreground = fgBrush,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(text, 1);
        rowGrid.Children.Add(text);

        if (item.Selected is not null)
        {
            var checkBox = new Grid { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
            if (item.Selected == true)
            {
                checkBox.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 13, Foreground = fgBrush });
            }
            Grid.SetColumn(checkBox, 2);
            rowGrid.Children.Add(checkBox);
        }

        var clearBrush = TransparentBrush;
        var hovered = false;
        var itemBorder = new Border
        {
            CornerRadius = new CornerRadius(MotionProfile.MenuItemCornerRadius),
            Padding = new Thickness(MotionProfile.MenuItemHorizontalPadding, 8, MotionProfile.MenuItemHorizontalPadding, 8),
            MinHeight = MotionProfile.MenuItemMinHeight,
            Background = TransparentBrush,
            Opacity = item.IsEnabled ? 1.0 : 0.4,
            Child = rowGrid
        };
        Motion.RegisterBrushTransition(itemBorder, MotionProfile.MenuItemHoverDuration);

        var itemStyle = Application.Current?.Resources.TryGetValue("OmniOptionMenuItemButtonStyle", out var stObj) == true
            ? stObj as Style
            : null;
        var btn = new Button
        {
            Style = itemStyle,
            IsEnabled = item.IsEnabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = TransparentBrush,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            CornerRadius = new CornerRadius(MotionProfile.MenuItemCornerRadius),
            Content = itemBorder
        };
        Motion.SetPressFeedback(btn, false);

        void AnimateItemPress(bool pressed)
        {
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || !itemBorder.IsLoaded) return;
            try
            {
                var iv = ElementCompositionPreview.GetElementVisual(itemBorder);
                var iw = itemBorder.ActualWidth > 0 ? (float)itemBorder.ActualWidth : 180f;
                var ih = itemBorder.ActualHeight > 0 ? (float)itemBorder.ActualHeight : MotionProfile.MenuItemMinHeight;
                iv.CenterPoint = new Vector3(iw * 0.5f, ih * 0.5f, 0f);
                CompositionVectorHelper.AnimateVector3(
                    iv,
                    "Scale",
                    pressed ? new Vector3(0.985f, 0.985f, 1f) : Vector3.One,
                    pressed ? 70 : 110,
                    MotionProfile.EnterCurve);
            }
            catch { }
        }

        btn.PointerEntered += (_, _) =>
        {
            hovered = true;
            if (!_isClosingStarted && btn.IsEnabled) MoveHoverPillTo(btn);
        };
        btn.GotFocus += (_, _) =>
        {
            if (!_isClosingStarted && btn.IsEnabled) MoveHoverPillTo(btn);
        };
        btn.PointerExited += (_, _) => { hovered = false; AnimateItemPress(false); };
        btn.PointerPressed += (_, _) =>
        {
            if (!_isClosingStarted && btn.IsEnabled)
            {
                itemBorder.Background = pressedBrush;
                AnimateItemPress(true);
            }
        };
        btn.PointerReleased += (_, _) => { itemBorder.Background = clearBrush; if (hovered) MoveHoverPillTo(btn); AnimateItemPress(false); };
        btn.PointerCaptureLost += (_, _) => { itemBorder.Background = clearBrush; AnimateItemPress(false); };
        btn.PointerCanceled += (_, _) => { hovered = false; itemBorder.Background = clearBrush; AnimateItemPress(false); };
        btn.Click += (_, _) =>
        {
            if (_isClosingStarted || State is OptionMenuState.Closing or OptionMenuState.Closed || !item.IsEnabled) return;
            BeginClose(item.OnClick, item.DeferActionUntilClosed);
        };

        return btn;
    }

    private void MoveHoverPillTo(Button btn)
    {
        if (_hoverPill is null || _itemsContainer is null || !btn.IsLoaded) return;
        try
        {
            var pt = btn.TransformToVisual(_itemsContainer).TransformPoint(new Point(0, 0));
            var h = btn.ActualHeight > 1 ? btn.ActualHeight : MotionProfile.MenuItemMinHeight;
            if (Math.Abs(_hoverPill.Height - h) > 0.5) _hoverPill.Height = h;
            var pv = ElementCompositionPreview.GetElementVisual(_hoverPill);
            var targetOffset = new Vector3(0f, (float)pt.Y, 0f);
            if (!_hoverPillPlaced || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                _hoverPillPlaced = true;
                pv.StopAnimation("Offset");
                pv.Offset = targetOffset;
                pv.Opacity = 1f;
                return;
            }
            var dur = Motion.ScaledDuration(MotionProfile.OptionMenuHighlightSlideDuration);
            CompositionVectorHelper.AnimateVector3(pv, "Offset", targetOffset, dur, MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateScalar(pv, "Opacity", 1f, dur, MotionProfile.EnterCurve);
        }
        catch { }
    }

    private void HideHoverPill()
    {
        if (_hoverPill is null) return;
        try
        {
            var pv = ElementCompositionPreview.GetElementVisual(_hoverPill);
            if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                pv.StopAnimation("Opacity");
                pv.Opacity = 0f;
                return;
            }
            CompositionVectorHelper.AnimateScalar(pv, "Opacity", 0f, Motion.ScaledDuration(MotionProfile.OptionMenuHighlightSlideDuration), MotionProfile.FadeOutCurve);
        }
        catch { }
    }

    private void StartOpenReveal()
    {
        if (_panel is null || _scrollViewer is null) return;
        EnsureCompositionBinding();

        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || _propSet is null)
        {
            ApplyStaticProgress(1f);
            State = OptionMenuState.Opened;
            return;
        }

        var gen = ++_lifecycleGen;
        var isFull = Motion.QualityLevel == MotionQualityLevel.Full;
        var durMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.MenuOpenDuration));
        using var openEase = isFull ? Motion.DropdownOvershootEase(_propSet.Compositor) : Motion.Ease(_propSet.Compositor);
        StartProgressAnimation(
            fromValue: 0f,
            toValue: 1f,
            durationMs: durMs,
            ease: openEase,
            onDone: () =>
            {
                if (gen == _lifecycleGen && State == OptionMenuState.Opening)
                {
                    State = OptionMenuState.Opened;
                }
            });
    }

    private void BeginClose(Action? action, bool deferActionUntilClosed)
    {
        if (_isClosingStarted || State == OptionMenuState.Closed) return;
        _isClosingStarted = true;
        State = OptionMenuState.Closing;
        UnhookOutsidePointerDismiss();

        // 关闭期立即禁止再次触发菜单项选择
        foreach (var btn in _itemButtons) btn.IsHitTestVisible = false;

        if (!deferActionUntilClosed && action is not null)
        {
            var actionGeneration = _lifecycleGen;
            try { action(); } catch { }
            // A business action may synchronously show a replacement menu or
            // unload its anchor. Its new surface must not inherit this close.
            if (actionGeneration != _lifecycleGen || State != OptionMenuState.Closing) return;
            _pendingAfterClose = null;
        }
        else
        {
            _pendingAfterClose = action;
        }

        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || _propSet is null || _popup is null || !_popup.IsOpen)
        {
            FinishClose();
            return;
        }

        var gen = ++_lifecycleGen;
        var durMs = Math.Max(1, Motion.ScaledDuration(MotionProfile.MenuCloseDuration));
        using var closeEase = Motion.RevealEase(_propSet.Compositor);
        StartProgressAnimation(
            fromValue: null,
            toValue: 0f,
            durationMs: durMs,
            ease: closeEase,
            onDone: () =>
            {
                if (gen == _lifecycleGen)
                {
                    FinishClose();
                }
            });
    }

    private void FinishClose()
    {
        var pending = _pendingAfterClose;
        _pendingAfterClose = null;
        var anchor = _anchor;

        ForceImmediateClose();
        try { anchor?.Focus(FocusState.Programmatic); } catch { }

        if (pending is not null)
        {
            try { pending(); } catch { }
        }
    }

    private void ForceImmediateClose()
    {
        _lifecycleGen++;
        _isClosingStarted = false;
        UnhookOutsidePointerDismiss();
        CancelActiveBatch();

        if (_anchor is not null)
        {
            try { _anchor.Unloaded -= OnAnchorUnloaded; } catch { }
            _anchor = null;
        }
        if (_xamlRoot is not null)
        {
            try { _xamlRoot.Changed -= OnXamlRootChanged; } catch { }
            _xamlRoot = null;
        }

        if (_panel is not null)
        {
            try
            {
                var pv = ElementCompositionPreview.GetElementVisual(_panel);
                pv.StopAnimation("Opacity");
                pv.Clip = null;
            }
            catch { }
        }
        if (_scrollViewer is not null)
        {
            try
            {
                var cv = ElementCompositionPreview.GetElementVisual(_scrollViewer);
                cv.StopAnimation("Opacity");
                cv.StopAnimation("Translation");
                cv.StopAnimation("Scale");
            }
            catch { }
        }

        DisposeExpressions();
        if (_panel is not null) _panel.KeyDown -= OnMenuKeyDown;
        if (_popup is not null)
        {
            _popup.Closed -= OnPopupClosed;
            try { _popup.IsOpen = false; _popup.Child = null; } catch { }
            _popup = null;
        }
        _panel = null;
        _scrollViewer = null;
        _itemsHost = null;
        _itemButtons.Clear();
        State = OptionMenuState.Closed;
    }

    private void EnsureCompositionBinding()
    {
        if (_panel is null || _scrollViewer is null || _propSet is not null) return;
        ElementCompositionPreview.SetIsTranslationEnabled(_scrollViewer, true);
        var panelV = ElementCompositionPreview.GetElementVisual(_panel);
        var contentV = ElementCompositionPreview.GetElementVisual(_scrollViewer);
        var compositor = panelV.Compositor;

        var ps = compositor.CreatePropertySet();
        ps.InsertScalar("P", 0f);
        ps.InsertScalar("W", (float)_panelW);
        ps.InsertScalar("H", (float)_panelH);
        ps.InsertScalar("R", MotionProfile.MenuContainerCornerRadius);
        ps.InsertScalar("Above", _opensAbove ? 1f : 0f);
        ps.InsertScalar("DirY", _opensAbove ? MotionProfile.MenuContentTravel : -MotionProfile.MenuContentTravel);
        _propSet = ps;

        var geo = compositor.CreateRoundedRectangleGeometry();
        _clipGeo = geo;
        panelV.Clip = compositor.CreateGeometricClip(geo);

        var seed = MotionProfile.MenuInitialRevealSize;
        var baseScale = MotionProfile.MenuContentInitialScale;

        // Clip 锁定完整宽度 ep.W，仅沿触发方向垂直展开高度，消除斜向拉伸变形
        _clipSizeExpr = compositor.CreateExpressionAnimation(
            $"Vector2(ep.W, Clamp({seed:0.##} + (ep.H - {seed:0.##}) * ep.P, {seed:0.##}, ep.H))");
        _clipSizeExpr.SetReferenceParameter("ep", ps);
        geo.StartAnimation("Size", _clipSizeExpr);

        _clipOffsetExpr = compositor.CreateExpressionAnimation(
            $"Vector2(0.0, ep.Above > 0.5 ? (ep.H - Clamp({seed:0.##} + (ep.H - {seed:0.##}) * ep.P, {seed:0.##}, ep.H)) : 0.0)");
        _clipOffsetExpr.SetReferenceParameter("ep", ps);
        geo.StartAnimation("Offset", _clipOffsetExpr);

        _clipRadiusExpr = compositor.CreateExpressionAnimation(
            $"Vector2(Min(ep.R, Min(ep.W, Clamp({seed:0.##} + (ep.H - {seed:0.##}) * ep.P, {seed:0.##}, ep.H)) * 0.5), Min(ep.R, Min(ep.W, Clamp({seed:0.##} + (ep.H - {seed:0.##}) * ep.P, {seed:0.##}, ep.H)) * 0.5))");
        _clipRadiusExpr.SetReferenceParameter("ep", ps);
        geo.StartAnimation("CornerRadius", _clipRadiusExpr);

        panelV.Opacity = 1f;

        contentV.CenterPoint = new Vector3((float)(_panelW * 0.5), _opensAbove ? (float)_panelH : 0f, 0f);
        _contentOpExpr = compositor.CreateExpressionAnimation("Clamp(ep.P, 0.0, 1.0)");
        _contentOpExpr.SetReferenceParameter("ep", ps);
        contentV.StartAnimation("Opacity", _contentOpExpr);

        // 内容采用同轴 Y 向 ±10 DIP 温和进入，替代横向飘入
        _contentTransExpr = compositor.CreateExpressionAnimation("Vector3(0.0, ep.DirY * (1.0 - ep.P), 0.0)");
        _contentTransExpr.SetReferenceParameter("ep", ps);
        contentV.StartAnimation("Translation", _contentTransExpr);

        _contentScaleExpr = compositor.CreateExpressionAnimation(
            $"Vector3({baseScale:0.##} + {1.0 - baseScale:0.##} * ep.P, {baseScale:0.##} + {1.0 - baseScale:0.##} * ep.P, 1.0)");
        _contentScaleExpr.SetReferenceParameter("ep", ps);
        contentV.StartAnimation("Scale", _contentScaleExpr);
    }

    private void ApplyStaticProgress(float p)
    {
        if (_propSet is not null) _propSet.InsertScalar("P", p);
        if (_panel is not null)
        {
            var pv = ElementCompositionPreview.GetElementVisual(_panel);
            pv.Opacity = 1f;
            pv.Clip = null;
        }
        if (_scrollViewer is not null)
        {
            var cv = ElementCompositionPreview.GetElementVisual(_scrollViewer);
            cv.Opacity = Math.Clamp(p, 0f, 1f);
            cv.Properties.InsertVector3("Translation", Vector3.Zero);
            cv.Scale = Vector3.One;
        }
    }

    private void StartProgressAnimation(float? fromValue, float toValue, int durationMs, CompositionEasingFunction ease, Action onDone)
    {
        if (_propSet is null) return;
        CancelActiveBatch();

        var compositor = _propSet.Compositor;
        if (fromValue is { } f) _propSet.InsertScalar("P", f);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeBatch = batch;
        _batchCompleted = (_, _) => onDone();
        batch.Completed += _batchCompleted;

        using var anim = compositor.CreateScalarKeyFrameAnimation();
        if (fromValue is { } fv) anim.InsertKeyFrame(0f, fv);
        else anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, toValue, ease);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        _propSet.StartAnimation("P", anim);

        batch.End();
    }

    private void CancelActiveBatch()
    {
        var b = _activeBatch;
        var c = _batchCompleted;
        _activeBatch = null;
        _batchCompleted = null;
        if (b is not null)
        {
            try { if (c is not null) b.Completed -= c; b.Dispose(); } catch { }
        }
    }

    private void DisposeExpressions()
    {
        _clipSizeExpr?.Dispose(); _clipSizeExpr = null;
        _clipOffsetExpr?.Dispose(); _clipOffsetExpr = null;
        _clipRadiusExpr?.Dispose(); _clipRadiusExpr = null;
        _contentOpExpr?.Dispose(); _contentOpExpr = null;
        _contentTransExpr?.Dispose(); _contentTransExpr = null;
        _contentScaleExpr?.Dispose(); _contentScaleExpr = null;
        _clipGeo?.Dispose(); _clipGeo = null;
        _propSet?.Dispose(); _propSet = null;
    }

    private void OnPopupClosed(object? sender, object args)
    {
        if (ReferenceEquals(sender, _popup)) FinishClose();
    }

    private void OnMenuKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            BeginClose(null, false);
            return;
        }
        if (e.Key is VirtualKey.Down or VirtualKey.Up or VirtualKey.Home or VirtualKey.End)
        {
            var enabled = _itemButtons.Where(b => b.IsEnabled).ToList();
            if (enabled.Count == 0) return;
            var cur = enabled.FindIndex(b => b.FocusState != FocusState.Unfocused);
            var next = e.Key switch
            {
                VirtualKey.Down => cur < 0 ? 0 : (cur + 1) % enabled.Count,
                VirtualKey.Up => cur <= 0 ? enabled.Count - 1 : cur - 1,
                VirtualKey.Home => 0,
                VirtualKey.End => enabled.Count - 1,
                _ => 0
            };
            enabled[next].Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }

    private void HookOutsidePointerDismiss()
    {
        UnhookOutsidePointerDismiss();
        if (_xamlRoot?.Content is not UIElement root) return;
        _outsideInputRoot = root;
        _outsidePointerHandler = OnRootPointerPressed;
        root.AddHandler(UIElement.PointerPressedEvent, _outsidePointerHandler, true);
    }

    private void UnhookOutsidePointerDismiss()
    {
        if (_outsideInputRoot is not null && _outsidePointerHandler is not null)
        {
            try { _outsideInputRoot.RemoveHandler(UIElement.PointerPressedEvent, _outsidePointerHandler); } catch { }
        }
        _outsideInputRoot = null;
        _outsidePointerHandler = null;
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isClosingStarted || State is OptionMenuState.Closed or OptionMenuState.Closing || _panel is null) return;
        try
        {
            var pt = e.GetCurrentPoint(_panel).Position;
            if (pt.X >= 0 && pt.Y >= 0 && pt.X <= _panel.ActualWidth && pt.Y <= _panel.ActualHeight)
            {
                return;
            }
        }
        catch { }
        BeginClose(null, deferActionUntilClosed: false);
    }

    private void OnAnchorUnloaded(object sender, RoutedEventArgs e) => ForceImmediateClose();
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (State is OptionMenuState.Opening or OptionMenuState.Opened)
        {
            BeginClose(null, false);
        }
    }
}
