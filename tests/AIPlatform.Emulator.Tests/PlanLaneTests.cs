using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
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
using Microsoft.Extensions.Logging;
using ZstdSharp;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

public sealed partial class PlanLaneTests : IAsyncDisposable
{
    private readonly string _dir = NewDataDir();
    private WebApplication? _vendor;
    private WebApplicationFactory<Program>? _platform;
    private string Origin => _vendor!.Urls.Single();
    private const string Admin = "/api/v1/plans";
    private const string Messages = "/plans/team/v1/messages?beta=true";
    private const string Responses = "/plans/team/backend-api/codex/responses";
    private readonly List<(string Target, string Auth, byte[] Body, bool HasProject)> _received = [];

    private async Task<HttpClient> StartVendor(bool messages = true, Action<WebApplication>? extra = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration["ANTHROPIC_DATA_DIR"] = builder.Configuration["OPENAI_DATA_DIR"] = "";
        if (messages) builder.Services.AddAnthropicEmulator(builder.Configuration);
        else builder.Services.AddOpenAIOrganizationEmulator(builder.Configuration);
        var app = _vendor = builder.Build();
        app.Use(async (http, next) =>
        {
            var r = http.Request;
            r.EnableBuffering();
            using var bytes = new MemoryStream();
            await r.Body.CopyToAsync(bytes, http.RequestAborted);
            r.Body.Position = 0;
            lock (_received) _received.Add((r.Path + r.QueryString, r.Headers.Authorization.ToString(),
                bytes.ToArray(), r.Headers.ContainsKey("x-aip-project")));
            await next();
        });
        extra?.Invoke(app);
        if (messages) app.MapAnthropicEmulator();
        else app.MapOpenAIOrganizationEmulator();
        await app.StartAsync(Ct);
        return new HttpClient { BaseAddress = new Uri(Origin) };
    }

