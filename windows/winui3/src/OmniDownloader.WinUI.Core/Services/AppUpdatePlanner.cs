using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace OmniDownloader.WinUI.Core.Services;

/// <summary>
/// 客户端版本比对、安装包完整性/SHA-256 校验、暂存解包及脱壳更新脚本生成逻辑。
/// </summary>
public static partial class AppUpdatePlanner
{
    private static readonly Regex SemVerRegex = MySemVerRegex();
    private static readonly Regex Sha256LineRegex = MySha256LineRegex();
    private const string ReleasePrefix = "https://github.com/baishu136/OmniDownloader/releases/download/";

    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)$", RegexOptions.Compiled)]
    private static partial Regex MySemVerRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.Compiled)]
    private static partial Regex MySha256LineRegex();

    public static string GetCurrentAppVersionString()
    {
        var ver = Assembly.GetEntryAssembly()?.GetName().Version
            ?? Assembly.GetExecutingAssembly().GetName().Version
            ?? new Version(1, 7, 65, 0);
        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
    }

    public static bool TryParseVersion(string? raw, out (int Major, int Minor, int Patch) parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var m = SemVerRegex.Match(raw.Trim());
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out var major)
            || !int.TryParse(m.Groups[2].Value, out var minor)
            || !int.TryParse(m.Groups[3].Value, out var patch)) return false;
        parsed = (major, minor, patch);
        return true;
    }

    public static bool IsNewerVersion(string? current, string? candidate)
    {
        if (!TryParseVersion(candidate, out var c)) return false;
        if (!TryParseVersion(current, out var cur)) return true;
        if (c.Major != cur.Major) return c.Major > cur.Major;
        if (c.Minor != cur.Minor) return c.Minor > cur.Minor;
        return c.Patch > cur.Patch;
    }

    public static bool IsAllowedReleaseDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsoluteUri.StartsWith(ReleasePrefix, StringComparison.Ordinal);
    }

    public static string? ParseSha256Sums(string? content, string? assetName)
    {
        if (string.IsNullOrWhiteSpace(content) || string.IsNullOrWhiteSpace(assetName)) return null;
        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Sha256LineRegex.Match(rawLine.Trim());
            if (!m.Success) continue;
            var fileToken = m.Groups[2].Value.Trim().Split(['/', '\\']).LastOrDefault();
            if (string.Equals(fileToken, assetName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return m.Groups[1].Value.ToLowerInvariant();
            }
        }
        return null;
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static bool ShouldRunPeriodicCheck(string? lastCheckedUtcIso, TimeSpan interval, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(lastCheckedUtcIso)) return true;
        if (!DateTimeOffset.TryParse(lastCheckedUtcIso, out var last)) return true;
        return nowUtc - last >= interval;
    }

    public static bool CanApplyInPlaceUpdate(string? appDirectory)
    {
        if (string.IsNullOrWhiteSpace(appDirectory)) return false;
        return File.Exists(Path.Combine(appDirectory, "OmniDownloader_WinUI.exe"))
            && File.Exists(Path.Combine(appDirectory, "OmniDownloader_Core", "OmniDownloader_Core.exe"));
    }

    public static (bool Valid, string Reason) ValidatePortableZipArchive(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            return (false, LocalizationService.Instance.T("更新压缩包不存在"));
        }

        using var archive = ZipFile.OpenRead(zipPath);
        var hasWinUi = false;
        var hasCore = false;
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Contains("..", StringComparison.Ordinal))
            {
                return (false, LocalizationService.Instance.T("更新包包含非法路径：%s", entry.FullName));
            }
            if (string.Equals(normalized, "OmniDownloader/OmniDownloader_WinUI.exe", StringComparison.OrdinalIgnoreCase))
            {
                hasWinUi = true;
            }
            if (string.Equals(normalized, "OmniDownloader/OmniDownloader_Core/OmniDownloader_Core.exe", StringComparison.OrdinalIgnoreCase))
            {
                hasCore = true;
            }
        }
        if (!hasWinUi || !hasCore)
        {
            return (false, LocalizationService.Instance.T("更新包缺少 OmniDownloader_WinUI.exe 或 OmniDownloader_Core.exe"));
        }
        return (true, string.Empty);
    }

    public static string StagePortableArchive(string zipPath, string stageRoot)
    {
        var (valid, reason) = ValidatePortableZipArchive(zipPath);
        if (!valid) throw new InvalidOperationException(reason);

        if (Directory.Exists(stageRoot))
        {
            Directory.Delete(stageRoot, recursive: true);
        }
        Directory.CreateDirectory(stageRoot);

        var fullRoot = Path.GetFullPath(stageRoot);
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrEmpty(entry.Name) || normalized.EndsWith('/'))
            {
                continue;
            }
            var destPath = Path.GetFullPath(Path.Combine(fullRoot, normalized));
            if (!destPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(LocalizationService.Instance.T("越界路径：%s", entry.FullName));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            entry.ExtractToFile(destPath, overwrite: true);
        }

        var stagedApp = Path.Combine(fullRoot, "OmniDownloader");
        if (!CanApplyInPlaceUpdate(stagedApp))
        {
            throw new InvalidOperationException(LocalizationService.Instance.T("解压后的目录缺少核心启动文件"));
        }
        return stagedApp;
    }

    public static string BuildInPlaceUpdaterScript(
        int winuiPid,
        string stagedAppDir,
        string targetAppDir,
        string backupDir,
        string logPath)
    {
        static string Q(string p) => "'" + p.Replace("'", "''") + "'";
        return $$"""
$ErrorActionPreference = "Stop"
$winuiPid = {{winuiPid}}
$staged = {{Q(stagedAppDir)}}
$target = {{Q(targetAppDir)}}
$prefix = ($target.TrimEnd('\','/') + '\')
$backup = {{Q(backupDir)}}
$logFile = {{Q(logPath)}}

function Write-Log([string]$msg) {
    $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $msg"
    Add-Content -LiteralPath $logFile -Value $line -Encoding UTF8
}

try {
    Write-Log "Updater started for PID=$winuiPid -> $target"
    for ($i = 0; $i -lt 90; $i++) {
        $aliveWin = Get-Process -Id $winuiPid -ErrorAction SilentlyContinue
        $aliveAny = Get-Process -Name "OmniDownloader_WinUI","OmniDownloader_Core" -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) }
        if (-not $aliveWin -and -not $aliveAny) { break }
        Start-Sleep -Milliseconds 350
    }
    $stillRunning = Get-Process -Name "OmniDownloader_WinUI","OmniDownloader_Core" -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) }
    if ($stillRunning) {
        throw "Old client processes still holding file handles after timeout"
    }

    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }
    New-Item -ItemType Directory -Path $backup -Force | Out-Null

    $stagedFiles = Get-ChildItem -LiteralPath $staged -Recurse -File
    foreach ($file in $stagedFiles) {
        $rel = $file.FullName.Substring($staged.Length).TrimStart('\','/')
        $dstFile = Join-Path $target $rel
        if (Test-Path -LiteralPath $dstFile) {
            $bakFile = Join-Path $backup $rel
            New-Item -ItemType Directory -Path (Split-Path -Parent $bakFile) -Force | Out-Null
            Copy-Item -LiteralPath $dstFile -Destination $bakFile -Force
        }
    }

    try {
        Get-ChildItem -LiteralPath $staged -Force | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $target -Recurse -Force }
        Write-Log "Replaced $($stagedFiles.Count) files cleanly"
    } catch {
        Write-Log "Copy failed, rolling back: $_"
        if (Test-Path -LiteralPath $backup) {
            Get-ChildItem -LiteralPath $backup -Force | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $target -Recurse -Force -ErrorAction SilentlyContinue }
        }
        throw
    }

    Start-Process -FilePath (Join-Path $target "OmniDownloader_WinUI.exe") -WorkingDirectory $target | Out-Null
    Write-Log "Relaunched updated client successfully"
    Get-ChildItem -LiteralPath (Split-Path -Parent $backup) -Directory -Filter 'backup-*' |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip 2 |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
} catch {
    Write-Log "Updater fatal error: $_"
    exit 1
}
""";
    }
}
