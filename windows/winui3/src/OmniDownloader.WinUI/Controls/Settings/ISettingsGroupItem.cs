namespace OmniDownloader.WinUI.Controls.Settings;

/// <summary>设置分组容器子项分割线契约，用于在条件行隐藏或重排时自动抑制末行多余分割线。</summary>
public interface ISettingsGroupItem
{
    bool ShowDivider { get; set; }
}

/// <summary>支持设置页统一搜索与高亮定位的控件契约。</summary>
public interface ISettingsSearchableItem
{
    string SearchTitle { get; }
    string SearchDescription { get; }
    string SearchKeywords { get; }
    void PulseSearchHighlight();
}
