using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>组件市场列表项视图模型。</summary>
public sealed class MarketplaceItemVm : INotifyPropertyChanged
{
    private double _progress;
    private bool _installing;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ComponentMarketplaceEntry Entry { get; set; } = new();

    /// <summary>文案翻译回调（由弹窗注入 <c>LocalizationService.T</c>），保证 4 语言下动作文字一致。</summary>
    public Func<string, string>? Translator { get; set; }

    private string T(string key) => Translator?.Invoke(key) ?? key;
    public string Name => Entry.Name;
    public string Description => Entry.Description;
    public string RepoName => Entry.RepoName;
    public bool HasAuthor => Entry.HasAuthor;
    public string AuthorText => Entry.HasAuthor ? Core.Services.LocalizationService.Instance.T("作者：%s", Entry.DisplayAuthor) : string.Empty;
    public string VersionBadge => string.IsNullOrWhiteSpace(Entry.Version) ? "—" : "v" + Entry.Version;
    public string Glyph => string.IsNullOrWhiteSpace(Entry.Glyph) ? "\uE943" : Entry.Glyph;
    public string SizeText => Entry.SizeBytes > 0
        ? Entry.SizeBytes >= 1024 * 1024 ? $"{Entry.SizeBytes / 1024.0 / 1024.0:0.#} MB" : $"{Entry.SizeBytes / 1024.0:0.#} KB"
        : string.Empty;

    public bool CanInstall => !_installing && Entry.State is ComponentInstallState.NotInstalled or ComponentInstallState.UpdateAvailable;
    public string ActionText => _installing ? T("下载中…") : Entry.State switch
    {
        ComponentInstallState.Installed => T("已安装"),
        ComponentInstallState.UpdateAvailable => T("更新"),
        ComponentInstallState.Unavailable => T("暂未发布"),
        _ => T("获取")
    };
    public Style ActionStyle => Entry.State is ComponentInstallState.Installed or ComponentInstallState.Unavailable
        ? (Style)Application.Current.Resources["OmniSubtleTextButtonStyle"]
        : (Style)Application.Current.Resources["AccentButtonStyle"];
    public Visibility ProgressVisibility => _installing ? Visibility.Visible : Visibility.Collapsed;
    public double Progress { get => _progress; private set { _progress = value; Notify(nameof(Progress)); } }
    public bool IsInstalling => _installing;

    public void SetInstalling(bool installing)
    {
        _installing = installing;
        Notify(nameof(IsInstalling));
        Notify(nameof(ActionText));
        Notify(nameof(CanInstall));
        Notify(nameof(ProgressVisibility));
    }

    public void SetProgress(double value)
    {
        Progress = value;
    }

