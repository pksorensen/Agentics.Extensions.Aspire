using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.AnthropicOrganization.Emulator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Anthropic.Emulator.Tests;

/// <summary>A fresh emulator per test: its organisation, ledger and clock are its own. Nothing leaves the process and
/// no port is bound unless a real client needs one. The keys are generated in the emulator's own shape (<c>sk-ant-api03-emu…</c>), which
/// no real key has.</summary>
public sealed class Emulator : IDisposable
{
    public const string Version = "2023-06-01";
    public static readonly DateTimeOffset Start = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly WebApplicationFactory<Program> _factory;

    public Emulator(AnthropicBehaviour? behaviour = null, string? dataDir = null, IEnumerable<AnthropicKeySeed>? keys = null,
        IEnumerable<AnthropicProfileSeed>? profiles = null, AnthropicSeatPlan? seatPlan = null, bool realPort = false)
    {
        var seed = new AnthropicSeed(
            keys?.ToList() ??
            [
                new AnthropicKeySeed("tangkraft-dev", Key),
                new AnthropicKeySeed("tangkraft-ci", SecondKey),
                new AnthropicKeySeed("tangkraft-reader", UserKey, Role: "user"),
                new AnthropicKeySeed("tangkraft-old", InactiveKey, Status: "inactive"),
            ],
            [AdminKey],
            Profiles: profiles?.ToList(),
            Behaviour: behaviour) { SeatPlan = seatPlan };
        Time = new FakeTimeProvider(Start);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting(AnthropicEmulatorExtensions.SeedKey, JsonSerializer.Serialize(seed));
            b.UseSetting("ANTHROPIC_DATA_DIR", dataDir ?? "");
            b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Time));
        });
        if (realPort) _factory.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        Client = _factory.CreateClient();
    }

    public string Key { get; } = AnthropicState.NewKey();
    public string SecondKey { get; } = AnthropicState.NewKey();
    public string UserKey { get; } = AnthropicState.NewKey();
    public string InactiveKey { get; } = AnthropicState.NewKey();
    public string AdminKey { get; } = AnthropicState.NewAdminKey();

    public FakeTimeProvider Time { get; }
    public HttpClient Client { get; }
    internal AnthropicState State => _factory.Services.GetRequiredService<AnthropicState>();

    public void Dispose() => _factory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A request as an Anthropic SDK sends it: <c>x-api-key</c> and <c>anthropic-version</c>.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string path, object? body = null, string? key = null,
        IDictionary<string, string>? headers = null, bool version = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body is string s ? s : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (key is not null) request.Headers.TryAddWithoutValidation("x-api-key", key);
        if (version) request.Headers.TryAddWithoutValidation("anthropic-version", Version);
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(k, v);
        return request;
    }

    public HttpRequestMessage Messages(object body, string? key = null, IDictionary<string, string>? headers = null) =>
        Request(HttpMethod.Post, "/v1/messages", body, key ?? Key, headers);

    public HttpRequestMessage Admin(HttpMethod method, string path, object? body = null, IDictionary<string, string>? headers = null) =>
        Request(method, "/v1/organizations" + path, body, AdminKey, headers);

    public static Dictionary<string, string> Beta => new() { ["anthropic-beta"] = AnthropicAdmin.AnalyticsBeta };

    public async Task<(HttpResponseMessage Response, string Body)> Send(HttpRequestMessage request)
    {
        var response = await Client.SendAsync(request, Ct);
        return (response, await response.Content.ReadAsStringAsync(Ct));
    }

    public async Task<(HttpResponseMessage Response, JsonObject Json)> SendJson(HttpRequestMessage request)
    {
        var (response, body) = await Send(request);
        return (response, JsonNode.Parse(body)!.AsObject());
    }

    public async Task<string> CreateProfile(string reference, string? key = null)
    {
        var (response, json) = await SendJson(Request(HttpMethod.Post, "/v1/user_profiles",
            new { access_type = "application", external_user_details = new { reference_id = reference } }, key ?? Key));
        Assert.Equal(200, (int)response.StatusCode);
        return (string)json["id"]!;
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

    public static object Message(string text, string model = "claude-haiku-5-5", int maxTokens = 256, bool stream = false) =>
        new Dictionary<string, object>
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            ["messages"] = new[] { new { role = "user", content = text } },
            ["stream"] = stream,
        };

    public static void AssertError(HttpResponseMessage response, JsonObject json, int status, string type, string? contains = null)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("error", (string?)json["type"]);
        Assert.Equal(type, (string?)json["error"]!["type"]);
        if (contains is not null) Assert.Contains(contains, (string?)json["error"]!["message"]);
        Assert.StartsWith("req_01", response.Headers.GetValues("request-id").Single());
    }
}
