using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.FakeVendors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// Spec Draft 3 §9.4 [D9.4-10]: a streamed answer from a model other than the one asked for does not complete
/// normally. Found on the first event, before anything was relayed, it is a whole <c>502 model_unavailable</c>;
/// found later, the stream ends with the surface's own error event carrying <c>model_unavailable</c>, and nothing
/// follows it (no <c>[DONE]</c>, no <c>response.completed</c>, no <c>message_stop</c>). The upstream is the fake
/// Vercel AI Gateway, whose last event names the model that served; a handler in front of it makes that model
/// another one when the request carries <c>[[late:other-model]]</c>.
/// </summary>
[Collection(nameof(VercelGatewayCollection))]
public sealed class StreamMismatchTests : IAsyncLifetime
{
    private const string Shared = "vck_platform0shared0key0not0real00000000000000";
    private const string Granted = "openai/gpt-5-mini";
    private const string Other = "google/fake-eu-chat";

    private WebApplication? _vercel;
    private readonly FakeVercelGatewayState _gw = new();
    private readonly List<IDisposable> _platforms = [];

    private static string Seed() => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["global"] },
          "upstreams": [
            { "id": "vercel", "kind": "openai-compatible", "baseUrl": "http://ai-gateway.vercel.test/v1", "anthropicBaseUrl": "http://ai-gateway.vercel.test",
              "apiKeyVariable": "VERCEL_KEY", "dataPlane": "full", "native": { "kind": "vercel", "settings": { } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["global"], "upstream": "vercel", "deployment": "{{Granted}}" }
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    public async ValueTask InitializeAsync()
    {
        _gw.Add(Shared);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _vercel = builder.Build();
        FakeVercelGatewayApp.Map(_vercel, _gw);
        await _vercel.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_vercel is not null) await _vercel.DisposeAsync();
    }

    /// <summary>Makes the served model in a stream's routing block (its last events) another one, on request.</summary>
    private sealed class LateSwitch : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var late = request.Content is not null && (await request.Content.ReadAsStringAsync(ct)).Contains("[[late:other-model]]", StringComparison.Ordinal);
            var response = await base.SendAsync(request, ct);
            if (!late || response.Content.Headers.ContentType?.MediaType != "text/event-stream") return response;
            var text = (await response.Content.ReadAsStringAsync(ct)).Replace($"\"originalModelId\":\"{Granted}\"", $"\"originalModelId\":\"{Other}\"", StringComparison.Ordinal);
            response.Content = new StringContent(text, Encoding.UTF8, "text/event-stream");
            return response;
        }
    }

    private HttpClient Platform()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed());
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("VERCEL_KEY", Shared);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream")
                .ConfigurePrimaryHttpMessageHandler(() => _vercel!.GetTestServer().CreateHandler())
                .AddHttpMessageHandler(() => new LateSwitch()));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        return factory.CreateClient();
    }

    /// <summary>The one usage row of the project, for the developer who called (spec §14.2).</summary>
    private static async Task<JsonNode> UsageAsync(HttpClient c)
    {
        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=kundeservice", await TokenAsync(c, Mikkel));
        Assert.NotNull(usage.Body!["completeThrough"]);
        return Assert.Single(usage.Body!["rows"]!.AsArray())!;
    }

    private static async Task<string> KeyAsync(HttpClient c)
    {
        var (_, key, _) = await RegisterAsync(c, await TokenAsync(c, Mikkel), "kundeservice", "assistent",
            new { roles = new object[] { new { name = "chat-fast" } }, dataBoundary = new[] { "global" } });
        return key;
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Stream(HttpClient c, string key, string protocol, string text) =>
        SendAsync(c, HttpMethod.Post, protocol switch
        {
            "openai.responses" => "/openai/v1/responses",
            "anthropic.messages" => "/anthropic/v1/messages",
            _ => "/openai/v1/chat/completions",
        }, null, protocol switch
        {
            "openai.responses" => new { model = "chat-fast", stream = true, input = text },
            "anthropic.messages" => new { model = "chat-fast", stream = true, max_tokens = 16, messages = new[] { new { role = "user", content = text } } },
            _ => (object)new { model = "chat-fast", stream = true, messages = new[] { new { role = "user", content = text } } },
        }, r =>
        {
            if (protocol == "anthropic.messages") { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
            else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        });

    /// <summary>The stream's events as (event name, data) pairs, in order.</summary>
    private static List<(string? Event, string Data)> Events(string text)
    {
        var events = new List<(string?, string)>();
        foreach (var block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? name = null, data = "";
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal)) name = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) data = line[5..].Trim();
            }
            events.Add((name, data));
        }
        return events;
    }

    [Theory]
    [InlineData("openai.chat")]
    [InlineData("openai.responses")]
    [InlineData("anthropic.messages")]
    public async Task A_mismatch_found_after_relaying_began_ends_the_stream_with_the_surfaces_error_event(string protocol)
    {
        var c = Platform();
        var key = await KeyAsync(c);

        // The model asked for streams to its normal end.
        var fine = await Stream(c, key, protocol, "Hej");
        Assert.Equal(HttpStatusCode.OK, fine.Status);
        var normal = Events(await fine.Response.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain(normal, e => e.Event == "error" || e.Data.Contains("\"error\"", StringComparison.Ordinal));

        var switched = await Stream(c, key, protocol, "Hej [[late:other-model]]");
        Assert.Equal(HttpStatusCode.OK, switched.Status);   // already streaming when the routing block came
        var text = await switched.Response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(Other, text);
        var events = Events(text);
        Assert.True(events.Count >= 2, text);   // something was relayed before the error
        var (name, data) = events[^1];          // the error event is the last: nothing completes the stream after it
        var error = JsonNode.Parse(data)!;
        switch (protocol)
        {
            case "openai.chat":
                Assert.Null(name);
                Assert.Equal(("model_unavailable", "server_error"), (error["error"]!["code"]!.GetValue<string>(), error["error"]!["type"]!.GetValue<string>()));
                Assert.DoesNotContain(events, e => e.Data == "[DONE]");
                break;
            case "openai.responses":
                Assert.Equal("error", name);
                Assert.Equal(("error", "model_unavailable"), (error["type"]!.GetValue<string>(), error["code"]!.GetValue<string>()));
                Assert.Equal(2, error["sequence_number"]!.GetValue<long>());   // after created (0) and the delta (1)
                Assert.DoesNotContain(events, e => e.Event == "response.completed");
                break;
            default:
                Assert.Equal("error", name);
                Assert.Equal("error", error["type"]!.GetValue<string>());
                Assert.Equal("api_error", error["error"]!["type"]!.GetValue<string>());
                Assert.StartsWith("model_unavailable:", error["error"]!["message"]!.GetValue<string>());
                Assert.DoesNotContain(events, e => e.Event == "message_stop");
                break;
        }

        // Spec §14.2 [D14-2]: the upstream answered both, so both are counted. The cut one's final count was never
        // read: it is an unmetered request.
        var row = await UsageAsync(c);
        Assert.Equal(2, row["requests"]!.GetValue<long>());
        Assert.Equal(1, row["unmeteredRequests"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_stream_cut_after_its_input_count_reports_no_tokens_on_its_unmetered_row()
    {
        // Messages reports input tokens in message_start, before the routing block ends the stream. Spec §14.2:
        // unmeteredRequests counts requests "whose tokens are not included", so the cut request's partial count is
        // not in inputTokens; only the complete request's tokens are.
        var c = Platform();
        var key = await KeyAsync(c);
        var fine = await Stream(c, key, "anthropic.messages", "Hej");
        await fine.Response.Content.ReadAsStringAsync(Ct);
        var whole = await UsageAsync(c);
        var (input, output) = (whole["inputTokens"]!.GetValue<long>(), whole["outputTokens"]!.GetValue<long>());
        Assert.True(input > 0, whole.ToJsonString());

        var cut = await Stream(c, key, "anthropic.messages", "Hej [[late:other-model]]");
        Assert.Contains("message_start", await cut.Response.Content.ReadAsStringAsync(Ct));
        var row = await UsageAsync(c);
        Assert.Equal(2, row["requests"]!.GetValue<long>());
        Assert.Equal(1, row["unmeteredRequests"]!.GetValue<long>());
        Assert.Equal((input, output), (row["inputTokens"]!.GetValue<long>(), row["outputTokens"]!.GetValue<long>()));
    }

    [Theory]
    [InlineData("openai.chat")]
    [InlineData("openai.responses")]
    [InlineData("anthropic.messages")]
    public async Task A_mismatch_on_the_first_event_is_a_whole_502_model_unavailable(string protocol)
    {
        var c = Platform();
        var key = await KeyAsync(c);
        // The gateway serves another model from the start (a team routing rule): its first event names it.
        var r = await Stream(c, key, protocol, "Hej [[vercel:other-model]]");
        Assert.Equal(HttpStatusCode.BadGateway, r.Status);
        Assert.Equal("application/json", r.Response.Content.Headers.ContentType?.MediaType);
        if (protocol == "anthropic.messages")
            Assert.StartsWith("model_unavailable:", r.Body!["error"]!["message"]!.GetValue<string>());
        else
            Assert.Equal("model_unavailable", r.Body!["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("fake-eu-chat", r.Body!.ToJsonString());

        // Refused after the upstream answered (spec §14.2 [D14-2]): counted, without tokens it never reported.
        var row = await UsageAsync(c);
        Assert.Equal(1, row["requests"]!.GetValue<long>());
        Assert.Equal(1, row["unmeteredRequests"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_whole_answer_from_another_model_is_refused_and_counted_with_its_tokens()
    {
        var c = Platform();
        var key = await KeyAsync(c);
        var r = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key,
            new { model = "chat-fast", messages = new[] { new { role = "user", content = "Hej [[vercel:other-model]]" } } });
        Assert.Equal(HttpStatusCode.BadGateway, r.Status);
        Assert.Equal("model_unavailable", r.Body!["error"]!["code"]!.GetValue<string>());

        // Spec §14.2 [D14-2]: the upstream answered and reported its tokens, so the request is counted with them.
        var row = await UsageAsync(c);
        Assert.Equal(1, row["requests"]!.GetValue<long>());
        Assert.True(row["inputTokens"]!.GetValue<long>() + row["outputTokens"]!.GetValue<long>() > 0, row.ToJsonString());
        Assert.Null(row["unmeteredRequests"]);
    }
}
