using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;

namespace OmniDownloader.WinUI.Services;

/// <summary>
/// 客户端安装包下载、SHA-256 校验、暂存提取与脱壳原位更新启动器。
/// </summary>
public sealed class AppUpdateService
{
    public static string GetUpdatesRootDirectory()
    {
        var baseDir = Environment.GetEnvironmentVariable("OMNI_STATE_DIR");
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OmniDownloader");
        }
        return Path.Combine(baseDir, "updates");
    }

    private static HttpClient CreateHttpClient(string? proxyUrl)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        if (!string.IsNullOrWhiteSpace(proxyUrl) && Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var proxyUri))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxyUri);
        }
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"OmniDownloader-WinUI/{AppUpdatePlanner.GetCurrentAppVersionString()}");
        return client;
    }

    public async Task<(string ArchivePath, string StagedAppDirectory)> DownloadVerifyAndStageAsync(
        ReleaseUpdateInfo release,
        string? proxyUrl,
        IProgress<double>? progressPercent,
        CancellationToken ct)
    {
        if (!AppUpdatePlanner.IsAllowedReleaseDownloadUrl(release.Url))
        {
            throw new InvalidOperationException("更新包下载地址不在受信任的 GitHub Release 路径内");
        }

        if (!AppUpdatePlanner.TryParseVersion(release.Version, out var v))
            throw new InvalidOperationException("更新版本号无效");
        var version = $"{v.Major}.{v.Minor}.{v.Patch}";
        var updatesDir = GetUpdatesRootDirectory();
        Directory.CreateDirectory(updatesDir);

        var fileName = string.IsNullOrWhiteSpace(release.AssetName)
            ? $"OmniDownloader-{version}-Windows-x64.zip"
            : Path.GetFileName(release.AssetName);
        var zipPath = Path.Combine(updatesDir, fileName);
        var partPath = zipPath + ".part";
        var stageRoot = Path.Combine(updatesDir, $"stage-{version}");

        using var http = CreateHttpClient(proxyUrl);

        var expectedSha = release.Sha256?.Trim().ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrEmpty(expectedSha) && AppUpdatePlanner.IsAllowedReleaseDownloadUrl(release.Sha256Url))
        {
            var sumsText = await http.GetStringAsync(release.Sha256Url, ct).ConfigureAwait(false);
            expectedSha = AppUpdatePlanner.ParseSha256Sums(sumsText, fileName) ?? string.Empty;
        }
        if (string.IsNullOrEmpty(expectedSha))
        {
            throw new InvalidOperationException("发布页未提供匹配的 SHA-256 校验值，出于安全考虑已中止应用");
        }

        // 若本地已有同名完整更新包且 SHA-256 一致，则直接复用免重复下载
        if (!File.Exists(zipPath) ||
            !string.Equals(AppUpdatePlanner.ComputeFileSha256(zipPath), expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            using var resp = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var totalBytes = resp.Content.Headers.ContentLength ?? (release.Size > 0 ? release.Size : -1);

            await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var local = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long received = 0;
                    int lastReportedPct = -1;
                    long lastReportTicks = 0;
                    int read;
                    while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        received += read;
                        if (totalBytes > 0 && progressPercent is not null)
                        {
                            var pct = Math.Clamp(received * 100.0 / totalBytes, 0, 99);
                            var pctInt = (int)Math.Floor(pct);
                            var now = Environment.TickCount64;
                            if (pctInt != lastReportedPct && (now - lastReportTicks >= 100 || lastReportedPct < 0))
                            {
                                lastReportedPct = pctInt;
                                lastReportTicks = now;
                                progressPercent.Report(pct);
                            }
                        }
                    }
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            }

            var actualSha = AppUpdatePlanner.ComputeFileSha256(partPath);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(partPath); } catch { }
                throw new InvalidOperationException("更新包 SHA-256 校验未通过，文件可能已损坏");
            }
            File.Move(partPath, zipPath, overwrite: true);
        }

        progressPercent?.Report(100);
        var stagedAppDir = AppUpdatePlanner.StagePortableArchive(zipPath, stageRoot);
        return (zipPath, stagedAppDir);
    }

    public static bool TryLaunchInPlaceUpdater(string stagedAppDirectory)
    {
        var currentDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/');
        if (!AppUpdatePlanner.CanApplyInPlaceUpdate(currentDir))
        {
            return false;
        }

        var updatesDir = GetUpdatesRootDirectory();
        Directory.CreateDirectory(updatesDir);
        var scriptPath = Path.Combine(updatesDir, "apply_update.ps1");
        var backupDir = Path.Combine(updatesDir, $"backup-{DateTime.Now:yyyyMMdd-HHmmss}");
        var logPath = Path.Combine(updatesDir, "updater.log");
        var script = AppUpdatePlanner.BuildInPlaceUpdaterScript(
            Environment.ProcessId,
            stagedAppDirectory,
            currentDir,
            backupDir,
            logPath);
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            WorkingDirectory = updatesDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(psi);
        return true;
    }
}
