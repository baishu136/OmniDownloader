using System.Net;
using System.Text;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class PersistenceAndP0SafetyTests
{
    [Fact]
    public async Task ConcurrentFlushAndDeferredSavePersistTheFinalVersionOnDispose()
    {
        var directory = Directory.CreateTempSubdirectory("omni-writer-");
        try
        {
            using (var state = new LocalStateService(directory.FullName))
            {
                var writes = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
                {
                    for (var i = 0; i < 20; i++)
                    {
                        state.UpdateAndSave(s => s.Theme = (worker + i) % 2 == 0 ? "dark" : "light", delayMs: 0);
                        if (i % 5 == 0) Assert.True(state.Flush());
                    }
                }));
                await Task.WhenAll(writes);
                state.UpdateAndSave(s => s.Language = "ja", delayMs: 10000);
            }
            using var restored = new LocalStateService(directory.FullName);
            Assert.Equal("ja", restored.Current.Language);
            Assert.Empty(directory.GetFiles("*.tmp"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void LocalStateServiceRetainsDirtyAndAllowsRecoveryAfterExclusiveWriteLock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"omni_state_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new LocalStateService(tempDir);
            svc.Current.Theme = "dark";
            svc.Current.BackdropStyle = "acrylic";
            Assert.True(svc.Save());
            Assert.False(svc.IsDirty);
            Assert.Equal(0, svc.ConsecutiveSaveFailures);

            // 使用独占文件锁模拟外部占用导致原子替换失败
            using (var lockStream = new FileStream(svc.StateFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                svc.UpdateAndSave(s => s.Theme = "light", immediate: false);
                Assert.True(svc.IsDirty);

                Assert.False(svc.Flush());
                Assert.True(svc.IsDirty);
                Assert.Equal(1, svc.ConsecutiveSaveFailures);
                Assert.False(string.IsNullOrWhiteSpace(svc.LastSaveError));

                // 失败期间又改了另一设置：下一次保存不能回滚旧快照
                svc.UpdateAndSave(s => s.Language = "en-US", immediate: false);
                Assert.False(svc.Flush());
                Assert.True(svc.IsDirty);
                Assert.Equal(2, svc.ConsecutiveSaveFailures);
            }

            // 锁释放后 Flush 补写成功并彻底清零失败计数
            Assert.True(svc.Flush());
            Assert.False(svc.IsDirty);
            Assert.Equal(0, svc.ConsecutiveSaveFailures);
            Assert.Null(svc.LastSaveError);

            // 验证磁盘内容反映全部最新更改
            var reloaded = new LocalStateService(tempDir);
            Assert.Equal("light", reloaded.Current.Theme);
            Assert.Equal("en-US", reloaded.Current.Language);
            Assert.Equal("acrylic", reloaded.Current.BackdropStyle);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LocalStateServicePreservesCorruptFileBackupBeforeNextSave()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"omni_state_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stateFile = Path.Combine(tempDir, "winui_state.json");
            const string corruptRaw = "{corrupt-json-payload";
            File.WriteAllText(stateFile, corruptRaw, Encoding.UTF8);

            var svc = new LocalStateService(tempDir);
            Assert.False(string.IsNullOrWhiteSpace(svc.LastLoadError));
            // 仅启动不保存时绝不用默认值覆写损坏原档
            Assert.Equal(corruptRaw, File.ReadAllText(stateFile, Encoding.UTF8));

            svc.UpdateAndSave(s => s.Theme = "dark", immediate: true);
            Assert.False(string.IsNullOrWhiteSpace(svc.QuarantinedCorruptFilePath));
            Assert.True(File.Exists(svc.QuarantinedCorruptFilePath));
            Assert.Equal(corruptRaw, File.ReadAllText(svc.QuarantinedCorruptFilePath!, Encoding.UTF8));

            var reloaded = new LocalStateService(tempDir);
            Assert.Equal("dark", reloaded.Current.Theme);
            Assert.Null(reloaded.LastLoadError);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApiClientParsesDeleteLockConflictAndStructuredClearResults()
    {
        using var handler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/api/tasks/t1")
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        "{\"status\":\"failed\",\"deleted\":false,\"fileAction\":\"failed\",\"errorCode\":\"FILE_LOCKED\",\"detail\":\"文件正被其他程序占用，无法删除：demo.mp4\"}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/api/tasks/clear")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"status\":\"partial\",\"mode\":\"active\",\"clearedCount\":2,\"cancelledCount\":2,\"cleanedTempCount\":3,\"timedOutTaskIds\":[\"t_stuck\"],\"retainedCount\":1,\"detail\":\"已清理 2 项，另有 1 个任务停止超时仍保留\"}",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var api = new OmniApiClient("http://127.0.0.1:58100", handler);
        var ex = await Assert.ThrowsAsync<OmniApiException>(() => api.DeleteTaskAsync("t1", deleteFile: true));
        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("FILE_LOCKED", ex.ErrorCode);
        Assert.Contains("占用", ex.Message);

        var clearRes = await api.ClearTasksAsync("active");
        Assert.Equal("partial", clearRes.Status);
        Assert.Equal("active", clearRes.Mode);
        Assert.Equal(2, clearRes.ClearedCount);
        Assert.Single(clearRes.TimedOutTaskIds);
        Assert.Equal("t_stuck", clearRes.TimedOutTaskIds[0]);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
