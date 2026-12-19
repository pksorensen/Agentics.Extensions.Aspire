using System.Net;
using AIPlatform.Emulator.Native;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Scaleway;
using Aspire.Hosting.Scaleway.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Scaleway.Emulator.Tests;

/// <summary>
/// The whole chain with no Scaleway account: the AI platform in front of the Scaleway emulator (the one
/// <c>AddScaleway(...).RunAsEmulator()</c> runs), both in-process on TestServers. It checks that the platform's
/// Scaleway provider and the emulator agree: the three surfaces through the shared key, a Project in the URL, a pool of
/// two moving off a key Scaleway refuses (403) but not off a 423 or 429, a locked model (423) as the platform's 503, the
/// Project rate limit (429) as upstream_rate_limited, a rerouted model refused, the service's headers kept back, and no
/// secret key or Project id in any answer or log line.
/// </summary>
[Collection(nameof(PlatformChainCollection))]
public sealed class PlatformChainTests : IAsyncLifetime
{
    // Made up, in Scaleway's shapes; not real keys.
    private const string SharedKey = "00000000-0000-4000-8000-00000000c0a1";
    private const string PoolKey = "00000000-0000-4000-8000-00000000c0b2";
    private const string Project = "11111111-2222-4333-8444-555555555555";
    private const string AdminKey = "00000000-0000-4000-8000-0000000a0d01";
    private const string Organization = "99999999-8888-4777-8666-555555555555";
    private const string PlatformUrl = "http://localhost:7300";
    private const string Mikkel = "mikkel.lund@tangkraft.test";
    private const string Anders = "anders.berg@tangkraft.test";

    private WebApplication? _scaleway;
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private readonly List<string> _logs = [];
    /// <summary>Every secret key the emulator's IAM API handed the platform in a test: none may reach a caller or a log.</summary>
    private readonly HashSet<string> _mintedSecrets = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScalewayState Service => _scaleway!.Services.GetRequiredService<ScalewayState>();

    private async Task StartScalewayAsync(ScalewayBehaviour? behaviour = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var seed = new ScalewaySeed([new("tangkraft-shared", "SCWTANGKRAFT0000000A", SharedKey), new("tangkraft-pool-b", "SCWTANGKRAFT0000000B", PoolKey)],
            Project, behaviour ?? new ScalewayBehaviour(),
            AdminKeys: [new("tangkraft-iam", "SCWTANGKRAFT0000ADM1", AdminKey)], OrganizationId: Organization);
        builder.Configuration[ScalewayEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        builder.Configuration[ScalewayEmulatorExtensions.DataDirKey] = "";
        builder.Services.AddScalewayEmulator(builder.Configuration);
        _scaleway = builder.Build();
        _scaleway.MapScalewayEmulator();
        await _scaleway.StartAsync(Ct);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_scaleway is not null) await _scaleway.DisposeAsync();
    }

