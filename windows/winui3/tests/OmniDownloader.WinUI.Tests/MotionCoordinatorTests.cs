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

    [Fact]
    public void PreferenceEnabledRemainsStableAcrossWindowHideRestoreAndSuppression()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        coordinator.UpdateOsPreference(true);
        coordinator.SetUserQualityLevel(MotionQualityLevel.Full);
        coordinator.SetWindowVisibility(main, true);

        Assert.True(coordinator.PreferenceEnabled);
        Assert.True(coordinator.EffectiveEnabled);

        // 隐藏到托盘：仅抑制运行期动效，持久偏好不能翻转，也不触发全量偏好刷新
        var (hideSuppressedChanged, hideEffectiveChanged, hideEffective) = coordinator.SetWindowVisibility(main, false);
        Assert.True(hideSuppressedChanged);
        Assert.True(hideEffectiveChanged);
        Assert.False(hideEffective);
        Assert.True(coordinator.IsSuppressed);
        Assert.False(coordinator.EffectiveEnabled);
        Assert.True(coordinator.PreferenceEnabled);
        Assert.Equal(
            MotionNotificationKind.VisibilitySuppressionOnly,
            MotionCoordinator.ResolveVisibilitySuppressionNotification(hideSuppressedChanged, hideEffectiveChanged, coordinator.IsSuppressed));

        // 窗口恢复可见：EffectiveEnabled 恢复，PreferenceEnabled 仍旧未翻转，觉醒通知不走 FullPreferenceRefresh
        var (wakeSuppressedChanged, wakeEffectiveChanged, wakeEffective) = coordinator.SetWindowVisibility(main, true);
        Assert.True(wakeSuppressedChanged);
        Assert.True(wakeEffectiveChanged);
        Assert.True(wakeEffective);
        Assert.False(coordinator.IsSuppressed);
        Assert.True(coordinator.EffectiveEnabled);
        Assert.True(coordinator.PreferenceEnabled);
        Assert.Equal(
            MotionNotificationKind.None,
            MotionCoordinator.ResolveVisibilitySuppressionNotification(wakeSuppressedChanged, wakeEffectiveChanged, coordinator.IsSuppressed));

        // 无窗口上下文下显式抑制与解除：EffectiveEnabled 切换，但持久偏好保持开启且不请求全量刷新
        var standalone = new MotionCoordinator();
        standalone.UpdateOsPreference(true);
        standalone.SetUserQualityLevel(MotionQualityLevel.Full);
        var (supOnChanged, supOnEffChanged, supOnEffective) = standalone.SetExplicitSuppress(true);
        Assert.True(supOnChanged);
        Assert.True(supOnEffChanged);
        Assert.False(supOnEffective);
        Assert.True(standalone.IsSuppressed);
        Assert.False(standalone.EffectiveEnabled);
        Assert.True(standalone.PreferenceEnabled);
        Assert.Equal(
            MotionNotificationKind.VisibilitySuppressionOnly,
            MotionCoordinator.ResolveVisibilitySuppressionNotification(supOnChanged, supOnEffChanged, standalone.IsSuppressed));

        var (supOffChanged, supOffEffChanged, supOffEffective) = standalone.SetExplicitSuppress(false);
        Assert.True(supOffChanged);
        Assert.True(supOffEffChanged);
        Assert.True(supOffEffective);
        Assert.False(standalone.IsSuppressed);
        Assert.True(standalone.EffectiveEnabled);
        Assert.True(standalone.PreferenceEnabled);
        Assert.Equal(
            MotionNotificationKind.None,
            MotionCoordinator.ResolveVisibilitySuppressionNotification(supOffChanged, supOffEffChanged, standalone.IsSuppressed));
    }

    [Fact]
    public void PreferenceEnabledTracksOsUserQualityAndDiagnosticOverridesEvenWhileSuppressed()
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, false);
        Assert.True(coordinator.PreferenceEnabled);

        // 系统关闭动画：即使窗口处于隐藏抑制期，sysChanged 仍为 true 且 PreferenceEnabled 应变为 false
        var (osOffChanged, _, _) = coordinator.UpdateOsPreference(false);
        Assert.True(osOffChanged);
        Assert.False(coordinator.PreferenceEnabled);

        var (osOnChanged, _, _) = coordinator.UpdateOsPreference(true);
        Assert.True(osOnChanged);
        Assert.True(coordinator.PreferenceEnabled);

        // 用户关闭动效等级
        var (qualityOffChanged, _, _, _) = coordinator.SetUserQualityLevel(MotionQualityLevel.Off);
        Assert.True(qualityOffChanged);
        Assert.False(coordinator.PreferenceEnabled);

        var (qualityLightChanged, _, _, _) = coordinator.SetUserQualityLevel(MotionQualityLevel.Light);
        Assert.True(qualityLightChanged);
        Assert.True(coordinator.PreferenceEnabled);

        // 诊断覆盖与清除（窗口处于隐藏抑制期时 EffectiveEnabled 保持 false，但 PreferenceEnabled 反映覆盖结果）
        var (diagOffEffChanged, diagOffEff) = coordinator.SetDiagnosticPreference(false);
        Assert.False(diagOffEffChanged);
        Assert.False(diagOffEff);
        Assert.False(coordinator.PreferenceEnabled);

        coordinator.SetDiagnosticPreference(null);
        Assert.True(coordinator.PreferenceEnabled);
    }

    [Theory]
    [InlineData(MotionQualityLevel.Full, 240)]
    [InlineData(MotionQualityLevel.Light, 163)]
    [InlineData(MotionQualityLevel.Off, 0)]
    public void EffectiveQualityDrivesConsistentDurationScaling(MotionQualityLevel level, int expectedMs)
    {
        var coordinator = new MotionCoordinator();
        var main = new object();
        coordinator.UpdateOsPreference(true);
        coordinator.SetWindowVisibility(main, true);
        coordinator.SetUserQualityLevel(level);

        Assert.Equal(expectedMs, MotionProfile.ScaleDuration(MotionProfile.WindowResizeDuration, coordinator.EffectiveQuality));
    }
}
