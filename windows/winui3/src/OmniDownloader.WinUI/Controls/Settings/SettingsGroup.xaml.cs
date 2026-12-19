using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace OmniDownloader.WinUI.Controls.Settings;

/// <summary>
/// 设置页统一分组容器：用一致的 8px 圆角低对比底面包裹同类设置行，
/// 并在布局变化时自动隐藏最后一个可见子项的底部分割线，避免动态显隐行后残留孤立细线。
/// </summary>
[ContentProperty(Name = "Items")]
public sealed partial class SettingsGroup : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SettingsGroup),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsGroup)d).UpdateHeader()));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingsGroup),
        new PropertyMetadata(string.Empty, (d, _) => ((SettingsGroup)d).UpdateHeader()));

    public static readonly DependencyProperty HeaderContentProperty = DependencyProperty.Register(
        nameof(HeaderContent), typeof(object), typeof(SettingsGroup),
        new PropertyMetadata(null, (d, _) => ((SettingsGroup)d).UpdateHeader()));

    private bool _refreshQueued;

    public SettingsGroup()
    {
        InitializeComponent();
        RowsPanel.Loaded += (_, _) => QueueRefreshDividers();
        RowsPanel.LayoutUpdated += (_, _) => RefreshDividers();
    }

    public UIElementCollection Items => RowsPanel.Children;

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

    public object? HeaderContent
    {
        get => GetValue(HeaderContentProperty);
        set => SetValue(HeaderContentProperty, value);
    }

    private void UpdateHeader()
    {
        var hasTitle = !string.IsNullOrWhiteSpace(Title);
        var hasDesc = !string.IsNullOrWhiteSpace(Description);
        var hasSlot = HeaderContent is not null;

        HeaderTitleText.Text = Title ?? string.Empty;
        HeaderTitleText.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;

        HeaderDescText.Text = Description ?? string.Empty;
        HeaderDescText.Visibility = hasDesc ? Visibility.Visible : Visibility.Collapsed;

        HeaderSlotPresenter.Content = HeaderContent;
        HeaderSlotPresenter.Visibility = hasSlot ? Visibility.Visible : Visibility.Collapsed;

        HeaderGrid.Visibility = hasTitle || hasDesc || hasSlot ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QueueRefreshDividers()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherQueue?.TryEnqueue(() =>
        {
            _refreshQueued = false;
            RefreshDividers();
        });
    }

    /// <summary>仅保留非末项可见行的底部分割线，确保隐藏条件项时容器边缘保持整洁。</summary>
    public void RefreshDividers()
    {
        var visibleItems = new List<ISettingsGroupItem>();
        foreach (var child in RowsPanel.Children)
        {
            if (child is UIElement ui && ui.Visibility == Visibility.Visible && child is ISettingsGroupItem item)
            {
                visibleItems.Add(item);
            }
        }

        for (var i = 0; i < visibleItems.Count; i++)
        {
            var shouldShow = i < visibleItems.Count - 1;
            if (visibleItems[i].ShowDivider != shouldShow)
            {
                visibleItems[i].ShowDivider = shouldShow;
            }
        }
    }
}
