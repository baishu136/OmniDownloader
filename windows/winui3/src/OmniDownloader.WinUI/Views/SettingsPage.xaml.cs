using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using OmniDownloader.WinUI.Controls;
using OmniDownloader.WinUI.Controls.Settings;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using OmniDownloader.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace OmniDownloader.WinUI.Views;

/// <summary>
/// 全面重构后的双栏设置页：
/// 左侧固定分类导航 + 实时设置搜索；右侧独立单滚动区 + 统一 SettingsGroup/Row/Expander 容器 + 按需懒加载面板。
/// 支持快速连续切换打断、逐分类滚动位置记忆、上下文动态显隐以及窄窗口自适应紧凑模式。
/// </summary>
public sealed partial class SettingsPage : Page
{
    private sealed record CategorySpec(string Key, string TitleKey, string SubtitleKey);

    private static readonly CategorySpec[] CategorySpecs =
    [
        new("general", "常规", "界面语言、开机自启动、关闭窗口行为与主页显示偏好"),
        new("appearance", "外观", "深浅色主题预览、四套窗口背景材质、背景融合与主题强调色"),
        new("downloads", "下载与输出", "默认与按媒体分类保存目录、并发队列"),
        new("gif", "视频转 GIF", "批量将本地视频转换为 GIF 动图，支持拖放与粘贴文件"),
        new("network", "网络与代理", "HTTP / SOCKS5 代理配置与第三方备用解析中转站点"),
        new("accounts", "平台与登录", "Cookie 状态、多平台会话仓库、自定义档案与 B 站登录"),
        new("engine", "组件与更新", "核心解析策略、GPU 硬件转码加速、版本更新与扩展组件管理"),
        new("about", "关于", "应用版本、支持平台名录与首次使用引导")
    ];

    private static readonly Dictionary<string, double> CategoryScrollOffsets = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _loadedPanels = new(StringComparer.OrdinalIgnoreCase) { "general" };
    private readonly List<WeakReference<FontIcon>> _swatchCheckIcons = new();
    private bool _eventsAttached;
    private bool _syncingControls;
    private bool _syncingMiniControls;
    private bool _updatingSearchBox;
    private bool _responsiveQueued;
    private bool _isCompactLayout;
    private double _lastPageWidth = -1;
    private string _activeCategory = "general";
    private int _catAnimGen;
    private int _backdropCols = 4;
    private int _themeCols = 3;
    private string? _pendingHighlightTarget;
    private string? _pendingAutoExpandName;
    private Brush? _gifDropDefaultBorderBrush;

