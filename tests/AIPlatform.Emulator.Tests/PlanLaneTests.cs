using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AnthropicOrganization.Emulator;
using Aspire.Hosting.OpenAIOrganization.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ZstdSharp;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

public sealed partial class PlanLaneTests : IAsyncDisposable
{
    private readonly string _dir = NewDataDir();
    private readonly List<WebApplication> _vendors = [];
    private readonly List<WebApplicationFactory<Program>> _platforms = [];
    private readonly List<(string Path, string Auth, byte[] Body, bool Project)> _received = [];
    private readonly string _sourceToken = "fictional-ingest-token-for-seat-tests";
    private const string Repository = "https://git.example.test/team/demo";
    private string _organization = "org-one";
    private bool _active = true;
    private static string Id(bool messages, string org = "org-one") => (messages ? "anthropic:" : "chatgpt:") + org + (messages ? ":team" : ":business");

    private async Task<HttpClient> Vendor(bool messages = true)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Configuration["ANTHROPIC_DATA_DIR"] = b.Configuration["OPENAI_DATA_DIR"] = "";
        if (messages) b.Services.AddAnthropicEmulator(b.Configuration);
        else b.Services.AddOpenAIOrganizationEmulator(b.Configuration);
        var app = b.Build(); _vendors.Add(app);
        app.Use(async (c, next) =>
        {
            c.Request.EnableBuffering();
            using var body = new MemoryStream(); await c.Request.Body.CopyToAsync(body, Ct); c.Request.Body.Position = 0;
            lock (_received) _received.Add((c.Request.Path + c.Request.QueryString, c.Request.Headers.Authorization.ToString(), body.ToArray(), c.Request.Headers.ContainsKey("x-aip-project")));
            c.Response.OnStarting(() =>
            {
                if (c.Request.Headers["x-client-request-id"].ToString() is { Length: > 0 } id) c.Response.Headers["request-id"] = id;
                return Task.CompletedTask;
            });
            await next(c);
        });
        if (messages)
        {
            // Two vendor-verified organisations can share a configured upstream.
            app.MapPost("/verify", () => Results.Json(new { active = _active, sub = "pilot", email = "pilot@seat.test", workspace = _organization, planType = "team", seatTier = "premium" }));
            app.MapAnthropicEmulator();
        }
        else app.MapOpenAIOrganizationEmulator();
        await app.StartAsync(Ct);
        var client = new HttpClient { BaseAddress = new(app.Urls.Single()) };
        if (!messages)
        {
            using var configured = await client.PutAsJsonAsync("/_emulator/workspace", new OpenAISeatPlan("business"), Ct);
            configured.EnsureSuccessStatusCode();
        }
        return client;
    }

    private HttpClient Platform(HttpClient vendor, bool messages = true, bool verify = true, string storage = "file", string[]? organizations = null, bool telemetry = false)
    {
        var config = JsonNode.Parse(Seed())!.AsObject();
        // In-process fake upstreams exercise the untouched §9 pipeline on both surfaces.
        config["upstreams"] = JsonSerializer.SerializeToNode(new[] { new { id = "fake", kind = "fake" } });
        foreach (var model in config["models"]!.AsArray()) model!["upstream"] = "fake";
        config["models"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { id = "claude", family = "claude", protocols = new[] { "anthropic.messages" }, geography = new[] { "SE" }, deployment = "claude", upstream = "fake" }));
        config["planStorage"] = storage;
        var profile = messages ? "anthropic-seat" : "chatgpt-seat";
        var settings = telemetry ? Settings(messages ? "claude-code" : "codex") : null;
        config["plans"] = JsonSerializer.SerializeToNode(new[] { new PlanConfig("vendor", profile, 150, "USD", vendor.BaseAddress!.ToString().TrimEnd('/'), Telemetry: settings, Organizations: organizations, Prices: new() { ["premium"] = 180 }) });
        if (verify) config["planProfiles"] = JsonSerializer.SerializeToNode(new Dictionary<string, object> { [profile] = messages
            ? new { identity = new { introspectionUrl = vendor.BaseAddress + "verify" } }
            : (object)new { identity = new { jwksUrl = vendor.BaseAddress + ".well-known/jwks.json" } } });
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", config.ToJsonString()); b.UseSetting("AIP_DATA_DIR", _dir); b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory); return factory.CreateClient();
    }

    private static async Task<JsonNode> Seat(HttpClient vendor, bool messages = true)
    {
        using var response = await vendor.PostAsJsonAsync("/_emulator/seats", new { email = "pilot@seat.test", displayName = "Test Pilot", name = "Test Pilot" }, Ct);
        response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<JsonNode>(Ct))!;
    }

    private static HttpRequestMessage Request(JsonNode seat, bool messages = true, string? project = null, string requestId = "request-one")
    {
        var body = messages ? JsonSerializer.SerializeToUtf8Bytes(new { model = "claude-sonnet-5-5", max_tokens = 24, messages = new[] { new { role = "user", content = "fictional prompt" } } })
            : JsonSerializer.SerializeToUtf8Bytes(new { model = "gpt-5.1-codex", input = "say hi", stream = true });
        if (!messages) { using var compressor = new Compressor(); body = compressor.Wrap(body).ToArray(); }
        var request = new HttpRequestMessage(HttpMethod.Post, messages ? "/anthropic/v1/messages?beta=true" : "/openai/v1/responses") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Authorization = new("Bearer", messages ? (string)seat["accessToken"]! : (string)seat["tokens"]!["access_token"]!);
        request.Headers.Add("x-client-request-id", requestId); request.Headers.Add("session-id", "session-one");
        if (messages) { request.Headers.Add("x-claude-code-session-id", "session-one"); request.Headers.Add("anthropic-beta", "oauth-2025-04-20"); request.Headers.Add("anthropic-version", "2023-06-01"); }
        else
        {
            request.Content.Headers.ContentEncoding.Add("zstd");
            request.Headers.Add("chatgpt-account-id", (string)seat["tokens"]!["account_id"]!);
        }
        if (project is not null) request.Headers.Add("x-aip-project", project);
        return request;
    }

    private static async Task<JsonNode> Inspect(HttpClient platform, string path)
    {
        var admin = await TokenAsync(platform, Anders, "ai.admin");
        using var response = await SendAsync(platform, HttpMethod.Get, "/api/v1/plans" + path, admin).ContinueWith(t => t.Result.Response, Ct);
        response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<JsonNode>(Ct))!;
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Shared_base_url_classifies_keys_and_seats_and_preserves_vendor_bytes(bool messages)
    {
        using var vendor = await Vendor(messages); var seat = await Seat(vendor, messages);
        if (!messages)
        {
            var claims = JsonNode.Parse(Encoding.UTF8.GetString(Ids.FromBase64Url(((string)seat["tokens"]!["access_token"]!).Split('.')[1])))!;
            _organization = (string)claims["https://api.openai.com/auth"]!["chatgpt_account_id"]!;
        }
        using var platform = Platform(vendor, messages);
        using var request = Request(seat, messages, "demo-a"); var bytes = await request.Content!.ReadAsByteArrayAsync(Ct);
        using var response = await platform.SendAsync(request, Ct); Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var call = Assert.Single((await Inspect(platform, "/" + Id(messages, _organization) + "/calls"))["calls"]!.AsArray())!;
        Assert.Equal("verified", (string?)call["confidence"]); Assert.Equal("demo-a", (string?)call["project"]);
        var received = _received.Single(r => r.Path.StartsWith(messages ? "/v1/messages" : "/backend-api/codex/responses"));
        Assert.Equal(bytes, received.Body); Assert.False(received.Project); Assert.Equal(request.Headers.Authorization!.ToString(), received.Auth);
        var token = await TokenAsync(platform, Mikkel); var (_, key, _) = await RegisterAsync(platform, token, "key-demo", "app",
            new { roles = new[] { new { name = messages ? "claude" : "chat", model = messages ? "claude" : "chat-eu", protocols = new[] { messages ? "anthropic.messages" : "openai.responses" } } }, dataBoundary = new[] { "EU" } });
        using var keyCall = new HttpRequestMessage(HttpMethod.Post, messages ? "/anthropic/v1/messages" : "/openai/v1/responses")
        { Content = JsonContent.Create(messages ? (object)new { model = "claude", max_tokens = 20, messages = new[] { new { role = "user", content = "hi" } } } : new { model = "chat", input = "hi" }) };
        if (messages) keyCall.Headers.Add("x-api-key", key); else keyCall.Headers.Authorization = new("Bearer", key);
        using var keyResponse = await platform.SendAsync(keyCall, Ct); Assert.True(keyResponse.IsSuccessStatusCode, await keyResponse.Content.ReadAsStringAsync(Ct));
        if (!messages)
        {
            // The Azure-style api-key header carries a platform key too; it must not be mistaken for a seat.
            using var azureCall = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/responses") { Content = JsonContent.Create(new { model = "chat", input = "hi" }) };
            azureCall.Headers.Add("api-key", key);
            using var azureResponse = await platform.SendAsync(azureCall, Ct); Assert.True(azureResponse.IsSuccessStatusCode, await azureResponse.Content.ReadAsStringAsync(Ct));
        }
        Assert.Single((await Inspect(platform, "/" + Id(messages, _organization) + "/calls"))["calls"]!.AsArray());
        using var invalid = new HttpRequestMessage(HttpMethod.Post, messages ? "/anthropic/v1/messages" : "/openai/v1/responses") { Content = JsonContent.Create(new { model = "chat" }) };
        invalid.Headers.Authorization = new("Bearer", "fictional-invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, (await platform.SendAsync(invalid, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.PostAsync("/plans/vendor/v1/messages", JsonContent.Create(new { }), Ct)).StatusCode);
    }

    [Theory]
    [InlineData("file")] [InlineData("sqlite")]
    public async Task Observed_seats_org_lock_tiers_and_restart_are_derived_from_traffic(string storage)
    {
        using var vendor = await Vendor(); var seat = await Seat(vendor);
        using (var platform = Platform(vendor, storage: storage, organizations: ["org-one"]))
        {
            Assert.Empty((await Inspect(platform, "")).AsArray());
            using var first = await platform.SendAsync(Request(seat), Ct); first.EnsureSuccessStatusCode();
            var observed = Assert.Single((await Inspect(platform, "/" + Id(true) + "/seats")).AsArray())!;
            Assert.Equal("observed", (string?)observed["source"]); Assert.Equal("premium", (string?)observed["tier"]);
            Assert.NotNull(observed["firstSeen"]); Assert.NotNull(observed["lastSeen"]);
            _organization = "org-two";
            using var second = await platform.SendAsync(Request(seat), Ct); second.EnsureSuccessStatusCode();
            Assert.Equal(2, (await Inspect(platform, "")).AsArray().Count);
            var compliance = await Inspect(platform, "/" + Id(true, "org-two") + "/compliance");
            Assert.Equal("unlisted-organization", (string?)Assert.Single(compliance["violations"]!.AsArray())!["reason"]);
            var allocation = await Inspect(platform, "/" + Id(true) + "/allocation");
            Assert.Equal(180m, (decimal)Assert.Single(allocation["projects"]!.AsArray())!["amount"]!);
        }
        await _platforms[0].DisposeAsync(); _platforms.Clear();
        using var again = Platform(vendor, storage: storage);
        Assert.Equal(2, (await Inspect(again, "")).AsArray().Count);
        Assert.Single((await Inspect(again, "/" + Id(true) + "/seats")).AsArray());
        var text = string.Join("", Directory.EnumerateFiles(_dir).Where(p => p.EndsWith("jsonl")).Select(File.ReadAllText));
        Assert.DoesNotContain((string)seat["accessToken"]!, text); Assert.DoesNotContain("fictional prompt", text);
    }

    [Fact]
    public async Task Client_asserted_identity_is_recorded_without_creating_seats()
    {
        using var vendor = await Vendor(); var seat = await Seat(vendor);
        using var platform = Platform(vendor, verify: false);
        using var request = Request(seat); using var response = await platform.SendAsync(request, Ct); Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty((await Inspect(platform, "/anthropic:unknown:unknown/seats")).AsArray());
        var call = Assert.Single((await Inspect(platform, "/anthropic:unknown:unknown/calls"))["calls"]!.AsArray())!;
        Assert.Equal("client-asserted", (string?)call["confidence"]);
    }

    [Fact]
    public async Task Verification_failure_does_not_prevent_vendor_relay_or_create_a_seat()
    {
        using var vendor = await Vendor(); var seat = await Seat(vendor); _active = false;
        using var platform = Platform(vendor);
        using var response = await platform.SendAsync(Request(seat), Ct); response.EnsureSuccessStatusCode();
        var call = Assert.Single((await Inspect(platform, "/anthropic:unknown:unknown/calls"))["calls"]!.AsArray())!;
        Assert.Equal("invalid", (string?)call["confidence"]);
        Assert.Empty((await Inspect(platform, "/anthropic:unknown:unknown/seats")).AsArray());
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var factory in _platforms) await factory.DisposeAsync();
        foreach (var vendor in _vendors) await vendor.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
