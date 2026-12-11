using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.System;
using WinRT.Interop;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// WinUI 3 原生内置 WebView2 辅助浏览提取窗口：
/// 当连接到无 pywebview 壳子的纯服务端模式时，提供本地网页验证播放与媒体 DOM 读取能力。
/// </summary>
public sealed partial class BrowserAssistWindow : Window
{
    private readonly AppServices _services;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private string _initialUrl;
    private bool _isClosed;
    private bool? _isNarrowToolbar;
    private Microsoft.Web.WebView2.Core.CoreWebView2? _boundCore;

    public BrowserAssistWindow(AppServices services, string initialUrl)
    {
        _services = services;
        _initialUrl = NormalizeUrl(initialUrl);
        InitializeComponent();
        _dispatcher = DispatcherQueue;

        _services.RegisterSecondaryWindow(this);
        Closed += BrowserAssistWindow_Closed;
        Title = $"OmniDownloader · {_services.Loc.T("内置浏览器辅助提取")}";
        _services.Loc.LanguageChanged += OnLanguageChanged;

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath)) AppWindow.SetIcon(icoPath);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1060, 780));
        NativeShellHelper.AttachAntiFlickerGuard(WindowNative.GetWindowHandle(this));
        ApplyTheme();

        RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
        _services.MainVm.ThemeAppearanceChanged += OnThemeChanged;

        AddressBox.Text = _initialUrl;
        _ = InitWebViewAsync();
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!_isClosed && ThemeAppearanceLogic.ShouldReapplyOnActualThemeChanged(_services.LocalState.Current.Theme))
        {
            ApplyTheme();
        }
    }

    private void OnThemeChanged(object? sender, (string Theme, bool PureBlack) e)
    {
        try
        {
            if (_dispatcher.HasThreadAccess) ApplyTheme();
            else _dispatcher.TryEnqueue(ApplyTheme);
        }
        catch
        {
        }
    }

    private void ApplyTheme()
    {
        if (_isClosed || NativeShellHelper.IsApplyingThemeRefresh) return;
        var state = _services.LocalState.Current;
#if PERFORMANCE_PROBE
        var backdropStyle = state.BackdropStyle;
#else
        var backdropStyle = BackdropStyleLogic.NormalizeVisibleStyle(state.BackdropStyle);
#endif
        NativeShellHelper.ApplyThemeAndTitleBarColors(this, state.Theme, state.UsePureBlackDarkMode, state.AccentColor, backdropStyle, enableBackdrop: true);
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 760;
        if (_isNarrowToolbar == narrow) return;
        _isNarrowToolbar = narrow;
        Grid.SetRow(ToolbarActionsPanel, narrow ? 1 : 0);
        Grid.SetColumn(ToolbarActionsPanel, narrow ? 0 : 2);
        Grid.SetColumnSpan(ToolbarActionsPanel, narrow ? 3 : 1);
        ToolbarActionsPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        try
        {
            if (_dispatcher.HasThreadAccess) Title = $"OmniDownloader · {_services.Loc.T("内置浏览器辅助提取")}";
            else _dispatcher.TryEnqueue(() => { if (!_isClosed) Title = $"OmniDownloader · {_services.Loc.T("内置浏览器辅助提取")}"; });
        }
        catch { }
    }

    private void BrowserAssistWindow_Closed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        Closed -= BrowserAssistWindow_Closed;
        RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
        _services.Loc.LanguageChanged -= OnLanguageChanged;
        _services.MainVm.ThemeAppearanceChanged -= OnThemeChanged;
        AssistWebView.NavigationCompleted -= AssistWebView_NavigationCompleted;
        if (_boundCore is { } core)
        {
            try { core.DownloadStarting -= Core_DownloadStarting; } catch { }
            try { core.NewWindowRequested -= Core_NewWindowRequested; } catch { }
            _boundCore = null;
        }
        try { AssistWebView.Close(); } catch { }
    }

    public void ActivateAndNavigateIfNeeded(string? url)
    {
        if (_isClosed) return;
        try { Activate(); } catch { }
        var current = AssistWebView.Source?.ToString() ?? _initialUrl;
        if (!BrowserAssistPolicy.ShouldNavigateOnReuse(current, url)) return;
        var normalized = BrowserAssistPolicy.NormalizeUrl(url);
        _initialUrl = normalized;
        AddressBox.Text = normalized;
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            if (_boundCore is not null) AssistWebView.Source = uri;
        }
    }

    private void Core_NewWindowRequested(Microsoft.Web.WebView2.Core.CoreWebView2 coreSender, Microsoft.Web.WebView2.Core.CoreWebView2NewWindowRequestedEventArgs args)
    {
        if (_isClosed) return;
        args.Handled = true;
        var target = args.Uri;
        if (!string.IsNullOrWhiteSpace(target) &&
            Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            try { coreSender.Navigate(uri.ToString()); } catch { }
            return;
        }

        _dispatcher.TryEnqueue(() =>
        {
            if (_isClosed) return;
            AssistStatusBar.Severity = InfoBarSeverity.Warning;
            AssistStatusBar.Message = _services.Loc.T("已拦截不受支持的弹窗跳转，请在当前页面完成操作。");
        });
    }

    private void Core_DownloadStarting(Microsoft.Web.WebView2.Core.CoreWebView2 coreSender, Microsoft.Web.WebView2.Core.CoreWebView2DownloadStartingEventArgs dlArgs)
    {
        if (_isClosed) return;
        // 客户端内置浏览器严禁落入 Edge 浏览器默认下载记录，全部拦截转由本地任务引擎直存
        dlArgs.Cancel = true;
        dlArgs.Handled = true;
        var dlUri = dlArgs.DownloadOperation?.Uri;
        var check = BrowserAssistPolicy.ValidateCandidate(new BrowserAssistCandidate { Url = dlUri ?? string.Empty });
        if (check.IsEligible && !string.IsNullOrWhiteSpace(dlUri))
        {
            var candidate = new BrowserAssistCandidate
            {
                Url = dlUri,
                Title = Path.GetFileNameWithoutExtension(dlArgs.ResultFilePath ?? string.Empty),
                SourcePage = coreSender.Source ?? AssistWebView.Source?.ToString() ?? string.Empty
            };
            _dispatcher.TryEnqueue(() =>
            {
                if (!_isClosed)
                {
                    _ = _services.MainVm.HomeVm.ConfirmAndDownloadAssistVideoAsync(candidate);
                }
            });
        }
        else
        {
            _dispatcher.TryEnqueue(() =>
            {
                if (_isClosed) return;
                AssistStatusBar.Severity = InfoBarSeverity.Warning;
                AssistStatusBar.Message = _services.Loc.T(string.IsNullOrEmpty(check.MessageKey) ? "该下载链接不是受支持的 HTTP/HTTPS 直链" : check.MessageKey);
            });
        }
    }

    private void AssistWebView_NavigationCompleted(WebView2 sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!_isClosed)
        {
            AddressBox.Text = AssistWebView.Source?.ToString() ?? _initialUrl;
        }
    }

    private static string NormalizeUrl(string raw) => BrowserAssistPolicy.NormalizeUrl(raw);

    private async Task InitWebViewAsync()
    {
        try
        {
            await WebViewEnvironmentHelper.EnsureInitializedAsync(AssistWebView, _services);
            if (_isClosed || AssistWebView.CoreWebView2 is null) return;
            _boundCore = AssistWebView.CoreWebView2;
            _boundCore.DownloadStarting += Core_DownloadStarting;
            _boundCore.NewWindowRequested += Core_NewWindowRequested;
            AssistWebView.NavigationCompleted += AssistWebView_NavigationCompleted;
            AssistWebView.Source = new Uri(_initialUrl);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                AssistStatusBar.Severity = InfoBarSeverity.Error;
                AssistStatusBar.Message = _services.Loc.T("初始化 WebView2 运行时失败，请确认本机已安装 Microsoft Edge WebView2：%s", _services.Loc.TranslateBackendText(ex.Message));
            }
        }
    }

    private void NavigateAddress()
    {
        var url = NormalizeUrl(AddressBox.Text);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            AssistWebView.Source = uri;
        }
    }

    private void AddressBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            NavigateAddress();
            e.Handled = true;
        }
    }

    private void GoBtn_Click(object sender, RoutedEventArgs e) => NavigateAddress();

    private void ReloadBtn_Click(object sender, RoutedEventArgs e) => AssistWebView.Reload();

    private async void CaptureVideoBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            const string js = """
                (() => {
                  const videos = Array.from(document.querySelectorAll('video')).map(v => {
                    const sourceEl = v.querySelector('source');
                    const src = v.currentSrc || v.src || (sourceEl && sourceEl.src) || '';
                    return {
                      url: src,
                      played: !!(v.played && v.played.length > 0),
                      width: v.videoWidth || 0,
                      height: v.videoHeight || 0,
                      duration: Number.isFinite(v.duration) ? v.duration : 0,
                      title: document.title || ''
                    };
                  });
                  const playable = videos.filter(x => x.played && /^https?:/i.test(x.url));
                  const unplayedHttp = videos.filter(x => !x.played && /^https?:/i.test(x.url)).length;
                  const blobCount = videos.filter(x => /^(blob|mediastream|data):/i.test(x.url)).length;
                  return JSON.stringify({ playable, unplayedHttp, blobCount });
                })()
                """;

            var rawJson = await AssistWebView.ExecuteScriptAsync(js);
            var innerJson = JsonSerializer.Deserialize<string>(rawJson) ?? "{}";
            using var probeDoc = JsonDocument.Parse(innerJson);
            var probeRoot = probeDoc.RootElement;
            var items = probeRoot.TryGetProperty("playable", out var playableProp)
                ? JsonSerializer.Deserialize<List<BrowserAssistCandidate>>(playableProp.GetRawText()) ?? new()
                : new();

            if (items.Count == 0)
            {
                var blobCount = probeRoot.TryGetProperty("blobCount", out var bc) ? bc.GetInt32() : 0;
                var unplayedHttp = probeRoot.TryGetProperty("unplayedHttp", out var uc) ? uc.GetInt32() : 0;
                AssistStatusBar.Severity = InfoBarSeverity.Warning;
                AssistStatusBar.Message = blobCount > 0 && unplayedHttp == 0
                    ? _services.Loc.T("检测到加密/blob 流媒体源，无法直接交接 HTTP 直链下载")
                    : unplayedHttp > 0
                        ? _services.Loc.T("检测到视频元素但尚未播放，请先点击播放视频数秒后再试。")
                        : _services.Loc.T("尚未发现可保存的已播放 HTTP/HTTPS 视频源；blob/MSE 流或未开始播放的视频不适用。");
                return;
            }

            var candidate = items[0];
            candidate.SourcePage = AssistWebView.Source?.ToString() ?? string.Empty;
            var validation = BrowserAssistPolicy.ValidateCandidate(candidate);
            if (!validation.IsEligible)
            {
                AssistStatusBar.Severity = InfoBarSeverity.Warning;
                AssistStatusBar.Message = _services.Loc.T(validation.MessageKey);
                return;
            }

            var enqueued = await _services.MainVm.HomeVm.ConfirmAndDownloadAssistVideoAsync(candidate);
            if (!_isClosed)
            {
                AssistStatusBar.Severity = enqueued ? InfoBarSeverity.Success : InfoBarSeverity.Informational;
                AssistStatusBar.Message = enqueued
                    ? _services.Loc.T("已确认交接并加入下载队列。")
                    : _services.Loc.T("已在主窗口显示确认弹窗或已取消提交。");
            }
        }
        catch (Exception ex)
        {
            AssistStatusBar.Severity = InfoBarSeverity.Error;
            AssistStatusBar.Message = _services.Loc.T("读取已播放媒体失败: %s", _services.Loc.TranslateBackendText(ex.Message));
        }
    }

    private async void CaptureImagesBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            const string js = """
                (() => {
                  const all = Array.from(document.querySelectorAll('img')).map((img, i) => ({
                    id: 'web_' + i,
                    url: img.currentSrc || img.src || '',
                    width: img.naturalWidth || 0,
                    height: img.naturalHeight || 0
                  }));
                  const valid = all
                    .filter(x => /^https?:/i.test(x.url) && x.width >= 320 && x.height >= 320)
                    .filter((x, idx, arr) => arr.findIndex(y => y.url === x.url) === idx)
                    .slice(0, 60);
                  const blockedNonHttp = all.filter(x => /^(blob|data):/i.test(x.url) && x.width >= 320 && x.height >= 320).length;
                  return JSON.stringify({
                    title: document.title || '网页图文捕获',
                    url: location.href,
                    images: valid,
                    blockedNonHttp
                  });
                })()
                """;

            var rawJson = await AssistWebView.ExecuteScriptAsync(js);
            var innerJson = JsonSerializer.Deserialize<string>(rawJson) ?? "{}";
            using var doc = JsonDocument.Parse(innerJson);
            var root = doc.RootElement;
            var imgs = root.GetProperty("images");

            if (imgs.GetArrayLength() == 0)
            {
                var blocked = root.TryGetProperty("blockedNonHttp", out var bProp) ? bProp.GetInt32() : 0;
                AssistStatusBar.Severity = InfoBarSeverity.Warning;
                AssistStatusBar.Message = blocked > 0
                    ? _services.Loc.T("当前大图均为 blob/data 内嵌资源而非公开 HTTPS 链接，无法直接交接下载。")
                    : _services.Loc.T("当前页面未检测到尺寸不小于 320×320 的公开 HTTPS 图片。");
                return;
            }

            var post = new ImagePost
            {
                Platform = _services.Loc.T("网页捕获"),
                Title = root.GetProperty("title").GetString() ?? _services.Loc.T("网页图文"),
                Url = root.GetProperty("url").GetString() ?? string.Empty,
                Route = "winui_webview2"
            };
            foreach (var el in imgs.EnumerateArray())
            {
                var u = el.GetProperty("url").GetString() ?? string.Empty;
                post.Resources.Add(new ImageResource
                {
                    Id = el.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N"),
                    Url = u,
                    PreviewUrl = u,
                    Width = el.GetProperty("width").GetInt32(),
                    Height = el.GetProperty("height").GetInt32(),
                    Kind = "IMAGE",
                    Original = true
                });
            }

            _services.MainVm.RunOnUi(() =>
            {
                _services.ShowMainWindow();
                _services.MainVm.HomeVm.LoadImagePost(post);
                _services.MainVm.Notify("已从网页提取 %d 张图片", InfoBarSeverity.Success, post.Resources.Count);
            });
            Close();
        }
        catch (Exception ex)
        {
            AssistStatusBar.Severity = InfoBarSeverity.Error;
            AssistStatusBar.Message = _services.Loc.T("提取页面图文失败: %s", _services.Loc.TranslateBackendText(ex.Message));
        }
    }
}
