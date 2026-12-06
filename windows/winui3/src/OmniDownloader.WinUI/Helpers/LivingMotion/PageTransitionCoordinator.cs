using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 阶段三：工作区双层错峰页面过渡协调器（第 08 / 17 节）：
/// 仅对工作区实际页面内容执行过渡（保持背景材质、标题栏、侧边栏、顶部磨砂罩与全局通知绝对静止）；
/// - 旧页退场：0ms 起步，230ms，0 → +33.33 DIP，Opacity 1 → 0，CubicBezier(0.4, 0, 0.8, 1)
/// - 新页入场：40ms 延迟，430ms，+50 → 0 DIP，Opacity 0 → 1，CubicBezier(0.16, 1, 0.3, 1)（总时序 470ms，交叠 190ms）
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
