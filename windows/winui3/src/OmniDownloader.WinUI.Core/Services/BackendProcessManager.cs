using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OmniDownloader.WinUI.Core.Services;

public enum BackendConnectionMode
{
    Disconnected,
    ExternalService,
    ManagedBundledProcess
}

/// <summary>
/// 本地无头核心下载引擎探测与生命周期管理器：
/// 在本地环回空闲端口静默拉起专属无头核心服务（OmniDownloader_Core.exe 或 omni_server.py --headless），
/// 并通过 Win32 Job Object（KILL_ON_JOB_CLOSE）与父进程监听双重绑定子进程树，确保退出或异常崩溃后绝不遗留残余进程。
/// </summary>
public sealed class BackendProcessManager : IDisposable
{
    public static readonly Version MinimumRequiredBackendVersion = new(1, 0, 0);

    private Process? _managedProcess;
    private IntPtr _jobHandle;
    private readonly object _lock = new();

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInfo
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInfoClass,
        ref JobObjectExtendedLimitInfo lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private string _statusNoteKey = string.Empty;
    private object[] _statusNoteArgs = Array.Empty<object>();
    private BackendConnectionMode _mode = BackendConnectionMode.Disconnected;
    private string _activeBaseUrl = "http://127.0.0.1:58000";
    private string _connectedVersion = string.Empty;
    private bool _isOutdatedBackend;
    private string _lastStatusNote = string.Empty;

    public BackendConnectionMode Mode { get { lock (_lock) return _mode; } private set { lock (_lock) _mode = value; } }
    public string ActiveBaseUrl { get { lock (_lock) return _activeBaseUrl; } private set { lock (_lock) _activeBaseUrl = value; } }
    public string ConnectedVersion { get { lock (_lock) return _connectedVersion; } private set { lock (_lock) _connectedVersion = value; } }
    public bool IsOutdatedBackend { get { lock (_lock) return _isOutdatedBackend; } private set { lock (_lock) _isOutdatedBackend = value; } }
    public string LastStatusNote { get { lock (_lock) return _lastStatusNote; } private set { lock (_lock) _lastStatusNote = value; } }

    private void SetStatusNote(string key, params object[] args)
    {
        var safeArgs = args ?? Array.Empty<object>();
        string formatted;
        if ((key == "已连接旧版引擎 v%s (建议更新或重连本地核心)" || key == "已连接旧版服务 v%s (缺少 1.7.63+ 普通浏览器登录修复)")
            && safeArgs.Length == 1 && safeArgs[0] is null)
        {
            formatted = LocalizationService.Instance.T(key, LocalizationService.Instance.T("未知"));
        }
        else
        {
            formatted = LocalizationService.Instance.T(key, safeArgs);
        }
        lock (_lock)
        {
            _statusNoteKey = key;
            _statusNoteArgs = safeArgs;
            _lastStatusNote = formatted;
        }
    }

    /// <summary>
    /// 按当前活动语言重新格式化最近一条引擎状态文案，确保运行时切换界面语言后标题栏同步更新。
    /// </summary>
    public string GetLocalizedStatusNote()
    {
        string key;
        object[] args;
        string last;
        lock (_lock)
        {
            key = _statusNoteKey;
            args = _statusNoteArgs;
            last = _lastStatusNote;
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            return last;
        }
        string formatted;
        if ((key == "已连接旧版引擎 v%s (建议更新或重连本地核心)" || key == "已连接旧版服务 v%s (缺少 1.7.63+ 普通浏览器登录修复)")
            && args.Length == 1 && args[0] is null)
        {
            formatted = LocalizationService.Instance.T(key, LocalizationService.Instance.T("未知"));
        }
        else
        {
            formatted = LocalizationService.Instance.T(key, args);
        }
        lock (_lock) { _lastStatusNote = formatted; }
        return formatted;
    }

