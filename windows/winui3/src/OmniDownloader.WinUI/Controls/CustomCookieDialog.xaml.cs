using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// Seal 风格的自定义 Cookie 档案弹窗：输入或快捷点选目标站点后，
/// 优先引导通过内置网页登录一键生成 Netscape Cookie，也支持导入文件与剪贴板粘贴并实时检验有效性。
/// </summary>
public sealed partial class CustomCookieDialog : ContentDialog
{
    private readonly AppServices _services;
    private readonly CustomCookieItem? _editing;
    private readonly DispatcherQueueTimer _debounce;
    private readonly CancellationTokenSource _inspectCts = new();
    private int _inspectVersion;
    private int _modeSwapGen;
    private int _modeIndex;
    private string _mode = "web";
    private string? _capturedCookies;
    private bool _autoFilledName;
    private bool _saved;

    public CustomCookieDialog(AppServices services, CustomCookieItem? editing = null)
    {
        InitializeComponent();
        _services = services;
        _editing = editing;

        _debounce = DispatcherQueue.CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(240);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => _ = InspectAsync();

        if (editing is not null)
        {
            Localized.SetTitle(this, "编辑 Cookie 档案");
            UrlBox.Text = editing.Url;
            NameBox.Text = editing.Name;
            WebCaptureSummary.Text = _services.Loc.T("正在编辑已有存档；留空保持原凭据，或重新抓取以覆盖");
            if (editing.CookieCount > 0)
            {
                ShowInspectInfo(
                    _services.Loc.T("当前已加密保存 %d 项 Cookie", Math.Max(editing.ValidCookieCount, editing.CookieCount)),
                    "&#xE73E;");
            }
        }
        else
        {
            WebCaptureSummary.Text = _services.Loc.T("点击左侧按钮打开内置网页完成登录");
        }

        Closed += (_, _) =>
        {
            _debounce.Stop();
            try { _inspectCts.Cancel(); } catch { }
            _inspectCts.Dispose();
        };

        Helpers.Localized.RegisterRoot(this);
    }

    public CustomCookieItem? SavedCookie { get; private set; }
    public bool Saved => _saved;

