using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace OmniDownloader.WinUI.Helpers;

public static partial class NativeShellHelper
{
    /// <summary>标识页面内承载主滚动内容的 ScrollViewer，避免双栏页将工作区顶部雾效误绑到左侧固定导航的 ScrollViewer。</summary>
    public static readonly DependencyProperty IsWorkspaceMainScrollerProperty = DependencyProperty.RegisterAttached(
        "IsWorkspaceMainScroller",
        typeof(bool),
        typeof(NativeShellHelper),
        new PropertyMetadata(false));

    public static bool GetIsWorkspaceMainScroller(DependencyObject element) => (bool)element.GetValue(IsWorkspaceMainScrollerProperty);
    public static void SetIsWorkspaceMainScroller(DependencyObject element, bool value) => element.SetValue(IsWorkspaceMainScrollerProperty, value);

    private static ScrollViewer? FindMarkedWorkspaceScrollViewer(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is ScrollViewer sv && GetIsWorkspaceMainScroller(sv))
            {
                return sv;
            }
            var count = VisualTreeHelper.GetChildrenCount(cur);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(cur, i);
                if (child is not null) queue.Enqueue(child);
            }
        }
        return null;
    }
}
