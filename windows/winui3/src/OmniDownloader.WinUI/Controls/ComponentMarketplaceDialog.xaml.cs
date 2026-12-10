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
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>组件市场列表项视图模型。</summary>
public sealed class MarketplaceItemVm : INotifyPropertyChanged
{
    private double _progress;
    private bool _installing;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ComponentMarketplaceEntry Entry { get; set; } = new();
    public string Name => Entry.Name;
    public string Description => Entry.Description;
    public string RepoName => Entry.RepoName;
    public string VersionBadge => string.IsNullOrWhiteSpace(Entry.Version) ? "—" : "v" + Entry.Version;
    public string Glyph => string.IsNullOrWhiteSpace(Entry.Glyph) ? "\uE943" : Entry.Glyph;
    public string SizeText => Entry.SizeBytes > 0
        ? Entry.SizeBytes >= 1024 * 1024 ? $"{Entry.SizeBytes / 1024.0 / 1024.0:0.#} MB" : $"{Entry.SizeBytes / 1024.0:0.#} KB"
        : string.Empty;

    public bool CanInstall => !_installing && Entry.State is ComponentInstallState.NotInstalled or ComponentInstallState.UpdateAvailable;
    public string ActionText => _installing ? "下载中…" : Entry.State switch
    {
        ComponentInstallState.Installed => "已安装",
        ComponentInstallState.UpdateAvailable => "更新",
        ComponentInstallState.Unavailable => "暂未发布",
        _ => "获取"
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
    private readonly ComponentRegistryService _registry = new();
    private readonly List<(ComponentRepositoryEntry Repository, ComponentRegistryDocument Document)> _sources = new();
    private string _selectedRepoId = "all";
    private string _keyword = string.Empty;
    private MarketplaceItemVm? _pendingInstall;

    public ObservableCollection<MarketplaceItemVm> Items { get; } = new();

    public ComponentMarketplaceDialog(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await ReloadAsync(forceRefresh: false);
        RebuildRepoTabs();
        UpdateEmptyHint();
    }

    // ---------------- 数据加载 ----------------

    private IReadOnlyList<ComponentRepositoryEntry> EnabledRepositories =>
        _services.LocalState.Current.ComponentRepositories.Where(r => r.Enabled || r.IsOfficial).ToList();

    private async Task ReloadAsync(bool forceRefresh)
    {
        _sources.Clear();
        foreach (var repo in EnabledRepositories)
        {
            try
            {
                var doc = await _registry.FetchRegistryAsync(repo, forceRefresh);
                _sources.Add((repo, doc));
            }
            catch
            {
                // 单个仓库不可用不影响其它仓库展示
            }
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var results = ComponentRegistryService.Search(_sources, _selectedRepoId, _keyword, _services.LocalState.Current.CustomComponents);
        Items.Clear();
        foreach (var entry in results)
        {
            Items.Add(new MarketplaceItemVm { Entry = entry });
        }
        UpdateEmptyHint();
    }

    private void UpdateEmptyHint()
    {
        if (EmptyHint is null) return;
        EmptyHint.Text = _services.Loc.T(_sources.Count == 0 ? "暂无可用的组件仓库，请先添加仓库" : "没有匹配的组件");
        EmptyHint.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- 顶栏仓库切换 ----------------

    private void RebuildRepoTabs()
    {
        RepoTabsPanel.Children.Clear();
        AddTab("all", _services.Loc.T("全部"), _selectedRepoId == "all");
        foreach (var repo in EnabledRepositories)
        {
            AddTab(repo.Id, repo.Name, string.Equals(_selectedRepoId, repo.Id, StringComparison.OrdinalIgnoreCase));
        }

        void AddTab(string id, string name, bool selected)
        {
            var button = new Button
            {
                Content = name,
                Tag = id,
                Style = (Style)Application.Current.Resources[selected ? "AccentButtonStyle" : "OmniSubtleTextButtonStyle"],
                Padding = new Thickness(12, 5, 12, 5)
            };
            button.Click += (s, _) =>
            {
                _selectedRepoId = (string)((Button)s!).Tag;
                RebuildRepoTabs();
                ApplyFilter();
            };
            RepoTabsPanel.Children.Add(button);
        }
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

    private async Task InstallAsync(MarketplaceItemVm vm)
    {
        if (vm.IsInstalling) return;
        vm.SetInstalling(true);
        try
        {
            var progress = new Progress<ComponentDownloadProgress>(p => vm.SetProgress(p.Fraction));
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
            _services.LocalState.Save();

            _services.MainVm.SettingsVm.RebuildManagedComponents();
            await ReloadAsync(forceRefresh: false);
            RebuildRepoTabs();
        }
        catch (Exception ex)
        {
            RepoError.Message = _services.Loc.T("组件获取失败：%s", ex.Message);
            RepoError.IsOpen = true;
        }
        finally
        {
            vm.SetInstalling(false);
            vm.RefreshState();
        }
    }

    // ---------------- 仓库管理视图 ----------------

    private async void ManageReposBtn_Click(object sender, RoutedEventArgs e)
    {
        RebuildRepoList();
        await SwitchViewAsync(toManage: true);
    }

    private async void BackToBrowse_Click(object sender, RoutedEventArgs e)
    {
        await SwitchViewAsync(toManage: false);
        RebuildRepoTabs();
        ApplyFilter();
    }

    /// <summary>两个子视图之间用全 GPU 的透明度 + 轻微横向位移过渡（约 200ms）。</summary>
    private async Task SwitchViewAsync(bool toManage)
    {
        var incoming = toManage ? ManageView : BrowseView;
        var outgoing = toManage ? BrowseView : ManageView;
        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 1;

        var inVisual = ElementCompositionPreview.GetElementVisual(incoming);
        var outVisual = ElementCompositionPreview.GetElementVisual(outgoing);
        ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
        ElementCompositionPreview.SetIsTranslationEnabled(outgoing, true);

        var compositor = inVisual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
        var duration = TimeSpan.FromMilliseconds(200);

        Animate(inVisual, toManage ? 14f : -14f, 0f, 0f, 1f);
        Animate(outVisual, 0f, toManage ? -14f : 14f, 1f, 0f);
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
        if (!ComponentRegistryService.TryNormalizeRepositoryUrl(RepoUrlBox.Text, out var normalized, out var error))
        {
            RepoError.Message = error;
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
                RepoError.Message = _services.Loc.T("该仓库已存在");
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
            RepoError.Message = _services.Loc.T("仓库验证失败：%s", ex.Message);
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
