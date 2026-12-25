using System.Globalization;
using System.Text;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using OmniDownloader.WinUI.Core.Services;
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
    private readonly Border _loadingCurtain;
    private readonly ProgressRing _loadingRing;
    private readonly Border _topBreathLine;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherQueueTimer _timer;
    private bool _disposed, _capturing, _initialNavigationSettled;
    private int _loadingStateGen;
    private string? _generation;
    private string? _lastPollErrorSignature;

    public WorkspaceLoginPanel(string platform)
    {
        _platform = platform;
        var layout = new Grid { Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"] };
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
        layout.Children.Add(toolbar);

        var webHost = new Grid();
        webHost.Children.Add(_web);

        _loadingRing = new ProgressRing { IsActive = true, Width = 28, Height = 28, HorizontalAlignment = HorizontalAlignment.Center };
        var curtainStack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        curtainStack.Children.Add(_loadingRing);
        curtainStack.Children.Add(new TextBlock
        {
            Text = _status.Text,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Center
        });
        _loadingCurtain = new Border
        {
            Background = (Brush)Application.Current.Resources["OmniWorkspaceSurfaceBrush"],
            Child = curtainStack
        };
        webHost.Children.Add(_loadingCurtain);

        _topBreathLine = new Border
        {
            Height = 2,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            Opacity = 0.65,
            IsHitTestVisible = false
        };
        webHost.Children.Add(_topBreathLine);

        Grid.SetRow(webHost, 1);
        layout.Children.Add(webHost);
        Content = layout;
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += TimerTick;
        Loaded += Initialize;
        Unloaded += OnUnloaded;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Dispose();

    private void SetLoadingVisuals(bool curtainActive, bool hairlineActive)
    {
        if (_disposed) return;
        var gen = ++_loadingStateGen;
        var curtainVisual = ElementCompositionPreview.GetElementVisual(_loadingCurtain);
        var lineVisual = ElementCompositionPreview.GetElementVisual(_topBreathLine);

        if (!Motion.Enabled)
        {
            curtainVisual.StopAnimation("Opacity");
            lineVisual.StopAnimation("Opacity");
            _loadingRing.IsActive = curtainActive;
            _loadingCurtain.Visibility = curtainActive ? Visibility.Visible : Visibility.Collapsed;
            _topBreathLine.Visibility = hairlineActive ? Visibility.Visible : Visibility.Collapsed;
            lineVisual.Opacity = hairlineActive ? 0.55f : 1f;
            return;
        }

        if (hairlineActive)
        {
            _topBreathLine.Visibility = Visibility.Visible;
            lineVisual.StopAnimation("Opacity");
            using var breathEase = Motion.CreateBezierEase(lineVisual.Compositor, new MotionBezier(0.42f, 0f, 0.58f, 1.0f));
            using var breath = lineVisual.Compositor.CreateScalarKeyFrameAnimation();
            breath.InsertKeyFrame(0f, 0.18f);
            breath.InsertKeyFrame(0.5f, 0.78f, breathEase);
            breath.InsertKeyFrame(1f, 0.18f, breathEase);
            breath.Duration = TimeSpan.FromMilliseconds(1300);
            breath.IterationBehavior = AnimationIterationBehavior.Forever;
            lineVisual.StartAnimation("Opacity", breath);
        }
        else if (_topBreathLine.Visibility == Visibility.Visible)
        {
            var batch = lineVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (_disposed || gen != _loadingStateGen) return;
                _topBreathLine.Visibility = Visibility.Collapsed;
                lineVisual.StopAnimation("Opacity");
                lineVisual.Opacity = 1f;
            };
            CompositionVectorHelper.AnimateScalar(lineVisual, "Opacity", 0f, Motion.ScaledDuration(160), MotionProfile.FadeOutCurve);
            batch.End();
        }

        if (!curtainActive && _loadingCurtain.Visibility == Visibility.Visible)
        {
            var batch = curtainVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (_disposed || gen != _loadingStateGen) return;
                _loadingRing.IsActive = false;
                _loadingCurtain.Visibility = Visibility.Collapsed;
                curtainVisual.Opacity = 1f;
            };
            CompositionVectorHelper.AnimateScalar(curtainVisual, "Opacity", 0f, Motion.ScaledDuration(180), MotionProfile.FadeOutCurve);
            batch.End();
        }
    }

    private async void Initialize(object sender, RoutedEventArgs args)
    {
        SetLoadingVisuals(curtainActive: true, hairlineActive: true);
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
            _web.CoreWebView2.NavigationStarting += NavigationStarting;
            _web.CoreWebView2.NavigationCompleted += NavigationCompleted;
            _web.Source = new Uri(Platforms[_platform].Url);
            _timer.Start();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                SetLoadingVisuals(curtainActive: false, hairlineActive: false);
                _status.Text = AppServices.Current.Loc.TranslateBackendText(ex.Message);
                PanelTransitionHelper.PlayHorizontalShake(_status, 220);
            }
            AppServices.WriteCrashLog("WorkspaceLogin.Initialize", ex);
        }
    }

    private void NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        => SetLoadingVisuals(curtainActive: !_initialNavigationSettled, hairlineActive: true);

    private void NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _initialNavigationSettled = true;
        SetLoadingVisuals(curtainActive: false, hairlineActive: false);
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
            static bool HasValidExpiry(CoreWebView2Cookie c, long nowSec) =>
                c.IsSession || (!double.IsNaN(c.Expires) && !double.IsInfinity(c.Expires) && c.Expires > nowSec);
            var valid = cookies.Where(c =>
                !string.IsNullOrWhiteSpace(c.Domain) &&
                !string.IsNullOrWhiteSpace(c.Name) &&
                !string.IsNullOrWhiteSpace(c.Value) &&
                HasValidExpiry(c, now) &&
                policy.Domains.Any(d =>
                    c.Domain.TrimStart('.').Equals(d, StringComparison.OrdinalIgnoreCase) ||
                    c.Domain.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))).ToList();
            bool Has(string name) => valid.Any(c => c.Name == name);
            var authenticated = _platform == "哔哩哔哩"
                ? Has("SESSDATA") && (manual || policy.Auth.All(Has))
                : policy.Auth.Any(Has);
            if (!authenticated)
            {
                if (manual)
                {
                    _status.Text = AppServices.Current.Loc.T("请先在网页完成登录");
                    PanelTransitionHelper.PlayHorizontalShake(_status, 220);
                }
                return;
            }
            var text = new StringBuilder("# Netscape HTTP Cookie File\n");
            foreach (var c in valid)
            {
                var path = string.IsNullOrEmpty(c.Path) ? "/" : (c.Path.StartsWith('/') ? c.Path : "/" + c.Path);
                if ((c.Domain + path + c.Name + c.Value).IndexOfAny(['\t', '\r', '\n', '\0']) >= 0) continue;
                var expiresText = "0";
                if (!c.IsSession)
                {
                    var clamped = Math.Clamp((long)Math.Floor(c.Expires), now + 1, 253402300799L);
                    expiresText = clamped.ToString(CultureInfo.InvariantCulture);
                }
                text.Append(c.IsHttpOnly ? "#HttpOnly_" : "").Append(c.Domain).Append('\t')
                    .Append(c.Domain.StartsWith('.') ? "TRUE" : "FALSE").Append('\t').Append(path).Append('\t')
                    .Append(c.IsSecure ? "TRUE" : "FALSE").Append('\t')
                    .Append(expiresText)
                    .Append('\t').Append(c.Name).Append('\t').Append(c.Value).Append('\n');
            }
            var imported = await AppServices.Current.ApiClient.ImportSessionAsync(_platform, text.ToString(), expectedGeneration: _generation);
            if (_disposed) return;
            // 会话已成功落盘：立即停止轮询并推进 generation，防止后续刷新异常导致重复提交旧 generation 触发 SOURCE_EXPIRED。
            _generation = imported.Generation;
            _lastPollErrorSignature = null;
            _timer.Stop();
            try
            {
                await AppServices.Current.MainVm.SettingsVm.LoadSelectedSessionPolicyAsync();
                if (_platform == "哔哩哔哩")
                {
                    await AppServices.Current.MainVm.SettingsVm.LoadInitialAsync();
                    await AppServices.Current.MainVm.SettingsVm.LoadBilibiliAccountAsync();
                }
            }
            catch (Exception refreshEx)
            {
                AppServices.WriteCrashLog("WorkspaceLogin.Refresh", refreshEx);
            }
            if (!_disposed)
            {
                AppServices.Current.MainVm.Notify("已保存 %d 项 Cookie 并关闭登录窗口；请重新解析验证账号。", InfoBarSeverity.Success, imported.CookieCount);
                AppServices.Current.CloseWorkspace();
            }
        }
        catch (Exception ex)
        {
            var isSourceExpired = ex.Message.Contains("SOURCE_EXPIRED", StringComparison.OrdinalIgnoreCase);
            if (isSourceExpired)
            {
                _timer.Stop();
            }
            if (!_disposed && (manual || isSourceExpired))
            {
                _status.Text = AppServices.Current.Loc.TranslateBackendText(ex.Message);
                PanelTransitionHelper.PlayHorizontalShake(_status, 220);
            }
            var sig = $"{ex.GetType().FullName}:{ex.Message}";
            if (manual || !string.Equals(_lastPollErrorSignature, sig, StringComparison.Ordinal))
            {
                _lastPollErrorSignature = sig;
                AppServices.WriteCrashLog("WorkspaceLogin.Capture", ex);
            }
        }
        finally { _capturing = false; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadingStateGen++;
        _timer.Stop(); _timer.Tick -= TimerTick; Loaded -= Initialize; Unloaded -= OnUnloaded;
        if (_web.CoreWebView2 is { } core)
        {
            core.NewWindowRequested -= NewWindowRequested;
            core.DownloadStarting -= DownloadStarting;
            core.NavigationStarting -= NavigationStarting;
            core.NavigationCompleted -= NavigationCompleted;
        }
        _web.Close();
        Content = null;
    }
}
