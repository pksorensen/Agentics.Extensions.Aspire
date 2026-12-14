using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using AIPlatform.FakeOpenAI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// OpenAI's upstream-key toggle (<c>settings.upstreamKeys</c>): <c>shared</c>, <c>pool</c> and <c>registration</c>
/// (<c>project</c> is <see cref="OpenAIProviderTests"/>), against a hostile <c>tests/AIPlatform.FakeOpenAI</c>: it
/// echoes keys in error bodies and headers, names its organisation and projects, refuses a comma-joined group_by, and
/// holds projects and service accounts that are not the platform's. Serial: the tests set static back-offs.
/// </summary>
[Collection(nameof(OpenAIKeyModeCollection))]
public sealed class OpenAIKeyModeTests : IAsyncLifetime
{
    private const string AdminKey = "sk-admin-test0not0a0real0key0000000000000000";
    private const string Shared = "sk-proj-operator0shared0key0not0real000000000000";
    private const string Instance = "aip-test";
    private const string Prefix = "aipp-aip-test-openai-";

    private WebApplication? _openai;
    private readonly FakeOpenAIState _oa = new() { AdminKey = AdminKey, SharedKey = Shared };
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private readonly List<string> _logs = [];
    private readonly TimeSpan _backoff = NativeKeys.UnavailableBackoff;
    private readonly TimeSpan _maintainBackoff = OpenAIProvider.MaintainBackoff;
    private readonly TimeSpan _confirmedFor = OpenAIProvider.ConfirmedFor;

