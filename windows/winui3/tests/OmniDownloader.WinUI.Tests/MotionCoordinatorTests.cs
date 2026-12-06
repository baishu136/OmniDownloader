using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// 全局动画协调器稳定性单元测试：覆盖多窗口可见性、系统偏好恢复与诊断覆盖边界。
/// </summary>
public sealed class MotionCoordinatorTests
{
    [Fact]
    public void VisibleSecondaryWindow_KeepsAnimationsActiveWhenMainWindowHidden()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        var mini = new object();

        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, false);
        Assert.True(coordinator.IsSuppressed);
        Assert.False(coordinator.EffectiveEnabled);

        // 打开独立小窗时立即解除全局抑制
        var (_, changed, effective) = coordinator.SetWindowVisibility(mini, true);
        Assert.True(changed);
        Assert.True(effective);
        Assert.False(coordinator.IsSuppressed);

        // 即使随后显式传入抑制，只要仍有可见窗口仍保持动画启用
        var (supChanged, effChanged, eff2) = coordinator.SetExplicitSuppress(true);
        Assert.False(supChanged);
        Assert.False(effChanged);
        Assert.True(eff2);

        // 关闭唯一可见小窗后（主窗仍在托盘隐藏），自动回到抑制状态
        var (_, closeChanged, effAfterClose) = coordinator.RemoveWindow(mini);
        Assert.True(closeChanged);
        Assert.False(effAfterClose);
        Assert.True(coordinator.IsSuppressed);

        // 主窗从托盘/任务栏恢复时立即恢复动画
        var (_, restoreChanged, effAfterRestore) = coordinator.SetWindowVisibility(main, true);
        Assert.True(restoreChanged);
        Assert.True(effAfterRestore);
        Assert.False(coordinator.IsSuppressed);
    }

    [Fact]
    public void SystemPreferenceRecovery_HealsAndRespectsReducedMotion()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        coordinator.SetWindowVisibility(main, true);

        Assert.True(coordinator.EffectiveEnabled);

        // 模拟系统关闭“在 Windows 中显示动画”
        var (sysOff, effOff, stateOff) = coordinator.UpdateOsPreference(false);
        Assert.True(sysOff);
        Assert.True(effOff);
        Assert.False(stateOff);
        Assert.False(coordinator.OsAnimationsEnabled);

        // 模拟系统恢复开启动画（即使托盘周期曾切换过也不滞留）
        coordinator.SetWindowVisibility(main, false);
        coordinator.SetWindowVisibility(main, true);
        Assert.False(coordinator.EffectiveEnabled);

        var (sysOn, effOn, stateOn) = coordinator.UpdateOsPreference(true);
        Assert.True(sysOn);
        Assert.True(effOn);
        Assert.True(stateOn);
        Assert.True(coordinator.OsAnimationsEnabled);
    }

    [Fact]
    public void DiagnosticOverride_NeverCorruptsOsPreference()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, true);

        var (changedFalse, effFalse) = coordinator.SetDiagnosticPreference(false);
        Assert.True(changedFalse);
        Assert.False(effFalse);
        Assert.True(coordinator.OsAnimationsEnabled);

        var (changedRestore, effRestore) = coordinator.SetDiagnosticPreference(null);
        Assert.True(changedRestore);
        Assert.True(effRestore);
    }

    [Fact]
    public void MultipleSecondaryWindows_KeepAnimationsEnabledUntilLastVisibleWindowCloses()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        var player = new object();
        var viewer = new object();

        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, true);
        coordinator.SetWindowVisibility(player, true);
        coordinator.SetWindowVisibility(viewer, true);
        coordinator.SetWindowVisibility(main, false);

        Assert.True(coordinator.EffectiveEnabled);
        coordinator.RemoveWindow(player);
        Assert.True(coordinator.EffectiveEnabled);

        coordinator.RemoveWindow(viewer);
        Assert.False(coordinator.EffectiveEnabled);
    }

    [Fact]
    public void DraggingAndRapidVisibilityToggling_AlwaysConvergeToTrueVisibilityState()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        var mini = new object();

        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, true);
        coordinator.SetWindowDragging(main, true);
        Assert.True(coordinator.IsWindowDragging(main));
        Assert.True(coordinator.IsAnyWindowDragging);
        Assert.True(coordinator.EffectiveEnabled);

        for (var i = 0; i < 60; i++)
        {
            coordinator.SetWindowVisibility(main, (i & 1) == 0);
            coordinator.SetWindowVisibility(mini, (i & 2) == 0);
            if (i % 5 == 0) coordinator.SetExplicitSuppress((i & 4) == 0);
        }

        coordinator.SetExplicitSuppress(false);
        coordinator.SetWindowDragging(main, false);
        coordinator.SetWindowVisibility(main, true);
        coordinator.RemoveWindow(mini);

        Assert.False(coordinator.IsAnyWindowDragging);
        Assert.False(coordinator.IsSuppressed);
        Assert.True(coordinator.EffectiveEnabled);
        Assert.Equal(1, coordinator.VisibleWindowCount);
    }

    [Fact]
    public void QualityLevelDegradesGracefullyAndRespectsSystemDisabledPriority()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, true);

        Assert.Equal(MotionQualityLevel.Full, coordinator.EffectiveQuality);

        coordinator.SetUserQualityLevel(MotionQualityLevel.Light);
        Assert.True(coordinator.EffectiveEnabled);
        Assert.Equal(MotionQualityLevel.Light, coordinator.EffectiveQuality);

        // 系统关闭动画时优先级高于用户选中的轻量/完整等级
        coordinator.UpdateOsPreference(false);
        Assert.False(coordinator.EffectiveEnabled);
        Assert.Equal(MotionQualityLevel.Off, coordinator.EffectiveQuality);

        coordinator.UpdateOsPreference(true);
        Assert.True(coordinator.EffectiveEnabled);
        Assert.Equal(MotionQualityLevel.Light, coordinator.EffectiveQuality);

        coordinator.SetUserQualityLevel(MotionQualityLevel.Off);
        Assert.False(coordinator.EffectiveEnabled);
        Assert.Equal(MotionQualityLevel.Off, coordinator.EffectiveQuality);
    }
}
