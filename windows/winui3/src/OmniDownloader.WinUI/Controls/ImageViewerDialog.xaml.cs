using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.System;

namespace OmniDownloader.WinUI.Controls;

/// <summary>
/// 原生图文大图查看弹窗，支持键盘左右方向键切换与独立图片加载
/// </summary>
public sealed partial class ImageViewerDialog : ContentDialog
{
    private readonly AppServices _services;
    private readonly ImagePost _post;
    private int _index;
    private CancellationTokenSource? _loadCts;
    private bool _closed;

    public ImageViewerDialog(AppServices services, ImagePost post, int startIndex)
    {
        _services = services;
        _post = post;
        _index = Math.Clamp(startIndex, 0, Math.Max(0, post.Resources.Count - 1));
        InitializeComponent();
        Closed += Dialog_Closed;
        Title = string.IsNullOrWhiteSpace(post.Title) ? _services.Loc.T("图片预览") : post.Title;
        _ = LoadCurrentAsync();
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        Closed -= Dialog_Closed;
        try { _loadCts?.Cancel(); } catch { }
        try { _loadCts?.Dispose(); } catch { }
        _loadCts = null;
        LoadingRing.IsActive = false;
        PreviewImage.Source = null;
    }

    private int _lastSlideDir;

    private async Task LoadCurrentAsync()
    {
        if (_closed || _post.Resources.Count == 0) return;
        try { _loadCts?.Cancel(); _loadCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        var res = _post.Resources[_index];
        CounterText.Text = $"{_index + 1} / {_post.Resources.Count}"
            + (res.Width > 0 && res.Height > 0 ? $" · {res.Width}×{res.Height}" : string.Empty);

        PrevBtn.IsEnabled = _post.Resources.Count > 1;
        NextBtn.IsEnabled = _post.Resources.Count > 1;

        var animate = IsLoaded && Motion.Enabled && Motion.QualityLevel != MotionQualityLevel.Off;
        LoadingRing.IsActive = true;
        if (animate)
        {
            Motion.SetVisible(LoadingRing, true, Motion.ScaledDuration(120), 0);
            Motion.SetVisible(FailedText, false, Motion.ScaledDuration(100), 0);
        }
        else
        {
            LoadingRing.Visibility = Visibility.Visible;
            FailedText.Visibility = Visibility.Collapsed;
        }

        // 保留旧图直到新图解码完成，避免翻页黑闪。
        var url = _services.ApiClient.BuildAbsoluteUrl(string.IsNullOrWhiteSpace(res.PreviewUrl) ? res.Url : res.PreviewUrl);
        var bmp = await NativeShellHelper.LoadImageAsync(url, decodePixelWidth: 1200, ct: cts.Token);
        if (_closed || cts.IsCancellationRequested) return;

        LoadingRing.IsActive = false;
        if (animate) Motion.SetVisible(LoadingRing, false, Motion.ScaledDuration(110), 0);
        else LoadingRing.Visibility = Visibility.Collapsed;

        if (bmp is not null)
        {
            PreviewImage.Source = bmp;
            if (animate)
            {
                try
                {
                    Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(PreviewImage, true);
                    var iv = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(PreviewImage);
                    var slideX = _lastSlideDir == 0 ? 0f : (_lastSlideDir > 0 ? 16f : -16f);
                    iv.StopAnimation("Opacity");
                    iv.StopAnimation("Translation");
                    iv.Opacity = 0f;
                    iv.Properties.InsertVector3("Translation", new System.Numerics.Vector3(slideX, 0f, 0f));
                    var dur = Motion.ScaledDuration(MotionProfile.ImageViewerSlideDuration);
                    CompositionVectorHelper.AnimateScalar(iv, "Opacity", 1f, dur, MotionProfile.EnterCurve);
                    CompositionVectorHelper.AnimateVector3(iv, "Translation", System.Numerics.Vector3.Zero, dur, MotionProfile.EnterCurve);
                }
                catch { }
            }
        }
        else
        {
            PreviewImage.Source = null;
            if (animate) Motion.SetVisible(FailedText, true, Motion.ScaledDuration(140), 4);
            else FailedText.Visibility = Visibility.Visible;
        }
    }

    private void PrevBtn_Click(object sender, RoutedEventArgs e)
    {
        _lastSlideDir = -1;
        _index = (_index - 1 + _post.Resources.Count) % _post.Resources.Count;
        _ = LoadCurrentAsync();
    }

    private void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        _lastSlideDir = 1;
        _index = (_index + 1) % _post.Resources.Count;
        _ = LoadCurrentAsync();
    }

    private void ContentDialog_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Left)
        {
            PrevBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Right)
        {
            NextBtn_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }
}
