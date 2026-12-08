namespace AIPlatform.Emulator.Tests;

/// <summary>
/// A platform in a container reaches the tenant at its container address, while browsers and the
/// issuer keep the public one (signIn.backchannel).
/// </summary>
public sealed class BackchannelHandlerTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    private static async Task<HttpRequestMessage> Send(string? backchannel, string url)
    {
        var capture = new Capture();
        using var client = new HttpClient(new BackchannelHandler(backchannel, "http://localhost:7365/tid/v2.0") { InnerHandler = capture });
        await client.GetAsync(url);
        return capture.Last!;
    }

    [Fact]
    public async Task Calls_to_the_issuer_origin_go_to_the_backchannel_with_the_issuer_host()
    {
        var sent = await Send("http://tenant.dev.internal:8080", "http://localhost:7365/tid/oauth2/v2.0/token?x=1");
        Assert.Equal("http://tenant.dev.internal:8080/tid/oauth2/v2.0/token?x=1", sent.RequestUri!.ToString());
        Assert.Equal("localhost:7365", sent.Headers.Host);
    }

    [Fact]
    public async Task Other_origins_and_an_unset_backchannel_are_left_alone()
    {
        var other = await Send("http://tenant.dev.internal:8080", "http://localhost:7381/healthz");
        Assert.Equal("http://localhost:7381/healthz", other.RequestUri!.ToString());
        Assert.Null(other.Headers.Host);

        var unset = await Send(null, "http://localhost:7365/tid/v2.0/.well-known/openid-configuration");
        Assert.Equal("http://localhost:7365/tid/v2.0/.well-known/openid-configuration", unset.RequestUri!.ToString());
    }
}