    public async Task<bool> EnsureConnectedAsync(
        OmniApiClient apiClient,
        string configuredBaseUrl,
        bool autoStartIfOffline,
        CancellationToken ct = default,
        bool preferDedicatedManagedEngine = false)
    {
        var targetUrl = string.IsNullOrWhiteSpace(configuredBaseUrl)
            ? "http://127.0.0.1:58100"
            : configuredBaseUrl.Trim().TrimEnd('/');

        if (preferDedicatedManagedEngine && autoStartIfOffline && IsLocalLoopbackUrl(targetUrl))
        {
            if (HasRunningManagedProcess())
            {
                apiClient.UpdateBaseUrl(ActiveBaseUrl);
                var runningProbe = await TryProbeBackendAsync(apiClient, 1000, ct).ConfigureAwait(false);
                if (runningProbe.Reachable)
                {
                    Mode = BackendConnectionMode.ManagedBundledProcess;
                    ConnectedVersion = runningProbe.Version;
                    IsOutdatedBackend = !IsVersionAtLeast(runningProbe.Version, MinimumRequiredBackendVersion);
                    SetStatusNote("已连接本地核心引擎");
                    return true;
                }
            }

            var corePort = FindAvailablePort(TryExtractPort(targetUrl, 58100));
            var bundledCorePre = LocateSiblingCoreExe();
            if (bundledCorePre is not null)
                return await StartBundledCoreServerAsync(apiClient, bundledCorePre, corePort, ct).ConfigureAwait(false);
            var devLayout = LocateServerAndPython();
            if (devLayout is not null)
                return await StartManagedServerAsync(apiClient, devLayout.Value, corePort, ct).ConfigureAwait(false);
        }

        apiClient.UpdateBaseUrl(targetUrl);
        ActiveBaseUrl = apiClient.BaseUrl;
        IsOutdatedBackend = false;
        ConnectedVersion = string.Empty;

        // 1. 探测目标服务是否在线及其版本号
        var probe = await TryProbeBackendAsync(apiClient, 1000, ct).ConfigureAwait(false);
        if (probe.Reachable)
        {
            ConnectedVersion = probe.Version;
            var isManaged = HasRunningManagedProcess();
            var compatible = IsVersionAtLeast(probe.Version, MinimumRequiredBackendVersion);

            if (compatible || isManaged || !autoStartIfOffline || !IsLocalLoopbackUrl(ActiveBaseUrl))
            {
                Mode = isManaged ? BackendConnectionMode.ManagedBundledProcess : BackendConnectionMode.ExternalService;
                IsOutdatedBackend = !compatible;
                if (compatible)
                {
                    SetStatusNote(
                        isManaged ? "已启动本地核心引擎" : "已连接本地运行引擎 (%s)",
                        ActiveBaseUrl);
                }
                else
                {
                    SetStatusNote(
                        "已连接旧版引擎 v%s (建议更新或重连本地核心)",
                        string.IsNullOrWhiteSpace(probe.Version) ? null! : probe.Version);
                }
                return true;
            }

            Mode = BackendConnectionMode.ExternalService;
            IsOutdatedBackend = true;
            SetStatusNote("检测到旧版引擎 v%s 正在占用端口", probe.Version);
            return true;
        }

        if (!autoStartIfOffline || !IsLocalLoopbackUrl(ActiveBaseUrl))
        {
            Mode = BackendConnectionMode.Disconnected;
            SetStatusNote("未检测到运行中的本地引擎");
            return false;
        }

        // 2. 启动内置独立无头核心引擎 OmniDownloader_Core.exe 或仓库 omni_server.py --headless
        var port = FindAvailablePort(TryExtractPort(ActiveBaseUrl, 58100));
        var bundledCore = LocateSiblingCoreExe();
        if (bundledCore is not null)
            return await StartBundledCoreServerAsync(apiClient, bundledCore, port, ct).ConfigureAwait(false);
        var layout = LocateServerAndPython();
        if (layout is not null)
            return await StartManagedServerAsync(apiClient, layout.Value, port, ct).ConfigureAwait(false);

        Mode = BackendConnectionMode.Disconnected;
        SetStatusNote("未在本机找到核心引擎程序或 omni_server.py");
        return false;
    }

