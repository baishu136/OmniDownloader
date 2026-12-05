using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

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
            if (IsClickEnabled && IsEnabled && ChevronIcon.Visibility == Visibility.Visible)
                Motion.Move(ChevronIcon, new System.Numerics.Vector3(2.5f, 0f, 0f), true);
        };
        InteractiveCardButton.PointerExited += (_, _) =>
        {
            Motion.Move(ChevronIcon, System.Numerics.Vector3.Zero, IsLoaded && IsEnabled);
        };
        Unloaded += (_, _) => Motion.Move(ChevronIcon, System.Numerics.Vector3.Zero, false);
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
        _isStacked = stacked;
        Grid.SetRow(ActionPresenter, stacked ? 1 : 0);
        Grid.SetColumn(ActionPresenter, stacked ? 1 : 2);
        Grid.SetColumnSpan(ActionPresenter, stacked ? 3 : 1);
        ActionPresenter.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void InteractiveCardButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsClickEnabled)
        {
            CardClicked?.Invoke(this, new RoutedEventArgs());
        }
    }
}
