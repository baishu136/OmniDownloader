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

    public static void PlayTransition(
        UIElement? incomingPage,
        UIElement? outgoingPage,
        ContentPresenter? outgoingHost,
        double savedScrollOffsetY,
        FrameworkElement? layoutContainer) =>
        Motion.PlayPageTransition(incomingPage, outgoingPage, outgoingHost, savedScrollOffsetY, layoutContainer);

    public static void ReleaseHost(ContentPresenter? outgoingHost) =>
        Motion.ReleaseOutgoingTransitionHost(outgoingHost);
}