    private HttpClient StartPlatform(bool messages = true, bool verify = false, string storage = "file",
        PlanSeat[]? seats = null, bool realPort = false, PlanTelemetryConfig? telemetry = null,
        System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null, PlanPolicy? policy = null, bool emulated = false)
    {
        var profile = messages ? "anthropic-seat" : "chatgpt-seat";
        var overrides = new Dictionary<string, object>();
        if (verify) overrides[profile] = messages
            ? new { identity = new { introspectionUrl = Origin + "/_emulator/seats/introspect" } }
            : new { identity = new { jwksUrl = Origin + "/.well-known/jwks.json" } };
        var seed = JsonSerializer.Serialize(new
        {
            publicUrl = PlatformUrl, planStorage = storage, planProfiles = overrides,
            plans = new[] { new PlanConfig("team", profile, 150, "EUR", Origin, Seats: seats, Telemetry: telemetry, Policy: policy, Emulated: emulated) },
        });
        _platform = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", _dir);
            b.ConfigureLogging(l => l.ClearProviders());
        });
        if (certificate is not null)
            _platform.UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        else if (realPort) _platform.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _platform.ClientOptions.AllowAutoRedirect = false;
        return _platform.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_platform is not null) await _platform.DisposeAsync();
        if (_vendor is not null) await _vendor.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static async Task<JsonNode> Seat(HttpClient vendor, string name = "pilot")
    {
        using var r = await vendor.PostAsJsonAsync("/_emulator/seats",
            new { email = name + "@seat.test", displayName = "Test Pilot", name = "Test Pilot" }, Ct);
        return (await r.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>(Ct))!;
    }

    private static HttpRequestMessage Message(JsonNode seat, string? project, string session, bool stream = false,
        string model = "claude-sonnet-5", string? claimed = null)
    {
        var user = new { account_uuid = claimed ?? (string?)seat["oauthAccount"]!["accountUuid"], session_id = session };
        var body = new
        {
            model, max_tokens = 20, stream, messages = new[] { new { role = "user", content = "private prompt" } },
            metadata = new { user_id = JsonSerializer.Serialize(user) },
        };
        var request = new HttpRequestMessage(HttpMethod.Post, Messages) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", (string)seat["accessToken"]!);
        request.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        request.Headers.Add("anthropic-version", "2023-06-01");
        if (project is not null) request.Headers.Add("x-aip-project", project);
        return request;
    }

    private static async Task<JsonNode> Inspect(HttpClient client, string path = "/team/calls")
    {
        var result = await SendAsync(client, HttpMethod.Get, Admin + path, await TokenAsync(client, Anders, "ai.admin"));
        Assert.Equal(HttpStatusCode.OK, result.Status);
        return result.Body!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Messages_json_and_sse_preserve_credentials_and_use_the_configured_identity(bool verify)
    {
        using var vendor = await StartVendor();
        var seat = await Seat(vendor);
        using var client = StartPlatform(verify: verify);
        var claimed = Guid.NewGuid().ToString();
        foreach (var stream in new[] { false, true })
        {
            using var request = Message(seat, "demo-a", "body", stream, "claude-opus-5", claimed);
            request.Headers.Add("x-claude-code-session-id", "header");
            var bytes = await request.Content!.ReadAsByteArrayAsync(Ct);
            using var result = await client.SendAsync(request, Ct);
            result.EnsureSuccessStatusCode();
            var response = await result.Content.ReadAsStringAsync(Ct);
            Assert.Contains(stream ? "message_delta" : "output_tokens", response);
            var received = _received.Last(r => r.Target == "/v1/messages?beta=true");
            Assert.Equal(bytes, received.Body);
            Assert.Equal("Bearer " + seat["accessToken"], received.Auth);
            Assert.False(received.HasProject);
            var call = (await Inspect(client))["calls"]!.AsArray().Last()!;
            Assert.Equal(result.Headers.GetValues("request-id").Single(), (string?)call["correlationId"]);
            Assert.Equal(verify ? "verified" : "client-asserted", (string?)call["confidence"]);
            Assert.Equal(verify ? (string?)seat["oauthAccount"]!["accountUuid"] : claimed, (string?)call["principalId"]);
            if (verify) Assert.Equal((string?)seat["oauthAccount"]!["organizationUuid"], (string?)call["workspace"]);
            Assert.Equal("header", (string?)call["sessionId"]);
            Assert.Equal("demo-a", (string?)call["project"]);
            Assert.Equal("allowed", (string?)call["quota"]![0]!["status"]);
            Assert.NotNull(call["quota"]![1]!["resetAt"]);
            Assert.True((int)call["tokens"]!["output"]! > 0);
        }
        var actual = await vendor.GetFromJsonAsync<JsonArray>("/_emulator/seat-calls", Ct);
        var calls = (await Inspect(client))["calls"]!.AsArray();
        Assert.Equal(2, calls.Count);
        for (var i = 0; i < 2; i++)
            Assert.Equal((decimal)actual![i]!["weightedTokens"]!, (decimal)calls[i]!["weightedTokens"]!);
        Assert.DoesNotContain("private prompt", File.ReadAllText(Path.Combine(_dir, "plans.jsonl")));
    }

    [Fact]
    public async Task Signed_seat_zstd_responses_and_tampered_bearer_are_relayed()
    {
        using var vendor = await StartVendor(messages: false);
        var seat = await Seat(vendor);
        using var client = StartPlatform(messages: false, verify: true);
        var token = (string)seat["tokens"]!["access_token"]!;
        using var compressor = new Compressor();
        var bytes = compressor.Wrap("""{"model":"gpt-emu","input":"hi","stream":true}"""u8).ToArray();
        var signature = token.LastIndexOf('.') + 1;
        var tampered = token[..signature] + (token[signature] == 'A' ? "B" : "A") + token[(signature + 1)..];
        foreach (var bearer in new[] { token, tampered })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Responses) { Content = new ByteArrayContent(bytes) };
            request.Headers.Authorization = new("Bearer", bearer);
            request.Content.Headers.ContentEncoding.Add("zstd");
            request.Headers.Add("session-id", "s1");
            request.Headers.Add("x-client-request-id", "corr");
            using var result = await client.SendAsync(request, Ct);
            var sent = _received.Last(r => r.Target == "/backend-api/codex/responses");
            Assert.Equal(bytes, sent.Body);
            Assert.Equal("Bearer " + bearer, sent.Auth);
            Assert.Equal(bearer == token ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, result.StatusCode);
            Assert.Contains(bearer == token ? "response.completed" : "invalid_token", await result.Content.ReadAsStringAsync(Ct));
        }
        var log = await Inspect(client);
        var call = Assert.Single(log["calls"]!.AsArray())!;
        Assert.Equal("verified", (string?)call["confidence"]);
        Assert.Equal("pilot@seat.test", (string?)call["email"]);
        Assert.Equal((string?)seat["tokens"]!["account_id"], (string?)call["workspace"]);
        Assert.NotNull(call["planType"]);
        Assert.Equal("corr", (string?)call["correlationId"]);
        Assert.Equal("s1", (string?)call["sessionId"]);
        Assert.Equal(2, call["quota"]!.AsArray().Count);
        Assert.True((decimal)call["weightedTokens"]! > 0);
        var rejected = Assert.Single(log["diagnostics"]!.AsArray())!;
        Assert.Equal("invalid", (string?)rejected["confidence"]);
        Assert.Equal(401, (int)rejected["status"]!);
        Assert.Equal("gpt-emu", (string?)rejected["model"]);
    }

    [Fact, Trait("Category", "RealClient")]
    public Task Claude_code_attributes_the_seat_call_to_the_configured_project() => RunClaude(null);

    private async Task RunClaude(string? protocol)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("RUN_CLAUDE_REAL_CLIENT") == "1", "Set RUN_CLAUDE_REAL_CLIENT=1 to run Claude Code.");
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var executable = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        Assert.SkipUnless(path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, executable))), "claude is not on PATH.");

        using var vendor = await StartVendor();
        var credentials = await Seat(vendor);
        using var client = StartPlatform(realPort: true, telemetry: protocol is null ? null : Settings());
        Assert.True(client.BaseAddress!.IsLoopback && !client.BaseAddress.IsDefaultPort);
        var account = credentials["oauthAccount"]!;
        var home = Path.Combine(AppContext.BaseDirectory, "claude-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            await File.WriteAllTextAsync(Path.Combine(home, ".claude.json"), JsonSerializer.Serialize(new { oauthAccount = account }), ct);
            var start = new ProcessStartInfo(executable)
            {
                ArgumentList = { "--strict-mcp-config", "--setting-sources", "user", "-p", "say hi" },
                WorkingDirectory = home,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // Do not inherit credentials, a parent Claude session or alternate provider settings.
            start.Environment.Clear();
            start.Environment["PATH"] = path;
            start.Environment["HOME"] = start.Environment["TMPDIR"] = start.Environment["CLAUDE_CONFIG_DIR"] = home;
            start.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = (string)credentials["accessToken"]!;
            start.Environment["ANTHROPIC_BASE_URL"] = client.BaseAddress!.GetLeftPart(UriPartial.Authority) + "/plans/team";
            if (protocol is null) start.Environment["ANTHROPIC_CUSTOM_HEADERS"] = "x-aip-project: demo-a";
            else await ConfigureClaudeTelemetry(start, client, protocol, ct);
            start.Environment["HTTPS_PROXY"] = start.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
            start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
            if (protocol is null) start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            try { await process.WaitForExitAsync(ct); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.True(process.ExitCode == 0, $"claude exited {process.ExitCode}: {await stderr} {await stdout}");
            var id = (string)account["accountUuid"]!;
            var report = await Inspect(client);
            var calls = report["calls"]!.AsArray();
            if (protocol is not null)
            {
                var lane = Assert.Single(calls, c => (string?)c!["source"] == "lane")!;
                Assert.Equal(id, (string?)lane["principalId"]);
                Assert.Equal("demo-a", (string?)lane["project"]);
                Assert.Equal("repository", (string?)lane["attributionSource"]);
                Assert.Contains(report["telemetry"]!.AsArray(), t => (string?)t!["disposition"] == "joined"
                    && (string?)t["correlationId"] == (string?)lane["correlationId"] && lane["correlationId"] is not null);
                return;
            }
            Assert.Single(calls, c => (string?)c!["principalId"] == id && (string?)c["project"] == "demo-a"
                && (string?)c["attributionSource"] == "header" && (decimal)c["weightedTokens"]! > 0);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task Allocation_and_session_attribution_survive_restart(string storage)
    {
        using var vendor = await StartVendor();
        var a = await Seat(vendor);
        var b = await Seat(vendor, "second");
        var id = (string)a["oauthAccount"]!["accountUuid"]!;
        PlanSeat[] declared = [new(id, "pilot@seat.test")];
        using var client = StartPlatform(storage: storage, seats: declared);
        (await client.SendAsync(Message(a, "alpha", "s", model: "claude-opus-5"), Ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Message(a, null, "s"), Ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Message(b, null, "unmapped"), Ct)).EnsureSuccessStatusCode();
        (await client.SendAsync(Message(b, "gamma", "other"), Ct)).EnsureSuccessStatusCode();

        var admin = await TokenAsync(client, Anders, "ai.admin");
        var before = (await Inspect(client))["calls"]!.AsArray();
        Assert.Equal("unattributed", (string?)before[1]!["project"]);
        Assert.Equal("pilot@seat.test", (string?)before[0]!["email"]);
        var mapped = await SendAsync(client, HttpMethod.Put, Admin + "/sessions/s", admin, new { project = "beta" });
        Assert.Equal(HttpStatusCode.NoContent, mapped.Status);
        Assert.Empty((await SendAsync(client, HttpMethod.Get, "/api/v1/usage", admin)).Body!["rows"]!.AsArray());

        await _platform!.DisposeAsync();
        using var again = StartPlatform(storage: storage, seats: declared);
        (await again.SendAsync(Message(a, null, "s"), Ct)).EnsureSuccessStatusCode();
        var calls = (await Inspect(again))["calls"]!.AsArray();
        Assert.Equal(5, calls.Count);
        Assert.Equal("alpha", (string?)calls[0]!["project"]);
        Assert.Equal("session", (string?)calls[1]!["attributionSource"]);
        Assert.Equal("beta", (string?)calls[1]!["project"]);
        Assert.Equal("beta", (string?)calls[4]!["project"]);
        var report = await Inspect(again, "/team/allocation");
        var seats = report["seats"]!.AsArray();
        Assert.Equal(2, seats.Count);
        foreach (var seat in seats)
        {
            var projects = seat!["projects"]!.AsArray();
            Assert.Equal(1m, projects.Sum(p => (decimal)p!["share"]!));
            Assert.Equal(150m, projects.Sum(p => (decimal)p!["amount"]!));
            Assert.Equal((decimal)seat["weightedTokens"]!, projects.Sum(p => (decimal)p!["weightedTokens"]!));
            foreach (var row in projects)
                Assert.Equal((decimal)row!["weightedTokens"]! / (decimal)seat["weightedTokens"]!, (decimal)row["share"]!, 12);
        }
        var totals = report["projects"]!.AsArray().ToDictionary(p => (string)p!["project"]!);
        Assert.Equal(["alpha", "beta", "gamma", "unattributed"], totals.Keys.Order());
        Assert.Equal(300m, totals.Values.Sum(p => (decimal)p!["amount"]!));
        Assert.True((decimal)totals["alpha"]!["amount"]! > (decimal)totals["beta"]!["amount"]!);
        var half = await Inspect(again, "/team/allocation?from=2024-04-01&to=2024-04-16");
        Assert.Equal(75m, (decimal)half["proratedPricePerSeat"]!);
        Assert.Equal("unattributed", (string?)Assert.Single(half["projects"]!.AsArray())!["project"]);
        Assert.Equal(150m, (decimal)half["projects"]![0]!["amount"]!);
        Assert.Equal(1.5m, Plans.Periods(new(2024, 2, 1, 0, 0, 0, TimeSpan.Zero), new(2024, 3, 16, 12, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task Discovery_admin_scope_websocket_fallback_and_non_usage_diagnostics()
    {
        using var vendor = await StartVendor();
        using var client = StartPlatform();
        var discovery = await client.GetFromJsonAsync<JsonNode>("/.well-known/ai-platform", Ct);
        var plan = Assert.Single(discovery!["extensions"]!["agentics"]!["plans"]!.AsArray())!;
        Assert.True(JsonNode.DeepEquals(plan, JsonSerializer.SerializeToNode(new
        {
            id = "team", profile = "anthropic-seat", baseUrl = PlatformUrl + "/plans/team",
        })));
        Assert.Null(discovery["inference"]!["anthropic"]);
        var developer = await TokenAsync(client, Mikkel);
        foreach (var path in new[] { "", "/team/calls", "/team/allocation", "/sessions/s" })
        {
            var verb = path == "/sessions/s" ? HttpMethod.Put : HttpMethod.Get;
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, verb, Admin + path)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, verb, Admin + path, developer)).Status);
        }
        Assert.Single((await Inspect(client, "")).AsArray());
        using var request = new HttpRequestMessage(HttpMethod.Get, Responses);
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request, timeout.Token)).StatusCode);
        Assert.Empty(_received);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/plans/team/missing", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/plans/team/healthz", Ct)).StatusCode);
        var report = await Inspect(client);
        Assert.Equal(2, (int)report["nonUsageCount"]!);
        Assert.Empty(report["calls"]!.AsArray());
    }

    [Fact]
    public async Task First_sse_event_arrives_before_next_is_produced_and_cache_classes_merge()
    {
        const string first = "event: message_start\r\ndata: {\"message\":{\"usage\":{\"input_tokens\":4,\"cache_read_input_tokens\":10,\"cache_creation_input_tokens\":8,\"output_tokens\":1}}}\r\n\r\n";
        const string last = "event: message_delta\ndata: {\"usage\":{\"output_tokens\":7}}\n\n";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vendor = await StartVendor(extra: app => app.MapGet("/stream", async (HttpContext http) =>
        {
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync(first, http.RequestAborted);
            await release.Task.WaitAsync(http.RequestAborted);
            await http.Response.WriteAsync(last, http.RequestAborted);
        }));
        using var client = StartPlatform();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await client.GetAsync("/plans/team/stream", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[first.Length];
            await stream.ReadExactlyAsync(bytes, timeout.Token);
            Assert.Equal(first, Encoding.UTF8.GetString(bytes));
            release.SetResult();
            using var reader = new StreamReader(stream);
            Assert.Equal(last, await reader.ReadToEndAsync(timeout.Token));
        }
        finally { release.TrySetResult(); }
        var call = Assert.Single((await Inspect(client))["calls"]!.AsArray())!;
        Assert.Equal(10, (int)call["tokens"]!["cacheRead"]!);
        Assert.Equal(8, (int)call["tokens"]!["cacheCreation"]!);
        Assert.Equal(10m, (decimal)call["weightedTokens"]!);
    }

    [Fact]
    public async Task Responses_json_on_an_arbitrary_method_preserves_headers_and_does_not_double_count_cache()
    {
        using var vendor = await StartVendor(messages: false, extra: app => app.MapPatch("/custom", (HttpContext http) =>
        {
            http.Response.Headers["x-codex-primary-used-percent"] = "51";
            return Results.Json(new
            {
                custom = http.Request.Headers["x-custom"].ToString(),
                hop = http.Request.Headers.ContainsKey("x-hop"),
                usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 5 }, output_tokens = 7 },
            });
        }));
        using var client = StartPlatform(messages: false);
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/plans/team/custom?a=%2F&a=B+C");
        request.Headers.Add("x-custom", "value");
        request.Headers.Connection.Add("x-hop");
        request.Headers.Add("x-hop", "local");
        using var result = await client.SendAsync(request, Ct);
        var json = await result.Content.ReadFromJsonAsync<JsonNode>(Ct);
        Assert.Equal("value", (string?)json!["custom"]);
        Assert.False((bool)json["hop"]!);
        Assert.Equal("/custom?a=%2F&a=B+C", Assert.Single(_received).Target);
        var call = Assert.Single((await Inspect(client))["calls"]!.AsArray())!;
        Assert.Equal(0.51m, (decimal)call["quota"]![0]!["utilization"]!);
        Assert.Equal(15, (int)call["tokens"]!["input"]!);
        Assert.Equal(5, (int)call["tokens"]!["cacheRead"]!);
        Assert.Equal(10.1m, (decimal)call["weightedTokens"]!);
    }

    [Fact]
    public async Task Malformed_upload_and_compressed_response_keep_their_original_bytes()
    {
        using var compressor = new Compressor();
        var compressed = compressor.Wrap("""{"usage":{"input_tokens":10,"output_tokens":4}}"""u8).ToArray();
        using var vendor = await StartVendor(messages: false, extra: app => app.MapPost("/opaque", (HttpContext http) =>
        {
            http.Response.Headers.ContentEncoding = "zstd";
            return Results.Bytes(compressed, "application/json");
        }));
        var auth = await Seat(vendor);
        using var client = StartPlatform(messages: false);
        var invalid = new byte[128 * 1024];
        using var request = new HttpRequestMessage(HttpMethod.Post, "/plans/team/opaque") { Content = new ByteArrayContent(invalid) };
        request.Headers.Authorization = new("Bearer", (string)auth["tokens"]!["access_token"]!);
        request.Headers.AcceptEncoding.ParseAdd("zstd");
        request.Content.Headers.ContentEncoding.Add("zstd");
        using var result = await client.SendAsync(request, Ct);
        Assert.Equal(invalid, _received.Last().Body);
        Assert.Equal("zstd", Assert.Single(result.Content.Headers.ContentEncoding));
        Assert.Equal(compressed, await result.Content.ReadAsByteArrayAsync(Ct));
        var call = Assert.Single((await Inspect(client))["calls"]!.AsArray())!;
        Assert.Equal("client-asserted", (string?)call["confidence"]);
        Assert.Equal("pilot@seat.test", (string?)call["email"]);
        Assert.Equal(6m, (decimal)call["weightedTokens"]!);
    }
}