    public SettingsPage()
    {
        InitializeComponent();
        Motion.HidePill(CategoryNavIndicator);
        AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(SettingsPage_KeyDown), true);
        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
        ActualThemeChanged += OnPageActualThemeChanged;
    }

    public SettingsViewModel Vm => AppServices.Current.MainVm.SettingsVm;

    public bool NegateBool(bool value) => !value;
    public Visibility CollapsedWhenTrue(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void OnPageActualThemeChanged(FrameworkElement sender, object args)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            RefreshSidebarThemeVisuals();
            UpdateAppearanceSelectionAndContext(animate: false);
            UpdateCategorySidebarSelection(animate: false);
        });
    }

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        AttachEvents();
        Helpers.Localized.RegisterRoot(this);
        Helpers.Localized.RefreshTree(this);

        // 先规范化当前分类并同步外观/控件状态，避免首次渲染闪烁
        var normalized = NormalizeCategoryKey(Vm.CurrentCategory);
        _activeCategory = normalized;
        EnsureCategoryPanelLoaded(normalized);
        SyncCategoryUiImmediate(normalized);
        SyncCombosFromVm(refreshLocalizedSelection: true);
        SyncMiniCombosFromVm(refreshLocalizedSelection: true);
        RefreshSidebarThemeVisuals();
        UpdateCategorySidebarSelection(animate: false);
        UpdateAppearanceSelectionAndContext(animate: false);

        if (ActualWidth > 0) ApplyResponsiveWidth(ActualWidth);
        HandleSpecialCategoryRouteIntent(Vm.CurrentCategory);
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        SaveCurrentScrollOffset();
        DetachEvents();
        ClearSwatchWatchers();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string routeParam && !string.IsNullOrWhiteSpace(routeParam))
        {
            Vm.OpenCategory(routeParam);
        }
    }

    private void AttachEvents()
    {
        if (_eventsAttached) return;
        _eventsAttached = true;

        AppServices.Current.Loc.LanguageChanged += Loc_LanguageChanged;
        Vm.PropertyChanged += Vm_PropertyChanged;
        Vm.MiniVm.PropertyChanged += MiniVm_PropertyChanged;
        Vm.AddRelaySiteDialogRequested += Vm_AddRelaySiteDialogRequested;
        Vm.BilibiliGuideDialogRequested += Vm_BilibiliGuideDialogRequested;
        Vm.BilibiliQrLoginRequested += Vm_BilibiliQrLoginRequested;
        Vm.BilibiliLoginWindowRequested += Vm_BilibiliLoginWindowRequested;
        Vm.PlatformCatalogDialogRequested += Vm_PlatformCatalogDialogRequested;
        Vm.AddCustomComponentDialogRequested += Vm_AddCustomComponentDialogRequested;
        Vm.CustomCookieDialogRequested += Vm_CustomCookieDialogRequested;
    }

    private void DetachEvents()
    {
        if (!_eventsAttached) return;
        _eventsAttached = false;

        AppServices.Current.Loc.LanguageChanged -= Loc_LanguageChanged;
        Vm.PropertyChanged -= Vm_PropertyChanged;
        Vm.MiniVm.PropertyChanged -= MiniVm_PropertyChanged;
        Vm.AddRelaySiteDialogRequested -= Vm_AddRelaySiteDialogRequested;
        Vm.BilibiliGuideDialogRequested -= Vm_BilibiliGuideDialogRequested;
        Vm.BilibiliQrLoginRequested -= Vm_BilibiliQrLoginRequested;
        Vm.BilibiliLoginWindowRequested -= Vm_BilibiliLoginWindowRequested;
        Vm.PlatformCatalogDialogRequested -= Vm_PlatformCatalogDialogRequested;
        Vm.AddCustomComponentDialogRequested -= Vm_AddCustomComponentDialogRequested;
        Vm.CustomCookieDialogRequested -= Vm_CustomCookieDialogRequested;
    }

    private void Loc_LanguageChanged(object? sender, string e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            UpdateCategoryHeader();
            SyncCombosFromVm(refreshLocalizedSelection: true);
            SyncMiniCombosFromVm(refreshLocalizedSelection: true);
            RefreshSearchResultsIfActive();
        });
    }

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.CurrentCategory):
                var rawCat = Vm.CurrentCategory;
                var next = NormalizeCategoryKey(rawCat);
                if (!string.Equals(_activeCategory, next, StringComparison.Ordinal))
                {
                    SwitchToCategory(next, animate: true);
                }
                HandleSpecialCategoryRouteIntent(rawCat);
                break;

            case nameof(SettingsViewModel.SelectedTheme):
            case nameof(SettingsViewModel.SelectedBackdropStyle):
            case nameof(SettingsViewModel.UsePureBlackDark):
            case nameof(SettingsViewModel.UnifiedBackdropSurface):
            case nameof(SettingsViewModel.SelectedAccentColor):
                RefreshSidebarThemeVisuals();
                UpdateAppearanceSelectionAndContext(animate: true);
                break;

            case nameof(SettingsViewModel.SelectedLanguage):
            case nameof(SettingsViewModel.CloseBehaviorMode):
            case nameof(SettingsViewModel.AutoStartWithWindows):
            case nameof(SettingsViewModel.GpuPreferredVendor):
            case nameof(SettingsViewModel.SelectedSessionPlatform):
                SyncCombosFromVm(refreshLocalizedSelection: false);
                break;
        }
    }

    private void MiniVm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        SyncMiniCombosFromVm(refreshLocalizedSelection: false);
    }

    private static string NormalizeCategoryKey(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "appearance" => "appearance",
        "downloads" or "mini" => "downloads",
        "gif" or "video2gif" or "video-to-gif" => "gif",
        "network" or "relay" => "network",
        "accounts" => "accounts",
        "engine" => "engine",
        "about" => "about",
        _ => "general"
    };

    private static CategorySpec FindSpec(string normalizedKey) =>
        CategorySpecs.FirstOrDefault(s => string.Equals(s.Key, normalizedKey, StringComparison.Ordinal)) ?? CategorySpecs[0];

    private FrameworkElement? GetPanelElement(string key) => key switch
    {
        "general" => PanelGeneral,
        "appearance" => _loadedPanels.Contains("appearance") ? FindName(nameof(PanelAppearance)) as FrameworkElement : null,
        "downloads" => _loadedPanels.Contains("downloads") ? FindName(nameof(PanelDownloads)) as FrameworkElement : null,
        "gif" => _loadedPanels.Contains("gif") ? FindName(nameof(PanelGif)) as FrameworkElement : null,
        "network" => _loadedPanels.Contains("network") ? FindName(nameof(PanelNetwork)) as FrameworkElement : null,
        "accounts" => _loadedPanels.Contains("accounts") ? FindName(nameof(PanelAccounts)) as FrameworkElement : null,
        "engine" => _loadedPanels.Contains("engine") ? FindName(nameof(PanelEngine)) as FrameworkElement : null,
        "about" => _loadedPanels.Contains("about") ? FindName(nameof(PanelAbout)) as FrameworkElement : null,
        _ => PanelGeneral
    };

    private FrameworkElement? EnsureCategoryPanelLoaded(string key)
    {
        if (key == "general") return PanelGeneral;
        var panelName = key switch
        {
            "appearance" => nameof(PanelAppearance),
            "downloads" => nameof(PanelDownloads),
            "gif" => nameof(PanelGif),
            "network" => nameof(PanelNetwork),
            "accounts" => nameof(PanelAccounts),
            "engine" => nameof(PanelEngine),
            "about" => nameof(PanelAbout),
            _ => nameof(PanelGeneral)
        };

        var el = FindName(panelName) as FrameworkElement;
        if (el is not null && _loadedPanels.Add(key))
        {
            Helpers.Localized.RefreshTree(el);
            if (key == "appearance")
            {
                UpdateAppearanceGridColumns();
                UpdateAppearanceSelectionAndContext(animate: false);
            }
            else if (key == "downloads")
            {
                // x:Load 创建子树时，XAML 的初始 Collapsed 可能覆盖已应用的 Expanded 绑定。
                // 首次显示前按当前偏好就位，后续开关变化仍由 Motion.Expanded 动画处理。
                Motion.SetImmediateVisibility(CustomMediaDirectories, Vm.UseCustomMediaDirs);
                SyncMiniCombosFromVm(refreshLocalizedSelection: true);
            }
            else if (key == "engine")
            {
                SyncCombosFromVm(refreshLocalizedSelection: true);
                _ = Vm.EnsureEngineDiagnosticsLoadedAsync();
            }
            else if (key == "accounts")
            {
                SyncCombosFromVm(refreshLocalizedSelection: true);
                _ = Vm.EnsureAccountsDataLoadedAsync();
            }
            else if (key == "network")
            {
                _ = Vm.RefreshRelaySitesAsync();
            }
        }
        return el;
    }

    private void SyncCategoryUiImmediate(string cat)
    {
        foreach (var spec in CategorySpecs)
        {
            var panel = GetPanelElement(spec.Key);
            if (panel is null) continue;
            var isTarget = string.Equals(spec.Key, cat, StringComparison.Ordinal);
            panel.Visibility = isTarget ? Visibility.Visible : Visibility.Collapsed;
            ResetVisual(panel);
        }
        UpdateCategoryHeader();
        UpdateCategorySidebarSelection(animate: false);
        SelectComboByTag(CompactCategoryCombo, cat);
    }

    private void SwitchToCategory(string nextKey, bool animate)
    {
        SaveCurrentScrollOffset();
        var prevKey = _activeCategory;
        _activeCategory = nextKey;

        var outgoing = GetPanelElement(prevKey);
        var incoming = EnsureCategoryPanelLoaded(nextKey) ?? PanelGeneral;

        UpdateCategoryHeader();
        UpdateCategorySidebarSelection(animate);
        SelectComboByTag(CompactCategoryCombo, nextKey);

        // 触发后台数据按需同步
        if (nextKey == "accounts") _ = Vm.EnsureAccountsDataLoadedAsync();
        else if (nextKey == "engine") _ = Vm.EnsureEngineDiagnosticsLoadedAsync();
        else if (nextKey == "network") _ = Vm.RefreshRelaySitesAsync();

        var gen = ++_catAnimGen;
        if (!animate || !Motion.Enabled || XamlRoot is null || ReferenceEquals(outgoing, incoming))
        {
            foreach (var spec in CategorySpecs)
            {
                var panel = GetPanelElement(spec.Key);
                if (panel is null) continue;
                var show = string.Equals(spec.Key, nextKey, StringComparison.Ordinal);
                panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                ResetVisual(panel);
            }
            RestoreOrExecutePendingScroll(nextKey);
            return;
        }

        // 确保非目标闲置旧面板即刻清场，仅保留当前退场与即将入场面板
        foreach (var spec in CategorySpecs)
        {
            var panel = GetPanelElement(spec.Key);
            if (panel is null || ReferenceEquals(panel, outgoing) || ReferenceEquals(panel, incoming)) continue;
            panel.Visibility = Visibility.Collapsed;
            ResetVisual(panel);
        }

        try
        {
            if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
            {
                var ov = ElementCompositionPreview.GetElementVisual(outgoing);
                ElementCompositionPreview.SetIsTranslationEnabled(outgoing, true);
                var oc = ov.Compositor;
                using var outEase = oc.CreateCubicBezierEasingFunction(new Vector2(0.35f, 0f), new Vector2(0.85f, 1f));
                using var opOut = oc.CreateScalarKeyFrameAnimation();
                opOut.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opOut.InsertKeyFrame(1f, 0f, outEase);
                opOut.Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(95));

                using var trOut = oc.CreateVector3KeyFrameAnimation();
                trOut.InsertExpressionKeyFrame(0f, "this.StartingValue");
                trOut.InsertKeyFrame(1f, new Vector3(0f, -4f, 0f), outEase);
                trOut.Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(95));

                var outBatch = oc.CreateScopedBatch(CompositionBatchTypes.Animation);
                ov.StartAnimation("Opacity", opOut);
                ov.StartAnimation("Translation", trOut);
                outBatch.End();
                outBatch.Completed += (_, _) =>
                {
                    outBatch.Dispose();
                    if (gen == _catAnimGen && !string.Equals(_activeCategory, prevKey, StringComparison.Ordinal))
                    {
                        outgoing.Visibility = Visibility.Collapsed;
                        ResetVisual(outgoing);
                    }
                };
            }

            incoming.Visibility = Visibility.Visible;
            var iv = ElementCompositionPreview.GetElementVisual(incoming);
            ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
            iv.Opacity = 0f;
            iv.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));

            var ic = iv.Compositor;
            using var inEase = ic.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
            using var opIn = ic.CreateScalarKeyFrameAnimation();
            opIn.InsertKeyFrame(0f, 0f);
            opIn.InsertKeyFrame(1f, 1f, inEase);
            opIn.Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(175));
            opIn.StopBehavior = AnimationStopBehavior.SetToFinalValue;

            using var trIn = ic.CreateVector3KeyFrameAnimation();
            trIn.InsertKeyFrame(0f, new Vector3(0f, 6f, 0f));
            trIn.InsertKeyFrame(1f, Vector3.Zero, inEase);
            trIn.Duration = TimeSpan.FromMilliseconds(Motion.ScaledDuration(185));
            trIn.StopBehavior = AnimationStopBehavior.SetToFinalValue;

            iv.StartAnimation("Opacity", opIn);
            iv.StartAnimation("Translation", trIn);
        }
        catch
        {
            if (outgoing is not null) outgoing.Visibility = Visibility.Collapsed;
            incoming.Visibility = Visibility.Visible;
            ResetVisual(incoming);
        }

        RestoreOrExecutePendingScroll(nextKey);
    }

    private static void ResetVisual(UIElement element)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch
        {
        }
    }

    private void HandleSpecialCategoryRouteIntent(string? rawRoute)
    {
        if (string.Equals(rawRoute, "relay", StringComparison.OrdinalIgnoreCase))
        {
            _pendingHighlightTarget = "RelaySitesGroup";
            RestoreOrExecutePendingScroll("network");
        }
    }

    private void SaveCurrentScrollOffset()
    {
        if (SettingsContentScroller is null) return;
        CategoryScrollOffsets[_activeCategory] = SettingsContentScroller.VerticalOffset;
    }

    private void SettingsContentScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!e.IsIntermediate)
        {
            CategoryScrollOffsets[_activeCategory] = SettingsContentScroller.VerticalOffset;
        }
    }

    private void RestoreOrExecutePendingScroll(string categoryKey)
    {
        var targetName = _pendingHighlightTarget;
        var expanderName = _pendingAutoExpandName;
        _pendingHighlightTarget = null;
        _pendingAutoExpandName = null;

        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!string.Equals(_activeCategory, categoryKey, StringComparison.Ordinal)) return;

            if (!string.IsNullOrWhiteSpace(targetName))
            {
                if (!string.IsNullOrWhiteSpace(expanderName) && FindName(expanderName) is SettingsExpander exp)
                {
                    exp.IsExpanded = true;
                }
                UpdateLayout();
                if (FindName(targetName) is FrameworkElement targetEl)
                {
                    ScrollTargetIntoView(targetEl);
                    (targetEl as ISettingsSearchableItem)?.PulseSearchHighlight();
                    return;
                }
            }

            var saved = CategoryScrollOffsets.TryGetValue(categoryKey, out var offset) ? offset : 0d;
            SettingsContentScroller.ChangeView(null, saved, null, disableAnimation: true);
        });
    }

    private void ScrollTargetIntoView(FrameworkElement target)
    {
        try
        {
            var transform = target.TransformToVisual(ContentStage);
            var pos = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            var desiredY = Math.Max(0, pos.Y - 68);
            SettingsContentScroller.ChangeView(null, desiredY, null, disableAnimation: !Motion.Enabled);
        }
        catch
        {
            try { target.StartBringIntoView(); } catch { }
        }
    }

    private void UpdateCategoryHeader()
    {
        var spec = FindSpec(_activeCategory);
        CurrentCategoryTitleText.Text = AppServices.Current.Loc.T(spec.TitleKey);
        CurrentCategorySubtitleText.Text = AppServices.Current.Loc.T(spec.SubtitleKey);
    }

    private (string Key, Button Btn)[] GetCategoryNavButtons() =>
    [
        ("general", NavBtnGeneral),
        ("appearance", NavBtnAppearance),
        ("downloads", NavBtnDownloads),
        ("gif", NavBtnGif),
        ("network", NavBtnNetwork),
        ("accounts", NavBtnAccounts),
        ("engine", NavBtnEngine),
        ("about", NavBtnAbout)
    ];

    private void UpdateCategorySidebarSelection(bool animate)
    {
        // 与外栏一致：选中底色交由 NavHoverSpread 扩散动效承载，独立强调色指示条由 Motion.MovePillTracked 弹性滑移；
        // 文字前景色保持 XAML ThemeResource 绑定，随深/浅色主题自动切换为浅色/深色。
        Button? activeBtn = null;
        foreach (var (key, btn) in GetCategoryNavButtons())
        {
            if (btn is null) continue;
            var isSel = string.Equals(key, _activeCategory, StringComparison.Ordinal);
            Motion.SetNavSelected(btn, isSel);
            if (isSel) activeBtn = btn;
        }

        if (activeBtn is not null)
        {
            PositionCategoryIndicator(activeBtn, animate);
        }
        else
        {
            Motion.HidePill(CategoryNavIndicator);
        }
    }

    private void PositionCategoryIndicator(Button targetBtn, bool animate)
    {
        if (CategoryNavIndicator is null || CategoryIndicatorCanvas is null || targetBtn.ActualHeight <= 0) return;
        try
        {
            var pt = targetBtn.TransformToVisual(CategoryIndicatorCanvas).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (double.IsNaN(pt.X) || double.IsNaN(pt.Y)) return;
            var pillHeight = CategoryNavIndicator.ActualHeight > 0 ? CategoryNavIndicator.ActualHeight : CategoryNavIndicator.Height;
            var targetX = Math.Round(pt.X + 4.0);
            var targetY = pt.Y + Math.Max(0, (targetBtn.ActualHeight - pillHeight) * 0.5);
            Motion.MovePillTracked(CategoryNavIndicator, new Vector3((float)targetX, (float)targetY, 0), animate);
        }
        catch
        {
        }
    }

    private void SettingsNavStack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var active = GetCategoryNavButtons().FirstOrDefault(x => string.Equals(x.Key, _activeCategory, StringComparison.Ordinal)).Btn;
        if (active is not null) PositionCategoryIndicator(active, animate: false);
    }

    private void CategoryNavBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            Vm.OpenCategory(tag);
        }
    }

    private void CompactCategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (CompactCategoryCombo.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            Vm.OpenCategory(tag);
        }
    }

    // ==================== 搜索逻辑 ====================
    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingSearchBox) return;
        _updatingSearchBox = true;
        SettingsSearchBoxCompact.Text = SettingsSearchBox.Text;
        _updatingSearchBox = false;
        ApplySearchQuery(SettingsSearchBox.Text);
    }

    private void SettingsSearchBoxCompact_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingSearchBox) return;
        _updatingSearchBox = true;
        SettingsSearchBox.Text = SettingsSearchBoxCompact.Text;
        _updatingSearchBox = false;
        ApplySearchQuery(SettingsSearchBoxCompact.Text);
    }

    private void RefreshSearchResultsIfActive()
    {
        if (!string.IsNullOrWhiteSpace(SettingsSearchBox.Text))
        {
            ApplySearchQuery(SettingsSearchBox.Text);
        }
    }

    private void ApplySearchQuery(string? raw)
    {
        var q = (raw ?? string.Empty).Trim();
        var hasQuery = q.Length > 0;
        if (!hasQuery)
        {
            SidebarSearchResultsScroller.Visibility = Visibility.Collapsed;
            SidebarNavScroller.Visibility = Visibility.Visible;
            CompactSearchResultsCard.Visibility = Visibility.Collapsed;
            return;
        }

        var results = SettingsSearchCatalog.Search(q, AppServices.Current.Loc);
        SidebarSearchResultsRepeater.ItemsSource = results;
        CompactSearchResultsRepeater.ItemsSource = results;

        var emptyVis = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SidebarSearchEmptyText.Visibility = emptyVis;
        CompactSearchEmptyText.Visibility = emptyVis;

        SidebarNavScroller.Visibility = Visibility.Collapsed;
        SidebarSearchResultsScroller.Visibility = Visibility.Visible;
        if (_isCompactLayout) CompactSearchResultsCard.Visibility = Visibility.Visible;
    }

    private void SettingsSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var results = SettingsSearchCatalog.Search(SettingsSearchBox.Text, AppServices.Current.Loc);
        if (results.Count > 0)
        {
            e.Handled = true;
            NavigateToSearchEntry(results[0].Entry);
        }
    }

    private void SearchResultItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string targetName }) return;
        var entry = SettingsSearchCatalog.Entries.FirstOrDefault(x => string.Equals(x.TargetName, targetName, StringComparison.Ordinal));
        if (entry is not null)
        {
            NavigateToSearchEntry(entry);
        }
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        ClearSearchQuery();
    }

    private void ClearSearchQuery()
    {
        _updatingSearchBox = true;
        SettingsSearchBox.Text = string.Empty;
        SettingsSearchBoxCompact.Text = string.Empty;
        _updatingSearchBox = false;
        ApplySearchQuery(string.Empty);
    }

    private void NavigateToSearchEntry(SettingsSearchEntry entry)
    {
        ClearSearchQuery();
        _pendingHighlightTarget = entry.TargetName;
        _pendingAutoExpandName = entry.ExpanderName;

        if (!string.Equals(_activeCategory, entry.CategoryKey, StringComparison.Ordinal))
        {
            Vm.OpenCategory(entry.CategoryKey);
        }
        else
        {
            RestoreOrExecutePendingScroll(entry.CategoryKey);
        }
    }

    // ==================== 窗口尺寸自适应 ====================
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - _lastPageWidth) < 1) return;
        _lastPageWidth = e.NewSize.Width;
        QueueResponsiveLayout();
    }

    private void QueueResponsiveLayout()
    {
        if (_responsiveQueued) return;
        _responsiveQueued = true;
        DispatcherQueue?.TryEnqueue(() =>
        {
            _responsiveQueued = false;
            ApplyResponsiveWidth(ActualWidth);
        });
    }

    private void ApplyResponsiveWidth(double w)
    {
        if (w <= 0) return;
        var compact = w < 680;
        if (_isCompactLayout != compact)
        {
            _isCompactLayout = compact;
            SidebarColumn.Width = compact ? new GridLength(0) : new GridLength(204);
            SettingsSidebarBorder.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            CompactNavHeader.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            CompactSearchResultsCard.Visibility = compact && !string.IsNullOrWhiteSpace(SettingsSearchBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        ContentStage.Padding = w < 520
            ? new Thickness(16, 14, 16, 24)
            : new Thickness(24, 20, 24, 28);

        // 宽窗口：内容列在可视宽度内适度放宽（上限 1080 DIP）并水平居中，两侧保留均衡留白，避免内容偏右被裁切
        var sidebar = compact ? 0d : 204d;
        var viewport = Math.Max(0d, w - sidebar);
        var preferred = compact ? 880d : Math.Max(880d, Math.Min(1080d, viewport - 72d));
        var stageWidth = Math.Max(0d, Math.Min(preferred, viewport));
        if (stageWidth > 0 && (double.IsNaN(ContentStage.Width) || Math.Abs(ContentStage.Width - stageWidth) > 0.5))
        {
            ContentStage.Width = stageWidth;
        }

        if (_loadedPanels.Contains("appearance"))
        {
            UpdateAppearanceGridColumns();
        }
    }

    private void PanelAppearance_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAppearanceGridColumns();
    private void BackdropTilesHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAppearanceGridColumns();

    private void UpdateAppearanceGridColumns()
    {
        if (FindName(nameof(ThemePreviewPanel)) is Grid themeGrid)
        {
            var tw = themeGrid.ActualWidth > 0 ? themeGrid.ActualWidth : ContentStage.ActualWidth - 76;
            var targetThemeCols = tw < 420 ? 1 : 3;
            if (_themeCols != targetThemeCols || themeGrid.ColumnDefinitions.Count != targetThemeCols)
            {
                _themeCols = targetThemeCols;
                themeGrid.ColumnDefinitions.Clear();
                for (var c = 0; c < targetThemeCols; c++)
                    themeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var themeBtns = new[] { ThemeBtnAuto, ThemeBtnLight, ThemeBtnDark };
                for (var i = 0; i < themeBtns.Length; i++)
                {
                    if (themeBtns[i] is null) continue;
                    Grid.SetRow(themeBtns[i], targetThemeCols == 1 ? i : 0);
                    Grid.SetColumn(themeBtns[i], targetThemeCols == 1 ? 0 : i);
                }
            }
        }

        if (FindName(nameof(BackdropTilesHost)) is Grid backdropGrid)
        {
            var bw = backdropGrid.ActualWidth > 0 ? backdropGrid.ActualWidth : ContentStage.ActualWidth - 76;
            var targetCols = bw >= 420 ? 4 : bw >= 240 ? 2 : 1;
            if (_backdropCols != targetCols || backdropGrid.ColumnDefinitions.Count != targetCols)
            {
                _backdropCols = targetCols;
                backdropGrid.ColumnDefinitions.Clear();
                for (var c = 0; c < targetCols; c++)
                    backdropGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var tiles = new[] { BackdropBtnAuto, BackdropBtnSolid, BackdropBtnAcrylic, BackdropBtnAero };
                for (var i = 0; i < tiles.Length; i++)
                {
                    if (tiles[i] is null) continue;
                    Grid.SetRow(tiles[i], i / targetCols);
                    Grid.SetColumn(tiles[i], i % targetCols);
                }
            }
        }
    }

    private void RefreshSidebarThemeVisuals()
    {
        if (SettingsSidebarBorder is null) return;
        var unified = Vm.UnifiedBackdropSurface &&
                      !string.Equals(Vm.SelectedBackdropStyle, "solid", StringComparison.OrdinalIgnoreCase) &&
                      !Vm.UsePureBlackDark;
        if (unified)
        {
            SettingsSidebarBorder.BorderThickness = new Thickness(0);
        }
        else
        {
            SettingsSidebarBorder.BorderThickness = new Thickness(0, 0, 1, 0);
        }
    }

    // ==================== 外观联动与选区高亮 ====================
    private void ThemePreviewCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            Vm.SelectedTheme = tag;
            UpdateAppearanceSelectionAndContext(animate: true);
        }
    }

    private void BackdropPreviewCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            Vm.SelectedBackdropStyle = BackdropStyleLogic.NormalizeVisibleStyle(tag);
            UpdateAppearanceSelectionAndContext(animate: true);
        }
    }

    private void BackdropTileBtn_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not UIElement tile || !Motion.Enabled) return;
        AnimateScale(tile, new Vector3(0.97f, 0.97f, 1f), 70);
    }

    private void BackdropTileBtn_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not UIElement tile || !Motion.Enabled) return;
        AnimateScale(tile, Vector3.One, 140);
    }

    private static void AnimateScale(UIElement el, Vector3 target, int durationMs)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(el);
            if (el is FrameworkElement fe)
            {
                visual.CenterPoint = new Vector3((float)fe.ActualWidth * 0.5f, (float)fe.ActualHeight * 0.5f, 0f);
            }
            var c = visual.Compositor;
            using var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
            using var anim = c.CreateVector3KeyFrameAnimation();
            anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            anim.InsertKeyFrame(1f, target, ease);
            anim.Duration = TimeSpan.FromMilliseconds(durationMs);
            anim.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Scale", anim);
        }
        catch
        {
        }
    }

    private void UpdateAppearanceSelectionAndContext(bool animate)
    {
        if (!_loadedPanels.Contains("appearance")) return;

        var accentBrush = Application.Current.Resources.TryGetValue("SystemControlForegroundAccentBrush", out var ab) && ab is Brush b
            ? b : new SolidColorBrush(Colors.DodgerBlue);
        var normalBorder = Application.Current.Resources.TryGetValue("OmniCardBorderBrush", out var nb) && nb is Brush nbb
            ? nbb : new SolidColorBrush(Color.FromArgb(40, 128, 128, 128));

        var curTheme = (Vm.SelectedTheme ?? "auto").Trim().ToLowerInvariant();
        var themeMap = new (string Key, Button? Btn, FontIcon? Check)[]
        {
            ("auto", FindName(nameof(ThemeBtnAuto)) as Button, FindName(nameof(ThemeCheckAuto)) as FontIcon),
            ("light", FindName(nameof(ThemeBtnLight)) as Button, FindName(nameof(ThemeCheckLight)) as FontIcon),
            ("dark", FindName(nameof(ThemeBtnDark)) as Button, FindName(nameof(ThemeCheckDark)) as FontIcon)
        };
        foreach (var (key, btn, check) in themeMap)
        {
            if (btn is null) continue;
            var sel = string.Equals(curTheme, key, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = sel ? accentBrush : normalBorder;
            btn.BorderThickness = new Thickness(sel ? 1.5 : 1);
            if (check is not null) check.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        }

        var curBackdrop = BackdropStyleLogic.NormalizeVisibleStyle(Vm.SelectedBackdropStyle);
        var tileMap = new (string Key, Button? Btn)[]
        {
            ("auto", FindName(nameof(BackdropBtnAuto)) as Button),
            ("solid", FindName(nameof(BackdropBtnSolid)) as Button),
            ("acrylic", FindName(nameof(BackdropBtnAcrylic)) as Button),
            ("aero", FindName(nameof(BackdropBtnAero)) as Button)
        };
        foreach (var (key, btn) in tileMap)
        {
            if (btn is null) continue;
            var sel = string.Equals(curBackdrop, key, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = sel ? accentBrush : normalBorder;
            btn.BorderThickness = new Thickness(sel ? 1.5 : 1);
        }

        // 上下文动态显隐：纯色模式下隐藏背景融合，浅色模式下隐藏纯黑 AMOLED 开关
        if (FindName(nameof(RowPureBlackDark)) is SettingsRow pureRow)
        {
            pureRow.Visibility = string.Equals(curTheme, "light", StringComparison.Ordinal)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        if (FindName(nameof(RowUnifiedBackdrop)) is SettingsRow unifiedRow)
        {
            var isPureBlackDarkActive = string.Equals(curTheme, "dark", StringComparison.Ordinal) && Vm.UsePureBlackDark;
            unifiedRow.Visibility = !string.Equals(curBackdrop, "solid", StringComparison.Ordinal) && !isPureBlackDarkActive
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        if (FindName(nameof(GroupBackdrop)) is SettingsGroup backdropGroup)
        {
            backdropGroup.RefreshDividers();
        }

        UpdateAccentPreviewChip(animate);
    }

    private void UpdateAccentPreviewChip(bool animate)
    {
        if (FindName(nameof(AccentSummaryDot)) is not Border dot) return;
        var uiColor = Vm.GetPickerInitialColor();
        if (dot.Background is SolidColorBrush solid)
        {
            Motion.AnimateColor(solid, uiColor, animate, MotionProfile.State);
        }
        else
        {
            dot.Background = new SolidColorBrush(uiColor);
        }
    }

    // ==================== 控件同步与事件绑定 ====================
    private void SyncCombosFromVm(bool refreshLocalizedSelection)
    {
        _syncingControls = true;
        try
        {
            SelectComboByTag(CompactCategoryCombo, _activeCategory);
            SelectComboByTag(LanguageCombo, Vm.SelectedLanguage);
            SelectComboByTag(CloseBehaviorCombo, Vm.CloseBehaviorMode);
            if (AutoStartToggle is not null && AutoStartToggle.IsOn != Vm.AutoStartWithWindows)
                AutoStartToggle.IsOn = Vm.AutoStartWithWindows;

            if (_loadedPanels.Contains("engine") && FindName(nameof(GpuVendorCombo)) is ComboBox gpuCombo)
                SelectComboByTag(gpuCombo, Vm.GpuPreferredVendor);
            if (_loadedPanels.Contains("accounts") && FindName(nameof(SessionPlatformCombo)) is ComboBox sessCombo)
                sessCombo.SelectedValue = Vm.SelectedSessionPlatform;

            if (refreshLocalizedSelection)
            {
                Localized.RefreshComboSelection(CompactCategoryCombo);
                Localized.RefreshComboSelection(LanguageCombo);
                Localized.RefreshComboSelection(CloseBehaviorCombo);
                if (_loadedPanels.Contains("engine") && FindName(nameof(GpuVendorCombo)) is ComboBox gpuCb)
                    Localized.RefreshComboSelection(gpuCb);
            }
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private void SyncMiniCombosFromVm(bool refreshLocalizedSelection)
    {
        if (!_loadedPanels.Contains("downloads")) return;
        _syncingMiniControls = true;
        try
        {
            if (FindName(nameof(MiniSettingsDownloadTypeCombo)) is ComboBox dtCombo)
            {
                SelectComboByTag(dtCombo, Vm.MiniVm.DownloadType);
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(dtCombo);
            }
            if (FindName(nameof(MiniSettingsResolutionCombo)) is ComboBox resCombo)
            {
                SelectComboByTag(resCombo, Vm.MiniVm.MaxHeight.ToString());
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(resCombo);
            }
            if (FindName(nameof(MiniSettingsCodecCombo)) is ComboBox codecCombo)
            {
                SelectComboByTag(codecCombo, Vm.MiniVm.CodecPreference);
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(codecCombo);
            }
            if (FindName(nameof(MiniSettingsContainerCombo)) is ComboBox ctCombo)
            {
                SelectComboByTag(ctCombo, Vm.MiniVm.Container);
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(ctCombo);
            }
            if (FindName(nameof(MiniSettingsDynamicRangeCombo)) is ComboBox drCombo)
            {
                SelectComboByTag(drCombo, Vm.MiniVm.DynamicRangePreference);
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(drCombo);
            }
            if (FindName(nameof(MiniSettingsFallbackCombo)) is ComboBox fbCombo)
            {
                SelectComboByTag(fbCombo, Vm.MiniVm.AllowLowerQuality ? "lower" : "exact");
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(fbCombo);
            }
            if (FindName(nameof(MiniSettingsAudioFormatCombo)) is ComboBox afCombo)
            {
                SelectComboByTag(afCombo, Vm.MiniVm.AudioFormat);
                if (refreshLocalizedSelection) Localized.RefreshComboSelection(afCombo);
            }
        }
        finally
        {
            _syncingMiniControls = false;
        }
    }

    private static void SelectComboByTag(ComboBox? combo, string? tag)
    {
        if (combo is null || string.IsNullOrEmpty(tag)) return;
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem ci && ci.Tag is string t && string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
            {
                if (!ReferenceEquals(combo.SelectedItem, ci)) combo.SelectedItem = ci;
                return;
            }
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (LanguageCombo.SelectedItem is ComboBoxItem { Tag: string code })
            Vm.SelectedLanguage = code;
    }

    private void CloseBehaviorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (CloseBehaviorCombo.SelectedItem is ComboBoxItem { Tag: string mode })
            Vm.CloseBehaviorMode = mode;
    }

    private void AutoStartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        _ = Vm.SaveAutoStartAsync(AutoStartToggle.IsOn);
    }

    private void GpuVendorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string vendor } })
            Vm.GpuPreferredVendor = vendor;
    }

    private void SessionPlatformCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedValue: string key })
            Vm.SelectedSessionPlatform = key;
    }

    private void PlatformCookieStatusItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            Vm.SelectedSessionPlatform = key;
            SyncCombosFromVm(refreshLocalizedSelection: false);
        }
    }

    private void PlatformCookieMenuBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlatformCookieStatusItem item } btn) return;
        var loc = AppServices.Current.Loc;
        var platform = item.Key;
        var flyout = new MenuFlyout
        {
            ShouldConstrainToRootBounds = true,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight
        };
        NativeShellHelper.ConfigureFlyout(flyout);

        var importItem = new MenuFlyoutItem
        {
            Text = loc.T("导入 Cookie 文件（本地）"),
            Icon = new FontIcon { Glyph = "\uE8E5" }
        };
        importItem.Click += (_, _) => _ = Vm.ImportPlatformCookieFileAsync(platform);

        var toggleItem = new MenuFlyoutItem
        {
            Text = loc.T(item.IsCookieDisabled ? "启用" : "禁用"),
            Icon = new FontIcon { Glyph = item.IsCookieDisabled ? "\uE768" : "\uE769" }
        };
        toggleItem.Click += (_, _) => _ = Vm.SetPlatformCookieDisabledAsync(platform, !item.IsCookieDisabled);

        var clearItem = new MenuFlyoutItem
        {
            Text = loc.T("清除 Cookie"),
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        clearItem.Click += (_, _) => _ = Vm.ClearPlatformCookieAsync(platform);

        flyout.Items.Add(importItem);
        flyout.Items.Add(toggleItem);
        flyout.Items.Add(clearItem);
        flyout.ShowAt(btn);
    }

    // ==================== 本地视频转 GIF 页面 ====================

    private void SettingsPage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.V || !string.Equals(_activeCategory, "gif", StringComparison.Ordinal)) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl) return;
        if (XamlRoot is null) return;
        if (VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => p.Child is not ToolTip)) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or PasswordBox or RichEditBox or AutoSuggestBox) return;
        e.Handled = true;
        _ = PasteGifFilesFromClipboardAsync();
    }

    private async Task PickGifFilesAsync()
    {
        var owner = AppServices.Current.Dialogs.OwnerWindow;
        if (owner is null) return;
        try
        {
            var paths = await NativeShellHelper.PickVideoFilesAsync(owner);
            if (paths.Count > 0) Vm.GifVm.AddFiles(paths);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.GifPicker", ex);
            AppServices.Current.MainVm.Notify(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void GifPickFilesBtn_Click(object sender, RoutedEventArgs e) => await PickGifFilesAsync();
    private async void GifDropZone_Tapped(object sender, TappedRoutedEventArgs e) => await PickGifFilesAsync();

    private async Task PasteGifFilesFromClipboardAsync()
    {
        var paths = await NativeShellHelper.ReadClipboardFilePathsAsync();
        if (paths.Count == 0)
        {
            AppServices.Current.MainVm.Notify("剪贴板中没有可转换的视频文件", InfoBarSeverity.Warning);
            return;
        }
        Vm.GifVm.AddFiles(paths);
    }

    private async void GifPasteBtn_Click(object sender, RoutedEventArgs e) => await PasteGifFilesFromClipboardAsync();

    private void GifStartBtn_Click(object sender, RoutedEventArgs e) => _ = Vm.GifVm.StartAsync();
    private void GifCancelBtn_Click(object sender, RoutedEventArgs e) => Vm.GifVm.Cancel();
    private void GifClearBtn_Click(object sender, RoutedEventArgs e) => Vm.GifVm.Clear();

    private void GifDropZone_DragOver(object sender, DragEventArgs e)
    {
        if (sender is not Border zone) return;
        var hasFiles = e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Text);
        e.AcceptedOperation = hasFiles ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (!hasFiles) return;
        try
        {
            if (e.DragUIOverride is not null)
            {
                e.DragUIOverride.Caption = AppServices.Current.Loc.T("拖放到此处转换为 GIF");
                e.DragUIOverride.IsCaptionVisible = true;
            }
        }
        catch
        {
        }
        if (_gifDropDefaultBorderBrush is null) _gifDropDefaultBorderBrush = zone.BorderBrush;
        if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brushObj) && brushObj is Brush accent)
        {
            zone.BorderBrush = accent;
        }
        zone.BorderThickness = new Thickness(2);
    }

    private void GifDropZone_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border zone) ResetGifDropVisual(zone);
    }

    private async void GifDropZone_Drop(object sender, DragEventArgs e)
    {
        if (sender is Border zone) ResetGifDropVisual(zone);
        var paths = await NativeShellHelper.ReadFilePathsFromDataPackageViewAsync(e.DataView);
        if (paths.Count == 0)
        {
            AppServices.Current.MainVm.Notify("未在拖放内容中找到可转换的视频文件", InfoBarSeverity.Warning);
            return;
        }
        Vm.GifVm.AddFiles(paths);
    }

    private void ResetGifDropVisual(Border zone)
    {
        if (_gifDropDefaultBorderBrush is not null) zone.BorderBrush = _gifDropDefaultBorderBrush;
        zone.BorderThickness = new Thickness(1);
    }

    private void GifItemRevealBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GifQueueItem item }) Vm.GifVm.Reveal(item);
    }

    private void GifItemRetryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GifQueueItem item }) _ = Vm.GifVm.RetryAsync(item);
    }

    private void GifItemRemoveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GifQueueItem item }) Vm.GifVm.Remove(item);
    }

    private void ConcurrentNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncingControls || double.IsNaN(args.NewValue)) return;
        var clamped = Math.Clamp((int)Math.Round(args.NewValue), 1, 10);
        if (clamped != Vm.MaxConcurrentTasks)
        {
            Vm.MaxConcurrentTasks = clamped;
            _ = Vm.SaveMaxConcurrentTasksAsync(clamped);
        }
    }

    private void SessionDisableCookieToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || sender is not ToggleSwitch ts) return;
        _ = Vm.ToggleSessionCookieDisabledAsync(ts.IsOn);
    }

    private void OpenRelayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RelaySite site })
            Vm.OpenRelaySiteCommand.Execute(site);
    }

    private void DeleteRelayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RelaySite site })
            Vm.DeleteRelaySiteCommand.Execute(site);
    }

    // ==================== 小窗预设联动 ====================
    private void MiniSettingsDownloadTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) Vm.MiniVm.DownloadType = tag;
    }

    private void MiniSettingsResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } } && int.TryParse(tag, out var h)) Vm.MiniVm.MaxHeight = h;
    }

    private void MiniSettingsCodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) Vm.MiniVm.CodecPreference = tag;
    }

    private void MiniSettingsContainerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) Vm.MiniVm.Container = tag;
    }

    private void MiniSettingsDynamicRangeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) Vm.MiniVm.DynamicRangePreference = tag;
    }

    private void MiniSettingsFallbackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } })
            Vm.MiniVm.AllowLowerQuality = !string.Equals(tag, "exact", StringComparison.OrdinalIgnoreCase);
    }

    private void MiniSettingsAudioFormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMiniControls || Localized.IsRefreshingSelection) return;
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string tag } }) Vm.MiniVm.AudioFormat = tag;
    }

    // ==================== 强调色盘 ====================
    private void AccentCheckIcon_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FontIcon icon) return;
        _swatchCheckIcons.RemoveAll(w => !w.TryGetTarget(out var target) || ReferenceEquals(target, icon));
        _swatchCheckIcons.Add(new WeakReference<FontIcon>(icon));
    }

    private void AccentCheckIcon_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FontIcon icon)
        {
            _swatchCheckIcons.RemoveAll(w => !w.TryGetTarget(out var t) || ReferenceEquals(t, icon));
        }
    }

    private void ClearSwatchWatchers() => _swatchCheckIcons.Clear();

    private void AccentSwatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex })
        {
            Vm.SelectedAccentColor = hex;
            UpdateAccentPreviewChip(animate: true);
        }
    }

    private void AccentPickerFlyout_Opening(object sender, object e)
    {
        if (FindName(nameof(CustomAccentColorPicker)) is ColorPicker picker)
        {
            picker.Color = Vm.GetPickerInitialColor();
        }
    }

    private void ApplyCustomAccentPicker_Click(object sender, RoutedEventArgs e)
    {
        if (FindName(nameof(CustomAccentColorPicker)) is ColorPicker picker)
        {
            Vm.ApplyCustomAccentColor(picker.Color);
            UpdateAccentPreviewChip(animate: true);
        }
        if (FindName(nameof(AccentPickerFlyout)) is Flyout flyout)
        {
            flyout.Hide();
        }
    }

    private void ResetAccentPicker_Click(object sender, RoutedEventArgs e)
    {
        Vm.ResetAccentColorCommand.Execute(null);
        UpdateAccentPreviewChip(animate: true);
    }

    // ==================== 弹窗与管理动作 ====================
    private async void Vm_AddRelaySiteDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(new AddRelaySiteDialog(AppServices.Current));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.AddRelaySite", ex);
        }
    }

    private async void Vm_BilibiliGuideDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            var title = AppServices.Current.Loc.T("登录哔哩哔哩 (Cookie / SESSDATA)");
            var body = AppServices.Current.Loc.T("如何获取？在电脑浏览器登录 B站 (bilibili.com) 后按 F12，在 Application -> Cookies 中复制 SESSDATA 的值粘贴到此处即可；或直接点击上方按钮通过内置网页一键登录获取。");
            await AppServices.Current.Dialogs.ShowMessageAsync(title, body);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.BilibiliGuide", ex);
        }
    }

    private async void Vm_BilibiliQrLoginRequested(object? sender, EventArgs e)
    {
        try
        {
            var dialog = new BilibiliQrLoginDialog(AppServices.Current);
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
            if (dialog.LoggedInAccount is { } acc)
            {
                Vm.ApplyBilibiliAccount(acc);
            }
            else if (dialog.OpenWebViewFallback)
            {
                Vm_BilibiliLoginWindowRequested(sender, e);
            }
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.BilibiliQrLogin", ex);
        }
    }

    private void Vm_BilibiliLoginWindowRequested(object? sender, EventArgs e)
    {
        try
        {
            var win = new BilibiliLoginWindow(AppServices.Current);
            win.Activate();
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.BilibiliLoginWindow", ex);
        }
    }

    private async void Vm_PlatformCatalogDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(new PlatformCatalogDialog(AppServices.Current));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.PlatformCatalog", ex);
        }
    }

    private async void OpenMarketplace_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(new ComponentMarketplaceDialog(AppServices.Current));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.Marketplace", ex);
        }
    }

    private void OpenAddLocalComponent_Click(object sender, RoutedEventArgs e) =>
        Vm_AddCustomComponentDialogRequested(sender, EventArgs.Empty);

    private async void Vm_AddCustomComponentDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            await AppServices.Current.Dialogs.ShowCustomDialogAsync(new AddCustomComponentDialog(AppServices.Current));
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.AddCustomComponent", ex);
        }
    }

    private async void Vm_CustomCookieDialogRequested(object? sender, EventArgs e)
    {
        try
        {
            await ShowCustomCookieDialogAsync(null);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.CustomCookieDialog", ex);
        }
    }

    private async Task ShowCustomCookieDialogAsync(CustomCookieItem? editing)
    {
        var dialog = new CustomCookieDialog(AppServices.Current, editing);
        await AppServices.Current.Dialogs.ShowCustomDialogAsync(dialog);
        if (dialog.Saved && dialog.SavedCookie is { } saved)
        {
            Vm.UpsertCustomCookie(saved);
        }
    }

    private async void VerifyCustomCookieBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CustomCookieCardVm vm }) return;
        await Vm.VerifyCustomCookieAsync(vm);
    }

    private async void EditCustomCookieBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CustomCookieCardVm vm }) return;
        try
        {
            await ShowCustomCookieDialogAsync(vm.Item);
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("SettingsPage.EditCustomCookie", ex);
        }
    }

    private async void DeleteCustomCookieBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CustomCookieCardVm vm }) return;
        await Vm.DeleteCustomCookieAsync(vm);
    }

    private async void CustomCookieToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: CustomCookieCardVm vm } ts) return;
        if (ts.IsOn == vm.Enabled) return;
        await Vm.SetCustomCookieEnabledAsync(vm, ts.IsOn);
    }

    private void ComponentCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: string id } cb)
        {
            Vm.ToggleComponentEnabled(id, cb.IsChecked == true);
        }
    }

    private void RemoveCustomComponentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            Vm.RemoveCustomComponent(id);
        }
    }

    private async void ComponentCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id }) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

        var item = Vm.ManagedComponents.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        e.Handled = true;
        await AppServices.Current.Dialogs.ShowComponentDetailAsync(item);
    }

    private static bool IsInteractiveSource(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ButtonBase or ToggleSwitch or CheckBox or HyperlinkButton) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void AboutPlatformsCard_Clicked(object sender, RoutedEventArgs e) =>
        Vm.ShowPlatformCatalogCommand.Execute(null);
}
