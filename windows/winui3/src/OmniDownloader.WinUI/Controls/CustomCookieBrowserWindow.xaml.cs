using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// Seal WebViewPage 风格的内置 Cookie 生成窗口：用户在内置网页中登录目标站点，
/// 顶部栏实时统计捕获到的相关域名 Cookie 数量，一键提取为 Netscape 格式并回填给弹窗。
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
        InitializeComponent();
        _services = services;
        _target = new Uri(url);

        ApplyLocalizedTitle();
        UrlDisplayText.Text = _target.ToString();
        CookieCountText.Text = _services.Loc.T("等待网页加载...");

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new Windows.Graphics.SizeInt32(1020, 720));

        _services.Loc.LanguageChanged += OnLanguageChanged;
        Activated += OnFirstActivated;
        Closed += (_, _) =>
        {
            _services.Loc.LanguageChanged -= OnLanguageChanged;
            try
            {
                if (Browser.CoreWebView2 is { } core)
                {
                    core.NavigationStarting -= Core_NavigationStarting;
                    core.NavigationCompleted -= Core_NavigationCompleted;
                }
            }
            catch { }
            Complete(null);
        };

        Helpers.Localized.RegisterRoot(RootLayout);
        var state = _services.LocalState.Current;
        Helpers.NativeShellHelper.ApplyThemeAndTitleBarColors(
            this,
            state.Theme,
            state.UsePureBlackDarkMode,
            state.AccentColor,
            state.BackdropStyle,
            enableBackdrop: true);
    }

    public Task<string?> WaitForCookiesAsync() => _completion.Task;

    private void OnLanguageChanged(object? sender, string language) =>
        DispatcherQueue?.TryEnqueue(ApplyLocalizedTitle);

    private void ApplyLocalizedTitle()
    {
        Title = _services.Loc.T("登录并抓取 Cookie - %s", _target.Host);
    }

    private async void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnFirstActivated;
        if (_initialized) return;
        _initialized = true;

        try
        {
            LoadProgress.Visibility = Visibility.Visible;
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OmniDownloader",
                "WebViewCustomCookie");
            Directory.CreateDirectory(folder);
            var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, folder, null);
            await Browser.EnsureCoreWebView2Async(env);
            if (Browser.CoreWebView2 is { } core)
            {
                core.NavigationStarting += Core_NavigationStarting;
                core.NavigationCompleted += Core_NavigationCompleted;
            }
            Browser.Source = _target;
        }
        catch (Exception ex)
        {
            FadeOutLoadProgress();
            StatusBanner.Title = _services.Loc.T("内置网页初始化失败");
            StatusBanner.Message = ex.Message;
            StatusBanner.IsOpen = true;
        }
    }

    private int _loadProgressGen;

    private void ShowLoadProgress()
    {
        _loadProgressGen++;
        LoadProgress.Visibility = Visibility.Visible;
        try
        {
            var v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(LoadProgress);
            v.StopAnimation("Opacity");
            v.Opacity = 1f;
        }
        catch { }
    }

    private void FadeOutLoadProgress()
    {
        var gen = ++_loadProgressGen;
        if (!Motion.Enabled || Motion.QualityLevel == Core.Services.MotionQualityLevel.Off || !LoadProgress.IsLoaded)
        {
            LoadProgress.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(LoadProgress);
            var batch = v.Compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (gen == _loadProgressGen)
                {
                    LoadProgress.Visibility = Visibility.Collapsed;
                    v.Opacity = 1f;
                }
            };
            CompositionVectorHelper.AnimateScalar(
                v,
                "Opacity",
                0f,
                Motion.ScaledDuration(Core.Services.MotionProfile.WebLoadProgressFadeDuration),
                Core.Services.MotionProfile.FadeOutCurve);
            batch.End();
        }
        catch
        {
            LoadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void Core_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            ShowLoadProgress();
            UrlDisplayText.Text = args.Uri;
            BackBtn.IsEnabled = sender.CanGoBack;
        });
    }

    private void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        DispatcherQueue?.TryEnqueue(async () =>
        {
            FadeOutLoadProgress();
            UrlDisplayText.Text = sender.Source;
            BackBtn.IsEnabled = sender.CanGoBack;
            await RefreshLiveCookieCountAsync();
        });
    }

    private async Task RefreshLiveCookieCountAsync()
    {
        try
        {
            if (Browser.CoreWebView2 is null) return;
            var matched = await CollectMatchedCookiesAsync();
            CookieCountText.Text = matched.Count > 0
                ? _services.Loc.T("已识别 %d 项相关 Cookie", matched.Count)
                : _services.Loc.T("暂未识别站点 Cookie");
        }
        catch
        {
        }
    }

    private async Task<List<CoreWebView2Cookie>> CollectMatchedCookiesAsync()
    {
        var manager = Browser.CoreWebView2.CookieManager;
        var all = await manager.GetCookiesAsync(null);
        var currentHost = Browser.Source?.Host;
        var dedup = new Dictionary<string, CoreWebView2Cookie>(StringComparer.OrdinalIgnoreCase);

        foreach (var cookie in all)
        {
            var matchTarget = CookieExportHelper.MatchesHost(cookie.Domain, _target.Host);
            var matchCurrent = !string.IsNullOrWhiteSpace(currentHost) &&
                               CookieExportHelper.MatchesHost(cookie.Domain, currentHost);
            if (!matchTarget && !matchCurrent) continue;
            var key = $"{cookie.Domain}|{cookie.Path}|{cookie.Name}";
            dedup[key] = cookie;
        }

        return dedup.Values.ToList();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Browser.CoreWebView2 is { CanGoBack: true } core)
            {
                core.GoBack();
            }
        }
        catch { }
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        try { Browser.Reload(); } catch { }
    }

    private async void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (Browser.CoreWebView2 is null)
        {
            StatusBanner.Message = _services.Loc.T("网页尚未加载完成，请稍候重试");
            StatusBanner.IsOpen = true;
            return;
        }

        ExtractBtn.IsEnabled = false;
        try
        {
            var matched = await CollectMatchedCookiesAsync();
            var netscape = CookieExportHelper.BuildNetscapeCookies(matched);
            if (string.IsNullOrWhiteSpace(netscape))
            {
                StatusBanner.Message = _services.Loc.T("未抓取到该站点的 Cookie，请确认已完成登录后重试");
                StatusBanner.IsOpen = true;
                return;
            }

            Complete(netscape);
            Close();
        }
        catch (Exception ex)
        {
            StatusBanner.Message = ex.Message;
            StatusBanner.IsOpen = true;
        }
        finally
        {
            ExtractBtn.IsEnabled = true;
        }
    }

    private void Complete(string? result)
    {
        if (_completed) return;
        _completed = true;
        _completion.TrySetResult(result);
    }
}