    public void RefreshState()
    {
        Notify(nameof(ActionText));
        Notify(nameof(CanInstall));
        Notify(nameof(ActionStyle));
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 组件市场弹窗：仓库浏览 + 搜索 + 在线安装 + 就地切换的仓库管理视图。
/// </summary>
public sealed partial class ComponentMarketplaceDialog : ContentDialog
{
    private readonly AppServices _services;
    private readonly ComponentRegistryService _registry;
    private readonly List<(ComponentRepositoryEntry Repository, ComponentRegistryDocument Document)> _sources = new();
    private readonly object _loadGate = new();
    private CancellationTokenSource? _loadCts;
    private int _loadVersion;
    private int _skeletonVersion;
    private bool _skeletonVisible;
    private string _selectedRepoId = "all";
    private string _selectedCategory = "all";
    private string _keyword = string.Empty;
    private MarketplaceItemVm? _pendingInstall;
    private bool _searchExpanded;

    public ObservableCollection<MarketplaceItemVm> Items { get; } = new();

    public ComponentMarketplaceDialog(AppServices services)
    {
        _services = services;
        // 复用应用级单例：10 分钟内存缓存跨次打开生效，且不会每次新建 HttpClient。
        _registry = services.Components;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        BuildSkeleton();
        ShowSkeleton(true);
        await ReloadAsync(forceRefresh: false);
        RebuildRepoTabs();
        UpdateEmptyHint();
        ShowSkeleton(false);
    }

    private void BuildSkeleton()
    {
        if (SkeletonList.ItemsSource is not null) return;
        var placeholders = new List<object>();
        for (var i = 0; i < 6; i++) placeholders.Add(new object());
        SkeletonList.ItemsSource = placeholders;
    }

    /// <summary>骨架屏显隐 + 真实卡片柔和交叉淡入（GPU Opacity，约 200ms）。</summary>
    private async void ShowSkeleton(bool show)
    {
        // 版本号防止「显示→隐藏→显示」快速切换时，过期的延时回调把骨架屏误关。
        var version = Interlocked.Increment(ref _skeletonVersion);
        _skeletonVisible = show;
        try
        {
            SkeletonLayer.Visibility = Visibility.Visible;
            var skeleton = ElementCompositionPreview.GetElementVisual(SkeletonLayer);
            var list = ElementCompositionPreview.GetElementVisual(ListScroller);
            var compositor = skeleton.Compositor;
            var duration = TimeSpan.FromMilliseconds(200);
            skeleton.StopAnimation("Opacity");
            list.StopAnimation("Opacity");
            if (show)
            {
                skeleton.Opacity = 1;
                list.Opacity = 0;
                using var breathe = compositor.CreateScalarKeyFrameAnimation();
                breathe.InsertKeyFrame(0f, 0.35f);
                breathe.InsertKeyFrame(0.5f, 0.72f);
                breathe.InsertKeyFrame(1f, 0.35f);
                breathe.Duration = TimeSpan.FromMilliseconds(1400);
                breathe.IterationBehavior = AnimationIterationBehavior.Forever;
                skeleton.StartAnimation("Opacity", breathe);
                return;
            }

            using var fadeOut = compositor.CreateScalarKeyFrameAnimation();
            fadeOut.InsertKeyFrame(0f, skeleton.Opacity);
            fadeOut.InsertKeyFrame(1f, 0f);
            fadeOut.Duration = duration;
            fadeOut.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            skeleton.StartAnimation("Opacity", fadeOut);
            using var fadeIn = compositor.CreateScalarKeyFrameAnimation();
            fadeIn.InsertKeyFrame(0f, 0f);
            fadeIn.InsertKeyFrame(1f, 1f);
            fadeIn.Duration = duration;
            fadeIn.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            list.StartAnimation("Opacity", fadeIn);
            await Task.Delay(210);
            if (version == Volatile.Read(ref _skeletonVersion) && !_skeletonVisible)
            {
                SkeletonLayer.Visibility = Visibility.Collapsed;
            }
        }
        catch { SkeletonLayer.Visibility = show ? Visibility.Visible : Visibility.Collapsed; }
    }

    // ---------------- 数据加载 ----------------

    private IReadOnlyList<ComponentRepositoryEntry> EnabledRepositories =>
        _services.LocalState.Current.ComponentRepositories.Where(r => r.Enabled || r.IsOfficial).ToList();

    /// <summary>
    /// 拉取所有已启用仓库并整体替换数据源。新请求会取消旧请求，且只有最新版本可写回
    /// <see cref="_sources"/> 并刷新 UI，避免快速切仓库时旧结果覆盖新结果。
    /// </summary>
    private async Task ReloadAsync(bool forceRefresh)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        var cts = new CancellationTokenSource();
        CancellationTokenSource? superseded;
        lock (_loadGate)
        {
            superseded = _loadCts;
            _loadCts = cts;
        }
        try { superseded?.Cancel(); } catch { }

        var sources = new List<(ComponentRepositoryEntry Repository, ComponentRegistryDocument Document)>();
        Exception? firstError = null;
        try
        {
            foreach (var repo in EnabledRepositories)
            {
                try
                {
                    var doc = await _registry.FetchRegistryAsync(repo, forceRefresh, cts.Token);
                    sources.Add((repo, doc));
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // 单个仓库不可用不影响其它仓库展示，但全部失败时需要用数字错误码明确告知。
                    firstError ??= ex;
                }
                if (version != Volatile.Read(ref _loadVersion)) return;
            }

            if (version != Volatile.Read(ref _loadVersion)) return;
            _sources.Clear();
            _sources.AddRange(sources);
            ApplyFilter();

            if (sources.Count == 0 && firstError is not null)
            {
                RepoError.Message = OmniErrorCatalog.Format(
                    OmniErrorCatalog.ResolveCode(firstError, null, OmniErrorCode.RepositoryFetchFailed),
                    firstError.Message);
                RepoError.IsOpen = true;
            }
            else
            {
                RepoError.IsOpen = false;
            }
        }
        finally
        {
            lock (_loadGate)
            {
                if (ReferenceEquals(_loadCts, cts)) _loadCts = null;
            }
            cts.Dispose();
        }
    }

    private void ApplyFilter()
    {
        var results = ComponentRegistryService.Search(_sources, _selectedRepoId, _keyword, _services.LocalState.Current.CustomComponents);
        Items.Clear();
        foreach (var entry in results)
        {
            if (!MatchesCategory(entry.Item.Kind)) continue;
            Items.Add(new MarketplaceItemVm { Entry = entry, Translator = key => _services.Loc.T(key) });
        }
        UpdateEmptyHint();
    }

    /// <summary>分类筛选：全部 / 核心 / 解析器 / 工具 / 扩展。</summary>
    private bool MatchesCategory(string kind)
    {
        if (_selectedCategory is "all" or "") return true;
        var normalized = (kind ?? string.Empty).ToLowerInvariant();
        return _selectedCategory switch
        {
            "core" => normalized is "binary" or "python",
            "parser" => normalized is "extension" or "extractor",
            "tool" => normalized is "tool" or "asset",
            "extension" => normalized is "extension" or "postprocessor",
            _ => true
        };
    }

    private void UpdateEmptyHint()
    {
        if (EmptyHint is null) return;
        EmptyHint.Text = _services.Loc.T(_sources.Count == 0 ? "暂无可用的组件仓库，请先添加仓库" : "没有匹配的组件");
        EmptyHint.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- 顶栏仓库切换 ----------------

    private void RepoSwitchBtn_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = false };
        NativeShellHelper.ConfigureFlyout(flyout);
        var all = new MenuFlyoutItem { Text = _services.Loc.T("全部仓库"), IsEnabled = _selectedRepoId != "all" };
        all.Click += (_, _) => { _selectedRepoId = "all"; OnRepoChanged(); };
        flyout.Items.Add(all);
        foreach (var repo in EnabledRepositories)
        {
            var item = new MenuFlyoutItem
            {
                Text = repo.Name,
                IsEnabled = !string.Equals(_selectedRepoId, repo.Id, StringComparison.OrdinalIgnoreCase)
            };
            var id = repo.Id;
            item.Click += (_, _) => { _selectedRepoId = id; OnRepoChanged(); };
            flyout.Items.Add(item);
        }
        flyout.ShowAt(RepoSwitchBtn);
    }

