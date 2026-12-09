using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// Immediate cached-page navigation with a short, interruptible incoming visual transition.
/// Window material and fixed shell regions remain stationary.
/// </summary>
internal static class PageTransitionCoordinator
{
    public static bool PrepareOutgoing(
        UIElement? outgoingPage,
        ContentPresenter? outgoingHost,
        out double savedScrollOffsetY) =>
        Motion.PrepareOutgoingCapture(outgoingPage, outgoingHost, out savedScrollOffsetY);

    /// <summary>
    /// 播放「景深压入 × 顺势接管」切页：direction 为侧边栏顺序差值符号（向下 +1 / 向上 -1 / 同级或首入 0）。
    /// </summary>
    public static void PlayTransition(
        UIElement? incomingPage,
        UIElement? outgoingPage,
        ContentPresenter? outgoingHost,
        double savedScrollOffsetY,
        FrameworkElement? layoutContainer,
        int direction = 1,
        bool isFirstActivation = false) =>
        Motion.PlayPageTransition(incomingPage, outgoingPage, outgoingHost, savedScrollOffsetY, layoutContainer, direction, isFirstActivation);

    public static void ReleaseHost(ContentPresenter? outgoingHost) =>
        Motion.ReleaseOutgoingTransitionHost(outgoingHost);
}
