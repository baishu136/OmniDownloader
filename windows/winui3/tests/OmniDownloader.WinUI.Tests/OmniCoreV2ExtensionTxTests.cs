using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

/// <summary>
/// OmniCore V2 阶段 5 Windows 组件事务安装、兼容性检查、SHA-256 失败不破坏旧版、原子回滚与中断恢复测试。
/// </summary>
public sealed class OmniCoreV2ExtensionTxTests : IDisposable
{
    private readonly string _tempDir;

    public OmniCoreV2ExtensionTxTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "omni_v2_comp_tx_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class MapHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _map;
        public MapHttpHandler(Dictionary<string, byte[]> map) => _map = map;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (_map.TryGetValue(url, out var bytes))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public void CheckCompatibility_RejectsNewerMinAppVersionAndWrongArch()
    {
        var future = new ComponentRegistryItem { Id = "c1", MinAppVersion = "9.0.0", Arch = "win-x64" };
        Assert.False(ComponentRegistryService.CheckCompatibility(future, "1.7.65", "win-x64").Compatible);

        var wrongArch = new ComponentRegistryItem { Id = "c2", MinAppVersion = "1.7.65", Arch = "win-arm64" };
        Assert.False(ComponentRegistryService.CheckCompatibility(wrongArch, "1.7.65", "win-x64").Compatible);

        var ok = new ComponentRegistryItem { Id = "c3", MinAppVersion = "1.7.65", Arch = "any" };
        Assert.True(ComponentRegistryService.CheckCompatibility(ok, "1.7.65", "win-x64").Compatible);
    }

