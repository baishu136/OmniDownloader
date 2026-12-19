using System.IO.Compression;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class AppUpdatePlannerTests
{
    [Theory]
    [InlineData("../1.2.3")]
    [InlineData("1.2.3/../../escaped")]
    [InlineData("999999999999999999.2.3")]
    [InlineData("1.2.3\\payload")]
    public void InvalidVersionIsRejectedWithoutThrowing(string raw)
    {
        Assert.False(AppUpdatePlanner.TryParseVersion(raw, out _));
    }

    [Fact]
    public void UpdateScriptCopiesLiteralPathsAndPrunesOnlyAfterRelaunch()
    {
        var script = AppUpdatePlanner.BuildInPlaceUpdaterScript(123, @"C:\stage[a]", @"C:\app[a]", @"C:\updates\backup-1", @"C:\updates\log");
        Assert.DoesNotContain("Copy-Item -Path", script);
        Assert.Contains("Get-ChildItem -LiteralPath $staged -Force", script);
        Assert.Contains("Get-ChildItem -LiteralPath $backup -Force", script);
        Assert.Contains("Select-Object -Skip 2", script);
        Assert.True(script.IndexOf("Relaunched updated client successfully", StringComparison.Ordinal)
            < script.IndexOf("Select-Object -Skip 2", StringComparison.Ordinal));
    }

    [Fact]
    public void VersionAndReleaseUrlValidation_EnforceMonotonicGitHubOrigin()
    {
        Assert.True(AppUpdatePlanner.IsNewerVersion("1.7.65", "v1.7.66"));
        Assert.True(AppUpdatePlanner.IsNewerVersion("1.7.65", "2.0.0"));
        Assert.False(AppUpdatePlanner.IsNewerVersion("1.7.65", "1.7.65"));
        Assert.False(AppUpdatePlanner.IsNewerVersion("1.7.65", "1.7.64"));
        Assert.False(AppUpdatePlanner.IsNewerVersion("1.7.65", "invalid"));

        Assert.True(AppUpdatePlanner.IsAllowedReleaseDownloadUrl(
            "https://github.com/baishu136/OmniDownloader/releases/download/v1.7.66/OmniDownloader-1.7.66-Windows-x64.zip"));
        Assert.False(AppUpdatePlanner.IsAllowedReleaseDownloadUrl(
            "http://github.com/baishu136/OmniDownloader/releases/download/v1.7.66/OmniDownloader-1.7.66-Windows-x64.zip"));
        Assert.False(AppUpdatePlanner.IsAllowedReleaseDownloadUrl(
            "https://evil.example/baishu136/OmniDownloader/releases/download/v1.7.66/app.zip"));
    }

    [Fact]
    public void Sha256SumsAndPeriodicCheck_ParseAndThrottleCorrectly()
    {
        var digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var sums = $"{digest}  *OmniDownloader-1.7.66-Windows-x64.zip\nfefefefe  other.zip\n";
        Assert.Equal(digest, AppUpdatePlanner.ParseSha256Sums(sums, "OmniDownloader-1.7.66-Windows-x64.zip"));
        Assert.Null(AppUpdatePlanner.ParseSha256Sums(sums, "missing.zip"));

        var now = new DateTimeOffset(2026, 12, 5, 22, 0, 0, TimeSpan.Zero);
        Assert.True(AppUpdatePlanner.ShouldRunPeriodicCheck(string.Empty, TimeSpan.FromHours(12), now));
        Assert.True(AppUpdatePlanner.ShouldRunPeriodicCheck("2026-12-05T09:59:00Z", TimeSpan.FromHours(12), now));
        Assert.False(AppUpdatePlanner.ShouldRunPeriodicCheck("2026-12-05T14:00:00Z", TimeSpan.FromHours(12), now));
    }

    [Fact]
    public void PortableZipValidationAndStaging_EnforcesRequiredLayoutAndBlocksZipSlip()
    {
        var root = Path.Combine(Path.GetTempPath(), "omni-upd-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var validZip = Path.Combine(root, "valid.zip");
            using (var z = ZipFile.Open(validZip, ZipArchiveMode.Create))
            {
                WriteEntry(z, "OmniDownloader/OmniDownloader_WinUI.exe", "winui");
                WriteEntry(z, "OmniDownloader/OmniDownloader_Core/OmniDownloader_Core.exe", "core");
            }
            var (ok, reason) = AppUpdatePlanner.ValidatePortableZipArchive(validZip);
            Assert.True(ok, reason);

            var stageDir = Path.Combine(root, "stage");
            var appDir = AppUpdatePlanner.StagePortableArchive(validZip, stageDir);
            Assert.True(AppUpdatePlanner.CanApplyInPlaceUpdate(appDir));

            var script = AppUpdatePlanner.BuildInPlaceUpdaterScript(1234, appDir, @"C:\Apps\OmniDownloader", Path.Combine(root, "bak"), Path.Combine(root, "upd.log"));
            Assert.Contains("StartsWith($prefix", script);
            Assert.Contains("OmniDownloader_WinUI.exe", script);

            var maliciousZip = Path.Combine(root, "slip.zip");
            using (var z = ZipFile.Open(maliciousZip, ZipArchiveMode.Create))
            {
                WriteEntry(z, "../escaped.txt", "x");
                WriteEntry(z, "OmniDownloader/OmniDownloader_WinUI.exe", "winui");
                WriteEntry(z, "OmniDownloader/OmniDownloader_Core/OmniDownloader_Core.exe", "core");
            }
            Assert.False(AppUpdatePlanner.ValidatePortableZipArchive(maliciousZip).Valid);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        static void WriteEntry(ZipArchive archive, string entryName, string content)
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
    }

    [Fact]
    public void AutoUpdateToggles_PersistAndRoundTripInLocalState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "omni-upd-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var svc = new LocalStateService(dir))
            {
                Assert.True(svc.Current.AutoCheckAppUpdates);
                Assert.True(svc.Current.AutoUpdateEngine);
                svc.Current.AutoCheckAppUpdates = false;
                svc.Current.AutoUpdateEngine = false;
                svc.Current.LastAppUpdateCheckUtc = "2026-12-05T12:00:00Z";
                svc.Save();
            }

            using var reloaded = new LocalStateService(dir);
            Assert.False(reloaded.Current.AutoCheckAppUpdates);
            Assert.False(reloaded.Current.AutoUpdateEngine);
            Assert.Equal("2026-12-05T12:00:00Z", reloaded.Current.LastAppUpdateCheckUtc);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