    private static string Seed(string settings, string baseUrl = "http://scaleway-emulator.test/v1", string pool = "", string geography = "\"FR\"", string chatProtocols = "\"openai.chat\", \"openai.responses\"", string dataPlane = "full") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["EU"] },
          "upstreams": [
            { "id": "scaleway", "kind": "openai-compatible", "baseUrl": "{{baseUrl}}",
              "apiKeyVariable": "SCW_SECRET_KEY", "dataPlane": "{{dataPlane}}",
              "native": { "kind": "scaleway", {{pool}} "settings": { {{settings}} } } }
          ],
          "models": [
            { "id": "chat-eu", "family": "mistral-small", "kinds": ["chat"], "protocols": [{{chatProtocols}}], "geography": [{{geography}}], "upstream": "scaleway", "deployment": "mistral-small-3.2-24b-instruct-2506" },
            { "id": "chat-gone", "family": "retired", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["EU"], "upstream": "scaleway", "deployment": "tangkraft-retired-1" },
            { "id": "embed-eu", "family": "bge", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["EU"], "upstream": "scaleway", "deployment": "bge-multilingual-gemma2" }
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    private WebApplicationFactory<Program> Factory(string seed, Dictionary<string, string>? extra = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", Path.Combine(AppContext.BaseDirectory, "aip-chain-data", Guid.NewGuid().ToString("n")));
            b.UseSetting("SCW_SECRET_KEY", SharedKey);
            foreach (var (k, v) in extra ?? []) b.UseSetting(k, v);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _scaleway!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(new LogCapture(_logs));
            });
        });
        _platforms.Add(factory);
        return factory;
    }

    private HttpClient Platform(string seed, Dictionary<string, string>? extra = null) => Factory(seed, extra).CreateDefaultClient(new Recorder(_seen));

    // ---- the platform's protocol, as a developer reaches it ----

    private static async Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> SendAsync(
        HttpClient client, HttpMethod method, string url, string? bearer = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is JsonNode node) request.Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        JsonNode? parsed = null;
        if (text.Length > 0 && text.TrimStart() is ['{' or '[', ..]) parsed = JsonNode.Parse(text);
        return (response.StatusCode, parsed, response);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> PostFormAsync(HttpClient client, string url, Dictionary<string, string> form)
    {
        using var response = await client.PostAsync(url, new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, (JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct)) as JsonObject)!);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<string> TokenAsync(HttpClient client, string username, string scope = "ai.develop")
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await PostFormAsync(client, "/idp/device/code", new()
        {
            ["client_id"] = "aip-cli", ["scope"] = scope, ["resource"] = PlatformUrl, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        });
        Assert.Equal(HttpStatusCode.OK, code.Status);
        var approve = await client.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = code.Body["user_code"]!.GetValue<string>(), username }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        var token = await PostFormAsync(client, "/idp/token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli",
            ["device_code"] = code.Body["device_code"]!.GetValue<string>(), ["resource"] = PlatformUrl, ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, token.Status);
        return token.Body["access_token"]!.GetValue<string>();
    }

    private static async Task<string> RegisterAsync(HttpClient c)
    {
        var token = await TokenAsync(c, Mikkel);
        Assert.True((await SendAsync(c, HttpMethod.Post, "/api/v1/projects", token, new { id = "kundeservice", displayName = "kundeservice", tier = "experiment" })).Status
            is HttpStatusCode.Created or HttpStatusCode.Conflict);
        Assert.True((await SendAsync(c, HttpMethod.Put, "/api/v1/projects/kundeservice/apps/assistent", token, new { displayName = "assistent" })).Status
            is HttpStatusCode.Created or HttpStatusCode.OK);
        var grant = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/kundeservice/apps/assistent/stages/dev", token, new
        {
            roles = new object[] { new { name = "chat-eu" }, new { name = "chat-gone" }, new { name = "embed-eu", kind = "embedding", protocols = new[] { "openai.embeddings" } } },
            dataBoundary = new[] { "EU" },
        });
        Assert.Equal(HttpStatusCode.OK, grant.Status);
        Assert.Equal("active", grant.Body!["status"]!.GetValue<string>());
        var mint = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/assistent/stages/dev/credentials", token, new { label = "chain" });
        Assert.Equal(HttpStatusCode.Created, mint.Status);
        return mint.Body!["key"]!.GetValue<string>();
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Chat(HttpClient c, string key, string model = "chat-eu", bool stream = false) =>
        SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key, stream
            ? new { model, stream = true, messages = new[] { new { role = "user", content = "Sig hej." } } }
            : new { model, messages = new[] { new { role = "user", content = "Sig hej." } } });

    private void AssertNothingLeaked()
    {
        Assert.NotEmpty(_seen);
        foreach (var (what, text) in _seen)
        {
            foreach (var secret in new[] { SharedKey, PoolKey, AdminKey, Project, Organization, "SCWTANGKRAFT" }.Concat(_mintedSecrets))
                Assert.False(text.Contains(secret, StringComparison.OrdinalIgnoreCase), $"{what} carries a Scaleway secret, access key or the Project id.");
            Assert.False(text.Contains("x-ratelimit-", StringComparison.OrdinalIgnoreCase), $"{what} carries the operator's rate-limit headers.");
            Assert.False(text.Contains("envoy", StringComparison.OrdinalIgnoreCase), $"{what} names the service's proxy.");
            Assert.False(text.Contains("x-request-id", StringComparison.OrdinalIgnoreCase), $"{what} carries the service's request id.");
        }
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.Contains("System.Net.Http.HttpClient.upstream", StringComparison.Ordinal));
        foreach (var secret in new[] { SharedKey, PoolKey, AdminKey }.Concat(_mintedSecrets))
            Assert.DoesNotContain(logs, l => l.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================================

    [Fact]
    public async Task Shared_mode_serves_the_three_surfaces_from_the_emulator_in_one_Project()
    {
        await StartScalewayAsync();
        var c = Platform(Seed("\"upstreamKeys\": \"shared\"", baseUrl: $"http://scaleway-emulator.test/{Project}/v1"));
        var key = await RegisterAsync(c);

        var chat = await Chat(c, key);
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("chat-eu", chat.Body!["model"]!.GetValue<string>());
        Assert.Contains("Emulated reply", chat.Body["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key, stream: true)).Status);
        var responses = await SendAsync(c, HttpMethod.Post, "/openai/v1/responses", key, new { model = "chat-eu", input = "Sig hej." });
        Assert.Equal(HttpStatusCode.OK, responses.Status);
        var embed = await SendAsync(c, HttpMethod.Post, "/openai/v1/embeddings", key, new { model = "embed-eu", input = "Tangkraft" });
        Assert.Equal((HttpStatusCode.OK, "embed-eu"), (embed.Status, embed.Body!["model"]!.GetValue<string>()));

        var served = Service.Requests.Where(r => r.Status == 200).ToList();
        Assert.True(served.Count >= 4);
        Assert.All(served, r => Assert.Equal(("tangkraft-shared", Project), (r.KeyName, r.ProjectInPath)));
        // Responses goes stateless: the platform pins store=false.
        Assert.Contains(Service.Requests, r => r.Path == "/v1/responses" && r.Body!.Contains("\"store\":false", StringComparison.Ordinal));

        // A model the service does not serve: the platform's 502 model_unavailable, not the service's 422.
        var gone = await Chat(c, key, "chat-gone");
        Assert.Equal((HttpStatusCode.BadGateway, "model_unavailable"), (gone.Status, gone.Body!["error"]!["code"]?.ToString()));
        // The geography is Scaleway's documentation (Paris), not something the platform pins.
        Assert.Equal("FR", chat.Response.Headers.GetValues("ai-platform-geography").Single());

        // No Messages surface for a Scaleway model.
        var messages = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", key, new { model = "chat-eu", max_tokens = 16, messages = new[] { new { role = "user", content = "x" } } });
        Assert.NotEqual(HttpStatusCode.OK, messages.Status);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/scaleway/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.Equal(("shared", true), (report.Body!["mode"]!.GetValue<string>(), report.Body["projectScoped"]!.GetValue<bool>()));
        Assert.Null(report.Body["enforced"]);
        Assert.Equal("declared", report.Body["geography"]!["attestation"]!.GetValue<string>());
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_pool_of_two_spreads_over_both_keys_and_moves_off_one_Scaleway_refuses()
    {
        await StartScalewayAsync();
        var c = Platform(Seed("\"upstreamKeys\": \"pool\"", pool: "\"poolKeyVariables\": [\"SCW_SECRET_KEY_2\"],"), new() { ["SCW_SECRET_KEY_2"] = PoolKey });
        var key = await RegisterAsync(c);

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var served = Service.Keys.ToDictionary(k => k.Name, k => k.Requests);
        Assert.True(served["tangkraft-shared"] >= 1 && served["tangkraft-pool-b"] >= 1, "both pool keys served");

        // The key loses its permission behind the platform's back: 403, the pool skips it, the caller sees nothing.
        Assert.True(Service.SetKey("tangkraft-pool-b", revoked: true, resetUsage: false));
        Service.ClearRequests();
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.Equal("tangkraft-shared", Service.Requests.Last().KeyName);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/scaleway/native-usage", admin);
        Assert.Equal("pool", report.Body!["mode"]!.GetValue<string>());
        var keys = report.Body["keys"]!.AsArray();
        Assert.Equal(["pool-0", "pool-1"], keys.Select(k => k!["key"]!.GetValue<string>()));
        Assert.NotNull(keys[1]!["skippedUntil"]);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_shared_key_Scaleway_refuses_is_the_platforms_502_never_invalid_credential()
    {
        await StartScalewayAsync();
        var c = Platform(Seed("\"upstreamKeys\": \"shared\""));
        var key = await RegisterAsync(c);
        Assert.True(Service.SetKey("tangkraft-shared", revoked: true, resetUsage: false));
        var refused = await Chat(c, key);
        Assert.Equal(HttpStatusCode.BadGateway, refused.Status);
        Assert.Equal("upstream_unavailable", refused.Body!["error"]!["code"]?.ToString());
        Assert.DoesNotContain("insufficient permissions", refused.Body.ToJsonString());
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_locked_model_is_503_with_Retry_After_and_the_Project_rate_limit_is_429()
    {
        await StartScalewayAsync(new ScalewayBehaviour(RequestsPerMinute: 2));
        var c = Platform(Seed("\"upstreamKeys\": \"shared\", \"lockedRetrySeconds\": \"120\""));
        var key = await RegisterAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var limited = await Chat(c, key);
        Assert.Equal((HttpStatusCode.TooManyRequests, "upstream_rate_limited"), (limited.Status, limited.Body!["error"]!["code"]?.ToString()));
        Assert.NotNull(limited.Response.Headers.RetryAfter);

        Service.SetAccount(locked: true, requestsPerMinute: 0, tokensPerMinute: null);
        var locked = await SendAsync(c, HttpMethod.Post, "/openai/v1/embeddings", key, new { model = "embed-eu", input = "Tangkraft" });
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "upstream_budget_exhausted"), (locked.Status, locked.Body!["error"]!["code"]?.ToString()));
        Assert.Equal(TimeSpan.FromSeconds(120), locked.Response.Headers.RetryAfter!.Delta);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_pool_does_not_retry_a_423_or_a_429_on_another_key_and_parks_none()
    {
        await StartScalewayAsync();
        var c = Platform(Seed("\"upstreamKeys\": \"pool\"", pool: "\"poolKeyVariables\": [\"SCW_SECRET_KEY_2\"],"), new() { ["SCW_SECRET_KEY_2"] = PoolKey });
        var key = await RegisterAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);

        // One injected answer each: a retry on the other key would have been served (200).
        foreach (var (status, expected, code) in new[] { (429, HttpStatusCode.TooManyRequests, "upstream_rate_limited"), (423, HttpStatusCode.ServiceUnavailable, "upstream_budget_exhausted") })
        {
            Service.ClearRequests();
            Service.AddFault(new ScalewayFault(status, Model: "mistral-small-3.2-24b-instruct-2506"));
            var refused = await Chat(c, key);
            Assert.Equal((expected, code), (refused.Status, refused.Body!["error"]!["code"]?.ToString()));
            Assert.Single(Service.Requests);
        }

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/scaleway/native-usage", admin);
        Assert.All(report.Body!["keys"]!.AsArray(), k => Assert.Null(k!["skippedUntil"]));
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task An_answer_from_a_rerouted_model_is_refused_and_a_422_about_the_request_is_relayed()
    {
        await StartScalewayAsync();
        var c = Platform(Seed("\"upstreamKeys\": \"shared\""));
        var key = await RegisterAsync(c);

        // Scaleway documents it may send a retired id to an alternative model: the answer is not the grant's.
        Service.SetAccount(null, null, null, reroutes: new Dictionary<string, string?> { ["mistral-small-3.2-24b-instruct-2506"] = "mistral-small-3.3-24b-instruct-2512" });
        var rerouted = await Chat(c, key);
        Assert.Equal(HttpStatusCode.BadGateway, rerouted.Status);
        var reroutedResponses = await SendAsync(c, HttpMethod.Post, "/openai/v1/responses", key, new { model = "chat-eu", input = "Sig hej." });
        Assert.Equal(HttpStatusCode.BadGateway, reroutedResponses.Status);   // ServedModels reads the Responses answer's model too
        // Spec §9.4 [D9.4-10]: every streamed event is checked; a mismatch on the first one is still a whole 502.
        Assert.Equal(HttpStatusCode.BadGateway, (await Chat(c, key, stream: true)).Status);
        Service.SetAccount(null, null, null, reroutes: new Dictionary<string, string?> { ["mistral-small-3.2-24b-instruct-2506"] = null });
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);

        // A 422 that is about the caller's request, not the model, is relayed in the native shape.
        Service.AddFault(new ScalewayFault(422, Type: "invalid_request_error", Message: "temperature must be between 0 and 2"));
        var invalid = await Chat(c, key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.Status);
        Assert.Contains("temperature", invalid.Body!["error"]!["message"]!.GetValue<string>());
        AssertNothingLeaked();
    }

    [Fact]
    public async Task An_upstream_error_body_is_relayed_with_the_Project_id_taken_out()
    {
        await StartScalewayAsync();
        Service.AddFault(new ScalewayFault(400, Type: "bad_request", Message: $"project {Project} rejected the request for key {SharedKey}"));
        var c = Platform(Seed("\"upstreamKeys\": \"shared\"", baseUrl: $"http://scaleway-emulator.test/{Project}/v1"));
        var key = await RegisterAsync(c);
        var relayed = await Chat(c, key);
        Assert.Equal(HttpStatusCode.BadRequest, relayed.Status);
        var message = relayed.Body!["error"]!["message"]!.GetValue<string>();
        Assert.Contains("[redacted]", message);
        AssertNothingLeaked();
    }

    [Theory]
    [InlineData("\"upstreamKeys\": \"registration\"", "", "\"FR\"", "needs an IAM admin key")]
    [InlineData("\"upstreamKeys\": \"shared\", \"readySeconds\": \"1\"", "", "\"FR\"", "readySeconds")]
    [InlineData("\"upstreamKeys\": \"shared\"", "", "\"DE\"", "hosted in Paris")]
    [InlineData("\"upstreamKeys\": \"pool\"", "", "\"FR\"", "names none")]
    [InlineData("\"upstreamKeys\": \"shared\", \"region\": \"fr-par\"", "", "\"FR\"", "unknown Scaleway setting")]
    [InlineData("\"upstreamKeys\": \"shared\"", "", "\"FR\"", "passthrough data plane", "passthrough")]
    public void What_the_provider_cannot_honour_stops_the_platform_at_start(string settings, string pool, string geography, string message, string dataPlane = "full")
    {
        var factory = Factory(Seed(settings, pool: pool, geography: geography, dataPlane: dataPlane));
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains(message, error.ToString());
    }

    [Theory]
    [InlineData("\"FR\"")]
    [InlineData("\"EU\"")]
    [InlineData("\"EEA\"")]
    [InlineData("\"unknown\"")]
    [InlineData("\"FR\", \"DE\"")]
    public void A_geography_that_contains_France_starts(string geography)
    {
        using var client = Factory(Seed("\"upstreamKeys\": \"shared\"", geography: geography)).CreateClient();
        Assert.NotNull(client);
    }

    // ---- a key per registration, minted through the emulator's IAM API ----

    /// <summary>Registration mode against the emulator: its IAM API on its own host (routed to the same TestServer),
    /// the admin key in SCW_ADMIN, the Project in the base URL, and instance <c>chain</c>.</summary>
    private HttpClient RegistrationPlatform(string settings = "\"readySeconds\": \"0\"") => Platform(
        Seed($"\"upstreamKeys\": \"registration\", \"instance\": \"chain\", {settings}", baseUrl: $"http://scaleway-emulator.test/{Project}/v1",
            pool: "\"adminKeyVariable\": \"SCW_ADMIN\", \"adminUrl\": \"http://scaleway-api.test\","),
        new() { ["SCW_ADMIN"] = AdminKey });

    private IServiceProvider LastPlatform => ((WebApplicationFactory<Program>)_platforms[^1]).Services;

    private const string OwnPrefix = "aipp-chain-scaleway-";

    /// <summary>This platform's applications at the emulator (not its group), and their live keys' secrets remembered.</summary>
    private List<ScalewayState.IamApplication> Ours()
    {
        foreach (var k in Service.MintedKeys) _mintedSecrets.Add(k.Key.SecretKey);
        return Service.Applications.Where(a => a.Name.StartsWith(OwnPrefix, StringComparison.Ordinal) && a.Name != OwnPrefix + "group").ToList();
    }

    private static async Task<(string Token, string Key, string Id, HttpStatusCode Status, JsonNode Mint)> RegisterOneAsync(HttpClient c, string app = "assistent")
    {
        var token = await TokenAsync(c, Mikkel);
        Assert.True((await SendAsync(c, HttpMethod.Post, "/api/v1/projects", token, new { id = "kundeservice", displayName = "kundeservice", tier = "experiment" })).Status
            is HttpStatusCode.Created or HttpStatusCode.Conflict);
        Assert.True((await SendAsync(c, HttpMethod.Put, $"/api/v1/projects/kundeservice/apps/{app}", token, new { displayName = app })).Status
            is HttpStatusCode.Created or HttpStatusCode.OK);
        var grant = await SendAsync(c, HttpMethod.Put, $"/api/v1/projects/kundeservice/apps/{app}/stages/dev", token,
            new { roles = new object[] { new { name = "chat-eu" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal(HttpStatusCode.OK, grant.Status);
        var mint = await SendAsync(c, HttpMethod.Post, $"/api/v1/projects/kundeservice/apps/{app}/stages/dev/credentials", token, new { label = "chain" });
        return (token, (string?)mint.Body?["key"] ?? "", (string?)mint.Body?["id"] ?? "", mint.Status, mint.Body!);
    }

    private static async Task WaitReadyAsync(JsonNode mint)
    {
        if ((string?)mint["readyAt"] is not { } text) return;
        var wait = DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture) - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait + TimeSpan.FromMilliseconds(50), Ct);
    }

    [Fact]
    public async Task Registration_mode_mints_an_application_and_key_per_registration_ready_at_readyAt_and_never_shows_it()
    {
        await StartScalewayAsync();
        var c = RegistrationPlatform("\"readySeconds\": \"2\"");
        var (token, key, _, status, mint) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.Created, status);

        // §8.8.1: readyAt at most 30 s on; before it 503 credential_not_ready with Retry-After.
        var readyAt = DateTimeOffset.Parse(mint["readyAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(readyAt - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(30));
        var early = await Chat(c, key);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, early.Status);
        Assert.Equal("credential_not_ready", early.Body!["error"]!["code"]!.GetValue<string>());
        Assert.NotNull(early.Response.Headers.RetryAfter);

        await WaitReadyAsync(mint);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var ours = Assert.Single(Ours());
        Assert.StartsWith(OwnPrefix + "kundeservice.assistent.dev-", ours.Name);
        Assert.True(ours.Name.Length <= 64);
        // The measured design: one group with one policy (Generative APIs on the Project), the application its member.
        var group = Assert.Single(Service.Groups, g => g.Name == OwnPrefix + "group");
        Assert.Equal([ours.Id], group.ApplicationIds);
        var policy = Assert.Single(Service.Policies, p => p.GroupId == group.Id);
        var rule = Assert.Single(policy.Rules);
        Assert.Equal(["GenerativeApisModelAccess"], rule.PermissionSets);
        Assert.Equal([Project], rule.ProjectIds!);
        var upstreamKey = Assert.Single(Service.MintedKeys);
        Assert.Equal(ours.Id, upstreamKey.ApplicationId);
        Assert.Equal(upstreamKey.Key.Name, Service.Requests.Last(r => r.Status == 200).KeyName);   // the registration's key served it, not the shared one

        // A second credential of the same registration shares the key: nothing new is minted, and it is ready now.
        var second = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/assistent/stages/dev/credentials", token, new { label = "chain-2" });
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.True((string?)second.Body!["readyAt"] is null || DateTimeOffset.Parse(second.Body["readyAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) <= DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, second.Body["key"]!.GetValue<string>())).Status);
        Assert.Single(Ours());

        // Another registration: an application of its own, in the same group; still one policy.
        var (_, other, _, _, otherMint) = await RegisterOneAsync(c, "faktura");
        await WaitReadyAsync(otherMint);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, other)).Status);
        Assert.Equal(2, Ours().Count);
        Assert.Equal(2, Assert.Single(Service.Groups, g => g.Name == OwnPrefix + "group").ApplicationIds.Count);
        Assert.Single(Service.Policies, p => p.GroupId == group.Id);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_revoked_credential_is_refused_by_the_platform_at_once_though_its_deleted_key_still_works_at_Scaleway()
    {
        // As measured: a deleted key keeps answering for about a minute.
        await StartScalewayAsync(new ScalewayBehaviour(RevocationLagSeconds: 60));
        var c = RegistrationPlatform();
        var (token, key, id, _, _) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Ours();
        var upstreamSecret = Assert.Single(Service.MintedKeys).Key.SecretKey;

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/kundeservice/apps/assistent/stages/dev/credentials/{id}", token)).Status);
        var after = await Chat(c, key);
        Assert.Equal(HttpStatusCode.Unauthorized, after.Status);
        Assert.Equal("invalid_credential", after.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Empty(Ours());                  // the application is deleted, its key with it …
        Assert.Empty(Service.MintedKeys);

        using var direct = _scaleway!.GetTestClient();
        var stillWorks = await direct.SendAsync(Emulator.Post("/v1/chat/completions", Emulator.Chat(), upstreamSecret), Ct);
        Assert.Equal(HttpStatusCode.OK, stillWorks.StatusCode);   // … yet it still answers, which is why the platform never relies on it
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Revoking_one_of_two_credentials_keeps_the_shared_application_and_removing_the_registration_deletes_it()
    {
        await StartScalewayAsync();
        var c = RegistrationPlatform();
        var (token, key, id, _, _) = await RegisterOneAsync(c);
        var second = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/assistent/stages/dev/credentials", token, new { label = "chain-2" });
        var otherKey = second.Body!["key"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, otherKey)).Status);
        var shared = Assert.Single(Ours());

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/kundeservice/apps/assistent/stages/dev/credentials/{id}", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Chat(c, key)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, otherKey)).Status);
        Assert.Equal(shared.Id, Assert.Single(Ours()).Id);   // still in use: not deleted

        // Spec §8.21: the registration's upstream objects are released with it.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, "/api/v1/projects/kundeservice/apps/assistent/stages/dev", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Chat(c, otherKey)).Status);
        Assert.Empty(Ours());
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Suspend_deletes_the_application_and_resume_mints_a_new_one()
    {
        await StartScalewayAsync(new ScalewayBehaviour(RevocationLagSeconds: 0));
        var c = RegistrationPlatform();
        var (_, key, _, _, _) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var first = Assert.Single(Ours());

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/assistent/stages/dev/suspend", admin, new { reason = "test" })).Status);
        var during = await Chat(c, key);
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), (during.Status, during.Body!["error"]!["code"]!.GetValue<string>()));
        Assert.Empty(Ours());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/assistent/stages/dev/resume", admin, new { })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.NotEqual(first.Id, Assert.Single(Ours()).Id);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_key_deleted_at_Scaleway_behind_the_platforms_back_is_minted_again_on_the_403()
    {
        await StartScalewayAsync(new ScalewayBehaviour(RevocationLagSeconds: 0));
        var c = RegistrationPlatform();
        var (_, key, _, _, _) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var gone = Assert.Single(Ours());
        Service.DeleteApplication(gone.Id);   // an operator cleaning up by hand, or the key's expiry

        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);   // refused once, repaired, retried
        var again = Assert.Single(Ours());
        Assert.NotEqual(gone.Id, again.Id);
        Assert.Single(Service.MintedKeys);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_mint_that_fails_half_way_leaves_no_application_and_is_503_upstream_capacity_exhausted()
    {
        // Two seeded keys and the admin key are three: a quota of three refuses the minted key after its application exists.
        await StartScalewayAsync(new ScalewayBehaviour(ApiKeyQuota: 3));
        var c = RegistrationPlatform();
        var (_, _, _, status, body) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("upstream_capacity_exhausted", (string?)body["code"]);   // the control plane's error shape
        Assert.Empty(Ours());                 // the application made before the key was refused is deleted again
        Assert.Empty(Service.MintedKeys);
        Assert.DoesNotContain("quota", body.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Reconcile_deletes_only_this_instances_unreferenced_applications_and_never_a_foreign_one()
    {
        await StartScalewayAsync();
        var c = RegistrationPlatform("\"readySeconds\": \"0\", \"reconcileSeconds\": \"0\"");
        var (_, key, _, _, _) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var live = Assert.Single(Ours());

        var old = DateTimeOffset.UtcNow.AddHours(-1);
        ScalewayState.IamApplication Make(string name, bool aged)
        {
            var a = Service.CreateApplication(name, null, null);
            if (aged) a.CreatedAt = old;
            return a;
        }
        var orphan = Make(OwnPrefix + "kundeservice.gammel.dev-20261201000000", aged: true);
        var young = Make(OwnPrefix + "kundeservice.ny.dev-20261214000000", aged: false);   // inside the two-minute grace
        var otherInstance = Make("aipp-other-scaleway-kundeservice.x.dev-20261201000000", aged: true);
        var otherUpstream = Make("aipp-chain-scaleway2-kundeservice.x.dev-20261201000000", aged: true);
        var otherPrefix = Make("tangkraft-chain-scaleway-kundeservice.x.dev-20261201000000", aged: true);
        var handMade = Make("ai platform", aged: true);

        await LastPlatform.GetRequiredService<NativeKeys>().SyncAsync(Ct);

        var ids = Service.Applications.Select(a => a.Id).ToHashSet();
        Assert.DoesNotContain(orphan.Id, ids);
        Assert.Contains(live.Id, ids);
        Assert.Contains(young.Id, ids);
        foreach (var foreign in new[] { otherInstance, otherUpstream, otherPrefix, handMade }) Assert.Contains(foreign.Id, ids);
        Assert.Single(Service.Groups, g => g.Name == OwnPrefix + "group");   // still in use
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
    }

    [Fact]
    public async Task Back_in_shared_mode_the_platform_deletes_what_its_registration_mode_left_and_then_its_group()
    {
        await StartScalewayAsync();
        var c = RegistrationPlatform();
        var (_, key, _, _, _) = await RegisterOneAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.Single(Ours());
        var foreign = Service.CreateApplication("ai platform", null, null);

        // The same instance, now shared, with the admin key still given: everything it made goes.
        var shared = Platform(
            Seed("\"upstreamKeys\": \"shared\", \"instance\": \"chain\", \"reconcileSeconds\": \"0\"", baseUrl: $"http://scaleway-emulator.test/{Project}/v1",
                pool: "\"adminKeyVariable\": \"SCW_ADMIN\", \"adminUrl\": \"http://scaleway-api.test\","),
            new() { ["SCW_ADMIN"] = AdminKey });
        Assert.NotNull(shared);
        await LastPlatform.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.Empty(Ours());
        Assert.DoesNotContain(Service.Groups, g => g.Name.StartsWith(OwnPrefix, StringComparison.Ordinal));
        Assert.DoesNotContain(Service.Policies, p => p.Name.StartsWith(OwnPrefix, StringComparison.Ordinal));
        Assert.Contains(Service.Applications, a => a.Id == foreign.Id);
    }

    [Fact]
    public void Registration_mode_needs_the_Project_in_the_base_url()
    {
        var factory = Factory(
            Seed("\"upstreamKeys\": \"registration\"", pool: "\"adminKeyVariable\": \"SCW_ADMIN\", \"adminUrl\": \"http://scaleway-api.test\","),
            new() { ["SCW_ADMIN"] = AdminKey });
        Assert.Contains("needs the Project", Assert.ThrowsAny<Exception>(() => factory.CreateClient()).ToString());
        var same = Factory(
            Seed("\"upstreamKeys\": \"registration\"", baseUrl: $"http://scaleway-emulator.test/{Project}/v1",
                pool: "\"adminKeyVariable\": \"SCW_ADMIN\", \"adminUrl\": \"http://scaleway-api.test\","),
            new() { ["SCW_ADMIN"] = SharedKey });
        Assert.Contains("different keys", Assert.ThrowsAny<Exception>(() => same.CreateClient()).ToString());
    }

    // ---- recording ----

    private sealed class Recorder(List<(string, string)> seen) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await response.Content.LoadIntoBufferAsync(ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var headers = string.Join("\n", response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
            lock (seen) seen.Add(($"{request.Method} {request.RequestUri?.PathAndQuery} → {(int)response.StatusCode}", headers + "\n\n" + text));
            return response;
        }
    }

    private sealed class LogCapture(List<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string category) => new Logger(lines, category);
        public void Dispose() { }
        private sealed class Logger(List<string> lines, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
            {
                var structured = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}")) : "";
                lock (lines) lines.Add($"{level} {category}: {format(state, e)} {structured} {e}");
            }
        }
    }
}

[CollectionDefinition(nameof(PlatformChainCollection), DisableParallelization = true)]
public sealed class PlatformChainCollection;
