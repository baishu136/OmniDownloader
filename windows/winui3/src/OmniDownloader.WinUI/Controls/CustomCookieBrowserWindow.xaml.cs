using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 内置 WebView2 网页登录窗口：用户登录任意站点后，提取该站点（含父域）全部 Cookie
/// 并返回 Netscape 文本给 <see cref="CustomCookieDialog"/>。窗口关闭未提取时返回 null。
/// </summary>
public sealed partial class CustomCookieBrowserWindow : Window
{
    private readonly AppServices _services;
    private readonly Uri _target;
    private readonly TaskCompletionSource<string?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _initialized;
    private bool _completed;

    public CustomCookieBrowserWindow(AppServices services, string url)
    {
        _services = services;
        _target = new Uri(url);
        InitializeComponent();
        ApplyLocalizedTitle();
        _services.Loc.LanguageChanged += OnLanguageChanged;
        HostText.Text = _target.Host;

        try
        {
            var appWindow = AppWindow;
            appWindow.Resize(new Windows.Graphics.SizeInt32(1080, 760));
        }
        catch
        {
        }

        Closed += (_, _) =>
        {
            _services.Loc.LanguageChanged -= OnLanguageChanged;
            Complete(null);
        };
        Activated += OnFirstActivated;
    }

    private void OnLanguageChanged(object? sender, string language) => ApplyLocalizedTitle();

    private void ApplyLocalizedTitle()
    {
        // 窗口没有 XAML 本地化附加属性可挂，标题统一在 code-behind 翻译并响应语言切换。
        Title = _services.Loc.T("登录并抓取 Cookie - %s", _target.Host);
    }

    /// <summary>等待用户提取 Cookie；关闭窗口或取消时结果为 null。</summary>
    public Task<string?> WaitForCookiesAsync() => _completion.Task;

    private async void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            await WebViewEnvironmentHelper.EnsureInitializedAsync(Browser, _services);
            var core = Browser.CoreWebView2;
            if (core is null) return;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess && !_completed)
                {
                    SetStatus(InfoBarSeverity.Warning, _services.Loc.T("页面加载失败，请检查网络或地址后重试"));
                }
            };
            Browser.Source = _target;
        }
        catch (Exception ex)
        {
            SetStatus(InfoBarSeverity.Error, _services.Loc.TranslateBackendText(ex.Message));
        }
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        try { Browser.Reload(); } catch { }
    }

    private async void Capture_Click(object sender, RoutedEventArgs e)
    {
        if (Browser.CoreWebView2 is null)
        {
            SetStatus(InfoBarSeverity.Warning, _services.Loc.T("网页尚未加载完成，请稍候重试"));
            return;
        }

        try
        {
            var manager = Browser.CoreWebView2.CookieManager;
            var merged = new Dictionary<(string Domain, string Path, string Name), CoreWebView2Cookie>();
            foreach (var target in new string?[] { null, _target.GetLeftPart(UriPartial.Authority) })
            {
                foreach (var cookie in await manager.GetCookiesAsync(target))
                {
                    if (!CookieExportHelper.MatchesHost(cookie.Domain, _target.Host)) continue;
                    var path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path;
                    merged[(cookie.Domain, path, cookie.Name)] = cookie;
                }
            }

            var netscape = CookieExportHelper.BuildNetscapeCookies(merged.Values);
            if (string.IsNullOrWhiteSpace(netscape))
            {
                SetStatus(InfoBarSeverity.Warning, _services.Loc.T("未抓取到该站点的 Cookie，请确认已完成登录后重试"));
                return;
            }

            Complete(netscape);
            Close();
        }
        catch (Exception ex)
        {
            SetStatus(InfoBarSeverity.Error, _services.Loc.TranslateBackendText(ex.Message));
        }
    }

    private void SetStatus(InfoBarSeverity severity, string message)
    {
        StatusBar.Title = string.Empty;
        StatusBar.Severity = severity;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    private void Complete(string? cookies)
    {
        if (_completed) return;
        _completed = true;
        _completion.TrySetResult(cookies);
    }
}
