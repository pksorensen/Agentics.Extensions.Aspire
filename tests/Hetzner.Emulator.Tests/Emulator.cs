using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Hetzner;
using Aspire.Hosting.Hetzner.Emulator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Hetzner.Emulator.Tests;

/// <summary>A fresh emulator per test: its account, rate windows and clock are its own. Nothing leaves the
/// process. The keys are made up and fictional; none of them is or resembles a real Hetzner key.</summary>
public sealed class Emulator : IDisposable
{
    public const string Key = "hit_TestKeyTangkraft000000000000000000000000000000000";
    public const string SecondKey = "hit_TestKeySecond00000000000000000000000000000000000";
    public const string ApiToken = "test-api-token-tangkraft-0000000000000000000000000000000000000000";

    private readonly WebApplicationFactory<Program> _factory;

    public Emulator(HetznerBehaviour? behaviour = null, string? dataDir = null, IEnumerable<HetznerTokenSeed>? tokens = null)
    {
        behaviour ??= new HetznerBehaviour();
        behaviour = behaviour with { ScenarioDirectory = behaviour.ScenarioDirectory ?? Path.Combine(AppContext.BaseDirectory, "scenarios") };
        var seed = new HetznerSeed(
            tokens?.ToList() ?? [new HetznerTokenSeed("tangkraft-dev", Key), new HetznerTokenSeed("tangkraft-ci", SecondKey, 1.00m)],
            [ApiToken],
            behaviour);
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting(HetznerEmulatorExtensions.SeedKey, JsonSerializer.Serialize(seed));
            b.UseSetting("HETZNER_DATA_DIR", dataDir ?? "");
            b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Time));
        });
        Client = _factory.CreateClient();
    }

    public FakeTimeProvider Time { get; }
    public HttpClient Client { get; }
    internal HetznerState State => _factory.Services.GetRequiredService<HetznerState>();

    public void Dispose() => _factory.Dispose();

    public static HttpRequestMessage Post(string path, object body, string? bearer = Key, IDictionary<string, string>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body is string s ? s : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(k, v);
        return request;
    }

    public static HttpRequestMessage Management(HttpMethod method, string path, object? body = null, string? token = ApiToken)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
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

    public static object Chat(string text, string model = "zai-org/GLM-5.3-Flash", bool stream = false, int? maxTokens = null) =>
        new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "user", content = text } },
            ["stream"] = stream,
            ["max_tokens"] = maxTokens,
            ["stream_options"] = stream ? new { include_usage = true } : null,
        }.Where(kv => kv.Value is not null).ToDictionary();
}
