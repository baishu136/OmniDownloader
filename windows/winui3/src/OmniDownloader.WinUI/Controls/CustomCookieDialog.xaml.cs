using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 添加 / 编辑自定义 Cookie：内置网页登录抓取（参考 Seal）、导入 cookies.txt、手动粘贴，
/// 并在保存前用后端 inspect 接口做 300ms 防抖的实时预览（识别平台 / 条目 / 静态有效性）。
/// </summary>
public sealed partial class CustomCookieDialog : ContentDialog
{
    private readonly AppServices _services;
    private readonly CustomCookieItem? _editing;
    private readonly DispatcherQueueTimer _debounce;
    private readonly CancellationTokenSource _inspectCts = new();
    private int _inspectVersion;
    private string _mode = "web";
    private string? _capturedCookies;
    private bool _saved;

    public CustomCookieDialog(AppServices services, CustomCookieItem? editing = null)
    {
        _services = services;
        _editing = editing;
        InitializeComponent();

        _debounce = DispatcherQueue.CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(300);
        _debounce.IsRepeating = false;
        _debounce.Tick += async (_, _) => await InspectAsync();

        if (editing is not null)
        {
            Title = _services.Loc.T("编辑自定义 Cookie");
            NameBox.Text = editing.Name;
            UrlBox.Text = editing.Url;
            ContentBox.PlaceholderText = _services.Loc.T("留空则保留原有 Cookie 内容");
        }
        else
        {
            Title = _services.Loc.T("添加自定义 Cookie");
        }

        Closed += (_, _) =>
        {
            try { _inspectCts.Cancel(); } catch { }
            _debounce.Stop();
        };
    }

    /// <summary>保存成功后的最新数据，供设置页就地刷新卡片。</summary>
    public CustomCookieItem? SavedCookie { get; private set; }

    public bool Saved => _saved;