    private static string Seed(string mode, string settings = "") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": {
            "experiment": { "tokensPerMinute": 200000, "tokensPerMonth": 5000000 },
            "standard":   { "tokensPerMinute": 200000, "tokensPerMonth": 100000000 }
          },
          "upstreams": [
            { "id": "openai", "kind": "openai-compatible", "baseUrl": "http://openai.test/v1", "apiKeyVariable": "OPENAI_KEY",
              "native": { "kind": "openai", "adminKeyVariable": "OPENAI_ADMIN_KEY",
                "settings": { "upstreamKeys": "{{mode}}", "instance": "{{Instance}}", "graceSeconds": "0", "usageIntervalSeconds": "0"{{settings}} } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-5-mini" },
            { "id": "chat-big", "family": "gpt-5.1", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-5.1" },
            { "id": "embed", "family": "text-embedding-3-small", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["global"], "upstream": "openai", "deployment": "text-embedding-3-small" },
            { "id": "chat-gone", "family": "gone", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-0-retired" }
          ],
          "tierDefaults": { "chat": "chat-fast" },
          "projectPolicy": { "dataBoundary": ["global"] },
          "mirrorIntervalSeconds": 3600
        }
        """;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _openai = builder.Build();
        FakeOpenAIApp.Map(_openai, _oa);
        await _openai.StartAsync();
        NativeKeys.UnavailableBackoff = TimeSpan.Zero;
        OpenAIProvider.MaintainBackoff = TimeSpan.Zero;
        OpenAIProvider.ConfirmedFor = TimeSpan.Zero;
    }

    public async ValueTask DisposeAsync()
    {
        NativeKeys.UnavailableBackoff = _backoff;
        OpenAIProvider.MaintainBackoff = _maintainBackoff;
        OpenAIProvider.ConfirmedFor = _confirmedFor;
        foreach (var p in _platforms) p.Dispose();
        if (_openai is not null) await _openai.DisposeAsync();
    }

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
                lock (lines) lines.Add($"{category}: {format(state, e)} {structured} {e}");
            }
        }
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed, string? dataDir = null, bool adminKey = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", dataDir ?? NewDataDir());
            b.UseSetting("OPENAI_KEY", Shared);
            b.UseSetting("OPENAI_ADMIN_KEY", adminKey ? AdminKey : "");
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _openai!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(new LogCapture(_logs));
                if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole();
            });
        });
        _platforms.Add(factory);
        return (factory, factory.CreateDefaultClient(new Recorder(_seen)));
    }

    private static readonly object AllRoles = new
    {
        roles = new object[]
        {
            new { name = "chat" }, new { name = "chat-big" }, new { name = "chat-gone" },
            new { name = "embed", kind = "embedding", protocols = new[] { "openai.embeddings" } },
        },
        dataBoundary = new[] { "global" },
    };

    private static async Task<(string Token, string Key, string CredentialId)> RegisterAllAsync(HttpClient c, string project = "oa", string app = "app", string tier = "experiment")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await RegisterAsync(c, token, project, app, AllRoles, tier);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key, id);
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));

    private static object Chat(string model = "chat") => new { model, max_completion_tokens = 64, messages = new[] { new { role = "user", content = "Sig hej." } } };

    private string Presented => _oa.Last!.Headers["authorization"]["Bearer ".Length..];

    private FakeOpenAIProject? PlatformProject => _oa.Projects.Values.SingleOrDefault(p => p.Name == "aipp-aip-test-openai" && p.Id.StartsWith("proj_", StringComparison.Ordinal) && !p.Id.StartsWith("proj_foreign", StringComparison.Ordinal));

    private IEnumerable<FakeOpenAIServiceAccount> Ours(FakeOpenAIProject p) => p.ServiceAccounts.Values.Where(a => a.Name.StartsWith(Prefix, StringComparison.Ordinal));

    private static OpenAIProvider ProviderOf(WebApplicationFactory<Program> f) => f.Services.GetServices<INativeKeyProvider>().OfType<OpenAIProvider>().Single();

    /// <summary>No key the fake ever issued (in full or in OpenAI's masked form), no admin key, no shared key, and
    /// nothing <c>sk-</c>-shaped at all, in anything the platform answered or logged. Outside the admin-only report,
    /// no organisation or project id either.</summary>
    /// <summary><c>sk-</c> at the start of a token. Not inside one: a signed access token is base64url, where
    /// "sk-" turns up by chance in about one token response in a hundred (it failed the suite that way).</summary>
    internal static readonly System.Text.RegularExpressions.Regex KeyShapedText = new(@"(?<![A-Za-z0-9_\-])sk-", System.Text.RegularExpressions.RegexOptions.Compiled);

    private void AssertNoKeyLeaked()
    {
        var keys = _oa.Projects.Values.SelectMany(p => p.Keys.Values.Concat(p.DeletedKeys.Values)).Select(k => k.Value).Append(AdminKey).Append(Shared).ToList();
        var secrets = keys.Concat(keys.Select(k => k[..8] + "*******" + k[^4..])).Concat(keys.Select(k => k[..12])).Distinct().ToList();
        Assert.NotEmpty(_seen);
        List<(string What, string Text)> seen;
        lock (_seen) seen = [.. _seen];
        foreach (var (what, text) in seen)
        {
            foreach (var secret in secrets)
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{what} carries an OpenAI key or key fragment.");
            Assert.False(KeyShapedText.IsMatch(text), $"{what} carries something key-shaped.");
            if (!what.Contains("/admin/", StringComparison.Ordinal))
            {
                Assert.False(text.Contains(_oa.Organization, StringComparison.Ordinal), $"{what} names OpenAI's organisation.");
                Assert.DoesNotContain(_oa.Projects.Keys, id => text.Contains(id, StringComparison.Ordinal));
            }
        }
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.Contains("System.Net.Http.HttpClient.upstream", StringComparison.Ordinal));
        foreach (var line in logs)
            foreach (var secret in secrets)
                Assert.False(line.Contains(secret, StringComparison.Ordinal), $"A log line carries an OpenAI key or key fragment: {line[..Math.Min(100, line.Length)]}");
    }

    // =========================================================================================
    // shared
    // =========================================================================================

    [Fact]
    public async Task Shared_mode_presents_the_operators_key_needs_no_admin_key_and_mints_nothing()
    {
        var (_, c) = Platform(Seed("shared"), adminKey: false);
        var (_, key, _) = await RegisterAllAsync(c);

        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat());
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal(Shared, Presented);
        // §9.4: the caller's alias comes back, not OpenAI's dated snapshot; reasoning-token accounting is relayed.
        Assert.Equal("chat", chat.Body!["model"]!.GetValue<string>());
        Assert.Equal(64, JsonNode.Parse(_oa.Last!.Body)!["max_completion_tokens"]!.GetValue<int>());
        Assert.True(chat.Body["usage"]!["completion_tokens_details"]!["reasoning_tokens"]!.GetValue<int>() > 0);
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("openai-", StringComparison.OrdinalIgnoreCase));

        // A reasoning model refuses max_tokens; OpenAI's 400 reaches the caller (it is the caller's mistake), scrubbed.
        var old = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 64, messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal((HttpStatusCode.BadRequest, "unsupported_parameter"), (old.Status, old.Body!["error"]!["code"]!.GetValue<string>()));

        var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat-big", input = "Hej" });
        Assert.Equal((HttpStatusCode.OK, "chat-big"), (responses.Status, responses.Body!["model"]!.GetValue<string>()));
        var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "Hej" });
        Assert.Equal((HttpStatusCode.OK, "embed"), (embeddings.Status, embeddings.Body!["model"]!.GetValue<string>()));

        Assert.Empty(_oa.AdminCalls);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_model_openai_does_not_serve_is_the_platforms_502_and_no_key_is_replaced()
    {
        var (_, c) = Platform(Seed("pool"));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var before = Ours(PlatformProject!).Select(a => a.Id).ToHashSet();

        var gone = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-gone"));
        Assert.Equal(HttpStatusCode.BadGateway, gone.Status);
        Assert.Equal(before, Ours(PlatformProject!).Select(a => a.Id).ToHashSet());
        AssertNoKeyLeaked();
    }

    // =========================================================================================
    // pool
    // =========================================================================================

    [Fact]
    public async Task Pool_mode_mints_service_accounts_in_its_own_project_limited_to_the_catalogue_and_spreads_requests()
    {
        var (_, c) = Platform(Seed("pool", ", \"poolSize\": \"3\""));
        var (_, key, _) = await RegisterAllAsync(c);

        var presented = new HashSet<string>();
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
            presented.Add(Presented);
        }
        var project = PlatformProject!;
        Assert.Equal(3, Ours(project).Count());
        Assert.Equal(3, presented.Count);
        Assert.DoesNotContain(Shared, presented);
        Assert.All(presented, p => Assert.Contains(project.Keys.Values, k => k.Value == p));
        // The project may call what the catalogue lists, and nothing else (spec §8.7 at the upstream).
        Assert.Equal("allow_list", project.PermissionsMode);
        Assert.Equal(["gpt-0-retired", "gpt-5-mini", "gpt-5.1", "text-embedding-3-small"], project.PermissionModels.Order(StringComparer.Ordinal));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Rotation_under_traffic_drops_no_request_and_deletes_the_old_service_accounts()
    {
        var (factory, c) = Platform(Seed("pool"));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var project = PlatformProject!;
        var before = Ours(project).Select(a => a.Id).ToHashSet();
        Assert.Equal(2, before.Count);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/openai/rotate", await TokenAsync(c, Mikkel))).Status);
        var traffic = Enumerable.Range(0, 12).Select(_ => Post(c, key, "/openai/v1/chat/completions", Chat())).ToList();
        var rotated = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/openai/rotate", admin);
        Assert.Equal(HttpStatusCode.OK, rotated.Status);
        Assert.Equal(2, rotated.Body!["rotated"]!.GetValue<int>());
        Assert.All(await Task.WhenAll(traffic), r => Assert.Equal(HttpStatusCode.OK, r.Status));

        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);   // grace 0: the retired ones go
        var after = Ours(project).Select(a => a.Id).ToHashSet();
        Assert.Equal(2, after.Count);
        Assert.Empty(after.Intersect(before));
        Assert.Equal(2, project.Keys.Count);   // a retired account's key went first
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        Assert.Contains(project.Keys.Values, k => k.Value == Presented);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_pool_key_at_its_spend_limit_is_parked_and_the_next_one_answers_until_all_are_spent()
    {
        _oa.UsdPerMillionTokens = 1_000_000m;   // a dollar a token: one request spends any 1-cent limit
        var (_, c) = Platform(Seed("pool", ", \"spendLimitUsd\": \"0.01\""));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var project = PlatformProject!;
        // The limit is on each key, in US cents, monthly, hard.
        Assert.All(project.Keys.Values, k => Assert.Equal(1, k.SpendLimitCents));

        // The second request hits whichever key spent, or the fresh one: either way it answers.
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        // Both spent now: the pool keys' limits are the operator's budget, no registration's (spec §9.7 limits are
        // per registration), so 503 with Retry-After and no protocol limit named.
        var spent = await Post(c, key, "/openai/v1/chat/completions", Chat());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, spent.Status);
        Assert.Equal("upstream_budget_exhausted", (string?)spent.Body!["error"]!["code"]);
        Assert.False(spent.Response.Headers.Contains("ai-platform-limit"));
        Assert.NotNull(spent.Response.Headers.RetryAfter);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task An_organisation_out_of_credit_is_a_503_and_parks_no_key_for_the_month()
    {
        var (factory, c) = Platform(Seed("pool"));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        _oa.OrganizationOutOfCredit = true;
        _oa.EchoKeys = true;
        var refused = await Post(c, key, "/openai/v1/chat/completions", Chat());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.Status);   // the organisation's credit: no registration's limit
        Assert.Equal("upstream_budget_exhausted", (string?)refused.Body!["error"]!["code"]);
        Assert.NotNull(refused.Response.Headers.RetryAfter);
        Assert.False(refused.Response.Headers.Contains("ai-platform-limit"));
        // Not the keys' own limit (enforcement is not "enforcing"), so none is parked until the month ends.
        var pool = factory.Services.GetRequiredService<PlatformStore>().Doc.NativePools!["openai"];
        Assert.All(pool, k => Assert.Null(k.CappedUntil));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Hostile_error_bodies_and_headers_that_echo_the_key_reach_the_caller_scrubbed()
    {
        _oa.EchoKeys = true;
        var (_, c) = Platform(Seed("pool"));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        foreach (var limit in PlatformProject!.RateLimits) limit.Value[0] = 1;
        // OpenAI's rate limit (on every pool key: one project), whose body names the key in full, the project and the
        // organisation. The platform's own window is far from full: this is OpenAI's.
        var limited = await Post(c, key, "/openai/v1/chat/completions", Chat());
        Assert.Equal((HttpStatusCode)429, limited.Status);
        Assert.NotEqual("token_limit_exceeded", (string?)limited.Body?["error"]?["code"]);
        Assert.False(limited.Response.Headers.Contains("ai-platform-limit"));
        Assert.True(limited.Response.Headers.Contains("Retry-After"));
        // A 400 that is relayed: the caller's mistake, the body scrubbed of what OpenAI added.
        var bad = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 5, messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        AssertNoKeyLeaked();
    }

    // =========================================================================================
    // registration (1:1)
    // =========================================================================================

    [Fact]
    public async Task A_registrations_own_key_at_its_spend_limit_is_the_protocols_monthly_limit()
    {
        // Registration mode: the key's limit is tokensPerMonth × price, the registration's own (spec §9.7).
        _oa.UsdPerMillionTokens = 1_000_000m;   // a dollar a token: one request spends the limit
        var (_, c) = Platform(Seed("registration", ", \"usdPerMillionTokens\": \"0.000002\""));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var spent = await Post(c, key, "/openai/v1/chat/completions", Chat());
        Assert.Equal((HttpStatusCode)429, spent.Status);
        Assert.Equal("token_limit_exceeded", spent.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("tokensPerMonth", spent.Response.Headers.GetValues("ai-platform-limit").Single());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Registration_mode_gives_each_registration_one_service_account_with_a_spend_limit_from_its_tier()
    {
        var (factory, c) = Platform(Seed("registration", ", \"usdPerMillionTokens\": \"2.00\""));
        var (token, key, _) = await RegisterAllAsync(c);
        var project = PlatformProject!;
        var mine = Assert.Single(Ours(project));
        Assert.EndsWith("-reg-oa.app.dev", mine.Name);
        // 5,000,000 tokens a month × 2.00 USD per million = 10.00 USD = 1000 cents.
        Assert.Equal(1000, Assert.Single(project.Keys.Values).SpendLimitCents);

        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var first = Presented;
        // A second credential of the same registration shares its key; nothing new at OpenAI.
        var second = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/oa/apps/app/stages/dev/credentials", token, new { label = "second" });
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, second.Body!["key"]!.GetValue<string>(), "/openai/v1/chat/completions", Chat())).Status);
        Assert.Equal(first, Presented);
        Assert.Single(Ours(project));

        // Another registration on a bigger tier: its own account, a bigger limit (100M × 2.00 = 200.00 USD).
        await RegisterAllAsync(c, "big", "app", "standard");
        Assert.Equal(2, Ours(project).Count());
        Assert.Contains(project.Keys.Values, k => k.SpendLimitCents == 20_000);

        // The limit drifted at OpenAI (someone edited it): the next grant change puts it back, through the key update API.
        var drifted = project.Keys.Values.Single(k => k.SpendLimitCents == 1000);
        drifted.SpendLimitCents = 5;
        var regrant = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/oa/apps/app/stages/dev", token, AllRoles);
        Assert.Equal(HttpStatusCode.OK, regrant.Status);
        await factory.Services.GetRequiredService<NativeKeys>().GrantChangedAsync("oa/app/dev", Ct);
        Assert.Equal(1000, drifted.SpendLimitCents);
        Assert.Contains(_oa.AdminCalls, call => call.StartsWith($"POST /v1/organization/projects/{project.Id}/api_keys/{drifted.Id}", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Suspend_deletes_the_account_resume_mints_a_new_one_and_the_last_revoke_deletes_it()
    {
        var (_, c) = Platform(Seed("registration"));
        var (token, key, id) = await RegisterAllAsync(c);
        var project = PlatformProject!;
        var before = Assert.Single(Ours(project));
        // No usdPerMillionTokens: the default 10.00 USD.
        Assert.Equal(1000, Assert.Single(project.Keys.Values).SpendLimitCents);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/oa/apps/app/stages/dev/suspend", admin, new { reason = "test" })).Status);
        Assert.Empty(Ours(project));   // OpenAI cannot disable a key
        Assert.Empty(project.Keys);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/oa/apps/app/stages/dev/resume", admin, new { })).Status);
        var after = Assert.Single(Ours(project));
        Assert.NotEqual(before.Id, after.Id);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);   // the same aip_ key works

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/oa/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Empty(Ours(project));
        Assert.Empty(project.Keys);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_registration_key_deleted_at_openai_is_replaced_on_the_first_refused_request()
    {
        var (_, c) = Platform(Seed("registration"));
        var (_, key, _) = await RegisterAllAsync(c);
        var project = PlatformProject!;
        var lost = Assert.Single(project.Keys.Values);
        project.Keys.TryRemove(lost.Id, out _);   // someone deleted it in OpenAI's dashboard

        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        Assert.NotEqual(lost.Value, Presented);
        Assert.Single(Ours(project));   // the old account went with its lost key
        AssertNoKeyLeaked([lost.Value]);
    }

    private void AssertNoKeyLeaked(IEnumerable<string> extra)
    {
        foreach (var value in extra)
            lock (_seen) Assert.DoesNotContain(_seen, s => s.Text.Contains(value, StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    // =========================================================================================
    // ownership
    // =========================================================================================

    [Fact]
    public async Task A_project_or_service_account_that_only_looks_like_the_platforms_is_never_adopted_or_touched()
    {
        // Someone else's project with exactly the platform's default name, and in it an account with the platform's
        // prefix and a model policy of its own.
        var foreign = new FakeOpenAIProject { Id = "proj_foreign00000000001", Name = "aipp-aip-test-openai", CreatedAt = 1, PermissionsMode = "allow_list", PermissionModels = ["gpt-4o"] };
        foreign.ServiceAccounts["svc_acct_foreign1"] = new FakeOpenAIServiceAccount { Id = "svc_acct_foreign1", Name = Prefix + "pool-20200101000000-abcdef", CreatedAt = 1 };
        _oa.Projects[foreign.Id] = foreign;

        var (factory, c) = Platform(Seed("pool"));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);

        Assert.Equal(2, _oa.Projects.Values.Count(p => p.Name == "aipp-aip-test-openai"));   // its own, beside the other
        Assert.Equal(["gpt-4o"], foreign.PermissionModels);
        Assert.True(foreign.ServiceAccounts.ContainsKey("svc_acct_foreign1"));
        Assert.DoesNotContain(_oa.AdminCalls, call => call.Contains(foreign.Id, StringComparison.Ordinal) && !call.StartsWith("GET", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Project_mode_never_adopts_a_project_by_its_name()
    {
        var foreign = new FakeOpenAIProject { Id = "proj_foreign00000000002", Name = "aipp-aip-test-openai:oa/app/dev", CreatedAt = 1, PermissionsMode = "allow_list", PermissionModels = ["gpt-4o"] };
        _oa.Projects[foreign.Id] = foreign;
        var (_, c) = Platform(Seed("project"));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);

        Assert.Equal(["gpt-4o"], foreign.PermissionModels);
        Assert.Empty(foreign.ServiceAccounts);
        var mine = _oa.Projects.Values.Single(p => p.Name == foreign.Name && p.Id != foreign.Id);
        Assert.Contains(mine.Keys.Values, k => k.Value == Presented);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task In_the_operators_project_the_platform_mints_but_never_changes_its_policy_or_anyone_elses_accounts()
    {
        var op = new FakeOpenAIProject { Id = "proj_operator000000000001", Name = "Tangkraft production", CreatedAt = 1 };
        foreach (var (id, model) in _oa.Models) op.RateLimits[id] = [model.TokensPerMinute, model.RequestsPerMinute];
        op.ServiceAccounts["svc_acct_ci"] = new FakeOpenAIServiceAccount { Id = "svc_acct_ci", Name = "ci-bot", CreatedAt = 1 };
        // Carries the platform's prefix, but the platform never recorded it: in a project it does not own, that is no proof.
        op.ServiceAccounts["svc_acct_lookalike"] = new FakeOpenAIServiceAccount { Id = "svc_acct_lookalike", Name = Prefix + "pool-20200101000000-000000", CreatedAt = 1 };
        _oa.Projects[op.Id] = op;

        var (factory, c) = Platform(Seed("pool", $", \"projectId\": \"{op.Id}\""));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);

        Assert.Single(_oa.Projects);   // no project of its own
        Assert.Equal(2, op.ServiceAccounts.Values.Count(a => a.Name.StartsWith(Prefix + "pool-2", StringComparison.Ordinal) && a.Id != "svc_acct_lookalike"));
        Assert.True(op.ServiceAccounts.ContainsKey("svc_acct_ci"));
        Assert.True(op.ServiceAccounts.ContainsKey("svc_acct_lookalike"));
        Assert.Null(op.PermissionsMode);
        Assert.DoesNotContain(_oa.AdminCalls, call => call.StartsWith("POST", StringComparison.Ordinal) && (call.Contains("model_permissions") || call.Contains("rate_limits")));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Switching_from_pool_to_registration_deletes_the_pool_accounts_and_nothing_else()
    {
        var dir = NewDataDir();
        _oa.Clock = () => DateTimeOffset.UtcNow.AddMinutes(-10);   // the pool was made a while ago
        var (pooled, c) = Platform(Seed("pool"), dir);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        _oa.Clock = () => DateTimeOffset.UtcNow;
        var project = PlatformProject!;
        var pool = Ours(project).Select(a => a.Id).ToHashSet();
        Assert.Equal(2, pool.Count);
        pooled.Dispose();

        var (switched, c2) = Platform(Seed("registration"), dir);
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat())).Status);
        await switched.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        var now = Ours(project).ToList();
        Assert.Single(now);
        Assert.DoesNotContain(now, a => pool.Contains(a.Id));
        Assert.EndsWith("-reg-oa.app.dev", now[0].Name);
        AssertNoKeyLeaked();
    }

    private const string RegistrationProjectName = "aipp-aip-test-openai:oa/app/dev";

    [Fact]
    public async Task Switching_from_registration_to_project_deletes_the_registration_account_at_once_and_mints_project_keys()
    {
        var dir = NewDataDir();
        var (registration, c) = Platform(Seed("registration"), dir);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var platform = PlatformProject!;
        var old = Assert.Single(platform.Keys.Values).Value;
        registration.Dispose();

        var (project, c2) = Platform(Seed("project"), dir);
        await project.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        // Seconds old, but recorded for another mode: an earlier run's, deleted without waiting two minutes.
        Assert.Empty(Ours(platform));
        Assert.Empty(platform.Keys);
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat())).Status);
        var mine = _oa.Projects.Values.Single(p => p.Name == RegistrationProjectName);
        Assert.Contains(mine.Keys.Values, k => k.Value == Presented);
        Assert.NotEqual(old, Presented);
        AssertNoKeyLeaked([old]);
    }

    [Fact]
    public async Task Switching_from_project_to_pool_revokes_each_credentials_key_and_archives_its_project()
    {
        var dir = NewDataDir();
        var (project, c) = Platform(Seed("project"), dir);
        var (token, key, id) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var mine = _oa.Projects.Values.Single(p => p.Name == RegistrationProjectName);
        var account = Assert.Single(mine.ServiceAccounts.Values);
        var old = Assert.Single(mine.Keys.Values);
        project.Dispose();

        var (pool, c2) = Platform(Seed("pool"), dir);
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat())).Status);
        await pool.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.Contains(_oa.AdminCalls, call => call == $"DELETE /v1/organization/projects/{mine.Id}/api_keys/{old.Id}");
        Assert.Contains(_oa.AdminCalls, call => call == $"DELETE /v1/organization/projects/{mine.Id}/service_accounts/{account.Id}");
        Assert.NotNull(mine.ArchivedAt);
        Assert.Contains(PlatformProject!.Keys.Values, k => k.Value == Presented);

        // Revoking the credential afterwards has nothing left to do, and fails nothing.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c2, HttpMethod.Delete, $"/api/v1/projects/oa/apps/app/stages/dev/credentials/{id}", token)).Status);
        AssertNoKeyLeaked([old.Value]);
    }

    [Fact]
    public async Task Switching_from_project_to_registration_revokes_the_project_key_and_mints_a_registration_key()
    {
        var dir = NewDataDir();
        var (project, c) = Platform(Seed("project"), dir);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var mine = _oa.Projects.Values.Single(p => p.Name == RegistrationProjectName);
        var old = Assert.Single(mine.Keys.Values).Value;
        project.Dispose();

        var (registration, c2) = Platform(Seed("registration"), dir);
        await registration.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.NotNull(mine.ArchivedAt);
        Assert.Contains(_oa.AdminCalls, call => call.StartsWith($"DELETE /v1/organization/projects/{mine.Id}/service_accounts/", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat())).Status);
        var account = Assert.Single(Ours(PlatformProject!));
        Assert.EndsWith("-reg-oa.app.dev", account.Name);
        Assert.Contains(PlatformProject!.Keys.Values, k => k.Value == Presented);
        AssertNoKeyLeaked([old]);
    }

    [Fact]
    public async Task A_pool_key_the_list_does_not_show_yet_is_kept_while_it_is_young()
    {
        var (factory, c) = Platform(Seed("pool", ", \"reconcileSeconds\": \"0\""));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var project = PlatformProject!;
        var accounts = Ours(project).Select(a => a.Id).ToHashSet();
        foreach (var a in accounts) _oa.ListLag[a] = true;   // freshly made: not in the list yet
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        _oa.ListLag.Clear();
        Assert.Equal(accounts, Ours(project).Select(a => a.Id).ToHashSet());   // no churn: nothing dropped, nothing minted
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
    }

    [Fact]
    public async Task A_platform_project_archived_outside_the_platform_is_replaced_and_its_accounts_are_not_touched_again()
    {
        var (_, c) = Platform(Seed("registration"));
        var (_, key, _) = await RegisterAllAsync(c);
        var first = PlatformProject!;
        var before = _oa.AdminCalls.Count;
        first.ArchivedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // archived in OpenAI's dashboard
        first.ServiceAccounts.Clear();
        first.Keys.Clear();

        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var second = _oa.Projects.Values.Single(p => p.Name == first.Name && p.ArchivedAt is null);
        Assert.Contains(second.Keys.Values, k => k.Value == Presented);
        // Nothing asked the archived project for an account (OpenAI answers those with 400 project_archived).
        Assert.DoesNotContain(_oa.AdminCalls.Skip(before), call => call.Contains($"/projects/{first.Id}/service_accounts", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_credential_from_before_the_platform_recorded_its_projects_is_revoked_and_its_adopted_project_is_not_archived()
    {
        var dir = NewDataDir();
        var (project, c) = Platform(Seed("project"), dir);
        var (token, key, id) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var mine = _oa.Projects.Values.Single(p => p.Name == RegistrationProjectName);
        Assert.Single(mine.ServiceAccounts);
        project.Dispose();
        // State written by the code before the record existed: no nativeObjects.
        var path = Path.Combine(dir, "state.json");
        var doc = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var name in doc.Select(p => p.Key).Where(k => k.Equals("nativeObjects", StringComparison.OrdinalIgnoreCase)).ToList()) doc.Remove(name);
        File.WriteAllText(path, doc.ToJsonString());

        var (_, c2) = Platform(Seed("project"), dir);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c2, HttpMethod.Delete, $"/api/v1/projects/oa/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Empty(mine.Keys);
        Assert.Empty(mine.ServiceAccounts);
        // Found through a reference the old code may have got by name: possibly another platform's too, so never archived.
        Assert.Null(mine.ArchivedAt);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Project_mode_sets_a_spend_limit_only_from_a_price_with_monthly_tokens_or_an_explicit_limit()
    {
        var noMonth = Seed("project", ", \"usdPerMillionTokens\": \"2.00\"").Replace(", \"tokensPerMonth\": 5000000", "");
        var (_, c) = Platform(noMonth);
        await RegisterAllAsync(c);
        Assert.Null(Assert.Single(_oa.Projects.Values.Single(p => p.Name == RegistrationProjectName).Keys.Values).SpendLimitCents);

        var (_, c2) = Platform(Seed("project", ", \"usdPerMillionTokens\": \"2.00\""));
        await RegisterAllAsync(c2, project: "priced");
        Assert.Equal(1000, Assert.Single(_oa.Projects.Values.Single(p => p.Name == "aipp-aip-test-openai:priced/app/dev").Keys.Values).SpendLimitCents);

        var (_, c3) = Platform(Seed("project", ", \"spendLimitUsd\": \"3.00\""));
        await RegisterAllAsync(c3, project: "capped");
        Assert.Equal(300, Assert.Single(_oa.Projects.Values.Single(p => p.Name == "aipp-aip-test-openai:capped/app/dev").Keys.Values).SpendLimitCents);
    }

    [Fact]
    public async Task A_lowered_pool_spend_limit_reaches_the_keys_already_minted()
    {
        var dir = NewDataDir();
        var (first, c) = Platform(Seed("pool", ", \"spendLimitUsd\": \"5.00\""), dir);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        var project = PlatformProject!;
        Assert.All(project.Keys.Values, k => Assert.Equal(500, k.SpendLimitCents));
        var ids = project.Keys.Keys.ToHashSet();
        first.Dispose();

        var (second, _) = Platform(Seed("pool", ", \"spendLimitUsd\": \"1.00\""), dir);
        await second.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.Equal(ids, project.Keys.Keys.ToHashSet());   // the same keys, not new ones
        Assert.All(project.Keys.Values, k => Assert.Equal(100, k.SpendLimitCents));
    }

    [Fact]
    public void Redaction_catches_keys_after_any_delimiter_and_leaves_words_ending_in_sk_alone()
    {
        Assert.Equal("task-summary-v2, disk-full, risk-high, mask-1234", OpenAIProvider.RedactText("task-summary-v2, disk-full, risk-high, mask-1234"));
        foreach (var text in new[]
        {
            "\"sk-proj-abcdef123456\"", "Bearer sk-svcacct-abcd1234", "key=sk-admin-zzzz9999", "Incorrect API key provided: sk-svcac*******abcd.",
            "(sk-abcd1234)", "_sk-abcd1234", "sk-abcd1234",
        })
            Assert.DoesNotContain("sk-", OpenAIProvider.RedactText(text), StringComparison.Ordinal);
    }

    // =========================================================================================
    // report
    // =========================================================================================

    /// <summary>Two registrations' first mints (each under its own registration's lock), or a mint and the
    /// maintenance loop, both create the platform project when it is missing; OpenAI happily makes a second one of
    /// the same name. Only one may ever exist.</summary>
    [Fact]
    public async Task Racing_first_mints_make_one_platform_project()
    {
        // Every project create takes a while, so the two first mints overlap.
        _oa.ProjectCreateDelay = TimeSpan.FromMilliseconds(500);
        try
        {
            var (factory, c) = Platform(Seed("registration"));
            var first = RegisterAllAsync(c, "oa", "app");
            var second = RegisterAllAsync(c, "ob", "app");
            var maintain = factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
            await Task.WhenAll(first, second, maintain);
            foreach (var (_, key, _) in new[] { await first, await second })
                Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);
        }
        finally { _oa.ProjectCreateDelay = TimeSpan.Zero; }
        Assert.Single(_oa.Projects.Values, p => p.Name == "aipp-aip-test-openai" && p.ArchivedAt is null);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task The_native_usage_report_maps_openai_usage_and_cost_to_pool_members_and_registrations_for_admins_only()
    {
        var (_, c) = Platform(Seed("registration", ", \"usdPerMillionTokens\": \"2.00\""));
        var (_, key, _) = await RegisterAllAsync(c);
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat())).Status);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/openai/native-usage", await TokenAsync(c, Mikkel))).Status);
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/openai/native-usage", await TokenAsync(c, Anders, "ai.develop ai.admin"));
        Assert.Equal(HttpStatusCode.OK, report.Status);
        var row = Assert.Single(report.Body!["keys"]!.AsArray());
        Assert.Equal("oa/app/dev", row!["owner"]!["registration"]!.GetValue<string>());
        Assert.Equal(3, row["requests"]!.GetValue<long>());
        Assert.True(row["costUsd"]!.GetValue<decimal>() > 0);
        Assert.True(row["models"]!["gpt-5-mini-2025-08-07"]!.GetValue<long>() > 0);
        Assert.True(report.Body["rateLimits"]![PlatformProject!.Id]!["gpt-5-mini"]!["tokensPerMinute"]!.GetValue<long>() > 0);
        // group_by is a repeated parameter (the fake refuses a comma-joined one, as OpenAI does).
        Assert.Contains(_oa.AdminCalls, call => call.Contains("/costs?") && call.Contains("group_by=project_id&group_by=api_key_id"));
        AssertNoKeyLeaked();
    }

    // =========================================================================================
    // configuration and the pure parts
    // =========================================================================================

    [Theory]
    [InlineData("pool", "", "needs an admin key")]
    [InlineData("registration", "", "needs an admin key")]
    [InlineData("sometimes", "", "upstreamKeys 'sometimes'")]
    [InlineData("project", ", \"projectId\": \"proj_x\"", "cannot use projectId")]
    [InlineData("pool", ", \"projectId\": \"Tangkraft\"", "is not an OpenAI project id")]
    [InlineData("pool", ", \"spendLimitUsd\": \"-1\"", "positive amount")]
    public void A_misconfigured_upstream_fails_at_start(string mode, string settings, string message)
    {
        var e = StartFailure(() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(mode, settings));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("OPENAI_KEY", Shared);
            b.UseSetting("OPENAI_ADMIN_KEY", mode is "pool" or "registration" && settings.Length == 0 ? "" : AdminKey);
            b.ConfigureLogging(l => l.ClearProviders());
        }), _platforms);
        Assert.Contains(message, e.ToString());
    }

    [Fact]
    public void OpenAIs_refusals_are_classified_by_their_documented_codes()
    {
        var (factory, _) = Platform(Seed("shared"), adminKey: false);
        var p = ProviderOf(factory);
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().Upstreams.Single(u => u.Id == "openai");
        static string E(string code, string message, string type = "invalid_request_error") =>
            new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = null, ["code"] = code } }.ToJsonString();

        Assert.Equal(UpstreamRefusalKind.ModelNotServed, p.Classify(upstream, 404, E("model_not_found", "The model `x` does not exist or you do not have access to it."))!.Kind);
        Assert.Equal(UpstreamRefusalKind.ModelNotServed, p.Classify(upstream, 403, E("model_not_found", "Project `proj_abc` does not have access to model `gpt-5`."))!.Kind);
        Assert.Equal(UpstreamRefusalKind.CostCap, p.Classify(upstream, 429, E("insufficient_quota", "You exceeded your current quota, please check your plan and billing details.", "insufficient_quota"))!.Kind);
        Assert.Equal(UpstreamRefusalKind.CostCap, p.Classify(upstream, 429, E("billing_hard_limit_reached", "This key has reached its spend limit."))!.Kind);
        Assert.Equal(UpstreamRefusalKind.RateLimit, p.Classify(upstream, 429, E("rate_limit_exceeded", "Rate limit reached for gpt-5-mini on tokens per min (TPM).", "tokens"))!.Kind);
        Assert.Equal(UpstreamRefusalKind.RateLimit, p.Classify(upstream, 429, "<html>too many</html>")!.Kind);
        Assert.Null(p.Classify(upstream, 401, E("invalid_api_key", "Incorrect API key provided.")));   // the platform's default: a key refusal
        Assert.Null(p.Classify(upstream, 400, E("unsupported_parameter", "Unsupported parameter: 'max_tokens'.")));
    }

    [Fact]
    public void Key_shaped_text_and_openai_ids_are_scrubbed_from_a_relayed_body()
    {
        var (factory, _) = Platform(Seed("shared"), adminKey: false);
        var p = ProviderOf(factory);
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().Upstreams.Single(u => u.Id == "openai");
        var body = "Incorrect API key provided: sk-svcac*******wxyz. Also sk-proj-abcdefghijklmnopqrstuvwxyz0123456789 and sk-admin-0123456789abcdef in project proj_AbCdEf0123456789 organization org-AbCdEf0123456789.";
        var scrubbed = Encoding.UTF8.GetString(p.Redact(upstream, Encoding.UTF8.GetBytes(body)));
        Assert.DoesNotContain("sk-", scrubbed);
        Assert.DoesNotContain("wxyz", scrubbed);
        Assert.DoesNotContain("proj_AbCdEf", scrubbed);
        Assert.DoesNotContain("org-AbCdEf", scrubbed);
        Assert.Contains("Incorrect API key provided", scrubbed);
        var clean = Encoding.UTF8.GetBytes("""{"error":{"message":"Unsupported parameter: 'max_tokens'."}}""");
        Assert.Same(clean, p.Redact(upstream, clean));
    }

    [Theory]
    [InlineData("10.00", 1000)]
    [InlineData("0.001", 1)]       // OpenAI's minimum is one cent
    [InlineData("0.015", 2)]       // rounded up: a limit never ends below what was asked
    [InlineData("1234.5678", 123457)]
    public void Spend_limits_are_whole_us_cents_rounded_up(string usd, long cents) =>
        Assert.Equal(cents, OpenAIProvider.Cents(decimal.Parse(usd, System.Globalization.CultureInfo.InvariantCulture)));
}

[CollectionDefinition(nameof(OpenAIKeyModeCollection), DisableParallelization = true)]
public sealed class OpenAIKeyModeCollection;
