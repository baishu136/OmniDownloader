using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.UI;

namespace OmniDownloader.WinUI.Controls;

public sealed class FeaturedPlatformChip
{
    public string Name { get; }
    public string DisplayName => LocalizationService.Instance.T(Name);
    public string Keywords { get; }
    public SolidColorBrush DotBrush { get; }

    public FeaturedPlatformChip(string name, string keywords, Color dotColor)
    {
        Name = name;
        Keywords = keywords;
        DotBrush = new SolidColorBrush(dotColor);
    }
}

/// <summary>
/// 统一支持平台目录弹窗：集成 22 大深度适配平台彩色标识 + yt-dlp 全量站点解析器实时检索
/// </summary>
public sealed partial class PlatformCatalogDialog : ContentDialog
{
    private static readonly FeaturedPlatformChip[] FeaturedPlatforms =
    {
        new("哔哩哔哩", "bilibili b23", Color.FromArgb(255, 251, 114, 153)),
        new("抖音", "douyin", Color.FromArgb(255, 110, 116, 128)),
        new("快手", "kuaishou", Color.FromArgb(255, 255, 80, 0)),
        new("小红书", "xiaohongshu xhs", Color.FromArgb(255, 255, 36, 66)),
        new("微博", "weibo", Color.FromArgb(255, 227, 75, 83)),
        new("YouTube", "youtube", Color.FromArgb(255, 255, 0, 0)),
        new("西瓜视频", "ixigua xigua", Color.FromArgb(255, 59, 91, 219)),
        new("TikTok", "tiktok", Color.FromArgb(255, 0, 194, 214)),
        new("X (Twitter)", "twitter x", Color.FromArgb(255, 29, 161, 242)),
        new("Instagram", "instagram", Color.FromArgb(255, 225, 48, 108)),
        new("Facebook", "facebook", Color.FromArgb(255, 24, 119, 242)),
        new("Reddit", "reddit", Color.FromArgb(255, 255, 69, 0)),
        new("Twitch", "twitch", Color.FromArgb(255, 145, 70, 255)),
        new("优酷", "youku", Color.FromArgb(255, 34, 139, 230)),
        new("爱奇艺", "iqiyi", Color.FromArgb(255, 0, 190, 6)),
        new("AcFun", "acfun", Color.FromArgb(255, 253, 76, 91)),
        new("虎牙", "huya", Color.FromArgb(255, 255, 162, 0)),
        new("TED", "ted", Color.FromArgb(255, 230, 43, 30)),
        new("Internet Archive", "archive", Color.FromArgb(255, 100, 116, 139)),
        new("Pinterest", "pinterest", Color.FromArgb(255, 230, 0, 35)),
        new("Pixiv", "pixiv", Color.FromArgb(255, 0, 150, 250)),
        new("小黑盒", "xiaoheihe heybox", Color.FromArgb(255, 100, 116, 139)),
    };

    private readonly AppServices _services;
    private List<string> _allExtractors = new();
    private readonly CancellationTokenSource _loadCts = new();
    private bool _closed;
    private Brush? _smokeBrush;
    private Brush? _surfaceBrush;
    private Brush? _borderBrush;
    private Brush? _transparentBrush;

    public PlatformCatalogDialog(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += Dialog_Loaded;
        Opened += Dialog_Opened;
        Closed += Dialog_Closed;
        FeaturedHintText.Text = _services.Loc.SupportedPlatformsHint + "\n" + _services.Loc.T("部分高画质/会员或风控资源需在「设置 → 账号」完成登录后解析。");
        FeaturedPlatformsControl.ItemsSource = FeaturedPlatforms;
        _ = LoadCatalogAsync();
    }

    internal void ApplyPlatformCatalogSurfaceSpec(Brush smokeBrush, Brush surfaceBrush, Brush borderBrush, Brush transparentBrush)
    {
        _smokeBrush = smokeBrush;
        _surfaceBrush = surfaceBrush;
        _borderBrush = borderBrush;
        _transparentBrush = transparentBrush;
        SyncTemplateSurfaces();
    }