    private void ModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _mode = (sender.SelectedItem?.Tag as string) ?? "web";
        WebRow.Visibility = _mode == "web" ? Visibility.Visible : Visibility.Collapsed;
        FileRow.Visibility = _mode == "file" ? Visibility.Visible : Visibility.Collapsed;
        ContentBox.Height = _mode == "paste" ? 200 : 150;
        if (_mode == "web" && string.IsNullOrWhiteSpace(ContentBox.Text) && _capturedCookies is null)
        {
            ContentBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            ContentBox.Visibility = Visibility.Visible;
        }
    }

    private void UrlBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleInspect();

    private void ContentBox_TextChanged(object sender, TextChangedEventArgs e) => ScheduleInspect();

    private void ScheduleInspect()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private async void OpenLoginBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = NormalizeTargetUrl(UrlBox.Text);
        if (url is null)
        {
            ShowError(OmniErrorCode.CookieFormatInvalid, _services.Loc.T("请先填写有效的目标网站地址，例如 https://www.youtube.com"));
            return;
        }

        try
        {
            var window = new CustomCookieBrowserWindow(_services, url);
            window.Activate();
            var cookies = await window.WaitForCookiesAsync();
            if (string.IsNullOrWhiteSpace(cookies))
            {
                return;
            }
            _capturedCookies = cookies;
            ContentBox.Visibility = Visibility.Visible;
            ContentBox.Text = cookies;
            ExtractBtn.IsEnabled = true;
            ErrorBar.IsOpen = false;
            ScheduleInspect();
        }
        catch (Exception ex)
        {
            ShowError(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CookieFormatInvalid), ex.Message);
        }
    }

    private void ExtractBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_capturedCookies))
        {
            ShowError(OmniErrorCode.CookieNoUsableEntries, _services.Loc.T("尚未抓取到 Cookie，请先在网页窗口完成登录"));
            return;
        }
        ContentBox.Visibility = Visibility.Visible;
        ContentBox.Text = _capturedCookies;
        ScheduleInspect();
    }

    private async void PickFileBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var window = _services.MainWindow;
            if (window is null) return;
            var path = await Helpers.NativeShellHelper.PickCookieFileAsync(window);
            if (string.IsNullOrWhiteSpace(path)) return;

            var info = new FileInfo(path);
            if (info.Length > 2 * 1024 * 1024)
            {
                ShowError(OmniErrorCode.CookieTooLarge, _services.Loc.T("Cookie 文件超过 2 MB 限制"));
                return;
            }

            var text = await File.ReadAllTextAsync(path);
            ContentBox.Visibility = Visibility.Visible;
            ContentBox.Text = text;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                NameBox.Text = Path.GetFileNameWithoutExtension(path);
            }
            ErrorBar.IsOpen = false;
            ScheduleInspect();
        }
        catch (Exception ex)
        {
            ShowError(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CookieFormatInvalid), ex.Message);
        }
    }

    private async Task InspectAsync()
    {
        if (_inspectCts.IsCancellationRequested) return;
        var content = ContentBox.Text ?? string.Empty;
        var url = NormalizeTargetUrl(UrlBox.Text);
        if (string.IsNullOrWhiteSpace(content))
        {
            PreviewBar.IsOpen = false;
            return;
        }

        var version = Interlocked.Increment(ref _inspectVersion);
        try
        {
            var resp = await _services.ApiClient
                .InspectCustomCookieAsync(content, url ?? string.Empty, _inspectCts.Token)
                .ConfigureAwait(true);
            if (version != Volatile.Read(ref _inspectVersion)) return;

            if (!resp.Ok)
            {
                PreviewBar.Severity = InfoBarSeverity.Error;
                PreviewBar.Message = OmniErrorCatalog.Format(
                    resp.NumericCode != 0 ? resp.NumericCode : OmniErrorCatalog.ResolveCode(null, resp.ErrorCode, OmniErrorCode.CookieFormatInvalid),
                    string.IsNullOrWhiteSpace(resp.Error) ? resp.ValidityDetail : resp.Error);
                PreviewBar.IsOpen = true;
                return;
            }

            var platforms = resp.DetectedPlatforms.Count > 0
                ? string.Join(" / ", resp.DetectedPlatforms)
                : string.Join(" / ", resp.Domains);
            var statusText = DescribeValidity(resp.ValidityStatus);
            PreviewBar.Severity = resp.ValidityStatus is "VALID" ? InfoBarSeverity.Success
                : resp.ValidityStatus is "EXPIRED" or "INVALID" ? InfoBarSeverity.Error
                : InfoBarSeverity.Warning;
            PreviewBar.Message = _services.Loc.T(
                "识别平台：%s · 有效 %d 项 / 过期 %d 项 · %s",
                platforms,
                resp.ValidCookieCount,
                resp.ExpiredCookieCount,
                statusText);
            PreviewBar.IsOpen = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version != Volatile.Read(ref _inspectVersion)) return;
            PreviewBar.Severity = InfoBarSeverity.Error;
            PreviewBar.Message = OmniErrorCatalog.Format(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CoreServiceUnavailable), ex.Message);
            PreviewBar.IsOpen = true;
        }
    }

    private string DescribeValidity(string status) => (status ?? string.Empty).ToUpperInvariant() switch
    {
        "VALID" => _services.Loc.T("静态检测有效"),
        "EXPIRING_SOON" => _services.Loc.T("7 天内即将过期"),
        "EXPIRED" => _services.Loc.T("已全部过期"),
        "MISSING_AUTH" => _services.Loc.T("缺少登录关键凭据"),
        "INVALID" => _services.Loc.T("无法解析"),
        _ => _services.Loc.T("未检测")
    };

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var url = NormalizeTargetUrl(UrlBox.Text);
            var content = ContentBox.Text ?? string.Empty;

            if (url is null)
            {
                args.Cancel = true;
                ShowError(OmniErrorCode.CookieFormatInvalid, _services.Loc.T("请填写有效的目标网站地址，例如 https://www.youtube.com"));
                return;
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                if (_editing is null)
                {
                    args.Cancel = true;
                    ShowError(OmniErrorCode.CookieNoUsableEntries, _services.Loc.T("请粘贴或导入 Cookie 内容"));
                    return;
                }
                content = string.Empty; // 编辑时留空代表保留原内容
            }

            if (System.Text.Encoding.UTF8.GetByteCount(content) > 2 * 1024 * 1024)
            {
                args.Cancel = true;
                ShowError(OmniErrorCode.CookieTooLarge, _services.Loc.T("Cookie 内容超过 2 MB 限制"));
                return;
            }

            var request = new CustomCookieUpsertRequest
            {
                Name = NameBox.Text.Trim(),
                Url = url,
                Content = content,
                Enabled = _editing?.Enabled ?? true
            };

            var resp = _editing is null
                ? await _services.ApiClient.CreateCustomCookieAsync(request)
                : await _services.ApiClient.UpdateCustomCookieAsync(_editing.Id, new CustomCookiePatchRequest
                {
                    Name = request.Name,
                    Url = request.Url,
                    Content = string.IsNullOrWhiteSpace(content) ? null : content
                });

            if (!resp.Ok || resp.Cookie is null)
            {
                args.Cancel = true;
                ShowError(
                    resp.NumericCode != 0 ? resp.NumericCode : OmniErrorCode.CookieFormatInvalid,
                    string.IsNullOrWhiteSpace(resp.Error) ? _services.Loc.T("保存自定义 Cookie 失败") : resp.Error);
                return;
            }

            SavedCookie = resp.Cookie;
            _saved = true;
            _services.MainVm.Notify("自定义 Cookie 已保存", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            ShowError(OmniErrorCatalog.ResolveCode(ex, null, OmniErrorCode.CookieFormatInvalid), ex.Message);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void ShowError(int code, string message)
    {
        ErrorBar.Message = OmniErrorCatalog.Format(code, message);
        ErrorBar.IsOpen = true;
    }

    /// <summary>把用户输入规范化为 scheme://host；非法返回 null。</summary>
    internal static string? NormalizeTargetUrl(string? input)
        => PublicLinkPolicy.TryNormalizeOrigin(input, out var origin) ? origin : null;
}
