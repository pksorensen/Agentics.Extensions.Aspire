using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.OpenAIOrganization.Emulator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace OpenAIOrganization.Emulator.Tests;

/// <summary>A fresh emulator per test: its organisation, rate windows and clock are its own. Only the opt-in
/// Codex tests bind a loopback port. The keys are made up; none of them is or resembles a real OpenAI key.</summary>
public sealed class Emulator : IDisposable
{
    public const string AdminKey = "sk-admin-TestTangkraftAdmin0000000000000000000000000000000000000000000";
    public const string ProjectKey = "sk-proj-TestTangkraftProject00000000000000000000000000000000000000000";
    public const string ProjectId = "proj_TangkraftDefault0000000";
    public const string ProtectedId = "proj_TangkraftProduction0000";

    private readonly WebApplicationFactory<Program> _factory;

    public Emulator(OpenAIBehaviour? behaviour = null, string? dataDir = null, long? spendLimitCents = null,
        OpenAISeatPlan? seatPlan = null, X509Certificate2? leaf = null)
    {
        var seed = new OpenAIEmulatorSeed(
            [AdminKey],
            [
                new OpenAIProjectSeed(ProjectId, "Tangkraft dev", Keys: [new OpenAIKeySeed("tangkraft-shared", ProjectKey, spendLimitCents)]),
                new OpenAIProjectSeed(ProtectedId, "Tangkraft production", Protected: true),
            ],
            behaviour ?? new OpenAIBehaviour()) { SeatPlan = seatPlan };
        Time = new FakeTimeProvider(leaf is null ? new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero) : DateTimeOffset.UtcNow);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting(OpenAIEmulatorExtensions.SeedKey, JsonSerializer.Serialize(seed));
            b.UseSetting("OPENAI_DATA_DIR", dataDir ?? "");
            b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(Time));
        });
        if (leaf is null) Client = _factory.CreateClient();
        else
        {
            _factory.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0, listen => listen.UseHttps(leaf)));
            var server = _factory.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            Client = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, certificate, _, _) => leaf.Equals(certificate),
            }) { BaseAddress = new Uri(address) };
        }
    }

    public FakeTimeProvider Time { get; }
    public HttpClient Client { get; }
    internal OpenAIEmulatorState State => _factory.Services.GetRequiredService<OpenAIEmulatorState>();

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
    }

    public static HttpRequestMessage Request(HttpMethod method, string path, object? body = null, string? bearer = ProjectKey)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body is string s ? s : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    public static HttpRequestMessage Post(string path, object body, string? bearer = ProjectKey) => Request(HttpMethod.Post, path, body, bearer);

    public static HttpRequestMessage Admin(HttpMethod method, string path, object? body = null) =>
        Request(method, "/v1/organization" + path, body, AdminKey);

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

    /// <summary>Creates a service account in <paramref name="project"/> and returns its id and its key's id and value.</summary>
    public async Task<(string Account, string KeyId, string Key)> ServiceAccount(string project = ProjectId, string name = "tangkraft-sa", object? spendLimit = null)
    {
        var body = new Dictionary<string, object> { ["name"] = name };
        if (spendLimit is not null) body["spend_limit"] = spendLimit;
        var (response, json) = await SendJson(Admin(HttpMethod.Post, $"/projects/{project}/service_accounts", body));
        Assert.True(response.IsSuccessStatusCode, json.ToJsonString());
        return ((string)json["id"]!, (string)json["api_key"]!["id"]!, (string)json["api_key"]!["value"]!);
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

    public static Dictionary<string, object?> Chat(string text, string model = "gpt-6.1-terra", bool stream = false, int? maxCompletionTokens = null) =>
        new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[] { new { role = "user", content = text } },
            ["stream"] = stream,
            ["max_completion_tokens"] = maxCompletionTokens,
            ["stream_options"] = stream ? new { include_usage = true } : null,
        }.Where(kv => kv.Value is not null).ToDictionary();

    /// <summary>The error object of an OpenAI error envelope, asserting the envelope's four fields are there.</summary>
    public static JsonObject Error(JsonObject json)
    {
        var error = json["error"]!.AsObject();
        foreach (var field in new[] { "message", "type", "param", "code" }) Assert.True(error.ContainsKey(field), $"error.{field} missing: {json}");
        return error;
    }
}