    private void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Dialog_Loaded;
        Localized.RefreshTree(this);
        SyncTemplateSurfaces();
    }

    private void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        SyncTemplateSurfaces();
    }

    private void SyncTemplateSurfaces()
    {
        if (_surfaceBrush is null) return;
        try
        {
            Background = _surfaceBrush;
            if (_borderBrush is not null) BorderBrush = _borderBrush;

            // 沿可视化模板确保遮罩层与底层弹窗背景一致落地，清除内置主题叠色阻挡毛玻璃采样
            if (FindTemplateElement<Border>(this, "BackgroundElement") is { } bgBorder)
            {
                bgBorder.Background = _surfaceBrush;
                if (_borderBrush is not null) bgBorder.BorderBrush = _borderBrush;
            }
            if (FindTemplateElement<Grid>(this, "DialogSpace") is { } dialogSpace)
            {
                dialogSpace.Background = _surfaceBrush;
            }
            if (_transparentBrush is not null && FindTemplateElement<Border>(this, "CommandSpace") is { } cmdBorder)
            {
                cmdBorder.Background = _transparentBrush;
            }
            if (_transparentBrush is not null && FindTemplateElement<Grid>(this, "CommandSpace") is { } cmdGrid)
            {
                cmdGrid.Background = _transparentBrush;
            }
            if (_smokeBrush is not null)
            {
                // ContentDialog 可能把全屏 SmokeLayer 放在 SmokeLayerBackground / LayoutRoot 的 Border 或 Rectangle 上
                foreach (var candidateName in new[] { "SmokeLayerBackground", "LayoutRoot" })
                {
                    if (FindTemplateElement<FrameworkElement>(this, candidateName) is { } smokeEl)
                    {
                        if (smokeEl is Border smokeBorder &&
                            (candidateName == "SmokeLayerBackground" || !ReferenceEquals(smokeBorder.Background, _surfaceBrush)))
                        {
                            smokeBorder.Background = _smokeBrush;
                        }
                        else if (smokeEl is Microsoft.UI.Xaml.Shapes.Shape smokeShape)
                        {
                            smokeShape.Fill = _smokeBrush;
                        }
                        else if (smokeEl is Panel smokePanel && !ReferenceEquals(smokePanel.Background, _surfaceBrush))
                        {
                            smokePanel.Background = _smokeBrush;
                        }
                    }
                }
            }
        }
        catch { }
    }

    private static T? FindTemplateElement<T>(DependencyObject? root, string targetName) where T : FrameworkElement
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Name, targetName, StringComparison.Ordinal))
            {
                return match;
            }
            var nested = FindTemplateElement<T>(child, targetName);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        Loaded -= Dialog_Loaded;
        Opened -= Dialog_Opened;
        Closed -= Dialog_Closed;
        _smokeBrush = null;
        _surfaceBrush = null;
        _borderBrush = null;
        _transparentBrush = null;
        try { _loadCts.Cancel(); } catch { }
        try { _loadCts.Dispose(); } catch { }
    }

    private async Task LoadCatalogAsync()
    {
        try
        {
            var data = await _services.ApiClient.GetPlatformCatalogAsync(_loadCts.Token);
            if (_closed) return;
            _allExtractors = data.Extractors;
            LoadingRing.IsActive = false;
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_closed) return;
            LoadingRing.IsActive = false;
            SummaryText.Text = ex.Message;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        var matchingFeatured = string.IsNullOrEmpty(query)
            ? FeaturedPlatforms
            : FeaturedPlatforms.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        FeaturedSection.Visibility = matchingFeatured.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FeaturedPlatformsControl.ItemsSource = matchingFeatured;
        FeaturedHeaderText.Text = string.IsNullOrEmpty(query)
            ? _services.Loc.T("主流直连与深度适配平台 (%d)", FeaturedPlatforms.Length)
            : _services.Loc.T("匹配主流平台 (%d)", matchingFeatured.Length);

        var filtered = string.IsNullOrEmpty(query)
            ? _allExtractors
            : _allExtractors.Where(x => x.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        SummaryText.Text = filtered.Count > 300
            ? _services.Loc.T("共匹配 %d 个解析器，当前展示前 300 项（输入关键词缩小范围）", filtered.Count)
            : _services.Loc.T("共 %d 个解析器", filtered.Count);

        ExtractorsListView.ItemsSource = filtered.Take(300).ToList();
    }
}