    private void PresetChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw }) return;
        var parts = raw.Split('|', 2);
        var presetUrl = parts[0];
        var presetName = parts.Length > 1 ? parts[1] : string.Empty;

        UrlBox.Text = presetUrl;
        if (string.IsNullOrWhiteSpace(NameBox.Text) || _autoFilledName)
        {
            NameBox.Text = presetName;
            _autoFilledName = !string.IsNullOrWhiteSpace(presetName);
        }
        ErrorBanner.IsOpen = false;
        ScheduleInspect();
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), NameBox))
        {
            _autoFilledName = false;
        }
    }

    private void ModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var newMode = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "web";
        if (string.Equals(_mode, newMode, StringComparison.Ordinal)) return;

        var oldIndex = _modeIndex;
        var newIndex = newMode switch { "web" => 0, "file" => 1, _ => 2 };
        var direction = newIndex >= oldIndex ? 1 : -1;
        _mode = newMode;
        _modeIndex = newIndex;

        FrameworkElement? outgoing = oldIndex switch { 0 => WebPanel, 1 => FilePanel, _ => PastePanel };
        FrameworkElement? incoming = newIndex switch { 0 => WebPanel, 1 => FilePanel, _ => PastePanel };
        AnimateModeSwitch(outgoing, incoming, direction);
        ScheduleInspect();
    }

    private void AnimateModeSwitch(FrameworkElement? outgoing, FrameworkElement? incoming, int direction)
    {
        var gen = ++_modeSwapGen;
        if (!Motion.Enabled || Motion.QualityLevel == MotionQualityLevel.Off || XamlRoot is null)
        {
            if (outgoing is not null) outgoing.Visibility = Visibility.Collapsed;
            if (incoming is not null) incoming.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var host = incoming?.Parent as FrameworkElement;
            if (host is not null && outgoing is not null && incoming is not null && outgoing != incoming)
            {
                var beforeH = outgoing.ActualHeight;
                var hv = ElementCompositionPreview.GetElementVisual(host);
                var clip = hv.Clip as InsetClip ?? hv.Compositor.CreateInsetClip(0f, 0f, 0f, 0f);
                hv.Clip = clip;
                host.LayoutUpdated += OnHostMeasured;
                void OnHostMeasured(object? s, object args)
                {
                    host.LayoutUpdated -= OnHostMeasured;
                    if (gen != _modeSwapGen) return;
                    var afterH = incoming.ActualHeight;
                    var diff = (float)(afterH - beforeH);
                    if (MathF.Abs(diff) > 2f)
                    {
                        clip.StopAnimation("BottomInset");
                        clip.BottomInset = Math.Max(0f, diff);
                        CompositionVectorHelper.AnimateScalar(
                            clip,
                            "BottomInset",
                            0f,
                            Motion.ScaledDuration(MotionProfile.CookieModeHeightDuration),
                            MotionProfile.CardExpandCurve);
                    }
                }
            }

            if (outgoing is not null && outgoing != incoming)
            {
                var outMs = Motion.ScaledDuration(95);
                var ov = ElementCompositionPreview.GetElementVisual(outgoing);
                ElementCompositionPreview.SetIsTranslationEnabled(outgoing, true);
                var c = ov.Compositor;
                using var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.35f, 0f), new Vector2(0.85f, 1f));
                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertExpressionKeyFrame(0f, "this.StartingValue");
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = TimeSpan.FromMilliseconds(outMs);
                using var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertExpressionKeyFrame(0f, "this.StartingValue");
                tr.InsertKeyFrame(1f, new Vector3(-12f * direction, 0f, 0f), ease);
                tr.Duration = TimeSpan.FromMilliseconds(outMs);
                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                ov.StartAnimation("Opacity", op);
                ov.StartAnimation("Translation", tr);
                batch.End();
                batch.Completed += (_, _) =>
                {
                    batch.Dispose();
                    if (gen == _modeSwapGen && outgoing is not null)
                    {
                        outgoing.Visibility = Visibility.Collapsed;
                        ov.Opacity = 1f;
                        ov.Properties.InsertVector3("Translation", Vector3.Zero);
                    }
                };
            }

            if (incoming is not null)
            {
                var inOpMs = Motion.ScaledDuration(170);
                var inTrMs = Motion.ScaledDuration(180);
                var iv = ElementCompositionPreview.GetElementVisual(incoming);
                ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
                iv.Opacity = 0f;
                iv.Properties.InsertVector3("Translation", new Vector3(14f * direction, 0f, 0f));
                incoming.Visibility = Visibility.Visible;
                var c = iv.Compositor;
                using var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
                using var op = c.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 0f);
                op.InsertKeyFrame(1f, 1f, ease);
                op.Duration = TimeSpan.FromMilliseconds(inOpMs);
                op.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                using var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0f, new Vector3(14f * direction, 0f, 0f));
                tr.InsertKeyFrame(1f, Vector3.Zero, ease);
                tr.Duration = TimeSpan.FromMilliseconds(inTrMs);
                tr.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                iv.StartAnimation("Opacity", op);
                iv.StartAnimation("Translation", tr);
            }
        }
        catch
        {
            if (outgoing is not null) outgoing.Visibility = Visibility.Collapsed;
            if (incoming is not null) incoming.Visibility = Visibility.Visible;
        }
    }

    private void UrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ErrorBanner.IsOpen = false;
        ScheduleInspect();
    }

    private void ContentBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ErrorBanner.IsOpen = false;
        ScheduleInspect();
    }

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
            ShowError(0, _services.Loc.T("请输入正确的站点网址或域名，例如 https://example.com"));
            return;
        }

        OpenLoginBtn.IsEnabled = false;
        ErrorBanner.IsOpen = false;
        try
        {
            var window = new CustomCookieBrowserWindow(_services, url);
            window.Activate();
            var cookies = await window.WaitForCookiesAsync();
            if (!string.IsNullOrWhiteSpace(cookies))
            {
                _capturedCookies = cookies;
                ContentBox.Text = cookies;
                WebCaptureSummary.Text = _services.Loc.T("已从内置网页抓取 Cookie，正在校验...");
                await InspectAsync();
            }
        }
        catch (Exception ex)
        {
            ShowError(0, ex.Message);
        }
        finally
        {
            OpenLoginBtn.IsEnabled = true;
        }
    }

    private async void PickFileBtn_Click(object sender, RoutedEventArgs e)
    {
        PickFileBtn.IsEnabled = false;
        ErrorBanner.IsOpen = false;
        try
        {
            var owner = _services.MainWindow ?? _services.Dialogs.OwnerWindow;
            if (owner is null) return;
            var path = await NativeShellHelper.PickCookieFileAsync(owner);
            if (string.IsNullOrWhiteSpace(path)) return;

            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 2 * 1024 * 1024)
            {
                ShowError(0, _services.Loc.T("Cookie 文件超过 2 MB 限制"));
                return;
            }

            var text = await File.ReadAllTextAsync(path);
            _capturedCookies = text;
            ContentBox.Text = text;
            FilePickSummary.Text = _services.Loc.T("已读取 %s", Path.GetFileName(path));
            await InspectAsync();
        }
        catch (Exception ex)
        {
            ShowError(0, ex.Message);
        }
        finally
        {
            PickFileBtn.IsEnabled = true;
        }
    }

    private async void PasteClipboardBtn_Click(object sender, RoutedEventArgs e)
    {
        ErrorBanner.IsOpen = false;
        try
        {
            var package = Clipboard.GetContent();
            if (package is not null && package.Contains(StandardDataFormats.Text))
            {
                var text = await package.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    ContentBox.Text = text.Trim();
                    await InspectAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ShowError(0, ex.Message);
        }
    }

    private void ClearPasteBtn_Click(object sender, RoutedEventArgs e)
    {
        ContentBox.Text = string.Empty;
        _capturedCookies = null;
        InspectBanner.Visibility = Visibility.Collapsed;
        if (IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
            Motion.AnimateExpandedContainer(InspectBanner, false);
        else
            Motion.SettleExpandedContainer(InspectBanner, false);
        ErrorBanner.IsOpen = false;
    }

    private async Task InspectAsync()
    {
        var ver = ++_inspectVersion;
        var content = ActiveCookieContent();
        if (string.IsNullOrWhiteSpace(content))
        {
            if (_editing is null)
            {
                if (IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
                    Motion.AnimateExpandedContainer(InspectBanner, false);
                else
                    Motion.SettleExpandedContainer(InspectBanner, false);
            }
            return;
        }

        try
        {
            var url = NormalizeTargetUrl(UrlBox.Text) ?? string.Empty;
            var resp = await _services.ApiClient.InspectCustomCookieAsync(content, url, _inspectCts.Token);
            if (ver != _inspectVersion || _inspectCts.IsCancellationRequested) return;

            if (!resp.Ok)
            {
                ShowInspectInfo(
                    string.IsNullOrWhiteSpace(resp.Error) ? _services.Loc.T("无法解析 Cookie 内容") : _services.Loc.TranslateBackendText(resp.Error),
                    "&#xEA39;");
                return;
            }

            var tags = resp.DetectedPlatforms.Count > 0
                ? string.Join(" / ", resp.DetectedPlatforms.Take(3))
                : string.Join(", ", resp.Domains.Take(2));
            var msg = string.IsNullOrWhiteSpace(tags)
                ? _services.Loc.T("有效 · %d 项", Math.Max(resp.ValidCookieCount, resp.CookieCount))
                : $"{_services.Loc.T("有效 · %d 项", Math.Max(resp.ValidCookieCount, resp.CookieCount))} · {tags}";
            if (!resp.HasAuthKeys)
            {
                msg = _services.Loc.T("已识别 %d 项 Cookie（未发现典型登录态键，请确认已完成账号登录）", resp.CookieCount);
            }
            if (_mode == "web")
            {
                WebCaptureSummary.Text = msg;
            }
            ShowInspectInfo(msg, resp.HasAuthKeys ? "&#xE73E;" : "&#xE7BA;");
        }
        catch
        {
        }
    }

    private void ShowInspectInfo(string message, string glyphHtml)
    {
        InspectSummaryText.Text = message;
        InspectIcon.Glyph = glyphHtml switch
        {
            "&#xE73E;" => "\uE73E",
            "&#xE7BA;" => "\uE7BA",
            "&#xEA39;" => "\uEA39",
            _ => "\uE946"
        };
        if (IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off)
            Motion.AnimateExpandedContainer(InspectBanner, true);
        else
            InspectBanner.Visibility = Visibility.Visible;
    }

    private string ActiveCookieContent() => _mode switch
    {
        "paste" => ContentBox.Text ?? string.Empty,
        _ => !string.IsNullOrWhiteSpace(_capturedCookies) ? _capturedCookies : (ContentBox.Text ?? string.Empty)
    };

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        IsPrimaryButtonEnabled = false;
        ErrorBanner.IsOpen = false;
        try
        {
            var url = NormalizeTargetUrl(UrlBox.Text);
            if (url is null)
            {
                args.Cancel = true;
                ShowError(0, _services.Loc.T("请输入正确的站点网址或域名，例如 https://example.com"));
                return;
            }

            var content = ActiveCookieContent().Trim();
            if (_editing is null && string.IsNullOrWhiteSpace(content))
            {
                args.Cancel = true;
                ShowError(0, _services.Loc.T("请先通过内置网页生成、导入文件或粘贴 Cookie 内容"));
                return;
            }

            var name = (NameBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name) && Uri.TryCreate(url, UriKind.Absolute, out var parsed))
            {
                name = parsed.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    ? parsed.Host[4..]
                    : parsed.Host;
            }

            CustomCookieResponse resp;
            if (_editing is null)
            {
                resp = await _services.ApiClient.CreateCustomCookieAsync(new CustomCookieUpsertRequest
                {
                    Name = name,
                    Url = url,
                    Content = content,
                    Enabled = true
                });
            }
            else
            {
                resp = await _services.ApiClient.UpdateCustomCookieAsync(_editing.Id, new CustomCookiePatchRequest
                {
                    Name = name,
                    Url = url,
                    Content = string.IsNullOrWhiteSpace(content) ? null : content
                });
            }

            if (!resp.Ok || resp.Cookie is null)
            {
                args.Cancel = true;
                ShowError(resp.NumericCode, string.IsNullOrWhiteSpace(resp.Error)
                    ? _services.Loc.T("保存自定义 Cookie 失败")
                    : _services.Loc.TranslateBackendText(resp.Error));
                return;
            }

            SavedCookie = resp.Cookie;
            _saved = true;
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            ShowError(0, ex.Message);
        }
        finally
        {
            IsPrimaryButtonEnabled = true;
            deferral.Complete();
        }
    }

    private void ShowError(int code, string message)
    {
        ErrorBanner.Title = code > 0 ? $"HTTP {code}" : _services.Loc.T("保存自定义 Cookie 失败");
        ErrorBanner.Message = message;
        ErrorBanner.IsOpen = true;
        // 错误条位于内容滚动区底部；主动滚动到可见位置，避免用户点击保存后误以为按键无响应。
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try { ErrorBanner.StartBringIntoView(); } catch { }
        });
    }

    internal static string? NormalizeTargetUrl(string? input)
    {
        var raw = (input ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "https://" + raw;
        }
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.ToString()
            : null;
    }
}
