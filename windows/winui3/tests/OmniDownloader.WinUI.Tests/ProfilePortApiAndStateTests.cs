using System.Net;
using System.Text;
using System.Text.Json;
using OmniDownloader.WinUI.Core.Models;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class ProfilePortApiAndStateTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _handler;
        public List<(string Path, string Method, string Body)> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> handler) => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.PathAndQuery, request.Method.Method, body));
            return _handler(request, body);
        }

        public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task AnalyzeMediaWithProfile_DeserializesUnifiedProfileJobAndAccountId()
    {
        var handler = new StubHandler((req, body) =>
        {
            if (req.RequestUri!.PathAndQuery == "/api/media/analyze")
            {
                Assert.Contains("\"accountId\":\"cookie-account-1\"", body);
                return StubHandler.Json(HttpStatusCode.OK, """
                {"kind":"profile","data":{
                  "id":"job123","url":"https://x.com/demo","canonicalUrl":"https://x.com/demo",
                  "platform":"X (Twitter)","route":"x_profile","status":"partial","stateDetail":"正在解析主页…",
                  "title":"@demo 的图片","author":"demo","avatarUrl":"https://pbs.twimg.com/a.jpg",
                  "profileUserId":"42","profileHandle":"demo","cursor":"cursor-a","complete":false,
                  "totalWorks":1,"processedWorks":1,"totalResources":1,"progress":14,"running":true,
                  "canResume":true,"resumable":true,
                  "resources":[{"id":"101:one","url":"https://pbs.twimg.com/media/one?format=jpg&name=orig","previewUrl":"/api/media/thumb?url=x","width":2048,"height":3072,"kind":"IMAGE","original":true}],
                  "artworks":[{"id":"101","title":"@demo · 101","url":"https://x.com/demo/status/101","kind":"IMAGE","resourceIds":["101:one"],"pageCount":1}],
                  "protection":{"status":{"id":"x","label":"X","warningPending":false,"strikes":0},"warning":null}
                }}
                """);
            }
            return StubHandler.Json(HttpStatusCode.NotFound, "{}");
        });
        using var client = new OmniApiClient("http://127.0.0.1:58000", handler);
        var (kind, video, images, profile) = await client.AnalyzeMediaWithProfileAsync("https://x.com/demo", default, "cookie-account-1");
        Assert.Equal("profile", kind);
        Assert.Null(video);
        Assert.Null(images);
        Assert.NotNull(profile);
        Assert.Equal("job123", profile!.Id);
        Assert.Equal("x_profile", profile.Route);
        Assert.True(profile.Running);
        Assert.Equal("42", profile.ProfileUserId);
        Assert.Single(profile.Resources);
        Assert.Equal("X (Twitter)", profile.Platform);
        Assert.NotNull(profile.Protection?.Status);
    }

    [Fact]
    public async Task ProfileApiClient_SendsControlDownloadAckAndProxyRequests()
    {
        var handler = new StubHandler((req, body) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/profiles/parse") return StubHandler.Json(HttpStatusCode.OK, """
                {"id":"j1","url":"https://www.pixiv.net/users/42","route":"pixiv_artist","platform":"Pixiv","status":"queued","running":true}
                """);
            if (path.EndsWith("/cancel") || path.EndsWith("/resume")) return StubHandler.Json(HttpStatusCode.OK, """
                {"id":"j1","url":"https://www.pixiv.net/users/42","route":"pixiv_artist","status":"cancelled"}
                """);
            if (path.EndsWith("/tasks")) return StubHandler.Json(HttpStatusCode.OK, """
                {"status":"success","idempotent":false,"jobId":"j1","count":1,"taskIds":["t1"],"tasks":[{"id":"t1","title":"work","downloadType":"IMAGE"}]}
                """);
            if (path.Contains("/guards/")) return StubHandler.Json(HttpStatusCode.OK, """{"platform":"pixiv","acknowledged":true}""");
            if (path == "/api/network/proxy-test") return StubHandler.Json(HttpStatusCode.OK, """
                {"valid":true,"proxy":"http://127.0.0.1:7890","direct":false,"elapsedMs":123,"allReachable":false,"results":[{"name":"Pixiv","platform":"Pixiv","reachable":false,"code":"TIMEOUT","message":"连接超时","elapsedMs":120}]}
                """);
            if (path == "/api/local/video-to-gif") return StubHandler.Json(HttpStatusCode.OK, """{"status":"success","path":"C:/out/clip.gif","bytes":12}""");
            return StubHandler.Json(HttpStatusCode.NotFound, "{}");
        });
        using var client = new OmniApiClient("http://127.0.0.1:58000", handler);
        var job = await client.ParseProfileAsync(new ProfileParseRequest { Url = "https://www.pixiv.net/users/42" });
        Assert.Equal("j1", job.Id);
        var cancelled = await client.CancelProfileJobAsync("j1");
        Assert.Equal("cancelled", cancelled.Status);
        await client.ResumeProfileJobAsync("j1");
        var tasks = await client.CreateProfileTasksAsync("j1", new ProfileDownloadRequest
        {
            SelectedIds = new List<string> { "101:p0" }, Archive = true, AnimationFormat = "ugoira_gif"
        });
        Assert.Equal(1, tasks.Count);
        Assert.Equal("t1", tasks.TaskIds[0]);
        var ack = await client.AcknowledgeProfileGuardAsync("pixiv", "warn-1");
        Assert.True(ack.GetProperty("acknowledged").GetBoolean());
        var proxy = await client.TestProxyAsync("http://127.0.0.1:7890");
        Assert.False(proxy.AllReachable);
        Assert.Equal("TIMEOUT", proxy.Results[0].Code);
        var gif = await client.ConvertLocalVideoToGifAsync("C:/in/clip.mp4");
        Assert.Equal("success", gif.GetProperty("status").GetString());
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("/tasks") && r.Body.Contains("\"archive\":true") && r.Body.Contains("\"animationFormat\":\"ugoira_gif\""));
    }

    [Fact]
    public void LocalState_NewNotificationAndProfileAccountDefaultsSurviveRoundTrip()
    {
        var directory = Path.Combine(Path.GetTempPath(), "omni-winui-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var service = new LocalStateService(directory))
            {
                Assert.True(service.Current.NotificationsEnabled);
                Assert.Equal(string.Empty, service.Current.LastProfileAccountId);
                service.Current.NotificationsEnabled = false;
                service.Current.LastProfileAccountId = "0123456789abcdef0123456789abcdef";
                service.Save();
            }
            using (var reloaded = new LocalStateService(directory))
            {
                Assert.False(reloaded.Current.NotificationsEnabled);
                Assert.Equal("0123456789abcdef0123456789abcdef", reloaded.Current.LastProfileAccountId);
            }
            // Legacy files without the new fields keep safe defaults.
            File.WriteAllText(Path.Combine(directory, "winui_state.json"), "{\"Language\":\"zh-CN\",\"Theme\":\"dark\"}");
            using (var legacy = new LocalStateService(directory))
            {
                Assert.True(legacy.Current.NotificationsEnabled);
                Assert.Equal(string.Empty, legacy.Current.LastProfileAccountId);
            }
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }
}
