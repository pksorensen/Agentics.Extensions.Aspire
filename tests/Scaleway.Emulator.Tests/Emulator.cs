using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Scaleway;
using Aspire.Hosting.Scaleway.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Scaleway.Emulator.Tests;

/// <summary>A fresh emulator per test, on a TestServer: its account, rate windows and clock are its own, and no port
/// is bound. The keys are made up: access keys in Scaleway's shape (SCW + 17), secret keys as UUIDs.</summary>
public sealed class Emulator : IAsyncDisposable
{
    public const string Key = "00000000-0000-4000-8000-0000000d0001";
    public const string SecondKey = "00000000-0000-4000-8000-0000000c0002";
    public const string AccessKey = "SCWTANGKRAFT00000001";
    public const string Project = "11111111-2222-4333-8444-555555555555";

    private readonly WebApplication _app;

    private Emulator(WebApplication app, FakeTimeProvider time, HttpClient client)
    {
        _app = app;
        Time = time;
        Client = client;
    }

    public const string AdminKey = "00000000-0000-4000-8000-0000000a0001";
    public const string Organization = "99999999-8888-4777-8666-555555555555";

    public static async Task<Emulator> StartAsync(ScalewayBehaviour? behaviour = null, string? dataDir = null, IEnumerable<ScalewayKeySeed>? keys = null)
    {
        var seed = new ScalewaySeed(
            keys?.ToList() ?? [new ScalewayKeySeed("tangkraft-dev", AccessKey, Key), new ScalewayKeySeed("tangkraft-ci", "SCWTANGKRAFT00000002", SecondKey)],
            Project,
            behaviour ?? new ScalewayBehaviour(),
            AdminKeys: [new ScalewayKeySeed("tangkraft-iam", "SCWTANGKRAFT0000ADM1", AdminKey)],
            OrganizationId: Organization);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration[ScalewayEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        builder.Configuration[ScalewayEmulatorExtensions.DataDirKey] = dataDir ?? "";
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddScalewayEmulator(builder.Configuration);
        var app = builder.Build();
        app.MapScalewayEmulator();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new Emulator(app, time, app.GetTestClient());
    }

    public FakeTimeProvider Time { get; }
    public HttpClient Client { get; }
    internal ScalewayState State => _app.Services.GetRequiredService<ScalewayState>();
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

    /// <summary>An IAM call: the admin key in <c>X-Auth-Token</c>, as Scaleway's control plane takes it.</summary>
    public static HttpRequestMessage Iam(HttpMethod method, string path, object? body = null, string? token = AdminKey)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.TryAddWithoutValidation("X-Auth-Token", token);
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

    public static JsonObject Chat(string text = "Sig hej.", string model = "mistral-small-3.2-24b-instruct-2506", bool stream = false)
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
