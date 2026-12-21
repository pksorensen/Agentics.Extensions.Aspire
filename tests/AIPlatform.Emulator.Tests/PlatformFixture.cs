using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Hosting.Foundry.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The real Foundry emulator on a TestServer, and the platform emulator in front of it. Settings go in
/// through <c>UseSetting</c>, so several platforms (one per data directory) can run side by side.
/// </summary>
public sealed class PlatformFixture : IAsyncLifetime
{
    public const string PlatformUrl = "http://localhost:7300";
    public const string PortalOrigin = "http://localhost:7373";
    public const string AccountKey = "tangkraft-local-account-key";
    public const string Mikkel = "mikkel.lund@tangkraft.test";
    public const string Anders = "anders.berg@tangkraft.test";

    private WebApplication? _foundry;
    private readonly List<IDisposable> _platforms = [];

    public HttpMessageHandler FoundryHandler => _foundry!.GetTestServer().CreateHandler();
    public HttpClient Foundry { get; private set; } = null!;
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;

    public static string Seed(long tokensPerMinute = 200_000, string? extraSeedProjects = null, string? dataDir = null) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "dataDir": {{System.Text.Json.JsonSerializer.Serialize(dataDir)}},
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin", "portal": "{{PortalOrigin}}" },
          "allowedOrigins": ["{{PortalOrigin}}"],
          "selfServiceProjects": true,
          "defaultTier": "experiment",
          "demoApproval": true,
          "users": [
            { "username": "{{Mikkel}}", "name": "Mikkel Lund", "admin": false },
            { "username": "{{Anders}}", "name": "Anders Berg", "admin": true }
          ],
          "clients": [
            { "clientId": "aip-cli", "grants": ["device_code", "authorization_code", "refresh_token"],
              "redirectUris": ["http://127.0.0.1:51789/callback", "http://127.0.0.1:51790/callback", "http://127.0.0.1:51791/callback"] },
            { "clientId": "aip-portal", "grants": ["authorization_code", "refresh_token"], "redirectUris": ["{{PortalOrigin}}/callback"] }
          ],
          "tiers": {
            "experiment": { "tokensPerMinute": {{tokensPerMinute}}, "tokensPerMonth": 5000000 },
            "standard":   { "tokensPerMinute": 60000, "tokensPerMonth": 10000000 },
            "tiny":       { "tokensPerMinute": 1, "tokensPerMonth": 5000000 }
          },
          "upstreams": [
            { "id": "foundry", "kind": "foundry-emulator", "baseUrl": "http://foundry.test", "account": "tangkraft-se", "accountKey": "{{AccountKey}}" }
          ],
          "models": [
            { "id": "chat-eu", "family": "gpt-5.1", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["SE"], "attestation": "declared", "upstream": "foundry", "deployment": "gpt-5.1" },
            { "id": "chat-small-eu", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["SE"], "attestation": "declared", "upstream": "foundry", "deployment": "gpt-5-mini" },
            { "id": "code-eu", "family": "gpt-5.1-codex", "kinds": ["chat"], "protocols": ["openai.responses", "openai.chat"], "geography": ["SE"], "attestation": "declared", "upstream": "foundry", "deployment": "gpt-5.1-codex" },
            { "id": "chat-global", "family": "gpt-5.1", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "attestation": "declared", "upstream": "foundry", "deployment": "gpt-5.1-global" }
          ],
          "tierDefaults": { "chat": "chat-eu", "chat-small": "chat-small-eu", "code": "code-eu" },
          "projectPolicy": { "dataBoundary": ["EU"], "attestationFloor": "declared", "recording": { "allowed": false, "stages": [] } },
          "seedProjects": {{extraSeedProjects ?? "[]"}},
          "mirrorIntervalSeconds": 10
        }
        """;

    private const string FoundrySeed = $$"""
        {"Accounts":[{"Name":"tangkraft-se","SubscriptionId":"00000000-0000-4000-8000-0000000000f1","ResourceGroup":"rg-ai","Location":"swedencentral","Kind":"AIServices",
          "Deployments":[
            {"Name":"gpt-5.1","ModelName":"gpt-5.1","ModelVersion":"2025-11-13","ModelFormat":"OpenAI","SkuName":"DataZoneStandard","Capacity":100},
            {"Name":"gpt-5-mini","ModelName":"gpt-5-mini","ModelVersion":"2025-08-07","ModelFormat":"OpenAI","SkuName":"DataZoneStandard","Capacity":100},
            {"Name":"gpt-5.1-codex","ModelName":"gpt-5.1-codex","ModelVersion":"2025-11-13","ModelFormat":"OpenAI","SkuName":"DataZoneStandard","Capacity":100},
            {"Name":"gpt-5.1-global","ModelName":"gpt-5.1","ModelVersion":"2025-11-13","ModelFormat":"OpenAI","SkuName":"GlobalStandard","Capacity":100}],
          "Keys":[{"Name":"key1","Value":"{{AccountKey}}"}]}]}
        """;

    /// <summary>The exception a platform that must not start throws. The test host has a race of its own: when
    /// starting fails, it sometimes reports an <see cref="ObjectDisposedException"/> for its service provider instead
    /// of the start's own exception. That one is not the platform's answer, so a fresh platform is tried again.</summary>
    public static Exception StartFailure(Func<WebApplicationFactory<Program>> make, List<IDisposable> owned)
    {
        for (var attempt = 1; ; attempt++)
        {
            var factory = make();
            owned.Add(factory);
            var e = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            if (e is ObjectDisposedException && attempt < 5) continue;
            return e;
        }
    }

    public static string NewDataDir() => Path.Combine(AppContext.BaseDirectory, "aip-test-data", Guid.NewGuid().ToString("n"));

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["FOUNDRY_EMULATOR_JSON"] = FoundrySeed;
        builder.Logging.ClearProviders();
        builder.Services.AddFoundryEmulator(builder.Configuration);
        _foundry = builder.Build();
        _foundry.MapFoundryEmulator();
        await _foundry.StartAsync();
        Foundry = _foundry.GetTestClient();

        Factory = CreatePlatform(Seed(), NewDataDir());
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    /// <summary>A platform on its own data directory, upstream wired to the shared Foundry.</summary>
    public WebApplicationFactory<Program> CreatePlatform(string seed, string dataDir)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", dataDir);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => FoundryHandler));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        return factory;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_foundry is not null) await _foundry.DisposeAsync();
    }

    // ---- helpers ----

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Device flow with PKCE, approved through the demo hook (contracts C§3.5).</summary>
    public static async Task<JsonObject> SignInAsync(HttpClient client, string username, string scope = "ai.develop")
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await PostFormAsync(client, "/idp/device/code", new()
        {
            ["client_id"] = "aip-cli", ["scope"] = scope, ["resource"] = PlatformUrl,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        });
        Assert.Equal(HttpStatusCode.OK, code.Status);
        var approve = await client.PostAsJsonAsync("/x/agentics/demo/device/approve",
            new { userCode = code.Body["user_code"]!.GetValue<string>(), username }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        var token = await PostFormAsync(client, "/idp/token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli",
            ["device_code"] = code.Body["device_code"]!.GetValue<string>(), ["resource"] = PlatformUrl, ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, token.Status);
        return token.Body;
    }

    public static async Task<string> TokenAsync(HttpClient client, string username, string scope = "ai.develop") =>
        (await SignInAsync(client, username, scope))["access_token"]!.GetValue<string>();

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static async Task<(HttpStatusCode Status, JsonObject Body)> PostFormAsync(HttpClient client, string url, Dictionary<string, string> form)
    {
        using var response = await client.PostAsync(url, new FormUrlEncodedContent(form), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, (JsonNode.Parse(text) as JsonObject)!);
    }

    public static async Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> SendAsync(
        HttpClient client, HttpMethod method, string url, string? bearer = null, object? body = null, Action<HttpRequestMessage>? tweak = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) request.Content = JsonContent.Create(body);
        tweak?.Invoke(request);
        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        JsonNode? node = null;
        if (text.Length > 0 && text.TrimStart() is ['{' or '[', ..]) node = JsonNode.Parse(text);
        return (response.StatusCode, node, response);
    }

    /// <summary>Creates a project with an app and a dev registration, and mints a developer key.</summary>
    public static async Task<(JsonObject Grant, string Key, string CredentialId)> RegisterAsync(HttpClient client, string token,
        string project, string app, object? request = null, string tier = "experiment")
    {
        var grant = await RegisterWithoutKeyAsync(client, token, project, app, request, tier);
        var mint = await MintAsync(client, token, project, app);
        Assert.Equal(HttpStatusCode.Created, mint.Status);
        return (grant, mint.Body!["key"]!.GetValue<string>(), mint.Body!["id"]!.GetValue<string>());
    }

    /// <summary>Creates a project with an app and a dev registration; no key.</summary>
    public static async Task<JsonObject> RegisterWithoutKeyAsync(HttpClient client, string token,
        string project, string app, object? request = null, string tier = "experiment")
    {
        var created = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", token, new { id = project, displayName = project, tier });
        Assert.True(created.Status is HttpStatusCode.Created or HttpStatusCode.Conflict, $"create project: {created.Status} {created.Body}");
        var put = await SendAsync(client, HttpMethod.Put, $"/api/v1/projects/{project}/apps/{app}", token, new { displayName = app });
        Assert.True(put.Status is HttpStatusCode.Created or HttpStatusCode.OK, $"put app: {put.Status} {put.Body}");
        var grant = await SendAsync(client, HttpMethod.Put, $"/api/v1/projects/{project}/apps/{app}/stages/dev", token,
            request ?? new { roles = new object[] { new { name = "chat" }, new { name = "code", protocols = new[] { "openai.responses" } } }, dataBoundary = new[] { "EU" } });
        Assert.Equal(HttpStatusCode.OK, grant.Status);
        return (JsonObject)grant.Body!;
    }

    /// <summary>Mints a developer key at the dev stage; the answer as it came.</summary>
    public static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> MintAsync(HttpClient client, string token, string project, string app) =>
        SendAsync(client, HttpMethod.Post, $"/api/v1/projects/{project}/apps/{app}/stages/dev/credentials", token, new { label = "test" });

    /// <summary>The model the caller may name, plus every way measured or read of steering a routing upstream to
    /// another one: a header over the body's model, a top-level fallback list, a gateway fallback list under
    /// providerOptions, and a proxy's client fallbacks.</summary>
    public const string SteeredModel = "steered/other-model";

    public static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> SteeringChatAsync(HttpClient client, string key, string model) =>
        SendAsync(client, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new JsonObject
            {
                ["model"] = model,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Say hello." }),
                ["models"] = new JsonArray(SteeredModel),
                ["providerOptions"] = new JsonObject { ["gateway"] = new JsonObject { ["models"] = new JsonArray(SteeredModel) } },
                ["fallbacks"] = new JsonArray(SteeredModel),
            },
            r =>
            {
                r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                r.Headers.TryAddWithoutValidation("ai-model-id", SteeredModel);
            });

    public static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> ChatAsync(HttpClient client, string key, string model,
        bool stream = false, string header = "authorization") =>
        SendAsync(client, HttpMethod.Post, "/openai/v1/chat/completions", null,
            stream
                ? new { model, stream = true, messages = new[] { new { role = "user", content = "Say hello." } } }
                : new { model, messages = new[] { new { role = "user", content = "Say hello." } } },
            r =>
            {
                if (header == "authorization") r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                else r.Headers.TryAddWithoutValidation(header, key);
            });
}

[CollectionDefinition(nameof(PlatformCollection))]
public sealed class PlatformCollection : ICollectionFixture<PlatformFixture>;