    private bool HasRunningManagedProcess()
    {
        lock (_lock)
        {
            try
            {
                return _managedProcess is { HasExited: false };
            }
            catch
            {
                return false;
            }
        }
    }

    private bool TryGetManagedExitCode(out int exitCode)
    {
        lock (_lock)
        {
            try
            {
                if (_managedProcess is { HasExited: true })
                {
                    exitCode = _managedProcess.ExitCode;
                    return true;
                }
            }
            catch
            {
            }
            exitCode = 0;
            return false;
        }
    }

    private void BindProcessToKillOnCloseJob(Process? proc)
    {
        if (proc is null || !OperatingSystem.IsWindows()) return;
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return;

            var info = new JobObjectExtendedLimitInfo();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            var size = (uint)Marshal.SizeOf<JobObjectExtendedLimitInfo>();
            if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, size) &&
                AssignProcessToJobObject(job, proc.Handle))
            {
                _jobHandle = job;
            }
            else
            {
                CloseHandle(job);
            }
        }
        catch
        {
        }
    }

    private async Task<bool> StartManagedServerAsync(
        OmniApiClient apiClient,
        (string PythonExe, string ServerScript, string WindowsDir) layout,
        int port,
        CancellationToken ct)
    {
        var stateDir = ResolveStateDir();
        try
        {
            lock (_lock)
            {
                StopManagedProcessInternal();
                var psi = new ProcessStartInfo
                {
                    FileName = layout.PythonExe,
                    Arguments = $"\"{layout.ServerScript}\" --headless --host 127.0.0.1 --port {port} --parent-pid {Environment.ProcessId}",
                    WorkingDirectory = layout.WindowsDir,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                };
                psi.Environment["PYTHONUTF8"] = "1";
                psi.Environment["PYTHONIOENCODING"] = "utf-8";
                psi.Environment["OMNI_STATE_DIR"] = stateDir;
                psi.Environment["OMNI_BUDGET_OWNER"] = Environment.ProcessId.ToString();
                psi.Environment["OMNI_HEADLESS"] = "1";
                _managedProcess = Process.Start(psi);
                BindProcessToKillOnCloseJob(_managedProcess);
            }
        }
        catch (Exception ex)
        {
            Mode = BackendConnectionMode.Disconnected;
            SetStatusNote("启动本地核心引擎失败 (%s)", ex.Message);
            return false;
        }

        if (!HasRunningManagedProcess() && !TryGetManagedExitCode(out _))
        {
            Mode = BackendConnectionMode.Disconnected;
            SetStatusNote("未能拉起本地核心引擎进程");
            return false;
        }

        return await WaitForManagedReadyAsync(apiClient, port, ct).ConfigureAwait(false);
    }

    private async Task<bool> StartBundledCoreServerAsync(
        OmniApiClient apiClient,
        string coreExePath,
        int port,
        CancellationToken ct)
    {
        var stateDir = ResolveStateDir();
        try
        {
            lock (_lock)
            {
                StopManagedProcessInternal();
                var psi = new ProcessStartInfo
                {
                    FileName = coreExePath,
                    Arguments = $"--host 127.0.0.1 --port {port} --parent-pid {Environment.ProcessId}",
                    WorkingDirectory = Path.GetDirectoryName(coreExePath) ?? AppContext.BaseDirectory,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                };
                psi.Environment["OMNI_PORT"] = port.ToString();
                psi.Environment["OMNI_STATE_DIR"] = stateDir;
                psi.Environment["OMNI_BUDGET_OWNER"] = Environment.ProcessId.ToString();
                psi.Environment["OMNI_HEADLESS"] = "1";
                _managedProcess = Process.Start(psi);
                BindProcessToKillOnCloseJob(_managedProcess);
            }
        }
        catch (Exception ex)
        {
            Mode = BackendConnectionMode.Disconnected;
            SetStatusNote("启动内置核心引擎失败 (%s)", ex.Message);
            return false;
        }

        return await WaitForManagedReadyAsync(apiClient, port, ct).ConfigureAwait(false);
    }

    private async Task<bool> WaitForManagedReadyAsync(OmniApiClient apiClient, int port, CancellationToken ct)
    {
        var launchedUrl = $"http://127.0.0.1:{port}";
        apiClient.UpdateBaseUrl(launchedUrl);
        ActiveBaseUrl = apiClient.BaseUrl;

        for (var i = 0; i < 60; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (TryGetManagedExitCode(out var exitCode))
            {
                Mode = BackendConnectionMode.Disconnected;
                SetStatusNote("伴随服务启动后提前退出 (Code %d)", exitCode);
                return false;
            }
            var probe = await TryProbeBackendAsync(apiClient, 1200, ct).ConfigureAwait(false);
            if (probe.Reachable)
            {
                Mode = BackendConnectionMode.ManagedBundledProcess;
                ConnectedVersion = probe.Version;
                IsOutdatedBackend = !IsVersionAtLeast(probe.Version, MinimumRequiredBackendVersion);
                SetStatusNote("已启动本地伴随引擎 (%s)", ActiveBaseUrl);
                return true;
            }
            var delayMs = i < 8 ? 100 : (i < 20 ? 150 : 250);
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }

        Mode = BackendConnectionMode.Disconnected;
        SetStatusNote("等待伴随引擎就绪超时");
        return false;
    }

    private static string ResolveStateDir()
    {
        var stateDir = Environment.GetEnvironmentVariable("OMNI_STATE_DIR");
        return !string.IsNullOrWhiteSpace(stateDir)
            ? stateDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmniDownloader");
    }

    public static bool IsVersionAtLeast(string? versionText, Version minimum)
    {
        var parsed = ParseSemanticVersion(versionText);
        return parsed is not null && parsed >= minimum;
    }

    public static Version? ParseSemanticVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Regex.Match(raw.Trim(), @"v?(\d+)\.(\d+)\.(\d+)");
        if (!m.Success) return null;
        if (int.TryParse(m.Groups[1].Value, out var major) &&
            int.TryParse(m.Groups[2].Value, out var minor) &&
            int.TryParse(m.Groups[3].Value, out var patch))
        {
            return new Version(major, minor, patch);
        }
        return null;
    }

    private static string ReadLocalScriptVersion(string windowsDir)
    {
        try
        {
            var featureFile = Path.Combine(windowsDir, "engine", "service_features.py");
            if (File.Exists(featureFile))
            {
                var content = File.ReadAllText(featureFile);
                var m = Regex.Match(content, @"VERSION\s*=\s*['""]([^'""]+)['""]");
                if (m.Success) return m.Groups[1].Value;
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    private static async Task<(bool Reachable, string Version)> TryProbeBackendAsync(
        OmniApiClient apiClient,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            var settings = await apiClient.GetSettingsAsync(timeoutCts.Token).ConfigureAwait(false);

            // 新版 /api/settings 直接附带 version，避免启动时触发 /api/platforms 导入 1800+ yt-dlp 提取器
            var version = settings?.Version ?? string.Empty;
            if (string.IsNullOrWhiteSpace(version))
            {
                try
                {
                    var catalog = await apiClient.GetPlatformCatalogAsync(timeoutCts.Token).ConfigureAwait(false);
                    version = catalog.Version ?? string.Empty;
                }
                catch
                {
                }
            }
            return (true, version);
        }
        catch
        {
            return (false, string.Empty);
        }
    }

    private static bool IsLocalLoopbackUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static int TryExtractPort(string url, int fallback)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Port > 0 ? uri.Port : fallback;
    }

    private static int FindAvailablePort(int startPort)
    {
        for (var port = Math.Clamp(startPort, 1024, 65000); port < 65500; port++)
        {
            try
            {
                using var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                return port;
            }
            catch
            {
                // 端口已被占用，尝试下一个
            }
        }
        return startPort;
    }

    private static (string PythonExe, string ServerScript, string WindowsDir)? LocateServerAndPython()
    {
        var probeRoots = new[]
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        foreach (var start in probeRoots)
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; depth < 10 && dir is not null; depth++, dir = dir.Parent)
            {
                // 场景 A：就在 windows/ 或其子目录下
                var directServer = Path.Combine(dir.FullName, "omni_server.py");
                if (File.Exists(directServer))
                {
                    var repoRoot = dir.Parent?.FullName ?? dir.FullName;
                    var py = FindPythonExecutable(repoRoot, dir.FullName);
                    if (py is not null) return (py, directServer, dir.FullName);
                }

                // 场景 B：在仓库根目录，下层存在 windows/omni_server.py
                var windowsSub = Path.Combine(dir.FullName, "windows");
                var subServer = Path.Combine(windowsSub, "omni_server.py");
                if (File.Exists(subServer))
                {
                    var py = FindPythonExecutable(dir.FullName, windowsSub);
                    if (py is not null) return (py, subServer, windowsSub);
                }
            }
        }

        return null;
    }

    private static string? LocateSiblingCoreExe()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 4 && baseDir is not null; depth++, baseDir = baseDir.Parent)
        {
            var direct = Path.Combine(baseDir.FullName, "OmniDownloader_Core.exe");
            if (File.Exists(direct)) return direct;

            var sibling = Path.Combine(baseDir.FullName, "OmniDownloader_Core", "OmniDownloader_Core.exe");
            if (File.Exists(sibling)) return sibling;
        }
        return null;
    }

    private static string? FindPythonExecutable(string repoRoot, string windowsDir)
    {
        var candidates = new[]
        {
            Path.Combine(repoRoot, ".venv", "Scripts", "python.exe"),
            Path.Combine(windowsDir, ".venv", "Scripts", "python.exe")
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exe = Path.Combine(segment.Trim(), "python.exe");
                if (File.Exists(exe)) return exe;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>
    /// 在桌面端关闭时彻底结束关联的核心引擎与全部子进程树（包含未结束的 FFmpeg 与登录浏览器实例）
    /// </summary>
    public async Task ShutdownAllAssociatedAsync(OmniApiClient? apiClient, bool stopAssociatedBackend = true)
    {
        if (stopAssociatedBackend && apiClient is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));
                await apiClient.ShutdownBackendAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // 本地引擎可能尚未监听或已退出
            }

            Process? procSnapshot;
            lock (_lock)
            {
                procSnapshot = _managedProcess;
            }
            if (procSnapshot is not null)
            {
                try
                {
                    if (!procSnapshot.HasExited)
                    {
                        await Task.Run(() => procSnapshot.WaitForExit(500)).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        }

        lock (_lock)
        {
            StopManagedProcessInternal();
            Mode = BackendConnectionMode.Disconnected;
        }
    }

    public async Task<bool> RestartManagedAsync(
        OmniApiClient apiClient,
        string configuredBaseUrl,
        CancellationToken ct = default)
    {
        if (Mode != BackendConnectionMode.ManagedBundledProcess && !HasRunningManagedProcess())
        {
            return false;
        }

        await ShutdownAllAssociatedAsync(apiClient, stopAssociatedBackend: true).ConfigureAwait(false);
        await Task.Delay(250, ct).ConfigureAwait(false);
        return await EnsureConnectedAsync(
            apiClient,
            configuredBaseUrl,
            autoStartIfOffline: true,
            ct: ct,
            preferDedicatedManagedEngine: true).ConfigureAwait(false);
    }

    private void StopManagedProcessInternal()
    {
        if (_managedProcess is not null)
        {
            try
            {
                if (!_managedProcess.HasExited)
                {
                    _managedProcess.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
            finally
            {
                try { _managedProcess.Dispose(); } catch { }
                _managedProcess = null;
            }
        }

        if (_jobHandle != IntPtr.Zero)
        {
            try { CloseHandle(_jobHandle); } catch { }
            _jobHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            StopManagedProcessInternal();
            Mode = BackendConnectionMode.Disconnected;
        }
    }
}
