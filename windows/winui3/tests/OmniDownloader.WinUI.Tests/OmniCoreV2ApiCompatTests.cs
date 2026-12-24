using System.Net;
using System.Text;
using OmniDownloader.WinUI.Core.Services;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class OmniCoreV2ApiCompatTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    [Fact]
    public async Task NegotiatesV2CapabilitiesWhenBackendSupportsV2()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath == "/api/v2/capabilities")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"protocolVersion":2,"target":"windows","apiVersions":[1,2],"pluginSchemas":["omni-plugin/v1","omni-plugin/v2"],"capabilities":{"extractVideo":{"protocolVersion":2}}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new OmniApiClient("http://127.0.0.1:58100", handler);
        var caps = await client.GetV2CapabilitiesAsync();
        Assert.True(caps.SupportsV2);
        Assert.Equal(2, caps.ProtocolVersion);
        Assert.Contains("omni-plugin/v2", caps.PluginSchemas);
        Assert.True(caps.Capabilities.ContainsKey("extractVideo"));
    }

    [Fact]
    public async Task GracefullyDegradesToV1WhenConnectingToLegacyCore()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath == "/api/v2/capabilities")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"detail":"Not Found"}""", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri?.AbsolutePath == "/api/core/info")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"serviceName":"OmniUnifiedCore","specVersion":1,"pluginSchemaVersion":1,"target":"windows","pluginCount":2,"enabledPluginCount":0,"platformCount":22}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new OmniApiClient("http://127.0.0.1:58100", handler);
        var caps = await client.GetV2CapabilitiesAsync();
        Assert.False(caps.SupportsV2);
        Assert.Equal(1, caps.ProtocolVersion);
        Assert.Equal("windows", caps.Target);
        Assert.Contains("omni-plugin/v1", caps.PluginSchemas);
    }
}
