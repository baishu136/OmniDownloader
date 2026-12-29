using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using QRCoder;
using Windows.Storage.Streams;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 哔哩哔哩原生扫码登录弹窗（借鉴 Ghost-Downloader-3 Passport 扫码流程）：
/// 申请官方二维码并在客户端侧高清绘制，轮询扫码确认后写入 DPAPI 加密会话。
/// </summary>
public sealed partial class BilibiliQrLoginDialog : ContentDialog
{
    private readonly AppServices _services;
    private readonly DispatcherQueue _dispatcher;
    private DispatcherQueueTimer? _pollTimer;
    private CancellationTokenSource? _requestCts;
    private string _qrcodeKey = string.Empty;
    private string _loginUrl = string.Empty;
    private bool _closed;
    private bool _pollInFlight;
    private bool _completed;

    public BilibiliAccountInfo? LoggedInAccount { get; private set; }
    public bool OpenWebViewFallback { get; private set; }

    public BilibiliQrLoginDialog(AppServices services)
    {
        _services = services;
        _dispatcher = DispatcherQueue;
        InitializeComponent();
        Loaded += Dialog_Loaded;
    }

    private async void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Dialog_Loaded;
        Localized.RefreshTree(this);
        await LoadNewQrCodeAsync();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        Loaded -= Dialog_Loaded;
        StopPolling();
        try { _requestCts?.Cancel(); } catch { }
        try { _requestCts?.Dispose(); } catch { }
        _requestCts = null;
    }

    private void StopPolling()
    {
        if (_pollTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= PollTimer_Tick;
            _pollTimer = null;
        }
    }

    private void StartPolling()
    {
        StopPolling();
        if (_closed || _completed || string.IsNullOrWhiteSpace(_qrcodeKey)) return;

        var timer = _dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(1500);
        timer.Tick += PollTimer_Tick;
        _pollTimer = timer;
        timer.Start();
    }

    private async void PollTimer_Tick(DispatcherQueueTimer sender, object args)
        => await PollOnceAsync();

    private CancellationToken ResetRequestToken()
    {
        try { _requestCts?.Cancel(); } catch { }
        try { _requestCts?.Dispose(); } catch { }
        _requestCts = new CancellationTokenSource();
        return _requestCts.Token;
    }

    private void SetOverlay(bool visible, string title = "", bool showProgress = false, bool showRefresh = false)
    {
        if (_closed) return;
        var canAnim = IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        if (canAnim) Motion.SetVisible(StateOverlay, visible, Motion.ScaledDuration(MotionProfile.Transient));
        else StateOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        OverlayTitleText.Text = title;
        var wantRing = visible && showProgress;
        var wantRefresh = visible && showRefresh;
        OverlayRing.IsActive = wantRing;
        if (canAnim)
        {
            var dur = Motion.ScaledDuration(MotionProfile.QrOverlaySwapDuration);
            Motion.SetVisible(OverlayRing, wantRing, dur, 0);
            Motion.SetVisible(OverlayRefreshBtn, wantRefresh, dur, 0);
        }
        else
        {
            OverlayRing.Visibility = wantRing ? Visibility.Visible : Visibility.Collapsed;
            OverlayRefreshBtn.Visibility = wantRefresh ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SetStatus(InfoBarSeverity severity, string message)
    {
        if (_closed) return;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Message = message;
    }

    private async Task LoadNewQrCodeAsync()
    {
        if (_closed || _completed) return;
        StopPolling();
        _qrcodeKey = string.Empty;
        _loginUrl = string.Empty;
        OpenBrowserBtn.IsEnabled = false;
        RefreshBtn.IsEnabled = false;

        SetOverlay(true, _services.Loc.T("正在获取二维码..."), showProgress: true, showRefresh: false);
        SetStatus(InfoBarSeverity.Informational, _services.Loc.T("正在向哔哩哔哩申请登录二维码..."));

        var ct = ResetRequestToken();
        try
        {
            var res = await _services.ApiClient.GenerateBilibiliQrCodeAsync(ct);
            if (_closed || ct.IsCancellationRequested) return;

            _qrcodeKey = res.QrcodeKey;
            _loginUrl = res.Url;
            await RenderQrImageAsync(_loginUrl);
            if (_closed || ct.IsCancellationRequested) return;

            OpenBrowserBtn.IsEnabled = Uri.TryCreate(_loginUrl, UriKind.Absolute, out _);
            SetOverlay(false);
            SetStatus(InfoBarSeverity.Informational, _services.Loc.T("请使用哔哩哔哩手机客户端扫码"));
            StartPolling();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                SetOverlay(true, _services.Loc.T("二维码获取失败"), showProgress: false, showRefresh: true);
                SetStatus(InfoBarSeverity.Error, _services.Loc.TranslateBackendText(ex.Message));
            }
        }
        finally
        {
            if (!_closed) RefreshBtn.IsEnabled = true;
        }
    }

    private async Task RenderQrImageAsync(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var pngQr = new PngByteQRCode(data);
        var pngBytes = pngQr.GetGraphic(8);

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(pngBytes.AsBuffer());
        stream.Seek(0);

        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        if (_closed) return;

        var qrVisual = ElementCompositionPreview.GetElementVisual(QrImage);
        if (Motion.Enabled)
        {
            var cx = QrImage.ActualWidth > 1 ? (float)QrImage.ActualWidth * 0.5f : 102f;
            var cy = QrImage.ActualHeight > 1 ? (float)QrImage.ActualHeight * 0.5f : 102f;
            qrVisual.CenterPoint = new Vector3(cx, cy, 0f);
            qrVisual.Opacity = 0f;
            qrVisual.Scale = new Vector3(0.94f, 0.94f, 1f);
            QrImage.Source = bmp;
            CompositionVectorHelper.AnimateVector3(qrVisual, "Scale", Vector3.One, Motion.ScaledDuration(220), MotionProfile.EnterCurve);
            CompositionVectorHelper.AnimateScalar(qrVisual, "Opacity", 1f, Motion.ScaledDuration(180), MotionProfile.EnterCurve);
        }
        else
        {
            qrVisual.StopAnimation("Scale");
            qrVisual.StopAnimation("Opacity");
            qrVisual.Scale = Vector3.One;
            qrVisual.Opacity = 1f;
            QrImage.Source = bmp;
        }
    }

    private async Task PollOnceAsync()
    {
        if (_closed || _completed || _pollInFlight || string.IsNullOrWhiteSpace(_qrcodeKey)) return;
        _pollInFlight = true;
        try
        {
            var ct = _requestCts?.Token ?? CancellationToken.None;
            var poll = await _services.ApiClient.PollBilibiliQrCodeAsync(_qrcodeKey, ct);
            if (_closed || _completed || ct.IsCancellationRequested) return;

            switch (poll.Status)
            {
                case "waiting":
                    SetOverlay(false);
                    SetStatus(InfoBarSeverity.Informational, _services.Loc.T("请使用哔哩哔哩手机客户端扫码"));
                    break;
                case "scanned":
                    SetOverlay(true, _services.Loc.T("已扫码\n请在手机端确认登录"), showProgress: true, showRefresh: false);
                    SetStatus(InfoBarSeverity.Success, _services.Loc.T("已扫码，请在手机上确认登录"));
                    break;
                case "expired":
                    StopPolling();
                    SetOverlay(true, _services.Loc.T("二维码已失效"), showProgress: false, showRefresh: true);
                    SetStatus(InfoBarSeverity.Warning, _services.Loc.T("二维码已失效，请点击刷新"));
                    break;
                case "confirmed":
                    _completed = true;
                    StopPolling();
                    LoggedInAccount = poll.Account;
                    SetOverlay(false);
                    SetStatus(InfoBarSeverity.Success, _services.Loc.T("登录成功，正在同步账号信息..."));
                    PlayConfirmedPulseAndHide();
                    break;
                default:
                    SetStatus(InfoBarSeverity.Warning, string.IsNullOrWhiteSpace(poll.Message) ? _services.Loc.T("扫码状态异常，请刷新二维码") : poll.Message);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 单次网络抖动时等待下一次轮询，避免提前打断用户扫码
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private async void RefreshQrBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadNewQrCodeAsync();
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("RefreshQrBtn_Click", ex);
        }
    }

    private async void OpenBrowserBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Uri.TryCreate(_loginUrl, UriKind.Absolute, out var uri))
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
        }
        catch (Exception ex)
        {
            AppServices.WriteCrashLog("OpenBrowserBtn_Click", ex);
        }
    }

    private void SwitchWebLoginBtn_Click(object sender, RoutedEventArgs e)
    {
        OpenWebViewFallback = true;
        Hide();
    }

    private void PlayConfirmedPulseAndHide()
    {
        if (_closed) return;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off)
        {
            Hide();
            return;
        }
        try
        {
            var durMs = Math.Max(120, Motion.ScaledDuration(MotionProfile.QrConfirmDuration));
            if (QrCard is Panel host)
            {
                var check = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 42,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.LimeGreen),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                };
                host.Children.Add(check);
                var cv = ElementCompositionPreview.GetElementVisual(check);
                cv.CenterPoint = new Vector3(21f, 21f, 0f);
                cv.Opacity = 0f;
                cv.Scale = new Vector3(0.5f, 0.5f, 1f);
                CompositionVectorHelper.AnimateScalar(cv, "Opacity", 1f, Math.Max(60, durMs / 2), MotionProfile.EnterCurve);
                CompositionVectorHelper.AnimateVector3(cv, "Scale", Vector3.One, durMs, MotionProfile.EnterCurve);
            }
            var visual = ElementCompositionPreview.GetElementVisual(QrCard);
            var w = QrCard.ActualWidth > 1 ? (float)QrCard.ActualWidth : 228f;
            var h = QrCard.ActualHeight > 1 ? (float)QrCard.ActualHeight : 228f;
            visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);
            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (!_closed) Hide();
            };
            CompositionVectorHelper.AnimateVector3Pulse(
                visual,
                "Scale",
                new Vector3(1.035f, 1.035f, 1f),
                Vector3.One,
                Math.Max(40, durMs / 2),
                Math.Max(40, durMs / 2),
                MotionProfile.EnterCurve,
                MotionProfile.EnterCurve);
            batch.End();
        }
        catch
        {
            if (!_closed) Hide();
        }
    }
}
