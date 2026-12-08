namespace OmniDownloader.WinUI.Helpers;

/// <summary>
/// 常驻页面缓存容器协议：页面在首访创建后常驻宿主而不反复卸载重建，
/// 将瞬时切换的轻量视觉同步与高速点击防抖停稳后的重刷新彻底分离。
/// </summary>
internal interface ICachedWorkspacePage
{
    /// <summary>页面切换为可见激活状态时同步触发（仅执行微秒级 UI 状态与表单选择同步）。</summary>
    void OnCacheActivated(bool isFirstActivation);

    /// <summary>导航防抖停稳后触发（执行语言树刷新、滚动霜化挂载及延迟数据拉取）。</summary>
    void OnNavigationSettled();
}
