using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.VercelAIGateway;
using Aspire.Hosting.VercelAIGateway.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace VercelAIGateway.Emulator.Tests;

/// <summary>A fresh emulator per test, on a TestServer: its account, rate windows and clock are its own, and no port
/// is bound. The keys are made up; none of them is or resembles a real AI Gateway key.</summary>
public sealed class Emulator : IAsyncDisposable
{
    public const string Key = "vck_TangkraftDevKey0000000000000000000000000000000000";
    public const string SecondKey = "vck_TangkraftCiKey00000000000000000000000000000000000";

    private readonly WebApplication _app;

    private Emulator(WebApplication app, FakeTimeProvider time, HttpClient client)
    {
        _app = app;
        Time = time;
        Client = client;
    }

    /// <summary>A made-up account token for the emulated account API.</summary>
    public const string AccountToken = "emu_acct_tangkraft0000000000000000000000000000";

    public static async Task<Emulator> StartAsync(VercelAIGatewayBehaviour? behaviour = null, string? dataDir = null, IEnumerable<VercelAIGatewayKeySeed>? keys = null,
        string? accountToken = AccountToken)
    {
        var seed = new VercelAIGatewaySeed(
            keys?.ToList() ?? [new VercelAIGatewayKeySeed("tangkraft-dev", Key), new VercelAIGatewayKeySeed("tangkraft-ci", SecondKey, 0.01m)],
            behaviour ?? new VercelAIGatewayBehaviour(), accountToken);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration[VercelAIGatewayEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        builder.Configuration[VercelAIGatewayEmulatorExtensions.DataDirKey] = dataDir ?? "";
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddVercelAIGatewayEmulator(builder.Configuration);
        var app = builder.Build();
        app.MapVercelAIGatewayEmulator();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new Emulator(app, time, app.GetTestClient());
    }

    public FakeTimeProvider Time { get; }
    public HttpClient Client { get; }
    internal VercelAIGatewayState State => _app.Services.GetRequiredService<VercelAIGatewayState>();
    public HttpMessageHandler Handler => _app.GetTestServer().CreateHandler();

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }

    public static HttpRequestMessage Post(string path, object body, string? bearer = Key, IDictionary<string, string>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body is string s ? s : body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(k, v);
        return request;
    }

    public static HttpRequestMessage Get(string path, string? bearer = Key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    public async Task<(HttpResponseMessage Response, string Body)> Send(HttpRequestMessage request)
    {
        var response = await Client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    public async Task<(HttpResponseMessage Response, JsonObject Json)> SendJson(HttpRequestMessage request)
    {
        var (response, body) = await Send(request);
        return (response, JsonNode.Parse(body)!.AsObject());
    }

    /// <summary>The <c>data:</c> payloads of an SSE body, with their event names.</summary>
    public static List<(string? Event, string Data)> Sse(string body)
    {
        var events = new List<(string?, string)>();
        string? name = null;
        foreach (var line in body.Split('\n'))
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                events.Add((name, line[6..]));
                name = null;
            }
        }
        return events;
    }

    public static JsonObject Chat(string text = "Sig hej.", string model = "openai/gpt-5-mini", bool stream = false)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text }),
        };
        if (stream)
        {
            body["stream"] = true;
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        return body;
    }
}
