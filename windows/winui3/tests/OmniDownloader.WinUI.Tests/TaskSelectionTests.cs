using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// 下载管理多选与「复制文件」组件解耦后的可用性规则测试：
/// 失败 / 取消 / 下载中的任务也能勾选并批量删除，复制仍要求已完成任务且组件启用。
/// </summary>
public sealed class TaskSelectionTests
{
    [Fact]
    public void ShowSelectionCheck_OnlyDependsOnMultiSelectMode()
    {
        Assert.True(TaskSelectionPolicy.ShowSelectionCheck(true));
        Assert.False(TaskSelectionPolicy.ShowSelectionCheck(false));
    }

    [Fact]
    public void CanDeleteSelected_RequiresAtLeastOneSelection()
    {
        Assert.False(TaskSelectionPolicy.CanDeleteSelected(0));
        Assert.True(TaskSelectionPolicy.CanDeleteSelected(1));
        Assert.True(TaskSelectionPolicy.CanDeleteSelected(12));
    }

    [Theory]
    // 复制文件组件关闭：即使选中项可复制也不可用
    [InlineData(true, false, true, false)]
    // 仅选中失败 / 取消 / 下载中任务（无可复制项）
    [InlineData(true, true, false, false)]
    // 未选中任何任务
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    // 选中项含已完成任务且组件启用
    [InlineData(true, true, true, true)]
    public void CanCopySelected_RequiresCopyComponentAndCopyableSelection(
        bool hasSelection, bool copyComponentEnabled, bool anySelectedCopyable, bool expected)
        => Assert.Equal(expected, TaskSelectionPolicy.CanCopySelected(hasSelection, copyComponentEnabled, anySelectedCopyable));

    [Theory]
    [InlineData(TaskCardSurfaceZone.SingleHeaderOrCover)]
    [InlineData(TaskCardSurfaceZone.SingleCover)]
    [InlineData(TaskCardSurfaceZone.CollectionCover)]
    [InlineData(TaskCardSurfaceZone.CollectionSummary)]
    [InlineData(TaskCardSurfaceZone.EpisodeRow)]
    public void MultiSelectMode_TogglesSelectionForNonCopyableTasks(TaskCardSurfaceZone zone)
    {
        // canCopyOrDrag = false：失败 / 取消 / 下载中的任务在多选模式下依旧可点击切换勾选。
        Assert.Equal(TaskCardClickAction.ToggleMultiSelect,
            OmniDomainLogic.ResolveTaskCardClickAction(zone, isMultiSelectMode: true, canCopyOrDrag: false,
                isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: true));
        Assert.Equal(TaskCardClickAction.ToggleMultiSelect,
            OmniDomainLogic.ResolveTaskCardClickAction(zone, isMultiSelectMode: true, canCopyOrDrag: false,
                isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: false));
    }

    [Fact]
    public void WithoutMultiSelect_FailedTaskStillRetriesAndIdleTaskIgnoresClicks()
    {
        Assert.Equal(TaskCardClickAction.RetryTask,
            OmniDomainLogic.ResolveTaskCardClickAction(TaskCardSurfaceZone.SingleCover, isMultiSelectMode: false,
                canCopyOrDrag: false, isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: true));
        Assert.Equal(TaskCardClickAction.None,
            OmniDomainLogic.ResolveTaskCardClickAction(TaskCardSurfaceZone.SingleHeaderOrCover, isMultiSelectMode: false,
                canCopyOrDrag: true, isCompleted: false, collectionHasCompleted: false, isFailedOrCancelled: false));
    }
}
