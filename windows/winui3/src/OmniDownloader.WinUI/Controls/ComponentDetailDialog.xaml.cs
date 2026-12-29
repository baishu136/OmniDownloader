using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 组件详情弹窗：展示完整说明、作者、开源协议、安装位置，并重点标注外部来源与可点击开源地址。
/// 所有链接在打开前统一经 <see cref="PublicLinkPolicy"/> 校验，仅允许 http/https。
/// </summary>
public sealed partial class ComponentDetailDialog : ContentDialog
{
    private static LocalizationService Loc => LocalizationService.Instance;
    private DispatcherQueueTimer? _copyResetTimer;
    private Button? _activeCopyBtn;

    public ComponentDetailDialog(ManagedComponentItem item)
    {
        InitializeComponent();
        Loaded += Dialog_Loaded;
        Closed += Dialog_Closed;
        Populate(item);
    }

    private void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Dialog_Loaded;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off) return;
        var idx = 0;
        var badgeRow = StatusBadge.Parent as FrameworkElement;
        if (badgeRow is { Visibility: Visibility.Visible })
        {
            Motion.AnimateStaggeredItemEntrance(badgeRow, idx++, shiftY: 6f, durationMs: Motion.ScaledDuration(180), stepDelayMs: 25);
        }
        foreach (var child in DetailBlocksPanel.Children)
        {
            if (child is FrameworkElement block && block.Visibility == Visibility.Visible)
            {
                Motion.AnimateStaggeredItemEntrance(block, idx++, shiftY: 6f, durationMs: Motion.ScaledDuration(180), stepDelayMs: 25);
            }
        }
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        Loaded -= Dialog_Loaded;
        Closed -= Dialog_Closed;
        if (_copyResetTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= CopyResetTimer_Tick;
            _copyResetTimer = null;
        }
        _activeCopyBtn = null;
    }

    private void CopyResetTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_activeCopyBtn is { } btn)
        {
            btn.Content = Loc.T("复制");
        }
    }

    private void Populate(ManagedComponentItem item)
    {
        NameText.Text = item.DisplayName;
        StatusText.Text = item.StatusBadge;
        StatusBadge.Visibility = string.IsNullOrWhiteSpace(item.StatusBadge) ? Visibility.Collapsed : Visibility.Visible;

        if (item.HasRoleBadge)
        {
            RoleText.Text = item.RoleBadge;
            RoleBadge.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(item.KindLabel))
        {
            KindText.Text = item.KindLabel;
            KindBadge.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(item.Version))
        {
            VersionText.Text = Loc.T("版本 %s", item.Version);
            VersionText.Visibility = Visibility.Visible;
        }

        var description = string.IsNullOrWhiteSpace(item.FullDescription) ? item.DisplayDescription : item.FullDescription;
        DescriptionText.Text = description;

        BuildMetaRows(item);
        BuildExternalCard(item);
    }

    private void BuildMetaRows(ManagedComponentItem item)
    {
        MetaPanel.Children.Clear();

        // 作者：有 AuthorUrl 时作者名可点击跳转
        if (item.HasAuthor)
        {
            var authorUri = PublicLinkPolicy.ToLaunchUri(item.AuthorUrl);
            if (authorUri is not null)
            {
                var link = CreateLink(item.DisplayAuthor, authorUri);
                AddRow("作者", link);
            }
            else
            {
                AddRow("作者", new TextBlock { Text = item.DisplayAuthor, TextWrapping = TextWrapping.WrapWholeWords, VerticalAlignment = VerticalAlignment.Center });
            }
        }

        if (item.HasLicense)
        {
            AddRow("开源协议", new TextBlock { Text = item.License, VerticalAlignment = VerticalAlignment.Center });
        }

        if (!string.IsNullOrWhiteSpace(item.SourceRepoName))
        {
            AddRow("来源组件仓库", new TextBlock { Text = item.SourceRepoName, TextWrapping = TextWrapping.WrapWholeWords, VerticalAlignment = VerticalAlignment.Center });
        }

        if (!string.IsNullOrWhiteSpace(item.EntryPoint))
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var pathText = new TextBlock
            {
                Text = item.EntryPoint,
                TextWrapping = TextWrapping.WrapWholeWords,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(pathText, 0);
            var copyBtn = new Button
            {
                Content = Loc.T("复制"),
                Padding = new Thickness(10, 2, 10, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            Motion.SetPressFeedback(copyBtn, true);
            copyBtn.Click += (_, _) =>
            {
                if (!NativeShellHelper.TryCopyText(item.EntryPoint))
                {
                    copyBtn.Content = OmniErrorCatalog.Format(OmniErrorCode.ClipboardWriteFailed, Loc.T("复制失败"));
                    return;
                }
                copyBtn.Content = Loc.T("已复制");
                PanelTransitionHelper.PlayCompactMicroSpringBounce(copyBtn, 0.90f);
                _activeCopyBtn = copyBtn;
                if (_copyResetTimer is null)
                {
                    _copyResetTimer = DispatcherQueue.CreateTimer();
                    _copyResetTimer.Interval = TimeSpan.FromMilliseconds(1600);
                    _copyResetTimer.IsRepeating = false;
                    _copyResetTimer.Tick += CopyResetTimer_Tick;
                }
                _copyResetTimer.Stop();
                _copyResetTimer.Start();
            };
            Grid.SetColumn(copyBtn, 1);
            row.Children.Add(pathText);
            row.Children.Add(copyBtn);
            AddRow("入口路径", row);
        }
    }

    private void AddRow(string labelKey, FrameworkElement value)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = new TextBlock
        {
            Text = Loc.T(labelKey),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(value, 1);
        grid.Children.Add(label);
        grid.Children.Add(value);
        MetaPanel.Children.Add(grid);
    }

    private void BuildExternalCard(ManagedComponentItem item)
    {
        var isExternal = item.IsExternal || item.IsFromMarketplace;
        var links = new List<(string LabelKey, string Url)>();
        if (PublicLinkPolicy.TryNormalize(item.RepositoryUrl, out var repo)) links.Add(("开源仓库地址", repo));
        if (PublicLinkPolicy.TryNormalize(item.HomepageUrl, out var home)) links.Add(("项目主页 / 文档", home));
        if (!string.IsNullOrWhiteSpace(item.SourceRepoName) && PublicLinkPolicy.TryNormalize(item.SourceRepoUrl, out var source))
        {
            links.Add(("来源组件仓库", source));
        }

        if (!isExternal && links.Count == 0) return;

        ExternalCard.Visibility = Visibility.Visible;
        ExternalTitle.Text = isExternal ? Loc.T("外部开源组件") : Loc.T("项目链接");
        ExternalHint.Text = !string.IsNullOrWhiteSpace(item.SourceRepoName)
            ? Loc.T("该组件由第三方开发或来自第三方组件仓库「%s」，请自行确认其来源与许可条款。", item.SourceRepoName)
            : Loc.T("该组件由第三方开发或打包，请自行确认其来源与许可条款。");
        if (!isExternal)
        {
            ExternalHint.Text = Loc.T("以下链接指向该组件的公开项目页面，点击将在系统默认浏览器中打开。");
        }

        ExternalLinks.Children.Clear();
        foreach (var (labelKey, url) in links)
        {
            var uri = PublicLinkPolicy.ToLaunchUri(url);
            if (uri is null) continue;
            ExternalLinks.Children.Add(CreateLink(Loc.T(labelKey), uri, showHost: true));
        }

        if (ExternalLinks.Children.Count == 0)
        {
            ExternalLinks.Children.Add(new TextBlock
            {
                Text = Loc.T("未提供公开链接"),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
            });
        }
    }

    private static HyperlinkButton CreateLink(string text, Uri uri, bool showHost = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        if (showHost)
        {
            content.Children.Add(new TextBlock
            {
                Text = uri.Host,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var button = new HyperlinkButton
        {
            Content = content,
            Padding = new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Tag = uri.AbsoluteUri
        };
        ToolTipService.SetToolTip(button, uri.AbsoluteUri);
        button.Click += async (_, _) => await OpenLinkAsync(button, uri);
        return button;
    }

    /// <summary>打开外部链接：再次校验协议，失败时用数字错误码提示而不是静默失败。</summary>
    internal static async Task OpenLinkAsync(FrameworkElement anchor, Uri uri)
    {
        var safe = PublicLinkPolicy.ToLaunchUri(uri.AbsoluteUri);
        if (safe is null)
        {
            ShowFailure(anchor, OmniErrorCode.RepositoryUrlInvalid);
            return;
        }

        try
        {
            var opened = await Windows.System.Launcher.LaunchUriAsync(safe);
            if (!opened) ShowFailure(anchor, OmniErrorCode.ApiRequestFailed);
        }
        catch (Exception ex)
        {
            ShowFailure(anchor, OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.ApiRequestFailed));
        }
    }

    private static void ShowFailure(FrameworkElement anchor, int code)
    {
        try
        {
            var flyout = new Flyout
            {
                Content = new TextBlock
                {
                    Text = OmniErrorCatalog.Format(code, Loc.T("无法打开该链接")),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            NativeShellHelper.ConfigureFlyout(flyout);
            flyout.ShowAt(anchor);
        }
        catch { }
    }
}
