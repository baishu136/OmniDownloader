using System.Security.Cryptography;
using System.Text;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 生成按运行目录与状态目录作用域隔离的单实例命名（互斥量与跨进程唤醒事件），
/// 防止「最小化到托盘后再次启动」产生第二个客户端进程，同时隔离测试夹具环境。
/// </summary>
public static class SingleInstanceNaming
{
    public static (string MutexName, string WakeEventName) BuildLockKeys(
        string? stateDirectory = null,
        string? executablePath = null)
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
        var seed = $"{normDir}|{normExe}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..24];
        return ($"Local\\OmniDownloader_WinUI_Mtx_{hash}", $"Local\\OmniDownloader_WinUI_Wake_{hash}");
    }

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