    private void OnRepoChanged()
    {
        var repo = EnabledRepositories.FirstOrDefault(r => string.Equals(r.Id, _selectedRepoId, StringComparison.OrdinalIgnoreCase));
        ShopNameText.Text = repo?.Name ?? "Components";
        RebuildRepoTabs();
        // 已加载过全部仓库时只在内存中重筛，不再为每次切换重拉一遍网络。
        if (_sources.Count > 0)
        {
            ApplyFilter();
            return;
        }
        _ = ReloadWithSkeletonAsync();
    }

    private async Task ReloadWithSkeletonAsync()
    {
        ShowSkeleton(true);
        await ReloadAsync(forceRefresh: true);
        ShowSkeleton(false);
    }

    private async void SearchToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _searchExpanded = !_searchExpanded;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(SearchBox);
            var compositor = visual.Compositor;
            SearchBox.MinWidth = _searchExpanded ? 220 : 0;
            SearchBox.IsHitTestVisible = _searchExpanded;
            SearchBox.Width = _searchExpanded ? 220 : 0;
            using var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, _searchExpanded ? 0f : 1f);
            opacity.InsertKeyFrame(1f, _searchExpanded ? 1f : 0f);
            opacity.Duration = TimeSpan.FromMilliseconds(200);
            opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Opacity", opacity);
            await Task.Delay(210);
            if (!_searchExpanded)
            {
                SearchBox.Text = string.Empty;
                SearchBox.Opacity = 0;
            }
            else
            {
                SearchBox.Opacity = 1;
                SearchBox.Focus(FocusState.Programmatic);
            }
        }
        catch { }
    }

    private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SearchBox.Text) || !_searchExpanded) return;
        _searchExpanded = false;
        SearchBox.Width = 0;
        SearchBox.MinWidth = 0;
        SearchBox.IsHitTestVisible = false;
        SearchBox.Opacity = 0;
    }

    private void CategoryBtn_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = false };
        NativeShellHelper.ConfigureFlyout(flyout);
        foreach (var (key, label) in new[]
        {
            ("all", _services.Loc.T("全部")),
            ("core", _services.Loc.T("核心")),
            ("parser", _services.Loc.T("解析器")),
            ("tool", _services.Loc.T("工具")),
            ("extension", _services.Loc.T("扩展"))
        })
        {
            var item = new MenuFlyoutItem
            {
                Text = string.Equals(_selectedCategory, key, StringComparison.Ordinal) ? "✓ " + label : label
            };
            item.Click += (_, _) => { _selectedCategory = key; ApplyFilter(); };
            flyout.Items.Add(item);
        }
        flyout.ShowAt(CategoryBtn);
    }

    private void MoreBtn_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = false };
        NativeShellHelper.ConfigureFlyout(flyout);
        var manage = new MenuFlyoutItem { Text = _services.Loc.T("管理与添加组件仓库") };
        manage.Click += async (_, _) => { RebuildRepoList(); await SwitchViewAsync(MarketView.Manage); };
        var refresh = new MenuFlyoutItem { Text = _services.Loc.T("刷新") };
        refresh.Click += async (_, _) => { ShowSkeleton(true); await ReloadAsync(forceRefresh: true); RebuildRepoTabs(); ShowSkeleton(false); };
        flyout.Items.Add(manage);
        flyout.Items.Add(refresh);
        flyout.ShowAt(MoreBtn);
    }

    /// <summary>顶栏商店名跟随当前仓库（原胶囊标签列表已改为「显示其他仓库」菜单）。</summary>
    private void RebuildRepoTabs()
    {
        var repo = EnabledRepositories.FirstOrDefault(r => string.Equals(r.Id, _selectedRepoId, StringComparison.OrdinalIgnoreCase));
        ShopNameText.Text = repo?.Name ?? "Components";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _keyword = SearchBox.Text ?? string.Empty;
        ApplyFilter();
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await ReloadAsync(forceRefresh: true);
        RebuildRepoTabs();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    // ---------------- 安装流程 ----------------

    private void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not MarketplaceItemVm vm) return;
        if (!vm.CanInstall) return;

        if (vm.Entry.State == ComponentInstallState.Unavailable)
        {
            return;
        }

        if (!vm.Entry.IsOfficial)
        {
            // 第三方仓库：内联确认，不再嵌套第二个 ContentDialog
            _pendingInstall = vm;
            ConfirmText.Text = _services.Loc.T("该组件来自第三方仓库「%s」，安装包将强制校验 SHA-256，确认获取？", vm.Entry.RepoName);
            ConfirmBar.Visibility = Visibility.Visible;
            return;
        }
        _ = InstallAsync(vm);
    }

    private void ConfirmInstall_Click(object sender, RoutedEventArgs e)
    {
        ConfirmBar.Visibility = Visibility.Collapsed;
        if (_pendingInstall is { } vm) _ = InstallAsync(vm);
        _pendingInstall = null;
    }

    private void CancelInstall_Click(object sender, RoutedEventArgs e)
    {
        ConfirmBar.Visibility = Visibility.Collapsed;
        _pendingInstall = null;
    }

    // ---------------- 详情视图 ----------------

    private async void ItemCard_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not MarketplaceItemVm vm) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        await ShowDetailAsync(vm);
    }

    /// <summary>点击命中按钮/链接等交互控件时不再触发卡片详情。</summary>
    private static bool IsInteractiveSource(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or ToggleSwitch or CheckBox or HyperlinkButton) return true;
            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private async Task ShowDetailAsync(MarketplaceItemVm vm)
    {
        _detailVm = vm;
        DetailConfirmBar.Visibility = Visibility.Collapsed;

        DetailIcon.Glyph = vm.Glyph;
        DetailName.Text = vm.Name;
        DetailVersion.Text = vm.VersionBadge;
        DetailVersionBadge.Visibility = string.IsNullOrWhiteSpace(vm.Entry.Version) ? Visibility.Collapsed : Visibility.Visible;
        DetailExternalBadge.Visibility = vm.Entry.IsExternalSource ? Visibility.Visible : Visibility.Collapsed;
        DetailSubline.Text = string.Join(" · ", new[] { vm.RepoName, vm.SizeText }.Where(x => !string.IsNullOrWhiteSpace(x)));
        DetailDescription.Text = vm.Description;

        BuildDetailMeta(vm);
        BuildDetailExternal(vm);

        var sha = vm.Entry.Item.Sha256?.Trim() ?? string.Empty;
        DetailSha.Text = sha;
        DetailShaCard.Visibility = sha.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        RefreshDetailAction(vm);
        await SwitchViewAsync(MarketView.Detail);
    }

    private void BuildDetailMeta(MarketplaceItemVm vm)
    {
        DetailMetaPanel.Children.Clear();
        var entry = vm.Entry;
        if (entry.HasAuthor) AddDetailRow(_services.Loc.T("作者"), entry.DisplayAuthor, entry.AuthorUrl);
        if (!string.IsNullOrWhiteSpace(entry.License)) AddDetailRow(_services.Loc.T("开源协议"), entry.License, null);
        AddDetailRow(_services.Loc.T("来源组件仓库"), entry.RepoName, entry.SourceRepoUrl);
        if (entry.State == ComponentInstallState.Installed && !string.IsNullOrWhiteSpace(entry.InstalledVersion))
        {
            AddDetailRow(_services.Loc.T("已安装版本"), entry.InstalledVersion, null);
        }
    }

    private void AddDetailRow(string label, string value, string? link)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelText = new TextBlock
        {
            Text = label,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(labelText, 0);

        FrameworkElement valueElement = new TextBlock { Text = value, TextWrapping = TextWrapping.WrapWholeWords, VerticalAlignment = VerticalAlignment.Center };
        if (Core.Services.PublicLinkPolicy.ToLaunchUri(link) is { } uri)
        {
            var linkButton = new HyperlinkButton
            {
                Content = value,
                Padding = new Thickness(0, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            ToolTipService.SetToolTip(linkButton, uri.AbsoluteUri);
            linkButton.Click += async (_, _) => await ComponentDetailDialog.OpenLinkAsync(linkButton, uri);
            valueElement = linkButton;
        }

        Grid.SetColumn(valueElement, 1);
        grid.Children.Add(labelText);
        grid.Children.Add(valueElement);
        DetailMetaPanel.Children.Add(grid);
    }

    private void BuildDetailExternal(MarketplaceItemVm vm)
    {
        var entry = vm.Entry;
        var links = new List<(string Label, string Url)>();
        if (Core.Services.PublicLinkPolicy.TryNormalize(entry.RepositoryUrl, out var repo)) links.Add((_services.Loc.T("开源仓库地址"), repo));
        if (Core.Services.PublicLinkPolicy.TryNormalize(entry.HomepageUrl, out var home)) links.Add((_services.Loc.T("项目主页 / 文档"), home));
        if (!string.IsNullOrWhiteSpace(entry.AuthorUrl) && Core.Services.PublicLinkPolicy.TryNormalize(entry.AuthorUrl, out var authorLink))
        {
            links.Add((_services.Loc.T("作者主页"), authorLink));
        }
        if (!entry.IsOfficial && Core.Services.PublicLinkPolicy.TryNormalize(entry.SourceRepoUrl, out var source))
        {
            links.Add((_services.Loc.T("来源组件仓库"), source));
        }

        DetailLinks.Children.Clear();
        if (!entry.IsExternalSource && links.Count == 0)
        {
            DetailExternalCard.Visibility = Visibility.Collapsed;
            return;
        }

        DetailExternalCard.Visibility = Visibility.Visible;
        DetailExternalTitle.Text = entry.IsExternalSource ? _services.Loc.T("外部/第三方开源组件") : _services.Loc.T("项目链接");
        DetailExternalHint.Text = entry.IsOfficial
            ? _services.Loc.T("该组件由第三方开发或打包，请自行确认其来源与许可条款。链接将在系统默认浏览器中打开。")
            : _services.Loc.T("该组件来自第三方组件仓库「%s」，安装包已强制校验 SHA-256；链接将在系统默认浏览器中打开。", entry.RepoName);

        foreach (var (label, url) in links)
        {
            var uri = Core.Services.PublicLinkPolicy.ToLaunchUri(url);
            if (uri is null) continue;
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock
            {
                Text = uri.Host,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            var button = new HyperlinkButton { Content = panel, Padding = new Thickness(0, 2, 0, 2), HorizontalAlignment = HorizontalAlignment.Left };
            ToolTipService.SetToolTip(button, uri.AbsoluteUri);
            button.Click += async (_, _) => await ComponentDetailDialog.OpenLinkAsync(button, uri);
            DetailLinks.Children.Add(button);
        }

        if (DetailLinks.Children.Count == 0)
        {
            DetailLinks.Children.Add(new TextBlock
            {
                Text = _services.Loc.T("未提供公开链接"),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
            });
        }
    }

    private void RefreshDetailAction(MarketplaceItemVm vm)
    {
        DetailActionBtn.Content = vm.ActionText;
        DetailActionBtn.IsEnabled = vm.CanInstall;
        DetailActionBtn.Style = vm.ActionStyle;
        DetailActionBtn.Tag = vm;
        DetailProgress.Visibility = vm.ProgressVisibility;
        DetailProgress.Value = vm.Progress;
        DetailHint.Text = vm.Entry.State switch
        {
            ComponentInstallState.Installed => _services.Loc.T("已安装，可随时在设置页停用或移除"),
            ComponentInstallState.UpdateAvailable => _services.Loc.T("已安装 %s，可更新到 %s", vm.Entry.InstalledVersion, vm.Entry.Version),
            ComponentInstallState.Unavailable => _services.Loc.T("该组件暂未发布，仓库仅保留占位信息"),
            _ => _services.Loc.T("获取后安装到本地组件目录，安装包会强制校验 SHA-256")
        };
    }

    private void DetailActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not MarketplaceItemVm vm) return;
        if (!vm.CanInstall) return;

        if (!vm.Entry.IsOfficial)
        {
            _pendingInstall = vm;
            DetailConfirmText.Text = _services.Loc.T("该组件来自第三方仓库「%s」，安装包将强制校验 SHA-256，确认获取？", vm.Entry.RepoName);
            DetailConfirmBar.Visibility = Visibility.Visible;
            return;
        }
        _ = InstallAsync(vm);
    }

    private void ConfirmDetailInstall_Click(object sender, RoutedEventArgs e)
    {
        DetailConfirmBar.Visibility = Visibility.Collapsed;
        if (_pendingInstall is { } vm) _ = InstallAsync(vm);
        _pendingInstall = null;
    }

    private void CancelDetailInstall_Click(object sender, RoutedEventArgs e)
    {
        DetailConfirmBar.Visibility = Visibility.Collapsed;
        _pendingInstall = null;
    }

    private async Task InstallAsync(MarketplaceItemVm vm)
    {
        if (vm.IsInstalling) return;
        vm.SetInstalling(true);
        try
        {
            var progress = new Progress<ComponentDownloadProgress>(p =>
            {
                vm.SetProgress(p.Fraction);
                if (ReferenceEquals(_detailVm, vm))
                {
                    DetailProgress.Value = p.Fraction;
                    DetailProgress.Visibility = Visibility.Visible;
                }
            });
            var installedEntry = await _registry.DownloadAndInstallAsync(vm.Entry.Item, progress);

            var state = _services.LocalState.Current;
            var existing = state.CustomComponents.FirstOrDefault(c =>
                string.Equals(c.Id, vm.Entry.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.PackageId, vm.Entry.Id, StringComparison.OrdinalIgnoreCase));
            existing ??= new CustomComponentEntry { Id = vm.Entry.Id };
            if (!state.CustomComponents.Contains(existing)) state.CustomComponents.Add(existing);

            existing.Name = string.IsNullOrWhiteSpace(vm.Entry.Name) ? vm.Entry.Id : vm.Entry.Name;
            existing.Description = vm.Entry.Description;
            existing.Kind = vm.Entry.Item.Kind;
            existing.Version = vm.Entry.Version;
            existing.PackageId = vm.Entry.Id;
            existing.SourceRepoId = vm.Entry.Repository.Id;
            existing.SourceRepoName = vm.Entry.Repository.Name;
            existing.Glyph = vm.Entry.Glyph;
            existing.InstalledPath = installedEntry;
            existing.EntryPoint = installedEntry;
            existing.IsFromMarketplace = true;
            existing.Enabled = true;
            existing.Author = vm.Entry.Author;
            existing.AuthorUrl = vm.Entry.AuthorUrl;
            existing.RepositoryUrl = vm.Entry.RepositoryUrl;
            existing.HomepageUrl = vm.Entry.HomepageUrl;
            existing.License = vm.Entry.License;
            existing.SourceRepoUrl = vm.Entry.SourceRepoUrl;
            existing.IsExternal = vm.Entry.IsExternalSource;
            _services.LocalState.Save();

            _services.MainVm.SettingsVm.RebuildManagedComponents();
            await ReloadAsync(forceRefresh: false);
            RebuildRepoTabs();
        }
        catch (Exception ex)
        {
            RepoError.Message = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.ComponentDownloadFailed), ex.Message);
            RepoError.IsOpen = true;
        }
        finally
        {
            vm.SetInstalling(false);
            vm.RefreshState();
            if (ReferenceEquals(_detailVm, vm))
            {
                DetailConfirmBar.Visibility = Visibility.Collapsed;
                RefreshDetailAction(vm);
            }
        }
    }

    // ---------------- 仓库管理视图 ----------------

    private async void ManageReposBtn_Click(object sender, RoutedEventArgs e)
    {
        RebuildRepoList();
        await SwitchViewAsync(MarketView.Manage);
    }

    private async void BackToBrowse_Click(object sender, RoutedEventArgs e)
    {
        await SwitchViewAsync(MarketView.Browse);
        RebuildRepoTabs();
        ApplyFilter();
    }

    private enum MarketView
    {
        Browse = 0,
        Manage = 1,
        Detail = 2
    }

    private MarketView _currentView = MarketView.Browse;
    private MarketplaceItemVm? _detailVm;

    /// <summary>子视图之间用全 GPU 的透明度 + 轻微横向位移过渡（约 200ms），方向跟随视图顺序。</summary>
    private async Task SwitchViewAsync(MarketView target)
    {
        if (_currentView == target) return;
        var forward = (int)target > (int)_currentView;
        var incoming = target switch
        {
            MarketView.Manage => ManageView,
            MarketView.Detail => DetailView,
            _ => BrowseView
        };
        var outgoing = _currentView switch
        {
            MarketView.Manage => ManageView,
            MarketView.Detail => DetailView,
            _ => BrowseView
        };
        _currentView = target;
        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 1;

        var inVisual = ElementCompositionPreview.GetElementVisual(incoming);
        var outVisual = ElementCompositionPreview.GetElementVisual(outgoing);
        ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
        ElementCompositionPreview.SetIsTranslationEnabled(outgoing, true);

        var compositor = inVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
        var duration = TimeSpan.FromMilliseconds(200);

        Animate(inVisual, forward ? 14f : -14f, 0f, 0f, 1f);
        Animate(outVisual, 0f, forward ? -14f : 14f, 1f, 0f);
        await Task.Delay(210);
        outgoing.Visibility = Visibility.Collapsed;
        outgoing.Opacity = 1;

        void Animate(Visual visual, float fromX, float toX, float fromOpacity, float toOpacity)
        {
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", new Vector3(fromX, 0, 0));
            visual.Opacity = fromOpacity;
            using var translation = compositor.CreateVector3KeyFrameAnimation();
            translation.InsertKeyFrame(0f, new Vector3(fromX, 0, 0));
            translation.InsertKeyFrame(1f, new Vector3(toX, 0, 0), ease);
            translation.Duration = duration;
            translation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Translation", translation);
            using var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0f, fromOpacity);
            opacity.InsertKeyFrame(1f, toOpacity, ease);
            opacity.Duration = duration;
            opacity.StopBehavior = AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Opacity", opacity);
        }
    }

    private void RebuildRepoList()
    {
        RepoListPanel.Children.Clear();
        foreach (var repo in _services.LocalState.Current.ComponentRepositories.ToList())
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            title.Children.Add(new TextBlock { Text = repo.Name, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            if (repo.IsOfficial)
            {
                title.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["OmniTagBorderStyle"],
                    Padding = new Thickness(6, 2, 6, 2),
                    Child = new TextBlock { Text = _services.Loc.T("官方"), Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] }
                });
            }
            info.Children.Add(title);
            info.Children.Add(new TextBlock
            {
                Text = repo.Url,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            if (!repo.IsOfficial)
            {
                var remove = new Button
                {
                    Content = _services.Loc.T("删除"),
                    Tag = repo.Id,
                    Style = (Style)Application.Current.Resources["OmniSubtleTextButtonStyle"]
                };
                remove.Click += RemoveRepo_Click;
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
            }

            var card = new Border
            {
                Padding = new Thickness(14, 11, 14, 11),
                CornerRadius = new CornerRadius(6),
                Background = (Brush)Application.Current.Resources["OmniCardInnerSurfaceBrush"],
                BorderBrush = (Brush)Application.Current.Resources["OmniCardInnerBorderBrush"],
                BorderThickness = new Thickness(1),
                Child = row
            };
            RepoListPanel.Children.Add(card);
        }
    }

    private async void AddRepoBtn_Click(object sender, RoutedEventArgs e)
    {
        RepoError.IsOpen = false;
        if (!ComponentRegistryService.TryNormalizeRepositoryUrl(RepoUrlBox.Text, out var normalized, out var error, out var errorCode))
        {
            RepoError.Message = OmniErrorCatalog.Format(errorCode == 0 ? OmniErrorCode.RepositoryUrlInvalid : errorCode, error ?? string.Empty);
            RepoError.IsOpen = true;
            return;
        }

        AddRepoBtn.IsEnabled = false;
        try
        {
            var probe = new ComponentRepositoryEntry
            {
                Id = "probe",
                Name = _services.Loc.T("验证中"),
                Url = normalized.Url
            };
            var doc = await _registry.FetchRegistryAsync(probe, forceRefresh: true);
            var state = _services.LocalState.Current;
            var repoId = string.IsNullOrWhiteSpace(doc.RepoId) ? "custom-" + Guid.NewGuid().ToString("N")[..8] : doc.RepoId;
            if (state.ComponentRepositories.Any(r => string.Equals(r.Url, normalized.Url, StringComparison.OrdinalIgnoreCase)))
            {
                RepoError.Message = OmniErrorCatalog.Format(OmniErrorCode.RepositoryDuplicate, _services.Loc.T("该仓库已存在"));
                RepoError.IsOpen = true;
                return;
            }
            state.ComponentRepositories.Add(new ComponentRepositoryEntry
            {
                Id = repoId,
                Name = string.IsNullOrWhiteSpace(doc.RepoName) ? repoId : doc.RepoName,
                Url = normalized.Url,
                IsOfficial = false,
                Enabled = true,
                AddedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            _services.LocalState.Save();
            RepoUrlBox.Text = string.Empty;
            RebuildRepoList();
            await ReloadAsync(forceRefresh: true);
            RebuildRepoTabs();
        }
        catch (Exception ex)
        {
            RepoError.Message = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.RepositoryFetchFailed), ex.Message);
            RepoError.IsOpen = true;
        }
        finally
        {
            AddRepoBtn.IsEnabled = true;
        }
    }

    private async void RemoveRepo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string repoId) return;
        var state = _services.LocalState.Current;
        var repo = state.ComponentRepositories.FirstOrDefault(r => r.Id == repoId);
        if (repo is null || repo.IsOfficial) return;
        state.ComponentRepositories.Remove(repo);
        _services.LocalState.Save();
        if (string.Equals(_selectedRepoId, repoId, StringComparison.OrdinalIgnoreCase)) _selectedRepoId = "all";
        RebuildRepoList();
        await ReloadAsync(forceRefresh: true);
        RebuildRepoTabs();
    }
}
