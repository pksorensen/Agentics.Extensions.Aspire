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
/// Native keys at OpenAI (mode B): one project per registration, one service account and key per credential,
/// through the organisation Admin API. Everything here runs against <c>tests/AIPlatform.FakeOpenAI</c>, in-process;
/// nothing was run against the real service.
/// </summary>
public sealed class OpenAIProviderTests : IAsyncLifetime
{
    private const string AdminKey = "sk-admin-test-not-a-real-key";
    private const string Unused = "sk-proj-shared-never-presented";

    private WebApplication? _openai;
    private readonly FakeOpenAIState _oa = new() { AdminKey = AdminKey };
    private readonly List<IDisposable> _platforms = [];

    private static string Seed(string dataPlane = "full", string keys = "mirrored", string settings = """{ "upstreamKeys": "project", "projectName": "aip", "usageIntervalSeconds": "0" }""", string protocols = """["openai.chat", "openai.responses"]""") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "upstreams": [
            { "id": "fake", "kind": "fake" },
            { "id": "openai", "kind": "openai-compatible", "baseUrl": "http://openai.test/v1", "apiKeyVariable": "OPENAI_SHARED", "dataPlane": "{{dataPlane}}",
              "native": { "kind": "openai", "keys": "{{keys}}", "adminKeyVariable": "OPENAI_ADMIN", "settings": {{settings}} } }
          ],
          "models": [
            { "id": "chat-a", "family": "fake", "protocols": ["openai.chat"], "geography": ["SE"], "upstream": "fake", "deployment": "fake-small" },
            { "id": "chat-global", "family": "gpt-5-mini", "protocols": {{protocols}}, "geography": ["global"], "upstream": "openai", "deployment": "gpt-5-mini" },
            { "id": "chat-big-global", "family": "gpt-5.1", "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-5.1" }
          ],
          "tierDefaults": { "chat": "chat-global" },
          "projectPolicy": { "dataBoundary": ["global"] }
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
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("OPENAI_SHARED", Unused);
            b.UseSetting("OPENAI_ADMIN", AdminKey);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _openai!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => { l.ClearProviders(); if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole(); });
        });
        _platforms.Add(factory);
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_openai is not null) await _openai.DisposeAsync();
    }

    private static readonly object AllRoles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "chat-big-global" }, new { name = "chat-a" } },
        dataBoundary = new[] { "global" },
    };

    private static async Task<(string Token, string Key, string CredentialId)> RegisterAllAsync(HttpClient c, string project = "thin", string app = "app")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await RegisterAsync(c, token, project, app, AllRoles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key, id);
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Raw(HttpClient c, string key, string json, string path = "/openai/v1/chat/completions") =>
        SendAsync(c, HttpMethod.Post, path, null, null, r =>
        {
            r.Content = new StringContent(json, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        });

    private string Presented => _oa.Last!.Headers["authorization"]["Bearer ".Length..];

    private static OpenAIProvider.NativeId NativeOf(WebApplicationFactory<Program> factory, string credentialId) =>
        OpenAIProvider.NativeId.Parse(factory.Services.GetRequiredService<PlatformStore>().Doc.Credentials.Single(x => x.Id == credentialId).Native!["openai"].KeyId)!;

    // ---- steering ----

    [Fact]
    public async Task A_caller_cannot_name_another_model_by_header_and_openai_gets_the_granted_one()
    {
        var (_, c) = Platform(Seed());
        var (_, key, _) = await RegisterAllAsync(c);
        var answer = await SteeringChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        // OpenAI routes on the body's model alone (and the project's allowlist): the header stays behind, the model is the grant's.
        Assert.False(_oa.Last!.Headers.ContainsKey("ai-model-id"));
        Assert.Equal("gpt-5-mini", JsonNode.Parse(_oa.Last.Body)!["model"]!.GetValue<string>());
    }

    // ---- compliance-affecting members (RequestFields) ----

    private static string WithPlane(string seed, string fields = "") => fields.Length == 0 ? seed
        : seed.Replace("\"apiKeyVariable\": \"OPENAI_SHARED\",", $"\"apiKeyVariable\": \"OPENAI_SHARED\", \"requestFields\": {fields},");

    private int Inferences => _oa.Seen.Count(s => s.Path is "/v1/responses" or "/v1/chat/completions");

    private JsonObject LastSent => (JsonObject)JsonNode.Parse(_oa.Seen.Last(s => s.Path is "/v1/responses" or "/v1/chat/completions").Body)!;

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_responses_request_is_never_stored_at_openai_and_a_caller_asking_for_storage_is_told(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        // Absent: OpenAI's default is to store for 30 days; the platform sends store:false on both planes.
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"chat","input":"Hej"}""", "/openai/v1/responses")).Status);
        Assert.False(LastSent["store"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"chat","input":"Hej","store":false}""", "/openai/v1/responses")).Status);
        var sent = Inferences;
        foreach (var (json, field) in new[]
        {
            ("""{"model":"chat","input":"Hej","store":true}""", "store"),
            ("""{"model":"chat","input":"Hej","background":true}""", "background"),
            ("""{"model":"chat","input":"Hej","previous_response_id":"resp_abc"}""", "previous_response_id"),
            ("""{"model":"chat","input":"Hej","conversation":"conv_abc"}""", "conversation"),
            ("""{"model":"chat","input":"Hej","prompt":{"id":"pmpt_abc"}}""", "prompt"),
            ("""{"model":"chat","input":"Hej","service_tier":"priority"}""", "service_tier"),
            ("""{"model":"chat","input":"Hej","service_tier":"flex"}""", "service_tier"),
        })
        {
            var answer = await Raw(c, key, json, "/openai/v1/responses");
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Equal("invalid_request_error", answer.Body!["error"]!["type"]!.GetValue<string>());
            Assert.Equal(field, answer.Body["error"]!["param"]!.GetValue<string>());
        }
        Assert.Equal(sent, Inferences);   // none of them reached OpenAI
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_chat_request_may_not_ask_for_storage_or_another_tier_and_gets_no_member_it_did_not_send(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"chat","messages":[{"role":"user","content":"Hej"}],"service_tier":"default"}""")).Status);
        Assert.Null(LastSent["store"]);                               // chat completions are not stored by default: nothing added
        // An end-user id is the platform's (spec Draft 3 §9.10 rule 3), and the OpenAI SDKs send `user` whenever an
        // application sets it: removed on both planes, the passthrough plane deleting exactly its bytes.
        var named = await Raw(c, key, """{"model":"chat","user":"u-1","messages":[{"role":"user","content":"Hej"}],"safety_identifier":"s-1"}""");
        Assert.Equal(HttpStatusCode.OK, named.Status);
        Assert.False(LastSent.ContainsKey("user"));
        Assert.False(LastSent.ContainsKey("safety_identifier"));
        if (dataPlane == "passthrough")
        {
            var deployment = LastSent["model"]!.GetValue<string>();
            // prompt_cache_retention: OpenAI caches for 24h when it is absent, so the platform inserts in_memory.
            Assert.Equal($$"""{"prompt_cache_retention":"in_memory","model":"{{deployment}}","messages":[{"role":"user","content":"Hej"}]}""",
                Encoding.UTF8.GetString(_oa.Seen.Last(s => s.Path == "/v1/chat/completions").Body));
        }
        foreach (var (json, field) in new[]
        {
            ("""{"model":"chat","messages":[{"role":"user","content":"Hej"}],"store":true}""", "store"),
            ("""{"model":"chat","messages":[{"role":"user","content":"Hej"}],"service_tier":"scale"}""", "service_tier"),
        })
        {
            var answer = await Raw(c, key, json);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Equal(field, answer.Body!["error"]!["param"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_operator_pins_prompt_cache_retention_and_allows_flex(string dataPlane)
    {
        var fields = """{ "prompt_cache_retention": { "action": "pin", "value": "in_memory", "reason": "Tangkraft keeps no cache beyond memory" }, "service_tier": { "action": "allow", "values": ["auto", "default", "flex"] } }""";
        var (_, c) = Platform(WithPlane(Seed(dataPlane), fields));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"chat","input":"Hej","service_tier":"flex"}""", "/openai/v1/responses")).Status);
        Assert.Equal("in_memory", LastSent["prompt_cache_retention"]!.GetValue<string>());
        Assert.False(LastSent["store"]!.GetValue<bool>());           // the baseline's pin stays beside the operator's
        var refused = await Raw(c, key, """{"model":"chat","input":"Hej","prompt_cache_retention":"24h"}""", "/openai/v1/responses");
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("Tangkraft keeps no cache beyond memory", refused.Body!["error"]!["message"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task Nested_members_hosted_tools_and_stored_references_are_refused_by_path_and_what_is_allowed_goes_as_sent(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        var sent = Inferences;
        foreach (var (json, path, field) in new[]
        {
            ("""{"model":"chat","input":"Hej","prompt_cache_retention":"24h"}""", "/openai/v1/responses", "prompt_cache_retention"),
            ("""{"model":"chat","input":"Hej","prompt_cache_options":{"ttl":"12h"}}""", "/openai/v1/responses", "prompt_cache_options.ttl"),
            ("""{"model":"chat","input":"Hej","include":["reasoning.encrypted_content","everything"]}""", "/openai/v1/responses", "include[1]"),
            ("""{"model":"chat","input":[{"type":"item_reference","id":"msg_1"}]}""", "/openai/v1/responses", "input[0].type"),
            ("""{"model":"chat","input":[{"role":"user","content":[{"type":"input_file","file_id":"file_1"}]}]}""", "/openai/v1/responses", "input[0].content[0].file_id"),
            ("""{"model":"chat","input":"Hej","tools":[{"type":"function","name":"f"},{"type":"file_search","vector_store_ids":["vs_1"]}]}""", "/openai/v1/responses", "tools[1].type"),
            ("""{"model":"chat","input":"Hej","tools":[{"type":"mcp","server_url":"https://x.test"}]}""", "/openai/v1/responses", "tools[0].type"),
            ("""{"model":"chat","input":"Hej","storage_routing":{"routing_key":"k"}}""", "/openai/v1/responses", "storage_routing"),
            ("""{"model":"chat","messages":[{"role":"user","content":"Hej"}],"web_search_options":{}}""", "/openai/v1/chat/completions", "web_search_options"),
            ("""{"model":"chat","messages":[{"role":"user","content":"Hej"}],"modalities":["text","audio"]}""", "/openai/v1/chat/completions", "modalities[1]"),
            ("""{"model":"chat","messages":[{"role":"user","content":[{"type":"file","file":{"file_id":"file_1"}}]}]}""", "/openai/v1/chat/completions", "messages[0].content[0].file.file_id"),
        })
        {
            var answer = await Raw(c, key, json, path);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Equal("field_not_allowed", answer.Body!["error"]!["code"]!.GetValue<string>());
            Assert.Equal(field, answer.Body["error"]!["param"]!.GetValue<string>());
            Assert.StartsWith(field + ":", answer.Body["error"]!["message"]!.GetValue<string>());
        }
        Assert.Equal(sent, Inferences);   // none of them reached OpenAI

        // A stateless request with client tools: what the caller sent goes on, plus the two members the platform pins.
        const string stateless = """{"model":"chat","input":"Hej","include":["reasoning.encrypted_content"],"prompt_cache_options":{"ttl":"30m"},"tools":[{"type":"function","name":"f","parameters":{"type":"object"}},{"type":"shell","environment":{"type":"local"}}]}""";
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, stateless, "/openai/v1/responses")).Status);
        Assert.Equal("in_memory", LastSent["prompt_cache_retention"]!.GetValue<string>());
        Assert.False(LastSent["store"]!.GetValue<bool>());
        Assert.Equal("local", LastSent["tools"]![1]!["environment"]!["type"]!.GetValue<string>());
        if (dataPlane == "passthrough")
        {
            var deployment = LastSent["model"]!.GetValue<string>();
            Assert.Equal("""{"store":false,"prompt_cache_retention":"in_memory",""" + stateless[1..].Replace("\"model\":\"chat\"", $"\"model\":\"{deployment}\""),
                Encoding.UTF8.GetString(_oa.Seen.Last(s => s.Path == "/v1/responses").Body));
        }
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_model_that_only_caches_for_a_day_goes_as_sent_in_the_eu_and_is_refused_where_its_cache_would_leave_the_region(string dataPlane)
    {
        var seed = Seed(dataPlane).Replace("""
            "deployment": "gpt-5.1" }
            """.Trim(), """
            "deployment": "gpt-5.1" },
                { "id": "day-eu", "family": "gpt-5.5", "protocols": ["openai.chat", "openai.responses"], "geography": ["EU"], "upstream": "openai", "deployment": "gpt-5.5" },
                { "id": "day-global", "family": "gpt-5.5", "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-5.5-pro" }
            """.Trim());
        Assert.Contains("day-global", seed);
        _oa.Models["gpt-5.5"] = new("gpt-5.5-2026-04-23", Reasoning: true);
        _oa.Models["gpt-5.5-pro"] = new("gpt-5.5-pro-2026-04-23", Reasoning: true);
        var (_, c) = Platform(seed);
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "day", "app", new { roles = new object[] { new { name = "day-eu" }, new { name = "day-global" } }, dataBoundary = new[] { "global" } });
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"day-eu","input":"Hej"}""", "/openai/v1/responses")).Status);
        Assert.Null(LastSent["prompt_cache_retention"]);                // no in_memory: the model takes none
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"day-eu","input":"Hej","prompt_cache_retention":"24h"}""", "/openai/v1/responses")).Status);
        var sent = Inferences;
        var refused = await Raw(c, key, """{"model":"day-global","messages":[{"role":"user","content":"Hej"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("model", refused.Body!["error"]!["param"]!.GetValue<string>());
        Assert.Equal(sent, Inferences);
    }

    [Theory]
    [InlineData("store", "strip")]
    [InlineData("service_tier", "forward")]
    [InlineData("background", "strip")]
    public void An_operator_may_not_remove_or_pass_unchecked_a_member_the_platform_rules(string member, string action)
    {
        // Spec Draft 3 §9.10 rule 2: such a member is relayed under a rule or refused, never silently dropped.
        var failure = Assert.ThrowsAny<Exception>(() => Platform(WithPlane(Seed(), $$"""{ "{{member}}": { "action": "{{action}}" } }""")));
        Assert.Contains($"requestFields '{member}'", failure.ToString());
    }

    [Fact]
    public async Task An_operator_allow_rule_on_store_stops_the_platform_adding_it_but_still_refuses_true()
    {
        var (_, c) = Platform(WithPlane(Seed(), """{ "store": { "action": "allow", "values": [false], "protocols": ["openai.responses"] } }"""));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, """{"model":"chat","input":"Hej"}""", "/openai/v1/responses")).Status);
        Assert.Null(LastSent["store"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Raw(c, key, """{"model":"chat","input":"Hej","store":true}""", "/openai/v1/responses")).Status);
    }

    [Fact]
    public void An_operator_may_not_relax_the_end_user_id_rule()
    {
        var failure = Assert.ThrowsAny<Exception>(() => Platform(WithPlane(Seed(), """{ "user": { "action": "forward" } }""")));
        Assert.Contains("requestFields 'user'", failure.ToString());
    }

    [Fact]
    public void An_operator_rule_that_names_no_valid_action_stops_the_platform_at_start()
    {
        var failure = Assert.ThrowsAny<Exception>(() => Platform(WithPlane(Seed(), """{ "store": { "action": "maybe" } }""")));
        Assert.Contains("requestFields 'store'", failure.ToString());
    }

    // ---- mint ----

    [Fact]
    public async Task A_credential_gets_a_project_for_its_registration_and_a_service_account_with_a_key()
    {
        var (factory, c) = Platform(Seed());
        var (_, key, id) = await RegisterAllAsync(c);

        // One project, named after the registration, limited to the grant's models on this upstream (spec §8.7).
        var project = Assert.Single(_oa.Projects.Values);
        Assert.Equal("aip:thin/app/dev", project.Name);
        Assert.Equal("allow_list", project.PermissionsMode);
        Assert.Equal(["gpt-5-mini", "gpt-5.1"], project.PermissionModels.Order(StringComparer.Ordinal));
        Assert.Equal(2_000_000, project.RateLimits["text-embedding-3-small"][0]);   // not granted: left at the organisation's
        // The registration's tokens per minute, on each granted model (OpenAI counts per model).
        Assert.All(project.PermissionModels, m => Assert.Equal(200_000, project.RateLimits[m][0]));

        // One service account, named after the credential, with one key that expires with the credential.
        var account = Assert.Single(project.ServiceAccounts.Values);
        Assert.Equal("member", account.Role);
        Assert.EndsWith("-cred-" + id.ToLowerInvariant(), account.Name);
        var native = Assert.Single(project.Keys.Values);
        Assert.StartsWith("sk-svcacct-", native.Value);
        Assert.NotNull(native.ExpiresAt);
        Assert.Equal(new OpenAIProvider.NativeId(project.Id, account.Id, native.Id, []).ToString(), NativeOf(factory, id).ToString());

        // OpenAI chose the value, so the platform keeps it (it cannot be derived), and presents it instead of the caller's.
        var store = factory.Services.GetRequiredService<PlatformStore>();
        Assert.Equal(native.Value, store.Doc.Credentials.Single(x => x.Id == id).Native!["openai"].Secret);
        var chat = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal(native.Value, Presented);
        Assert.DoesNotContain(_oa.Last!.Headers.Values, v => v.Contains("aip_") || v.Contains(AdminKey) || v.Contains(Unused));

        // Full data plane: the caller's model name comes back, not the dated snapshot OpenAI answered with (§9.4),
        // and nothing names the organisation or the project (§9.8).
        Assert.Equal("chat", chat.Body!["model"]!.GetValue<string>());
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("openai-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("unknown", chat.Response.Headers.GetValues("ai-platform-geography").Single());
    }

    [Fact]
    public async Task Settings_from_before_the_toggle_still_mean_a_project_per_registration_named_aip()
    {
        // What WithOpenAIProjects wrote before upstreamKeys existed: an admin key and no mode.
        var (_, c) = Platform(Seed(settings: """{ "usageIntervalSeconds": "0" }"""));
        var (_, key, id) = await RegisterAllAsync(c);
        var project = Assert.Single(_oa.Projects.Values);
        Assert.Equal("aip:thin/app/dev", project.Name);
        Assert.EndsWith("-cred-" + id.ToLowerInvariant(), Assert.Single(project.ServiceAccounts.Values).Name);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
    }

    [Fact]
    public async Task The_key_openai_chose_is_still_presented_after_the_grant_changed()
    {
        var (factory, c) = Platform(Seed());
        var (token, key, id) = await RegisterAllAsync(c);
        var value = Assert.Single(_oa.Projects.Values.Single().Keys.Values).Value;

        var narrowed = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/thin/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "chat" } }, requestedLimits = new { tokensPerMinute = 500 }, dataBoundary = new[] { "global" } });
        Assert.Equal(HttpStatusCode.OK, narrowed.Status);

        // Re-scoped in place: same project, same account, same key; a narrower allowlist and a lower limit.
        var project = Assert.Single(_oa.Projects.Values);
        Assert.Equal(["gpt-5-mini"], project.PermissionModels);
        Assert.Equal(500, project.RateLimits["gpt-5-mini"][0]);
        Assert.Equal(value, Assert.Single(project.Keys.Values).Value);
        // The value is shown once, so the provider can only say "unchanged". The platform must keep what it stored.
        Assert.Equal(value, factory.Services.GetRequiredService<PlatformStore>().Doc.Credentials.Single(x => x.Id == id).Native!["openai"].Secret);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
        Assert.Equal(value, Presented);
    }

    [Fact]
    public async Task Credentials_of_one_registration_share_a_project_and_registrations_do_not()
    {
        var (_, c) = Platform(Seed());
        var (token, _, first) = await RegisterAllAsync(c);
        var second = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/credentials", token, new { label = "second" });
        Assert.Equal(HttpStatusCode.Created, second.Status);
        var project = Assert.Single(_oa.Projects.Values);
        // Named after the credential, under this platform instance's prefix: the platform's proof the account is its own.
        Assert.Equal([first, second.Body!["id"]!.GetValue<string>()], project.ServiceAccounts.Values.Select(a => a.Name[(a.Name.IndexOf("-cred-", StringComparison.Ordinal) + 6)..]).Order(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        Assert.All(project.ServiceAccounts.Values, a => Assert.StartsWith("aipp-", a.Name));
        Assert.Equal(2, project.Keys.Count);

        await RegisterAllAsync(c, "thin", "other-app");
        await RegisterAllAsync(c, "second-project");
        Assert.Equal(["aip:second-project/app/dev", "aip:thin/app/dev", "aip:thin/other-app/dev"], _oa.Projects.Values.Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Two_mints_at_once_for_a_new_registration_make_one_project()
    {
        var (factory, c) = Platform(Seed());
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<OpenAIProvider>().Single();
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("openai")!;
        var minted = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => provider.EnsureAsync(Request(upstream, $"cred_{i}"), Ct)));
        var project = Assert.Single(_oa.Projects.Values);
        Assert.Equal(6, project.ServiceAccounts.Count);
        Assert.All(minted, m => Assert.StartsWith(project.Id + "/", m.KeyId));
    }

    private static NativeKeyRequest Request(UpstreamConfig upstream, string credential, string? keyId = null, bool blocked = false, long tpm = 1_000,
        string key = "", string project = "direct", DateTimeOffset? expires = null) =>
        new(upstream, credential, key, keyId, project, "app", "dev", "workload", null, ["gpt-5-mini"], ["chat-global"], tpm, 0,
            expires ?? DateTimeOffset.UtcNow.AddDays(90), blocked, new Dictionary<string, string>());

    // ---- suspend, resume, revoke ----

    [Fact]
    public async Task Suspend_deletes_the_key_and_keeps_the_account_and_resume_mints_a_new_key_the_caller_never_sees()
    {
        var (factory, c) = Platform(Seed());
        var (_, key, id) = await RegisterAllAsync(c);
        var project = Assert.Single(_oa.Projects.Values);
        var before = Assert.Single(project.Keys.Values);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/suspend", admin, new { reason = "test" })).Status);
        // OpenAI cannot disable a key, so there is none while the registration is suspended (spec §8.10). The key the
        // platform held is useless even to someone who took it from the platform's state.
        Assert.Empty(project.Keys);
        Assert.Single(project.ServiceAccounts);
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), await Code(ChatAsync(c, key, "chat")));
        var direct = await SendAsync(_openai!.GetTestClient(), HttpMethod.Post, "/v1/chat/completions", before.Value, new { model = "gpt-5-mini", messages = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Unauthorized, direct.Status);
        Assert.Equal("", NativeOf(factory, id).Key);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/resume", admin, new { })).Status);
        var after = Assert.Single(project.Keys.Values);
        Assert.NotEqual(before.Value, after.Value);
        Assert.Equal(Assert.Single(project.ServiceAccounts.Values).Id, after.ServiceAccountId);
        // The caller's platform key is the same one as before, and works again.
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
        Assert.Equal(after.Value, Presented);
        // The key that was deleted is remembered by id, for the usage it still explains.
        Assert.Equal((after.Id, before.Id), (NativeOf(factory, id).Key, Assert.Single(NativeOf(factory, id).Retired)));
    }

    [Fact]
    public async Task Revoke_deletes_the_key_and_the_account_and_archives_the_project_when_it_was_the_last_credential()
    {
        var (_, c) = Platform(Seed());
        var (token, key, id) = await RegisterAllAsync(c);
        var value = Assert.Single(_oa.Projects.Values.Single().Keys.Values).Value;
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/thin/apps/app/stages/dev/credentials/{id}", token)).Status);

        var project = Assert.Single(_oa.Projects.Values);
        Assert.Empty(project.Keys);
        Assert.Empty(project.ServiceAccounts);
        // Projects cannot be deleted, only archived: the last credential gone, the project is archived so it cannot be
        // used again and stops counting against the organisation.
        Assert.NotNull(project.ArchivedAt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(c, key, "chat")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(_openai!.GetTestClient(), HttpMethod.Post, "/v1/chat/completions", value, new { model = "gpt-5-mini", messages = Array.Empty<object>() })).Status);

        // The next key of the same registration gets a new project of the same name; the archived one is not reused.
        var again = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/credentials", token, new { label = "again" });
        Assert.Equal(HttpStatusCode.Created, again.Status);
        Assert.Equal(2, _oa.Projects.Count);
        Assert.Single(_oa.Projects.Values.Single(p => p.ArchivedAt is null).Keys);
    }

    // ---- repair ----

    [Fact]
    public async Task A_key_that_openai_no_longer_has_is_minted_again_on_the_first_refused_request()
    {
        foreach (var plane in new[] { "full", "passthrough" })
        {
            var (_, c) = Platform(Seed(plane));
            var (_, key, _) = await RegisterAllAsync(c, "lost-" + plane);
            var project = _oa.Projects.Values.Single(p => p.Name == $"aip:lost-{plane}/app/dev");
            var lost = Assert.Single(project.Keys.Values);
            project.Keys.Clear();   // deleted in the dashboard, or expired by an organisation policy

            Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
            var minted = Assert.Single(project.Keys.Values);
            Assert.NotEqual(lost.Value, minted.Value);
            Assert.Equal(minted.Value, Presented);
            Assert.Single(project.ServiceAccounts);
        }
    }

    [Fact]
    public async Task An_archived_project_is_replaced_by_a_new_one_of_the_same_name()
    {
        var (factory, c) = Platform(Seed());
        var (_, key, id) = await RegisterAllAsync(c);
        var old = Assert.Single(_oa.Projects.Values);
        var archive = await SendAsync(_openai!.GetTestClient(), HttpMethod.Post, $"/v1/organization/projects/{old.Id}/archive", AdminKey);
        Assert.Equal("archived", archive.Body!["status"]!.GetValue<string>());

        // There is no un-archive: the registration moves to a second project, and the first one stays for ever.
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
        Assert.Equal(2, _oa.Projects.Count);
        var fresh = Assert.Single(_oa.Active);
        Assert.Equal((old.Name, "allow_list"), (fresh.Name, fresh.PermissionsMode));
        Assert.Equal(fresh.Id, NativeOf(factory, id).Project);
    }

    [Fact]
    public async Task A_service_account_left_behind_by_a_failed_mint_is_replaced_not_doubled()
    {
        var (factory, _) = Platform(Seed());
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<OpenAIProvider>().Single();
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("openai")!;
        // The first mint reached OpenAI, but the platform never learned the ids (it crashed, or the answer was lost).
        await provider.EnsureAsync(Request(upstream, "cred_lost"), Ct);
        var second = await provider.EnsureAsync(Request(upstream, "cred_lost"), Ct);
        var project = Assert.Single(_oa.Projects.Values);
        var account = Assert.Single(project.ServiceAccounts.Values);
        Assert.Equal(second.Secret, Assert.Single(project.Keys.Values).Value);
        Assert.Equal(account.Id, OpenAIProvider.NativeId.Parse(second.KeyId)!.ServiceAccount);
    }

    [Fact]
    public async Task A_credential_minted_while_the_registration_is_blocked_has_nothing_at_openai_until_it_is_unblocked()
    {
        var (factory, _) = Platform(Seed());
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<OpenAIProvider>().Single();
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("openai")!;
        var pending = await provider.EnsureAsync(Request(upstream, "cred_pending", blocked: true), Ct);
        var project = Assert.Single(_oa.Projects.Values);
        Assert.Equal(("", $"{project.Id}//"), (pending.Secret, pending.KeyId));
        Assert.Empty(project.ServiceAccounts);
        Assert.Null(project.PermissionsMode);

        var approved = await provider.EnsureAsync(Request(upstream, "cred_pending", pending.KeyId), Ct);
        Assert.StartsWith("sk-svcacct-", approved.Secret);
        Assert.Equal("member", Assert.Single(project.ServiceAccounts.Values).Role);
        // Revoking a credential that never got a key is not an error.
        await provider.RevokeAsync(new NativeKeyRef(upstream, "cred_other", pending.KeyId, ""), Ct);
    }

    // ---- limits ----

    [Fact]
    public async Task A_limit_above_the_organisations_is_refused_by_openai_and_the_key_is_minted_anyway()
    {
        var (factory, _) = Platform(Seed());
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<OpenAIProvider>().Single();
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("openai")!;
        var low = await provider.EnsureAsync(Request(upstream, "cred_limit", tpm: 500), Ct);
        var project = Assert.Single(_oa.Projects.Values);
        Assert.Equal(500, project.RateLimits["gpt-5-mini"][0]);
        Assert.Equal(2_000_000, project.RateLimits["gpt-5.1"][0]);   // not granted: left alone

        // The grant is raised beyond what the organisation has. The adapter cannot learn the organisation's figure
        // from the Admin API, so the earlier, lower project limit stays: stricter than the grant, never looser.
        var high = await provider.EnsureAsync(Request(upstream, "cred_limit", low.KeyId, tpm: 50_000_000, key: low.Secret), Ct);
        Assert.Equal(500, project.RateLimits["gpt-5-mini"][0]);
        Assert.Equal(low.Secret, high.Secret);
    }

    [Fact]
    public async Task A_limit_openai_enforces_reaches_the_caller_as_the_platforms_429_without_openais_ids()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "limited", "app", new { roles = new object[] { new { name = "chat" } }, requestedLimits = new { tokensPerMinute = 1 }, dataBoundary = new[] { "global" } });
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
        var limited = await ChatAsync(c, key, "chat");
        Assert.Equal((HttpStatusCode)429, limited.Status);
        // OpenAI's rate limit is classified and answered by the platform: not `token_limit_exceeded` (that is a monthly
        // budget, spec §9.7), with OpenAI's Retry-After, and without the organisation and project OpenAI names (§9.8).
        Assert.NotEqual("token_limit_exceeded", (string?)limited.Body!["error"]!["code"]);
        Assert.False(limited.Response.Headers.Contains("ai-platform-limit"));
        Assert.True(limited.Response.Headers.Contains("Retry-After"));
        var text = limited.Body.ToJsonString();
        Assert.DoesNotContain(_oa.Organization, text);
        Assert.DoesNotContain(_oa.Projects.Values.Single().Id, text);
    }

    // ---- usage ----

    [Fact]
    public async Task Usage_is_read_per_key_from_the_usage_api_and_lands_under_the_platform_model()
    {
        _oa.CachedTokens = 2;
        var (factory, c) = Platform(Seed("passthrough"));
        var (token, key, id) = await RegisterAllAsync(c);
        var keys = factory.Services.GetRequiredService<NativeKeys>();

        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat-big-global")).Status);
        // Passthrough does not read the answer: the caller gets the dated snapshot OpenAI answered with (§9.4 SHOULD),
        // also through the Responses API.
        var responses = await Raw(c, key, """{"model":"chat","input":"Hej"}""", "/openai/v1/responses");
        Assert.Equal((HttpStatusCode.OK, "gpt-5-mini-2025-08-07"), (responses.Status, responses.Body!["model"]!.GetValue<string>()));

        await keys.SyncAsync(Ct);
        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=thin&groupBy=platformModel", token);
        // OpenAI reports the dated snapshot (gpt-5-mini-2025-08-07); the ledger names the platform model (spec §14.1).
        var rows = usage.Body!["rows"]!.AsArray().ToDictionary(r => r!["platformModel"]!.GetValue<string>(), r => r!);
        Assert.Equal(["chat-big-global", "chat-global"], rows.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((1, 2), (rows["chat-big-global"]["requests"]!.GetValue<long>(), rows["chat-global"]["requests"]!.GetValue<long>()));
        Assert.True(rows["chat-global"]["inputTokens"]!.GetValue<long>() > 0 && rows["chat-global"]["outputTokens"]!.GetValue<long>() > 0);
        // input_cached_tokens of both requests (2 of the chat, 1 of the one-token Responses call).
        Assert.Equal(3, rows["chat-global"]["cachedInputTokens"]!.GetValue<long>());

        // Totals, so a second read adds nothing, and a key that was replaced still counts.
        await keys.SyncAsync(Ct);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/suspend", admin, new { reason = "test" });
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/resume", admin, new { });
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);
        await keys.SyncAsync(Ct);
        var after = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=thin&groupBy=platformModel", token);
        var chat = after.Body!["rows"]!.AsArray().Single(r => r!["platformModel"]!.GetValue<string>() == "chat-global")!;
        Assert.Equal(3, chat["requests"]!.GetValue<long>());
        Assert.Equal(2, NativeOf(factory, id).AllKeys.Count());

        // Asked by project and key, grouped by model, in day buckets.
        var call = _oa.AdminCalls.Last(x => x.Contains("/usage/completions"));
        Assert.Contains("group_by=model", call);
        Assert.Contains("project_ids=" + _oa.Projects.Values.Single().Id, call);
        Assert.Equal(2, call.Split("api_key_ids=").Length - 1);
    }

    [Fact]
    public async Task Usage_older_than_one_page_of_buckets_is_followed_and_reads_are_spaced_out()
    {
        var (factory, _) = Platform(Seed("passthrough", settings: """{ "upstreamKeys": "project", "projectName": "aip", "usageIntervalSeconds": "3600" }"""));
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<OpenAIProvider>().Single();
        var upstream = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("openai")!;
        var minted = await provider.EnsureAsync(Request(upstream, "cred_old"), Ct);
        var id = OpenAIProvider.NativeId.Parse(minted.KeyId)!;
        var now = DateTimeOffset.UtcNow;
        // One request 80 days ago and one today: three pages of 31 day-buckets.
        _oa.Usage.Enqueue(new FakeOpenAIUsage(now.AddDays(-80), "completions", id.Project, id.Key, "gpt-5-mini-2025-08-07", 10, 0, 5));
        _oa.Usage.Enqueue(new FakeOpenAIUsage(now.AddMinutes(-1), "completions", id.Project, id.Key, "gpt-5-mini-2025-08-07", 20, 0, 7));
        // Embeddings are metered by an endpoint of their own.
        _oa.Usage.Enqueue(new FakeOpenAIUsage(now.AddMinutes(-1), "embeddings", id.Project, id.Key, "text-embedding-3-small", 4, 0, 0));
        _oa.Usage.Enqueue(new FakeOpenAIUsage(now.AddMinutes(-1), "completions", id.Project, "key_of_someone_else", "gpt-5-mini-2025-08-07", 999, 0, 999));

        var key = new NativeKeyRef(upstream, "cred_old", minted.KeyId, minted.Secret);
        var rows = await provider.UsageAsync(key, now.AddDays(-90), Ct);
        Assert.Equal([new NativeUsage("gpt-5-mini", 2, 30, 12), new NativeUsage("text-embedding-3-small", 1, 4, 0)], rows!.OrderBy(r => r.UpstreamModel, StringComparer.Ordinal));
        Assert.Equal(3, _oa.AdminCalls.Count(x => x.Contains("/usage/completions")));
        // Within the interval the provider does not ask again: null means "nothing new to say", and nothing is written.
        Assert.Null(await provider.UsageAsync(key, now.AddDays(-90), Ct));
        Assert.Equal(3, _oa.AdminCalls.Count(x => x.Contains("/usage/completions")));
    }

    [Theory]
    [InlineData("gpt-5-mini-2025-08-07", "gpt-5-mini")]
    [InlineData("gpt-5-mini", "gpt-5-mini")]
    [InlineData("gpt-5.1-2025-11-13", "gpt-5.1")]
    [InlineData("gpt-5.1-codex-2025-11-13", "gpt-5.1-codex")]     // the longest catalogue name, not the first prefix
    [InlineData("gpt-5-mini-preview", "gpt-5-mini-preview")]      // not a date: another model
    [InlineData("o9-2026-01-01", "o9-2026-01-01")]                // not in the catalogue: reported as it is
    public void A_snapshot_name_in_usage_maps_back_to_the_catalogues_name(string reported, string expected) =>
        Assert.Equal(expected, OpenAIProvider.Deployment(reported, ["gpt-5.1", "gpt-5.1-codex", "gpt-5-mini"]));

    // ---- what OpenAI is not ----

    [Fact]
    public void Caller_keys_are_impossible_because_openai_chooses_the_key_value()
    {
        var failure = Assert.ThrowsAny<Exception>(() => Platform(Seed(keys: "caller")));
        Assert.Contains("'caller'", failure.ToString());
    }

    [Fact]
    public async Task There_is_no_messages_api_so_the_platform_offers_none_for_these_models()
    {
        var (_, c) = Platform(Seed().Replace("""{ "id": "fake", "kind": "fake" },""", "").Replace("""{ "id": "chat-a", "family": "fake", "protocols": ["openai.chat"], "geography": ["SE"], "upstream": "fake", "deployment": "fake-small" },""", ""));
        var discovery = await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.DoesNotContain("anthropic.messages", discovery.Body!["models"]!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        // D6.3-1: inference.anthropic only when Messages is served; the paths below /anthropic still answer 404 in the
        // Anthropic shape.
        Assert.False(discovery.Body["inference"]!.AsObject().ContainsKey("anthropic"));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "no-messages", "app", new { roles = new object[] { new { name = "chat" } }, dataBoundary = new[] { "global" } });
        var messages = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, new { model = "chat", max_tokens = 10, messages = new[] { new { role = "user", content = "Hej" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
        Assert.Equal(HttpStatusCode.NotFound, messages.Status);
        Assert.Equal("error", messages.Body!["type"]!.GetValue<string>());
        Assert.Empty(_oa.Seen);
        // A role that asks for Messages is denied in the grant, with the reason, not at request time.
        var denied = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/no-messages/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "chat", protocols = new[] { "anthropic.messages" } } }, dataBoundary = new[] { "global" } });
        Assert.Contains("protocol.unavailable", denied.Body!.ToJsonString());
    }

    /// <summary>What the hosting verb refuses, a hand-written configuration can still say: a model on the OpenAI
    /// upstream that lists <c>anthropic.messages</c>. The emulator does not refuse the configuration; it advertises the
    /// protocol, grants it, and answers 502 at request time without calling OpenAI. Recorded as it is.</summary>
    [Fact]
    public async Task A_hand_written_catalogue_that_claims_messages_for_an_openai_model_is_advertised_and_fails_at_request_time()
    {
        var (_, c) = Platform(Seed().Replace("""{ "id": "chat-global", "family": "gpt-5-mini", "protocols": ["openai.chat", "openai.responses"]""",
            """{ "id": "chat-global", "family": "gpt-5-mini", "protocols": ["openai.chat", "openai.responses", "anthropic.messages"]"""));
        var discovery = await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.Contains("anthropic.messages", discovery.Body!["models"]!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "claims-messages", "app",
            new { roles = new object[] { new { name = "chat", protocols = new[] { "anthropic.messages" } } }, dataBoundary = new[] { "global" } });
        var messages = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, new { model = "chat", max_tokens = 10, messages = new[] { new { role = "user", content = "Hej" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
        Assert.Equal(HttpStatusCode.BadGateway, messages.Status);
        Assert.Empty(_oa.Seen);
    }

    [Fact]
    public async Task A_caller_cannot_steer_openai_with_its_organisation_and_project_headers()
    {
        foreach (var plane in new[] { "full", "passthrough" })
        {
            var (_, c) = Platform(Seed(plane));
            var (_, key, _) = await RegisterAllAsync(c, "steer-" + plane);
            var r = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key, new { model = "chat", messages = new[] { new { role = "user", content = "Hej" } } },
                m => { m.Headers.TryAddWithoutValidation("OpenAI-Project", "proj_someone_elses"); m.Headers.TryAddWithoutValidation("OpenAI-Organization", "org-other"); m.Headers.TryAddWithoutValidation("x-app-trace", "t-1"); });
            Assert.Equal(HttpStatusCode.OK, r.Status);
            var seen = _oa.Last!.Headers;
            Assert.False(seen.ContainsKey("openai-project") || seen.ContainsKey("openai-organization"));
            Assert.Equal("t-1", seen["x-app-trace"]);
            // A third party: the developer's name and the project's context stay at the platform by default (§9.5).
            Assert.DoesNotContain(seen.Keys, k => k.StartsWith("ai-platform-", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(r.Response.Headers, h => h.Key.StartsWith("openai-", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task The_admin_api_is_down_at_mint_and_the_mint_is_502_until_it_is_back()
    {
        _oa.AdminKey = "rotated";   // every admin call is refused: 401
        var (factory, c) = Platform(Seed());
        var token = await TokenAsync(c, Mikkel);
        await RegisterWithoutKeyAsync(c, token, "thin", "app", AllRoles);
        // spec §8.8.1 [D9.8-16]: a key whose upstream credential cannot be made is not minted.
        var refused = await MintAsync(c, token, "thin", "app");
        Assert.Equal((HttpStatusCode.BadGateway, "upstream_unavailable"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Null(refused.Body["key"]);
        Assert.DoesNotContain(AdminKey, refused.Body.ToJsonString());

        _oa.AdminKey = AdminKey;
        var minted = await MintAsync(c, token, "thin", "app");
        Assert.Equal(HttpStatusCode.Created, minted.Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, minted.Body!["key"]!.GetValue<string>(), "chat")).Status);
        Assert.Equal(Assert.Single(_oa.Projects.Values.Single().Keys.Values).Value, Presented);
        Assert.NotEqual("", NativeOf(factory, minted.Body!["id"]!.GetValue<string>()).Key);
    }

    private static async Task<(HttpStatusCode, string?)> Code(Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> call)
    {
        var (status, body, _) = await call;
        return (status, (string?)body?["error"]?["code"]);
    }
}
