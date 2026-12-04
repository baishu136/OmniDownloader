using System.Security.Cryptography;
using System.Text;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 生成按运行目录与状态目录作用域隔离的单实例命名（互斥量与跨进程唤醒事件），
/// 防止「最小化到托盘后再次启动」产生第二个客户端进程，同时隔离测试夹具环境。
/// </summary>
public static class SingleInstanceNaming
{
    /// <summary>
    /// 基于状态目录、可执行文件路径及当前窗口桌面名称构建单实例互斥锁与唤醒事件名称。
    /// 隔离桌面（非 Default，例如自动化沙盒桌面）不会与用户真实 Default 桌面争抢单实例锁。
    /// </summary>
    public static (string MutexName, string WakeEventName) BuildLockKeys(
        string? stateDirectory = null,
        string? executablePath = null)
        => BuildLockKeys(stateDirectory, executablePath, desktopName: null);

    public static (string MutexName, string WakeEventName) BuildLockKeys(
        string? stateDirectory,
        string? executablePath,
        string? desktopName)
    {
        var dir = string.IsNullOrWhiteSpace(stateDirectory)
            ? Environment.GetEnvironmentVariable("OMNI_STATE_DIR")
            : stateDirectory;

        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OmniDownloader");
        }

        var exe = string.IsNullOrWhiteSpace(executablePath)
            ? (Environment.ProcessPath ?? AppContext.BaseDirectory)
            : executablePath;

        var normDir = NormalizeToken(dir);
        var normExe = NormalizeToken(exe);
        var resolvedDesktop = desktopName is null ? GetCurrentThreadDesktopName() : desktopName;
        var normDesktop = NormalizeToken(resolvedDesktop ?? string.Empty);
        var seed = string.IsNullOrEmpty(normDesktop) || normDesktop == "default"
            ? $"{normDir}|{normExe}"
            : $"{normDir}|{normExe}|desktop:{normDesktop}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..24];
        return ($"Local\\OmniDownloader_WinUI_Mtx_{hash}", $"Local\\OmniDownloader_WinUI_Wake_{hash}");
    }

    /// <summary>
    /// 查询当前线程所属的 Win32 桌面名称（常规用户交互桌面通常为 "Default"）。
    /// </summary>
    public static string? GetCurrentThreadDesktopName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var desktop = GetThreadDesktop(GetCurrentThreadId());
            if (desktop == 0)
            {
                return null;
            }

            const int UoiName = 2;
            const int ErrorInsufficientBuffer = 122;
            var buffer = new byte[256];
            if (!GetUserObjectInformationW(desktop, UoiName, buffer, buffer.Length, out var needed))
            {
                if (System.Runtime.InteropServices.Marshal.GetLastWin32Error() != ErrorInsufficientBuffer
                    || needed <= 0
                    || needed > 4096)
                {
                    return null;
                }

                buffer = new byte[needed];
                if (!GetUserObjectInformationW(desktop, UoiName, buffer, buffer.Length, out needed))
                {
                    return null;
                }
            }

            var length = Math.Min(needed, buffer.Length);
            if (length <= 0)
            {
                return null;
            }

            return Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0').Trim();
        }
        catch
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetThreadDesktop(uint dwThreadId);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(
        nint hObj,
        int nIndex,
        byte[]? pvInfo,
        int nLength,
        out int lpnLengthNeeded);

    private static string NormalizeToken(string raw)
    {
        try
        {
            return Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        }
        catch
        {
            return raw.Trim().ToUpperInvariant();
        }
    }
}
