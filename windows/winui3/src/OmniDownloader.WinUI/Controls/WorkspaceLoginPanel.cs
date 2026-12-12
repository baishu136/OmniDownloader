using System.Globalization;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;

namespace OmniDownloader.WinUI.Controls;

/// <summary>Owns an isolated, short-lived login WebView; never reparents an Edge HWND.</summary>
public sealed class WorkspaceLoginPanel : UserControl, IDisposable
{
    private static readonly Dictionary<string, (string Url, string[] Domains, string[] Auth)> Platforms = new()
    {
        ["哔哩哔哩"] = ("https://passport.bilibili.com/login", ["bilibili.com"], ["SESSDATA", "DedeUserID", "bili_jct"]),
        ["微博"] = ("https://weibo.com/", ["weibo.com", "weibo.cn"], ["SUB"]),
        ["Pixiv"] = ("https://www.pixiv.net/", ["pixiv.net"], ["PHPSESSID"]),
        ["小黑盒"] = ("https://www.xiaoheihe.cn/", ["xiaoheihe.cn", "heybox.cn"], ["user_pkey", "pkey"]),
        ["Reddit"] = ("https://www.reddit.com/login/", ["reddit.com", "redd.it"], ["reddit_session"])
    };
    public static bool Supports(string platform) => Platforms.ContainsKey(platform);
    private readonly string _platform;
    private readonly WebView2 _web = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherQueueTimer _timer;
    private bool _disposed, _capturing;
    private string? _generation;

    public WorkspaceLoginPanel(string platform)
    {
        _platform = platform;
        var layout = new Grid { Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var toolbar = new Grid { Padding = new Thickness(12), ColumnSpacing = 12 };
        toolbar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _status.Text = AppServices.Current.Loc.T("浏览器登录") + " · " + platform;
        toolbar.Children.Add(_status);
        var capture = new Button { Content = new SemanticSaveIcon() };
        ToolTipService.SetToolTip(capture, AppServices.Current.Loc.T("保存会话并关闭"));
        Motion.SetPressFeedback(capture, true);
        capture.Click += async (_, _) => await CaptureAsync(true);
        Grid.SetColumn(capture, 1); toolbar.Children.Add(capture);
        var close = new Button { Content = new SemanticInlineInputActionIcon { HasInput = true } };
        ToolTipService.SetToolTip(close, AppServices.Current.Loc.T("关闭"));
        Motion.SetPressFeedback(close, true);
        close.Click += (_, _) => AppServices.Current.CloseWorkspace();
        Grid.SetColumn(close, 2); toolbar.Children.Add(close);
        layout.Children.Add(toolbar); Grid.SetRow(_web, 1); layout.Children.Add(_web);
        Content = layout;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += TimerTick;
        Loaded += Initialize;
        Unloaded += (_, _) => Dispose();
    }

    private async void Initialize(object sender, RoutedEventArgs args)
    {
        try
        {
            var session = (await AppServices.Current.ApiClient.GetSessionsAsync()).First(s => s.Platform == _platform);
            if (_disposed) return;
            if (!session.Enabled) throw new InvalidOperationException("Cookie 已禁用，请先启用");
            _generation = session.Generation;
            var state = Environment.GetEnvironmentVariable("OMNI_STATE_DIR") ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmniDownloader");
            var folder = Path.Combine(state, "WebView2", "Login", Platforms[_platform].Domains[0].Replace('.', '_'));
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, folder, null);
            if (_disposed) return;
            await _web.EnsureCoreWebView2Async(environment);
            if (_disposed) { _web.Close(); return; }
            _web.CoreWebView2.NewWindowRequested += NewWindowRequested;
            _web.CoreWebView2.DownloadStarting += DownloadStarting;
            _web.Source = new Uri(Platforms[_platform].Url);
            _timer.Start();
        }
        catch (Exception ex) { if (!_disposed) _status.Text = AppServices.Current.Loc.TranslateBackendText(ex.Message); AppServices.WriteCrashLog("WorkspaceLogin.Initialize", ex); }
    }
    private void NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (!_disposed && Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && uri.Scheme == "https") sender.Navigate(args.Uri);
    }
    private static void DownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args) { args.Cancel = true; args.Handled = true; }
    private async void TimerTick(DispatcherQueueTimer sender, object args)
    {
        try { await CaptureAsync(false); }
        catch (Exception ex) { AppServices.WriteCrashLog("WorkspaceLogin.Poll", ex); }
    }
    private async Task CaptureAsync(bool manual)
    {
        if (_disposed || _capturing || _web.CoreWebView2 is null) return;
        _capturing = true;
        try
        {
            var policy = Platforms[_platform];
            var cookies = await _web.CoreWebView2.CookieManager.GetCookiesAsync(null);
            if (_disposed) return;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var valid = cookies.Where(c => !string.IsNullOrWhiteSpace(c.Value) &&
                (c.IsSession || c.Expires > now) && policy.Domains.Any(d =>
                    c.Domain.TrimStart('.').Equals(d, StringComparison.OrdinalIgnoreCase) ||
                    c.Domain.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))).ToList();
            bool Has(string name) => valid.Any(c => c.Name == name);
            var authenticated = _platform == "哔哩哔哩"
                ? Has("SESSDATA") && (manual || policy.Auth.All(Has))
                : policy.Auth.Any(Has);
            if (!authenticated) { if (manual) _status.Text = AppServices.Current.Loc.T("请先在网页完成登录"); return; }
            var text = new StringBuilder("# Netscape HTTP Cookie File\n");
            foreach (var c in valid)
            {
                var path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path;
                if ((c.Domain + path + c.Name + c.Value).IndexOfAny(['\t', '\r', '\n', '\0']) >= 0) continue;
                text.Append(c.IsHttpOnly ? "#HttpOnly_" : "").Append(c.Domain).Append('\t')
                    .Append(c.Domain.StartsWith('.') ? "TRUE" : "FALSE").Append('\t').Append(path).Append('\t')
                    .Append(c.IsSecure ? "TRUE" : "FALSE").Append('\t')
                    .Append(c.IsSession ? "0" : ((long)c.Expires).ToString(CultureInfo.InvariantCulture))
                    .Append('\t').Append(c.Name).Append('\t').Append(c.Value).Append('\n');
            }
            await AppServices.Current.ApiClient.ImportSessionAsync(_platform, text.ToString(), expectedGeneration: _generation);
            if (_disposed) return;
            await AppServices.Current.MainVm.SettingsVm.LoadAllAsync();
            if (!_disposed) AppServices.Current.CloseWorkspace();
        }
        catch (Exception ex) { if (!_disposed && manual) _status.Text = AppServices.Current.Loc.TranslateBackendText(ex.Message); AppServices.WriteCrashLog("WorkspaceLogin.Capture", ex); }
        finally { _capturing = false; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop(); _timer.Tick -= TimerTick; Loaded -= Initialize;
        if (_web.CoreWebView2 is { } core) { core.NewWindowRequested -= NewWindowRequested; core.DownloadStarting -= DownloadStarting; }
        _web.Close();
        Content = null;
    }
}
