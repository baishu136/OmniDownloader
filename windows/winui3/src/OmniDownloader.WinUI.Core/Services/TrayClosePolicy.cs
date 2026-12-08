namespace OmniDownloader.WinUI.Core.Services;

public enum TrayHideDisposition
{
    HideToTray,
    MinimizeToTaskbarWithWarning
}

/// <summary>
/// 托盘隐藏守卫策略：仅当 Shell_NotifyIconW 确实已注册成功时才允许隐藏主窗口到托盘，
/// 否则改用常规最小化并提示用户，防止既无托盘图标又隐藏任务栏入口导致用户无法唤回应用。
/// </summary>
public static class TrayClosePolicy
{
    public static TrayHideDisposition ResolveHideDisposition(bool isTrayIconRegistered)
        => isTrayIconRegistered
            ? TrayHideDisposition.HideToTray
            : TrayHideDisposition.MinimizeToTaskbarWithWarning;
}