    [Fact]
    public async Task TransactionalInstall_HashFailurePreservesActive_RollbackRestoresPrevious_AndCrashRecoveryCleansStaging()
    {
        var v1Bytes = Encoding.UTF8.GetBytes("binary-v1-payload");
        var v2Bytes = Encoding.UTF8.GetBytes("binary-v2-payload");
        var badV3Bytes = Encoding.UTF8.GetBytes("tampered-v3-payload");

        var handler = new MapHttpHandler(new Dictionary<string, byte[]>
        {
            ["https://cdn.example.com/tool-1.0.bin"] = v1Bytes,
            ["https://cdn.example.com/tool-2.0.bin"] = v2Bytes,
            ["https://cdn.example.com/tool-3.0.bin"] = badV3Bytes,
        });
        var svc = new ComponentRegistryService(new HttpClient(handler), _tempDir);

        // 1. 安装 v1.0.0
        var itemV1 = new ComponentRegistryItem
        {
            Id = "demo-tool",
            Name = "Demo Tool",
            Version = "1.0.0",
            MinAppVersion = "1.7.65",
            Arch = "win-x64",
            EntryPoint = "tool.bin",
            Status = "available",
            Sha256 = Sha256Hex(v1Bytes),
            Urls = new() { "https://cdn.example.com/tool-1.0.bin" }
        };
        var entry1 = await svc.DownloadAndInstallAsync(itemV1, hostAppVersion: "1.7.65", hostArch: "win-x64");
        Assert.True(File.Exists(entry1));
        Assert.Equal("1.0.0", svc.GetComponentVersionHistory("demo-tool")?.ActiveVersion);

        // 2. 更新到 v2.0.0（v1.0.0 仍完整保留供回滚与运行中任务使用）
        var itemV2 = new ComponentRegistryItem
        {
            Id = "demo-tool",
            Name = "Demo Tool",
            Version = "2.0.0",
            MinAppVersion = "1.7.65",
            Arch = "win-x64",
            EntryPoint = "tool.bin",
            Status = "available",
            Sha256 = Sha256Hex(v2Bytes),
            Urls = new() { "https://cdn.example.com/tool-2.0.bin" }
        };
        var entry2 = await svc.DownloadAndInstallAsync(itemV2, hostAppVersion: "1.7.65", hostArch: "win-x64");
        Assert.True(File.Exists(entry1));
        Assert.True(File.Exists(entry2));
        Assert.Equal("2.0.0", svc.GetComponentVersionHistory("demo-tool")?.ActiveVersion);

        // 3. 篡改哈希的 v3.0.0 被拒绝，活动版本仍为 2.0.0 且无 .staging-* 残留
        var badV3 = new ComponentRegistryItem
        {
            Id = "demo-tool",
            Name = "Demo Tool",
            Version = "3.0.0",
            MinAppVersion = "1.7.65",
            Arch = "win-x64",
            EntryPoint = "tool.bin",
            Status = "available",
            Sha256 = new string('0', 64),
            Urls = new() { "https://cdn.example.com/tool-3.0.bin" }
        };
        await Assert.ThrowsAsync<OmniCodedException>(() => svc.DownloadAndInstallAsync(badV3, hostAppVersion: "1.7.65", hostArch: "win-x64"));
        Assert.Equal("2.0.0", svc.GetComponentVersionHistory("demo-tool")?.ActiveVersion);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_tempDir, "demo-tool"), ".staging-*"));

        // 4. 原子回滚到 v1.0.0
        var rb = svc.RollbackComponent("demo-tool");
        Assert.Equal("2.0.0", rb.FromVersion);
        Assert.Equal("1.0.0", rb.RolledBackToVersion);
        Assert.Equal(entry1, rb.EntryPoint);
        Assert.Equal("1.0.0", svc.GetComponentVersionHistory("demo-tool")?.ActiveVersion);

        // 5. 模拟异常崩溃遗留 .staging-* 与 .replace-__<ver>__<guid> 目录，启动恢复必须还原缺失版本并清理暂存
        var orphan = Path.Combine(_tempDir, "demo-tool", ".staging-crash-001");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "half.tmp"), "partial");
        var v2Dir = Path.Combine(_tempDir, "demo-tool", "2.0.0");
        var replaceBackup = Path.Combine(_tempDir, "demo-tool", ".replace-__2.0.0__crashguid");
        Directory.Move(v2Dir, replaceBackup);
        var recovered = svc.RecoverInterruptedInstalls();
        Assert.True(recovered >= 2);
        Assert.False(Directory.Exists(orphan));
        Assert.False(Directory.Exists(replaceBackup));
        Assert.True(File.Exists(entry1));
        Assert.True(File.Exists(entry2));

        // 6. 复核 B5：省略 hostAppVersion/hostArch 时仍强制执行默认兼容性检查
        var incompatDefault = new ComponentRegistryItem
        {
            Id = "future-tool",
            Name = "Future Tool",
            Version = "1.0.0",
            MinAppVersion = "9.9.9",
            Arch = "win-x64",
            EntryPoint = "tool.bin",
            Status = "available",
            Sha256 = Sha256Hex(v1Bytes),
            Urls = new() { "https://cdn.example.com/tool-1.0.bin" }
        };
        await Assert.ThrowsAsync<OmniCodedException>(() => svc.DownloadAndInstallAsync(incompatDefault));

        // 7. 复核 B3：同版本重装写入内容寻址目录 <ver>__<sha8>，不覆盖旧同版本文件
        var v1AltBytes = Encoding.UTF8.GetBytes("binary-v1-rebuilt-payload");
        var handler2 = new MapHttpHandler(new Dictionary<string, byte[]>
        {
            ["https://cdn.example.com/tool-1.0-alt.bin"] = v1AltBytes,
        });
        var svc2 = new ComponentRegistryService(new HttpClient(handler2), _tempDir);
        var itemV1Alt = new ComponentRegistryItem
        {
            Id = "demo-tool",
            Name = "Demo Tool",
            Version = "1.0.0",
            MinAppVersion = "1.7.65",
            Arch = "win-x64",
            EntryPoint = "tool.bin",
            Status = "available",
            Sha256 = Sha256Hex(v1AltBytes),
            Urls = new() { "https://cdn.example.com/tool-1.0-alt.bin" }
        };
        var entry1Alt = await svc2.DownloadAndInstallAsync(itemV1Alt);
        Assert.NotEqual(entry1, entry1Alt);
        Assert.True(File.Exists(entry1));
        Assert.Equal("binary-v1-payload", File.ReadAllText(entry1));
        Assert.Equal("binary-v1-rebuilt-payload", File.ReadAllText(entry1Alt));
    }
}
