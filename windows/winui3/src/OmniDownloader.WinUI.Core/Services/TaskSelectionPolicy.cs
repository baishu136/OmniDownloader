namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 下载管理多选与「复制文件」组件的可用性规则。
/// 勾选 / 删除与复制文件组件解耦：任意状态的任务都可被勾选用于批量删除记录，
/// 而复制文件 / 路径仍要求选中项中存在可复制（已完成）任务且组件已启用。
/// </summary>
public static class TaskSelectionPolicy
{
    /// <summary>多选模式下是否显示勾选框：只取决于是否处于多选，与复制文件组件无关。</summary>
    public static bool ShowSelectionCheck(bool isMultiSelectMode) => isMultiSelectMode;

    /// <summary>「复制所选文件 / 路径」是否可用。</summary>
    public static bool CanCopySelected(bool hasSelection, bool copyFileComponentEnabled, bool anySelectedCopyable) =>
        hasSelection && copyFileComponentEnabled && anySelectedCopyable;

    /// <summary>「删除记录 / 删除记录和文件」是否可用：只要选中数大于 0。</summary>
    public static bool CanDeleteSelected(int selectedCount) => selectedCount > 0;
}
