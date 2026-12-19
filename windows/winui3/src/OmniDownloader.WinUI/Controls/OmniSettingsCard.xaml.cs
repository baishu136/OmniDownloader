using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 对齐 Windows 11 原生 SettingsCard 的可复用列表卡片组件（支持点击跳转与右侧内嵌交互控件）
/// </summary>
[ContentProperty(Name = nameof(ActionContent))]
public sealed partial class OmniSettingsCard : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(OmniSettingsCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(OmniSettingsCard), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(OmniSettingsCard), new PropertyMetadata("\uE713"));

    public static readonly DependencyProperty ActionContentProperty = DependencyProperty.Register(
        nameof(ActionContent), typeof(object), typeof(OmniSettingsCard), new PropertyMetadata(null));

    public static readonly DependencyProperty IsClickEnabledProperty = DependencyProperty.Register(
        nameof(IsClickEnabled), typeof(bool), typeof(OmniSettingsCard), new PropertyMetadata(false));

    public event RoutedEventHandler? CardClicked;

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public object? ActionContent
    {
        get => GetValue(ActionContentProperty);
        set => SetValue(ActionContentProperty, value);
    }

    public bool IsClickEnabled
    {
        get => (bool)GetValue(IsClickEnabledProperty);
        set => SetValue(IsClickEnabledProperty, value);
    }

    private bool _hasDisabledOverrides;

    public OmniSettingsCard()
    {
        InitializeComponent();
        IsEnabledChanged += (_, _) => UpdateDisabledVisualState();
        ActualThemeChanged += (_, _) => UpdateDisabledVisualState();
        Loaded += (_, _) => UpdateDisabledVisualState();
        InteractiveCardButton.PointerEntered += (_, _) =>
        {
            if (IsClickEnabled && IsEnabled)
            {
                if (ChevronIcon.Visibility == Visibility.Visible) ChevronIcon.SetExternalHover(true);
                AnimateHoverBorder(hovered: true);
            }
        };
        InteractiveCardButton.PointerExited += (_, _) =>
        {
            ChevronIcon.SetExternalHover(false);
            AnimateHoverBorder(hovered: false);
            AnimateCardPress(pressed: false);
        };
        InteractiveCardButton.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            if (IsClickEnabled && IsEnabled) AnimateCardPress(pressed: true);
        }), true);
        InteractiveCardButton.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => AnimateCardPress(pressed: false)), true);
        InteractiveCardButton.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => AnimateCardPress(pressed: false)), true);
        InteractiveCardButton.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            AnimateHoverBorder(hovered: false);
            AnimateCardPress(pressed: false);
        }), true);
        Unloaded += (_, _) =>
        {
            ChevronIcon.SettleImmediate();
            AnimateHoverBorder(hovered: false, immediate: true);
            AnimateCardPress(pressed: false, immediate: true);
        };
    }

    private Border? _hoverBorderCache;

    private Border? ResolveHoverBorder()
    {
        if (_hoverBorderCache is not null) return _hoverBorderCache;
        InteractiveCardButton.ApplyTemplate();
        _hoverBorderCache = FindBorderByName(InteractiveCardButton, "HoverBorder");
        return _hoverBorderCache;
    }

    private static Border? FindBorderByName(DependencyObject root, string name)
    {
        if (root is Border b && b.Name == name) return b;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindBorderByName(VisualTreeHelper.GetChild(root, i), name) is { } found) return found;
        }
        return null;
    }

    private void AnimateHoverBorder(bool hovered, bool immediate = false)
    {
        var border = ResolveHoverBorder();
        if (border is null) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(border);
            var target = hovered ? 1f : 0f;
            if (immediate || !IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                v.StopAnimation("Opacity");
                v.Opacity = target;
                return;
            }
            CompositionVectorHelper.AnimateScalar(v, "Opacity", target, 140,
                hovered ? MotionProfile.EnterCurve : MotionProfile.NaturalExitCurve);
        }
        catch { }
    }

    private void AnimateCardPress(bool pressed, bool immediate = false)
    {
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(this);
            if (ActualWidth > 0 && ActualHeight > 0)
            {
                v.CenterPoint = new Vector3((float)(ActualWidth * 0.5), (float)(ActualHeight * 0.5), 0f);
            }
            if (immediate || !IsLoaded || !Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
            {
                v.StopAnimation("Scale");
                v.Scale = Vector3.One;
                return;
            }
            CompositionVectorHelper.AnimateVector3(
                v,
                "Scale",
                pressed ? new Vector3(0.992f, 0.992f, 1f) : Vector3.One,
                pressed ? 80 : 140,
                MotionProfile.EnterCurve);
        }
        catch { }
    }

    private void UpdateDisabledVisualState()
    {
        if (IsEnabled)
        {
            // 未发生禁用态覆写时不触碰局部属性，完整保留 XAML {ThemeResource ...} 实时跟随能力
            if (!_hasDisabledOverrides) return;
            CardGlyphIcon.Foreground = WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorPrimaryBrush") ?? CardGlyphIcon.Foreground;
            CardTitleText.Foreground = WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorPrimaryBrush") ?? CardTitleText.Foreground;
            CardDescriptionText.Foreground = WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorSecondaryBrush") ?? CardDescriptionText.Foreground;
            ChevronIcon.Foreground = WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorSecondaryBrush") ?? ChevronIcon.Foreground;
            StaticBgBorder.Background = WindowMaterialPalette.ResolveThemeBrush(this, "OmniCardSurfaceBrush") ?? StaticBgBorder.Background;
            StaticBgBorder.BorderBrush = WindowMaterialPalette.ResolveThemeBrush(this, "OmniCardBorderBrush") ?? StaticBgBorder.BorderBrush;
            _hasDisabledOverrides = false;
            return;
        }

        if (WindowMaterialPalette.ResolveThemeBrush(this, "TextFillColorDisabledBrush") is { } disabledFg)
        {
            CardGlyphIcon.Foreground = disabledFg;
            CardTitleText.Foreground = disabledFg;
            CardDescriptionText.Foreground = disabledFg;
            ChevronIcon.Foreground = disabledFg;
            _hasDisabledOverrides = true;
        }
        if (WindowMaterialPalette.ResolveThemeBrush(this, "OmniCardInnerSurfaceBrush") is { } disabledBg)
        {
            StaticBgBorder.Background = disabledBg;
            _hasDisabledOverrides = true;
        }
        if (WindowMaterialPalette.ResolveThemeBrush(this, "OmniCardInnerBorderBrush") is { } disabledBorder)
        {
            StaticBgBorder.BorderBrush = disabledBorder;
            _hasDisabledOverrides = true;
        }
    }

    private bool? _isStacked;

    private void RootBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ActionContent is null) return;
        // 增加滞回区间防止宽度临界 430 DIP 附近反复震荡排布
        var stacked = _isStacked switch
        {
            null => e.NewSize.Width < 430,
            true => e.NewSize.Width <= 446,
            false => e.NewSize.Width < 414
        };
        if (_isStacked == stacked) return;
        var initial = _isStacked is null;
        _isStacked = stacked;
        Grid.SetRow(ActionPresenter, stacked ? 1 : 0);
        Grid.SetColumn(ActionPresenter, stacked ? 1 : 2);
        Grid.SetColumnSpan(ActionPresenter, stacked ? 3 : 1);
        ActionPresenter.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        if (!initial && IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(ActionPresenter, true);
                var av = ElementCompositionPreview.GetElementVisual(ActionPresenter);
                av.StopAnimation("Translation");
                av.Properties.InsertVector3("Translation", new Vector3(0f, -4f, 0f));
                CompositionVectorHelper.AnimateVector3(av, "Translation", Vector3.Zero, 180, MotionProfile.EnterCurve);
            }
            catch { }
        }
    }

    private void InteractiveCardButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClickEnabled)
        {
            CardClicked?.Invoke(this, new RoutedEventArgs());
        }
    }
}
