using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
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
        new("YouTube", "youtube", Color.FromArgb(255, 255, 0, 0)),
        new("TikTok", "tiktok", Color.FromArgb(255, 0, 194, 214)),
        new("Instagram", "instagram", Color.FromArgb(255, 225, 48, 108)),
        new("X (Twitter)", "twitter x", Color.FromArgb(255, 29, 161, 242)),
        new("Facebook", "facebook", Color.FromArgb(255, 24, 119, 242)),
        new("Reddit", "reddit", Color.FromArgb(255, 255, 69, 0)),
        new("Twitch", "twitch", Color.FromArgb(255, 145, 70, 255)),
        new("Pinterest", "pinterest", Color.FromArgb(255, 230, 0, 35)),
        new("Pixiv", "pixiv", Color.FromArgb(255, 0, 150, 250)),
        new("TED", "ted", Color.FromArgb(255, 230, 43, 30)),
        new("Internet Archive", "archive", Color.FromArgb(255, 100, 116, 139)),
        new("哔哩哔哩", "bilibili b23", Color.FromArgb(255, 251, 114, 153)),
        new("抖音", "douyin", Color.FromArgb(255, 110, 116, 128)),
        new("快手", "kuaishou", Color.FromArgb(255, 255, 80, 0)),
        new("小红书", "xiaohongshu xhs", Color.FromArgb(255, 255, 36, 66)),
        new("微博", "weibo", Color.FromArgb(255, 227, 75, 83)),
        new("西瓜视频", "ixigua xigua", Color.FromArgb(255, 59, 91, 219)),
        new("优酷", "youku", Color.FromArgb(255, 34, 139, 230)),
        new("爱奇艺", "iqiyi", Color.FromArgb(255, 0, 190, 6)),
        new("AcFun", "acfun", Color.FromArgb(255, 253, 76, 91)),
        new("虎牙", "huya", Color.FromArgb(255, 255, 162, 0)),
        new("小黑盒", "xiaoheihe heybox", Color.FromArgb(255, 100, 116, 139)),
    };

    // Promote the primary extractor for each featured international site, keeping the
    // backend order for specialized extractors and all remaining sites.
    private static readonly Dictionary<string, int> ExtractorPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        ["youtube"] = 0, ["TikTok"] = 1, ["Instagram"] = 2, ["twitter"] = 3,
        ["facebook"] = 4, ["Reddit"] = 5, ["twitch:vod"] = 6, ["Pinterest"] = 7,
        ["Pixiv"] = 8, ["TedTalk"] = 9, ["archive.org"] = 10
    };

    private readonly AppServices _services;
    private List<string> _allExtractors = new();
    private readonly CancellationTokenSource _loadCts = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;
    private string? _lastFeaturedSignature;
    private string? _lastAppliedQuery;
    private string? _localizedLanguage;
    private bool _opened;
    private bool _catalogReady;
    private bool _closed;

    public PlatformCatalogDialog(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += Dialog_Loaded;
        Opened += Dialog_Opened;
        Closed += Dialog_Closed;
        FeaturedHintText.Text = _services.Loc.SupportedPlatformsHint + "\n" + _services.Loc.T("部分高画质/会员或风控资源需在「设置 → 账号」完成登录后解析。");
        FeaturedPlatformsControl.ItemsSource = FeaturedPlatforms;
        _lastFeaturedSignature = string.Join("|", FeaturedPlatforms.Select(p => p.Name));
        FeaturedHeaderText.Text = _services.Loc.T("主流直连与深度适配平台 (%d)", FeaturedPlatforms.Length);
        _ = LoadCatalogAsync();
    }

    private void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Dialog_Loaded;
        var lang = _services.Loc.CurrentLanguage;
        if (!string.Equals(_localizedLanguage, lang, StringComparison.Ordinal))
        {
            _localizedLanguage = lang;
            Localized.RefreshTree(this);
        }
    }

    private void Dialog_Opened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        Opened -= Dialog_Opened;
        _opened = true;
        if (_catalogReady && !_closed)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_closed) return;
                try
                {
                    ApplyFilter(forceListUpdate: true);
                    RevealExtractorsFromSpinner(hasList: true);
                }
                catch (Exception ex)
                {
                    AppServices.WriteCrashLog("PlatformCatalogDialog.OpenedApply", ex);
                }
            });
        }
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        Loaded -= Dialog_Loaded;
        Opened -= Dialog_Opened;
        Closed -= Dialog_Closed;
        try { _searchTimer?.Stop(); } catch { }
        _searchTimer = null;
        try { LoadingRing.IsActive = false; } catch { }
        try { _loadCts.Cancel(); } catch { }
        try { _loadCts.Dispose(); } catch { }
        try { ExtractorsListView.ItemsSource = null; } catch { }
        try { FeaturedPlatformsControl.ItemsSource = null; } catch { }
    }

    private async Task LoadCatalogAsync()
    {
        try
        {
            var data = await _services.ApiClient.GetPlatformCatalogAsync(_loadCts.Token);
            if (_closed) return;
            _allExtractors = data.Extractors
                .OrderBy(name => ExtractorPriority.GetValueOrDefault(name, int.MaxValue))
                .ToList();
            _catalogReady = true;
            if (_opened)
            {
                ApplyFilter(forceListUpdate: true);
                RevealExtractorsFromSpinner(hasList: true);
            }
            else
            {
                SummaryText.Text = _allExtractors.Count > 300
                    ? _services.Loc.T("共匹配 %d 个解析器，当前展示前 300 项（输入关键词缩小范围）", _allExtractors.Count)
                    : _services.Loc.T("共 %d 个解析器", _allExtractors.Count);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_closed) return;
            SummaryText.Text = _services.Loc.TranslateBackendText(ex.Message);
            RevealExtractorsFromSpinner(hasList: false);
        }
    }

    /// <summary>加载环与解析器列表非对称 GPU 交接。</summary>
    private void RevealExtractorsFromSpinner(bool hasList)
    {
        if (_closed) return;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            ExtractorsListView.Visibility = hasList ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var ringVisual = ElementCompositionPreview.GetElementVisual(LoadingRing);
        var rw = LoadingRing.ActualWidth > 1 ? (float)LoadingRing.ActualWidth : 32f;
        var rh = LoadingRing.ActualHeight > 1 ? (float)LoadingRing.ActualHeight : 32f;
        ringVisual.CenterPoint = new Vector3(rw * 0.5f, rh * 0.5f, 0f);

        var batch = ringVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (_closed) return;
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
            ringVisual.Scale = Vector3.One;
            ringVisual.Opacity = 1f;
        };
        CompositionVectorHelper.AnimateScalar(ringVisual, "Opacity", 0f, Motion.ScaledDuration(130), MotionProfile.FadeOutCurve);
        CompositionVectorHelper.AnimateVector3(ringVisual, "Scale", new Vector3(0.84f, 0.84f, 1f), Motion.ScaledDuration(130), MotionProfile.FadeOutCurve);
        batch.End();

        if (!hasList) return;
        ExtractorsListView.Visibility = Visibility.Visible;
        ElementCompositionPreview.SetIsTranslationEnabled(ExtractorsListView, true);
        var listVisual = ElementCompositionPreview.GetElementVisual(ExtractorsListView);
        listVisual.Opacity = 0f;
        listVisual.Properties.InsertVector3("Translation", new Vector3(0f, 8f, 0f));
        var delay = Motion.ScaledDuration(30);
        CompositionVectorHelper.AnimateScalar(listVisual, "Opacity", 1f, Motion.ScaledDuration(220), MotionProfile.EnterCurve, delayMs: delay);
        CompositionVectorHelper.AnimateVector3(listVisual, "Translation", Vector3.Zero, Motion.ScaledDuration(240), MotionProfile.EnterCurve, delayMs: delay);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_closed) return;
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            _searchTimer?.Stop();
            ApplyFilter();
            return;
        }
        if (_searchTimer is null)
        {
            _searchTimer = DispatcherQueue.CreateTimer();
            _searchTimer.IsRepeating = false;
            _searchTimer.Interval = TimeSpan.FromMilliseconds(MotionProfile.CatalogSearchDebounceMs);
            _searchTimer.Tick += (_, _) =>
            {
                if (!_closed) ApplyFilter();
            };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ApplyFilter(bool forceListUpdate = false)
    {
        if (_closed) return;
        var query = SearchBox.Text.Trim();
        if (!forceListUpdate && string.Equals(query, _lastAppliedQuery, StringComparison.Ordinal)) return;
        _lastAppliedQuery = query;

        var matchingFeatured = string.IsNullOrEmpty(query)
            ? FeaturedPlatforms
            : FeaturedPlatforms.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        PanelTransitionHelper.SetEdgeClipVisible(
            FeaturedSection,
            matchingFeatured.Length > 0,
            edge: EdgeAnchor.Top,
            cornerRadius: 4f,
            slideDistance: 6f,
            openMs: 210,
            closeMs: 160,
            immediate: !IsLoaded);
        var signature = matchingFeatured.Length == FeaturedPlatforms.Length
            ? string.Join("|", FeaturedPlatforms.Select(p => p.Name))
            : string.Join("|", matchingFeatured.Select(p => p.Name));
        if (!string.Equals(signature, _lastFeaturedSignature, StringComparison.Ordinal))
        {
            _lastFeaturedSignature = signature;
            FeaturedPlatformsControl.ItemsSource = matchingFeatured;
        }
        FeaturedHeaderText.Text = string.IsNullOrEmpty(query)
            ? _services.Loc.T("主流直连与深度适配平台 (%d)", FeaturedPlatforms.Length)
            : _services.Loc.T("匹配主流平台 (%d)", matchingFeatured.Length);

        var filtered = string.IsNullOrEmpty(query)
            ? _allExtractors
            : _allExtractors.Where(x => x.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        SummaryText.Text = filtered.Count > 300
            ? _services.Loc.T("共匹配 %d 个解析器，当前展示前 300 项（输入关键词缩小范围）", filtered.Count)
            : _services.Loc.T("共 %d 个解析器", filtered.Count);

        var items = filtered.Take(300).ToList();
        var isEmpty = items.Count == 0 && !string.IsNullOrEmpty(query);
        ExtractorsListView.ItemsSource = items;
        if (IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
        {
            Motion.SetVisible(EmptyHintText, isEmpty, Motion.ScaledDuration(140), 4);
            Motion.SetVisible(ExtractorsListView, !isEmpty, Motion.ScaledDuration(120), 0);
            if (!isEmpty)
            {
                try
                {
                    var lv = ElementCompositionPreview.GetElementVisual(ExtractorsListView);
                    lv.StopAnimation("Opacity");
                    lv.Opacity = 0.45f;
                    CompositionVectorHelper.AnimateScalar(lv, "Opacity", 1f, Motion.ScaledDuration(120), MotionProfile.EnterCurve);
                }
                catch { }
            }
        }
        else
        {
            EmptyHintText.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            ExtractorsListView.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
