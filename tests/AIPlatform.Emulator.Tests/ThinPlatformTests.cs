using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using AIPlatform.FakeGateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The platform as a thin proxy in front of a gateway that has keys of its own (the fake gateway, in-process):
/// the native-key seam (<see cref="INativeKeyProvider"/>), the <c>passthrough</c> data plane, and
/// <c>native.keys: caller</c> (zero-rewrite).
/// </summary>
public sealed class ThinPlatformTests : IAsyncLifetime
{
    private const string Shared = "gw-shared-platform-secret";
    private const string AdminKey = "gw-admin-secret";

    private WebApplication? _gateway;
    private readonly FakeGatewayState _gw = new() { AdminKey = AdminKey, SharedKey = Shared };
    private readonly List<IDisposable> _platforms = [];
    private readonly Recorder _recorder = new();

    private static string Seed(string dataPlane = "full", string? native = null, string strip = "[]") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "upstreams": [
            { "id": "fake", "kind": "fake" },
            { "id": "gw", "kind": "openai-compatible", "baseUrl": "http://gw.test/v1", "anthropicBaseUrl": "http://gw.test",
              "apiKeyVariable": "GW_SHARED", "dataPlane": "{{dataPlane}}", "upstreamOnlyHeaders": {{strip}}, "native": {{native ?? "null"}} }
          ],
          "models": [
            { "id": "chat-a", "family": "fake", "protocols": ["openai.chat"], "geography": ["SE"], "upstream": "fake", "deployment": "fake-small" },
            { "id": "gw-chat", "family": "gw", "protocols": ["openai.chat", "anthropic.messages"], "geography": ["DE"], "upstream": "gw", "deployment": "gw-chat" },
            { "id": "mapped", "family": "gw", "protocols": ["openai.chat"], "geography": ["DE"], "upstream": "gw", "deployment": "vendor/gpt-5-mini" }
          ],
          "tierDefaults": { "chat": "mapped" }
        }
        """;

    private const string FakeGatewayNative = """{ "kind": "fake-gateway", "adminKeyVariable": "GW_ADMIN" }""";
    private const string FakeGatewayCaller = """{ "kind": "fake-gateway", "keys": "caller", "adminKeyVariable": "GW_ADMIN" }""";
    private const string RecordingNative = """{ "kind": "recording" }""";

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _gateway = builder.Build();
        FakeGatewayApp.Map(_gateway, _gw);
        await _gateway.StartAsync();
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("GW_SHARED", Shared);
            b.UseSetting("GW_ADMIN", AdminKey);
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _gateway!.GetTestServer().CreateHandler());
                s.AddSingleton<INativeKeyProvider>(_recorder);
            });
            b.ConfigureLogging(l => { l.ClearProviders(); if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole(); });
        });
        _platforms.Add(factory);
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_gateway is not null) await _gateway.DisposeAsync();
    }

    private static readonly object AllRoles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "gw-chat" }, new { name = "chat-a" } },
        dataBoundary = new[] { "EU" },
    };

    private static async Task<(string Token, string Key, string CredentialId)> RegisterAllAsync(HttpClient c, string project = "thin")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await RegisterAsync(c, token, project, "app", AllRoles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key, id);
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> RawChat(HttpClient c, string key, string json,
        string path = "/openai/v1/chat/completions", string header = "authorization") =>
        SendAsync(c, HttpMethod.Post, path, null, null, r =>
        {
            r.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (header == "authorization") r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            else r.Headers.TryAddWithoutValidation(header, key);
            if (path.StartsWith("/anthropic")) r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        });

    // ---- the seam ----

    [Fact]
    public async Task Without_native_keys_no_provider_is_called_and_the_upstream_sees_the_shared_key()
    {
        var (_, c) = Platform(Seed());
        var (token, key, id) = await RegisterAllAsync(c);
        var chat = await ChatAsync(c, key, "gw-chat");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("gw-chat", chat.Body!["model"]!.GetValue<string>());
        Assert.Equal("Bearer " + Shared, _gw.Last!.Headers["authorization"]);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/suspend", admin, new { reason = "test" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/thin/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Empty(_recorder.Calls);
        Assert.Empty(_gw.AdminCalls);
    }

    [Fact]
    public async Task The_seam_fires_on_mint_grant_change_suspend_resume_and_revoke()
    {
        var (factory, c) = Platform(Seed(native: RecordingNative));
        var (token, key, id) = await RegisterAllAsync(c);

        // Mint: one native key for the credential, scoped to the granted models on that upstream, with the limits.
        var (verb, minted) = Assert.Single(_recorder.Calls);
        Assert.Equal("ensure", verb);
        var request = (NativeKeyRequest)minted;
        Assert.Equal(id, request.CredentialId);
        Assert.Equal("gw", request.Upstream.Id);
        Assert.StartsWith("rec_", request.Key);
        Assert.Null(request.KeyId);
        Assert.Equal(["gw-chat", "vendor/gpt-5-mini"], request.UpstreamModels.Order(StringComparer.Ordinal));
        Assert.Equal(["gw-chat", "mapped"], request.PlatformModels.Order(StringComparer.Ordinal));
        Assert.Equal(("thin", "app", "dev", "developer", Mikkel), (request.Project, request.App, request.Stage, request.Holder, request.Developer));
        Assert.Equal(200_000, request.TokensPerMinute);
        Assert.False(request.Blocked);

        // The provider chose the key value itself (the shared one, so the gateway accepts it): the platform keeps it and presents it.
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "gw-chat")).Status);
        Assert.Equal("Bearer " + Shared, _gw.Last!.Headers["authorization"]);
        var store = factory.Services.GetRequiredService<PlatformStore>();
        Assert.Equal(Shared, store.Doc.Credentials.Single(x => x.Id == id).Native!["gw"].Secret);

        // Grant change: fewer models, a lower limit.
        _recorder.Calls.Clear();
        var narrowed = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/thin/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "gw-chat" } }, requestedLimits = new { tokensPerMinute = 500 } });
        Assert.Equal(HttpStatusCode.OK, narrowed.Status);
        (verb, var rescoped) = Assert.Single(_recorder.Calls);
        Assert.Equal("ensure", verb);
        Assert.Equal(["gw-chat"], ((NativeKeyRequest)rescoped).UpstreamModels);
        Assert.Equal(500, ((NativeKeyRequest)rescoped).TokensPerMinute);
        Assert.Equal("native-" + id, ((NativeKeyRequest)rescoped).KeyId);
        // The provider answered with the same value again. It is still the stored one, and still what goes upstream.
        Assert.Equal(Shared, store.Doc.Credentials.Single(x => x.Id == id).Native!["gw"].Secret);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "gw-chat")).Status);
        Assert.Equal("Bearer " + Shared, _gw.Last!.Headers["authorization"]);

        // Suspend, resume, revoke.
        _recorder.Calls.Clear();
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/suspend", admin, new { reason = "test" });
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/resume", admin, new { });
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/thin/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Equal(["suspend", "resume", "revoke"], _recorder.Calls.Select(x => x.Verb));
        Assert.All(_recorder.Calls, x => Assert.Equal("native-" + id, ((NativeKeyRef)x.Argument).KeyId));
        Assert.True(store.Doc.Credentials.Single(x => x.Id == id).Native!["gw"].Removed);
    }

    private const string Stage = "/api/v1/projects/thin/apps/app/stages/dev";

    [Fact]
    public async Task A_resume_never_unblocks_the_upstream_credentials_of_a_pending_registration()
    {
        var (factory, c) = Platform(Seed(native: RecordingNative));
        var (_, _, id) = await RegisterAllAsync(c);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, Stage + "/suspend", admin, new { reason = "audit" })).Status);
        // Suspended and, meanwhile, waiting for approval (a changed grant an approver has not decided on yet).
        var store = factory.Services.GetRequiredService<PlatformStore>();
        lock (store.Gate) store.Registration("thin", "app", "dev")!.Status = "pending";

        _recorder.Calls.Clear();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, Stage + "/resume", admin, new { reason = "done" })).Status);
        // The suspension is lifted; the approval is not given by it: the upstream key stays blocked.
        Assert.DoesNotContain(_recorder.Calls, x => x.Verb == "resume");
        lock (store.Gate) Assert.True(store.Doc.Credentials.Single(x => x.Id == id).Native!["gw"].Blocked);
    }

    /// <summary>A project, an app and a dev registration with <see cref="AllRoles"/> (or <paramref name="roles"/>), no key yet.</summary>
    private static async Task<string> RegisterOnlyAsync(HttpClient c, object? roles = null)
    {
        var token = await TokenAsync(c, Mikkel);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects", token, new { id = "thin", displayName = "thin", tier = "experiment" })).Status);
        await SendAsync(c, HttpMethod.Put, "/api/v1/projects/thin/apps/app", token, new { displayName = "app" });
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Put, Stage, token, roles ?? AllRoles)).Status);
        return token;
    }

    private static async Task<JsonArray> ListedAsync(HttpClient c, string token) =>
        (JsonArray)(await SendAsync(c, HttpMethod.Get, Stage + "/credentials", token)).Body!["credentials"]!;

    [Theory]
    [InlineData("http")]      // the gateway is away
    [InlineData("null")]      // an adapter that trips over an admin answer it did not expect
    [InlineData("format")]
    public async Task A_key_whose_upstream_credential_cannot_be_made_is_not_minted_502_never_a_500(string failure)
    {
        var (factory, c) = Platform(Seed(native: RecordingNative));
        var token = await RegisterOnlyAsync(c);
        _recorder.Fail = failure;

        // spec §8.8.1 [D9.8-16]: the grant resolves to the gateway, which cannot make the key: 502, no key shown.
        var refused = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "x" });
        Assert.Equal((HttpStatusCode.BadGateway, "upstream_unavailable"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.Null(refused.Body["key"]);
        Assert.DoesNotContain("the gateway is away", refused.Body.ToJsonString());
        Assert.Empty(await ListedAsync(c, token));
        lock (factory.Services.GetRequiredService<PlatformStore>().Gate)
            Assert.All(factory.Services.GetRequiredService<PlatformStore>().Doc.Credentials, x => Assert.NotNull(x.RevokedAt));

        // Suspend and revoke are the platform's own: a failing provider never fails them.
        _recorder.Fail = null;
        var minted = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "y" });
        Assert.Equal(HttpStatusCode.Created, minted.Status);
        _recorder.Fail = failure;
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, Stage + "/suspend", admin, new { reason = "test" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"{Stage}/credentials/{minted.Body!["id"]!.GetValue<string>()}", token)).Status);
    }

    [Theory]
    [InlineData("http", HttpStatusCode.BadGateway, "upstream_unavailable")]
    [InlineData("capacity", HttpStatusCode.ServiceUnavailable, "upstream_capacity_exhausted")]
    public async Task A_resume_whose_upstream_credentials_cannot_come_back_fails_and_the_registration_stays_suspended(string failure, HttpStatusCode status, string code)
    {
        var (factory, c) = Platform(Seed(native: RecordingNative));
        var (_, key, _) = await RegisterAllAsync(c);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        _recorder.Fail = failure;
        // Not suspended: nothing to bring back, so a provider that fails does not fail the resume.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, Stage + "/resume", admin, new { reason = "no-op" })).Status);
        _recorder.Fail = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, Stage + "/suspend", admin, new { reason = "audit TK-4411" })).Status);

        _recorder.Fail = failure;
        var resume = await SendAsync(c, HttpMethod.Post, Stage + "/resume", admin, new { reason = "done" });
        Assert.Equal((status, code), (resume.Status, (string?)resume.Body!["code"]));
        if (status == HttpStatusCode.ServiceUnavailable) Assert.True(resume.Response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        // spec §8.10: still suspended, with its reason, on L2 and L3.
        var stage = await SendAsync(c, HttpMethod.Get, Stage, admin);
        Assert.True(stage.Body!["suspended"]!.GetValue<bool>());
        var store = factory.Services.GetRequiredService<PlatformStore>();
        lock (store.Gate) Assert.Equal("audit TK-4411", store.Registration("thin", "app", "dev")!.SuspendReason);
        var refused = await ChatAsync(c, key, "gw-chat");
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), (refused.Status, (string?)refused.Body!["error"]!["code"]));

        _recorder.Fail = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, Stage + "/resume", admin, new { reason = "done" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "gw-chat")).Status);
    }

    [Fact]
    public async Task An_upstream_the_grant_does_not_resolve_to_never_fails_a_mint()
    {
        var (_, c) = Platform(Seed(native: RecordingNative));
        var token = await RegisterOnlyAsync(c, new { roles = new object[] { new { name = "chat-a" } }, dataBoundary = new[] { "EU" } });
        _recorder.Fail = "http";
        var minted = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "x" });
        Assert.Equal(HttpStatusCode.Created, minted.Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, minted.Body!["key"]!.GetValue<string>(), "chat-a")).Status);
    }

    [Fact]
    public async Task An_upstream_out_of_credentials_is_503_upstream_capacity_exhausted_with_retry_after_and_the_key_never_works()
    {
        var (_, c) = Platform(Seed(native: RecordingNative));
        var token = await RegisterOnlyAsync(c);
        _recorder.Fail = "capacity";
        var refused = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "x" });
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "upstream_capacity_exhausted"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.True(refused.Response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Null(refused.Body["key"]);
        Assert.Empty(await ListedAsync(c, token));

        // Not counted against the caller: with room again the mint succeeds and the key works.
        _recorder.Fail = null;
        var minted = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "y" });
        Assert.Equal(HttpStatusCode.Created, minted.Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, minted.Body!["key"]!.GetValue<string>(), "gw-chat")).Status);
    }

    [Theory]
    [InlineData("perRegistration", "Registration thin/app/dev")]
    [InlineData("perDeveloper", "You already hold")]
    public async Task Live_keys_are_capped_per_registration_and_per_developer_with_429_too_many_credentials(string cap, string says)
    {
        var limits = $$"""{ "perRegistration": {{(cap == "perRegistration" ? 2 : 0)}}, "perDeveloper": {{(cap == "perDeveloper" ? 2 : 0)}} }""";
        var (_, c) = Platform(Seed(native: RecordingNative).Replace("\"tierDefaults\"", $"\"credentialLimits\": {limits}, \"tierDefaults\""));
        var token = await RegisterOnlyAsync(c);
        var first = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "1" });
        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "2" })).Status);
        var over = await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "3" });
        Assert.Equal(((HttpStatusCode)429, "too_many_credentials"), (over.Status, (string?)over.Body!["code"]));
        Assert.Contains(says, (string?)over.Body["detail"]);
        Assert.Null(over.Body["key"]);
        Assert.Equal(2, (await ListedAsync(c, token)).Count);

        // A revoked key frees its place.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"{Stage}/credentials/{first.Body!["id"]!.GetValue<string>()}", token)).Status);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(c, HttpMethod.Post, Stage + "/credentials", token, new { label = "4" })).Status);
    }

    [Fact]
    public async Task The_default_caps_apply_only_where_an_upstream_keeps_a_key_per_credential()
    {
        var (_, plain) = Platform(Seed());
        var token = await RegisterOnlyAsync(plain);
        for (var i = 0; i < CredentialLimitsConfig.DefaultPerDeveloper + 1; i++)
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(plain, HttpMethod.Post, Stage + "/credentials", token, new { label = $"k{i}" })).Status);

        var (_, keyed) = Platform(Seed(native: RecordingNative));
        token = await RegisterOnlyAsync(keyed);
        for (var i = 0; i < CredentialLimitsConfig.DefaultPerDeveloper; i++)
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(keyed, HttpMethod.Post, Stage + "/credentials", token, new { label = $"k{i}" })).Status);
        Assert.Equal((HttpStatusCode)429, (await SendAsync(keyed, HttpMethod.Post, Stage + "/credentials", token, new { label = "over" })).Status);
    }

    [Fact]
    public async Task A_provider_names_the_header_its_gateway_reads_and_its_control_headers_stay_out()
    {
        _recorder.Capabilities = _recorder.Capabilities with { KeyHeader = "api-key", UpstreamOnlyHeaderPrefixes = ["x-fakegw-"] };
        foreach (var plane in new[] { "full", "passthrough" })
        {
            var (_, c) = Platform(Seed(plane, RecordingNative));
            var (_, key, _) = await RegisterAllAsync(c, "hdr-" + plane);
            var r = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key,
                new { model = "gw-chat", messages = new[] { new { role = "user", content = "Hej" } } },
                m => { m.Headers.TryAddWithoutValidation("x-fakegw-route-to", "somewhere-else"); m.Headers.TryAddWithoutValidation("x-app-trace", "t-1"); });
            Assert.Equal(HttpStatusCode.OK, r.Status);
            var seen = _gw.Last!.Headers;
            Assert.Equal(Shared, seen["api-key"]);
            Assert.False(seen.ContainsKey("authorization"));
            // A caller cannot steer the gateway with the gateway's own headers; its other headers go on.
            Assert.False(seen.ContainsKey("x-fakegw-route-to"));
            Assert.Equal("t-1", seen["x-app-trace"]);
        }
    }

    [Fact]
    public void Unknown_native_kinds_and_impossible_modes_stop_the_platform_at_start()
    {
        Assert.Contains("no-such-gateway", Assert.ThrowsAny<Exception>(() => Platform(Seed(native: """{ "kind": "no-such-gateway" }"""))).ToString());
        // `recording` cannot take a key value the platform chose, so the caller's key cannot be the native key.
        Assert.Contains("'caller'", Assert.ThrowsAny<Exception>(() => Platform(Seed(native: """{ "kind": "recording", "keys": "caller" }"""))).ToString());
        var fakePassthrough = Seed().Replace("""{ "id": "fake", "kind": "fake" }""", """{ "id": "fake", "kind": "fake", "dataPlane": "passthrough" }""");
        Assert.Contains("passthrough", Assert.ThrowsAny<Exception>(() => Platform(fakePassthrough)).ToString());
    }

    // ---- passthrough ----

    [Fact]
    public async Task Passthrough_forwards_the_body_byte_for_byte_and_swaps_only_the_key()
    {
        var (_, c) = Platform(Seed("passthrough", strip: """["x-fakegw-"]"""));
        var (_, key, _) = await RegisterAllAsync(c);
        // Spacing, member order, an unknown member and non-ASCII text: a parser that writes the body again changes all four.
        const string body = "{ \"messages\" :[{\"role\":\"user\",\"content\":\"Hej  æøå \\u00e9\"}],\n  \"x_unknown\": {\"model\":\"nested\"},\n\t\"model\":   \"gw-chat\" }";
        var r = await RawChat(c, key, body);
        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal(body, Encoding.UTF8.GetString(_gw.Last!.Body));
        Assert.Equal("/v1/chat/completions", _gw.Last.Path);
        Assert.Equal("Bearer " + Shared, _gw.Last.Headers["authorization"]);
        Assert.DoesNotContain(_gw.Last.Headers.Values, v => v.Contains("aip_"));
        // §9.6 needs no body: the headers are there, and the gateway's own are not.
        Assert.Equal("DE", r.Response.Headers.GetValues("ai-platform-geography").Single());
        Assert.Equal("thin/app/dev", string.Join("/", new[] { "project", "app", "stage" }.Select(k => r.Response.Headers.GetValues("ai-platform-" + k).Single())));
        Assert.DoesNotContain(r.Response.Headers, h => h.Key.StartsWith("x-fakegw-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("gw-chat", r.Body!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Passthrough_rewrites_only_the_model_bytes_when_the_route_maps_it_and_the_answer_keeps_the_upstream_name()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (_, key, _) = await RegisterAllAsync(c);
        const string body = "{\"model\" :  \"chat\",  \"messages\":[ {\"role\":\"user\",\"content\":\"chat\"} ]}";
        var r = await RawChat(c, key, body);
        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal("{\"model\" :  \"vendor/gpt-5-mini\",  \"messages\":[ {\"role\":\"user\",\"content\":\"chat\"} ]}", Encoding.UTF8.GetString(_gw.Last!.Body));
        // The gap against full (spec §9.4 SHOULD): the answer names the upstream model, not what the caller sent.
        Assert.Equal("vendor/gpt-5-mini", r.Body!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Passthrough_relays_a_stream_unmodified_and_adds_nothing_to_the_request()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (_, key, _) = await RegisterAllAsync(c);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/chat/completions")
        {
            Content = new StringContent("""{"model":"gw-chat","stream":true,"messages":[{"role":"user","content":"Hej"}]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await c.SendAsync(request, Ct);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        var text = await response.Content.ReadAsStringAsync(Ct);
        // The gateway writes two spaces after the id; a relay that parsed and re-wrote the events would lose them.
        Assert.StartsWith("data: {\"id\":\"chatcmpl-fgw\",  \"object\"", text);
        Assert.EndsWith("data: [DONE]\n\n", text);
        Assert.DoesNotContain("stream_options", Encoding.UTF8.GetString(_gw.Last!.Body));
        Assert.Equal("DE", response.Headers.GetValues("ai-platform-geography").Single());

        // Messages: x-api-key in, the upstream's key out in both headers its API reads.
        var messages = await RawChat(c, key, """{"model":"gw-chat","max_tokens":20,"messages":[{"role":"user","content":"Hej"}]}""", "/anthropic/v1/messages", "x-api-key");
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.Equal("/v1/messages", _gw.Last.Path);
        Assert.Equal(Shared, _gw.Last.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", _gw.Last.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Passthrough_still_refuses_what_it_can_judge_without_the_body()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (_, key, _) = await RegisterAllAsync(c);
        const string ok = """{"model":"gw-chat","messages":[]}""";

        var unknown = await RawChat(c, "aip_not-a-key", ok);
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_credential"), (unknown.Status, unknown.Body!["error"]!["code"]!.GetValue<string>()));
        var notGranted = await RawChat(c, key, """{"model":"vendor/gpt-5-mini","messages":[]}""");
        Assert.Equal((HttpStatusCode.Forbidden, "model_not_allowed"), (notGranted.Status, notGranted.Body!["error"]!["code"]!.GetValue<string>()));
        // Two models: the platform would judge one and the upstream could serve the other.
        var twice = await RawChat(c, key, """{"model":"vendor/other","messages":[],"model":"gw-chat"}""");
        Assert.Equal(HttpStatusCode.BadRequest, twice.Status);
        var notJson = await RawChat(c, key, "model=gw-chat");
        Assert.Equal(HttpStatusCode.BadRequest, notJson.Status);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/suspend", admin, new { reason = "test" });
        var suspended = await RawChat(c, key, ok);
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), (suspended.Status, suspended.Body!["error"]!["code"]!.GetValue<string>()));
        Assert.Empty(_gw.Seen);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_duplicate_model_is_invalid_request_on_both_planes_and_reaches_no_upstream(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        // Spec §9.4 [D9.4-6]: on the full plane the parser used to throw here (an unshaped 500).
        var twice = await RawChat(c, key, """{"model":"gw-chat","messages":[],"model":"vendor/other"}""");
        Assert.Equal(HttpStatusCode.BadRequest, twice.Status);
        Assert.Equal("invalid_request", twice.Body!["error"]!["code"]!.GetValue<string>());
        var notAnObject = await RawChat(c, key, "[]");
        Assert.Equal("invalid_request", notAnObject.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_gw.Seen);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_refused_member_carries_field_not_allowed_and_one_named_twice_invalid_request(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        var refused = await RawChat(c, key, """{"model":"gw-chat","messages":[],"service_tier":"priority"}""");
        Assert.Equal((HttpStatusCode.BadRequest, "field_not_allowed", "service_tier"),
            (refused.Status, refused.Body!["error"]!["code"]!.GetValue<string>(), refused.Body!["error"]!["param"]!.GetValue<string>()));
        var twice = await RawChat(c, key, """{"model":"gw-chat","messages":[],"store":false,"store":true}""");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), (twice.Status, twice.Body!["error"]!["code"]!.GetValue<string>()));
        var messages = await RawChat(c, key, """{"model":"gw-chat","max_tokens":16,"messages":[],"speed":"fast"}""", "/anthropic/v1/messages");
        Assert.Equal(HttpStatusCode.BadRequest, messages.Status);
        Assert.StartsWith("field_not_allowed: speed:", messages.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Empty(_gw.Seen);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_callers_end_user_id_never_reaches_the_upstream(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        // Spec §9.10 rule 3: platform-owned whether or not the platform sets one; removed on both planes.
        var chat = await RawChat(c, key, """{"model":"gw-chat","messages":[],"user":"mikkel.lund@tangkraft.test","temperature":0.2}""");
        var messages = await RawChat(c, key, """{"model":"gw-chat","max_tokens":16,"messages":[],"metadata":{"user_id":"mikkel.lund@tangkraft.test","trace":"t1"}}""", "/anthropic/v1/messages");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        var seen = _gw.Seen.ToArray();
        Assert.Equal(2, seen.Length);
        var sentChat = JsonNode.Parse(seen[0].Body)!.AsObject();
        Assert.False(sentChat.ContainsKey("user"));
        Assert.Equal(0.2, sentChat["temperature"]!.GetValue<double>());
        var sentMessages = JsonNode.Parse(seen[1].Body)!.AsObject();
        Assert.False(sentMessages["metadata"]!.AsObject().ContainsKey("user_id"));
        Assert.Equal("t1", sentMessages["metadata"]!["trace"]!.GetValue<string>());
        Assert.DoesNotContain("tangkraft.test", Encoding.UTF8.GetString(seen[1].Body));
        if (dataPlane == "passthrough")
        {
            // Removed as bytes: everything else exactly as the caller sent it (the gateway's model id is the caller's).
            Assert.Equal("""{"model":"gw-chat","messages":[],"temperature":0.2}""", Encoding.UTF8.GetString(seen[0].Body));
            Assert.Equal("""{"model":"gw-chat","max_tokens":16,"messages":[],"metadata":{"trace":"t1"}}""", Encoding.UTF8.GetString(seen[1].Body));
        }
    }

    [Fact]
    public async Task A_forged_reserved_caller_context_header_is_removed_on_inference()
    {
        var (_, c) = Platform(Seed().Replace("\"dataPlane\": \"full\"", "\"dataPlane\": \"full\", \"callerContext\": true"));
        var (_, key, _) = await RegisterAllAsync(c);
        var r = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, null, m =>
        {
            m.Content = new StringContent("""{"model":"gw-chat","messages":[]}""", Encoding.UTF8, "application/json");
            m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            // Spec §9.5: user and connector are set only by /mcp, and reserved on every surface.
            m.Headers.TryAddWithoutValidation("ai-platform-user", "sara.holt@tangkraft.test");
            m.Headers.TryAddWithoutValidation("ai-platform-connector", "field-service");
            m.Headers.TryAddWithoutValidation("ai-platform-ticket", "TK-4411");
        });
        Assert.Equal(HttpStatusCode.OK, r.Status);
        var sent = _gw.Last!.Headers;
        Assert.False(sent.ContainsKey("ai-platform-user"));
        Assert.False(sent.ContainsKey("ai-platform-connector"));
        Assert.True(sent.ContainsKey("ai-platform-ticket"));
        Assert.True(sent.ContainsKey("ai-platform-project"));
    }

    [Fact]
    public async Task Passthrough_turns_a_refused_upstream_key_into_502_and_passes_other_upstream_errors_through()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (_, key, _) = await RegisterAllAsync(c);
        // 400 from the gateway, in the gateway's own shape (spec §9.8: SHOULD pass through).
        var bad = await RawChat(c, key, """{"model":"gw-chat"}""");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal("400", bad.Body!["error"]!["code"]!.GetValue<string>());

        _gw.SharedKey = "rotated-away";
        var refused = await RawChat(c, key, """{"model":"gw-chat","messages":[]}""");
        Assert.Equal(HttpStatusCode.BadGateway, refused.Status);
        Assert.DoesNotContain("gw-share", refused.Body!.ToJsonString());
    }

    [Fact]
    public async Task Passthrough_attributes_the_request_but_not_its_tokens()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (token, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await RawChat(c, key, """{"model":"gw-chat","messages":[]}""")).Status);
        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=thin&groupBy=platformModel", token);
        var row = Assert.Single(usage.Body!["rows"]!.AsArray());
        Assert.Equal(("gw-chat", 1, 0), (row!["platformModel"]!.GetValue<string>(), row["requests"]!.GetValue<long>(), row["inputTokens"]!.GetValue<long>()));
    }

    // ---- passthrough with a native key per credential ----

    [Fact]
    public async Task Mirrored_native_keys_follow_the_credential_through_its_life()
    {
        var (factory, c) = Platform(Seed("passthrough", FakeGatewayNative));
        var (token, key, id) = await RegisterAllAsync(c);

        // Mint: the gateway holds a key named after the credential, scoped to the grant's models on that upstream.
        var native = Assert.Single(_gw.Keys.Values);
        Assert.Equal(id, native.Id);
        Assert.StartsWith("fgw_", native.Key);
        Assert.Equal(["gw-chat", "vendor/gpt-5-mini"], native.Models.Order(StringComparer.Ordinal));
        Assert.Equal(200_000, native.TokensPerMinute);
        Assert.Equal(Mikkel, native.Metadata!["developer"]!.GetValue<string>());
        // Derived, so nothing is stored.
        var store = factory.Services.GetRequiredService<PlatformStore>();
        Assert.Null(store.Doc.Credentials.Single(x => x.Id == id).Native!["gw"].Secret);

        var chat = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("Bearer " + native.Key, _gw.Last!.Headers["authorization"]);
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("x-fakegw-", StringComparison.OrdinalIgnoreCase));

        // The gateway forgot its keys: the platform puts the key back and the caller notices nothing.
        _gw.Restart();
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "gw-chat")).Status);
        Assert.Single(_gw.Keys);

        // Usage comes from the gateway, by key, into the platform's ledger.
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=thin&groupBy=platformModel", token);
        var row = Assert.Single(usage.Body!["rows"]!.AsArray());
        Assert.Equal(("gw-chat", 1), (row!["platformModel"]!.GetValue<string>(), row["requests"]!.GetValue<long>()));
        Assert.True(row["inputTokens"]!.GetValue<long>() > 0);
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.Equal(1, (await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=thin", token)).Body!["rows"]![0]!["requests"]!.GetValue<long>());

        // Grant change, suspend, resume, revoke.
        await SendAsync(c, HttpMethod.Put, "/api/v1/projects/thin/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "gw-chat" } }, requestedLimits = new { tokensPerMinute = 500 } });
        Assert.Equal((500, "gw-chat"), (_gw.Keys[id].TokensPerMinute, Assert.Single(_gw.Keys[id].Models)));
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/suspend", admin, new { reason = "test" });
        Assert.True(_gw.Keys[id].Blocked);
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/thin/apps/app/stages/dev/resume", admin, new { });
        Assert.False(_gw.Keys[id].Blocked);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/thin/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Empty(_gw.Keys);
    }

    [Fact]
    public async Task A_limit_the_gateway_enforces_reaches_the_caller_in_the_gateways_shape()
    {
        var (_, c) = Platform(Seed("passthrough", FakeGatewayNative));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "limited", "app", new { roles = new object[] { new { name = "gw-chat" } }, requestedLimits = new { tokensPerMinute = 1 } });
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "gw-chat")).Status);
        // The platform has not read any usage yet, so its own window is empty and the gateway's limit answers.
        var limited = await ChatAsync(c, key, "gw-chat");
        Assert.Equal((HttpStatusCode)429, limited.Status);
        // The gateway's key holds this registration's tokensPerMinute: a mirror, so its refusal is the registration's
        // limit reached by the gateway's count (spec Draft 3 §9.7), whatever words the gateway used.
        Assert.Equal("token_limit_exceeded", limited.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("tokensPerMinute", limited.Response.Headers.GetValues("ai-platform-limit").Single());
        Assert.True(limited.Response.Headers.Contains("Retry-After"));
    }

    // ---- zero-rewrite ----

    [Fact]
    public async Task With_caller_keys_the_platform_key_is_the_gateways_key_and_no_header_is_rewritten()
    {
        var (_, c) = Platform(Seed("passthrough", FakeGatewayCaller));
        var (token, key, id) = await RegisterAllAsync(c);
        Assert.Equal(key, _gw.Keys[id].Key);

        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "gw-chat")).Status);
        Assert.Equal("Bearer " + key, _gw.Last!.Headers["authorization"]);
        // Whatever header the caller chose is the one that goes on, alone.
        var messages = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, null, r =>
        {
            r.Content = new StringContent("""{"model":"gw-chat","max_tokens":20,"messages":[{"role":"user","content":"Hej"}]}""", Encoding.UTF8, "application/json");
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Headers.TryAddWithoutValidation("api-key", "something-else");
        });
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.Equal(key, _gw.Last.Headers["x-api-key"]);
        Assert.False(_gw.Last.Headers.ContainsKey("authorization"));
        Assert.False(_gw.Last.Headers.ContainsKey("api-key"));

        // The migration path: the same key works against the gateway directly, under the gateway's own names.
        var direct = _gateway!.GetTestClient();
        var straight = await SendAsync(direct, HttpMethod.Post, "/v1/chat/completions", key, new { model = "gw-chat", messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal(HttpStatusCode.OK, straight.Status);
        var role = await SendAsync(direct, HttpMethod.Post, "/v1/chat/completions", key, new { model = "chat", messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal(HttpStatusCode.Forbidden, role.Status);   // a model role exists only at the platform

        // Grant change without the key value (the platform has only its hash): updated by id.
        await SendAsync(c, HttpMethod.Put, "/api/v1/projects/thin/apps/app/stages/dev", token, new { roles = new object[] { new { name = "gw-chat" } } });
        Assert.Equal((key, "gw-chat"), (_gw.Keys[id].Key, Assert.Single(_gw.Keys[id].Models)));

        // Revoked at the platform, deleted at the gateway.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/thin/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Empty(_gw.Keys);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(c, key, "gw-chat")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(direct, HttpMethod.Post, "/v1/chat/completions", key, new { model = "gw-chat", messages = Array.Empty<object>() })).Status);
    }

    [Fact]
    public async Task A_caller_key_the_gateway_lost_cannot_be_put_back()
    {
        var (_, c) = Platform(Seed("passthrough", FakeGatewayCaller));
        var (_, key, _) = await RegisterAllAsync(c);
        _gw.Restart();
        // The platform stores only the hash (spec §8.8.1), so it cannot register the value again: 502 until a new key is minted.
        Assert.Equal(HttpStatusCode.BadGateway, (await ChatAsync(c, key, "gw-chat")).Status);
        // A grant change must not create a key with a value nobody holds.
        var token = await TokenAsync(c, Mikkel);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Put, "/api/v1/projects/thin/apps/app/stages/dev", token, new { roles = new object[] { new { name = "gw-chat" } } })).Status);
        Assert.Empty(_gw.Keys);
    }

    [Fact]
    public async Task The_key_prefix_is_configuration_and_discovery_states_it()
    {
        var (_, c) = Platform(Seed().Replace("\"demoApproval\": true,", "\"demoApproval\": true, \"keyPrefix\": \"sk-aip_\","));
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.StartsWith("sk-aip_", key);
        Assert.Equal("sk-aip_", (await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform")).Body!["credentials"]!["keyPrefix"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat-a")).Status);
    }

    // ---- the model peek ----

    [Theory]
    [InlineData("""{"model":"a"}""", "a", 1)]
    [InlineData("""{ "x": {"model":"nested"}, "model" : "b\u002dc" }""", "b-c", 1)]
    [InlineData("""{"messages":[{"model":"in-array"}]}""", null, 0)]
    [InlineData("""{"model":7}""", null, 1)]
    [InlineData("""{"model":"a","model":"b"}""", "b", 2)]
    public void The_peek_reads_only_the_top_level_model(string json, string? model, int count)
    {
        var peek = ModelPeek.Read(Encoding.UTF8.GetBytes(json));
        Assert.True(peek.IsObject);
        Assert.Equal((model, count), (peek.Model, peek.Count));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"model":"a" """)]
    [InlineData("""{"model":"a"} trailing""")]
    [InlineData("")]
    public void The_peek_refuses_what_is_not_one_json_object(string json) =>
        Assert.False(ModelPeek.Read(Encoding.UTF8.GetBytes(json)).IsObject);

    /// <summary>A provider that writes down what it is asked and chooses the key value itself.</summary>
    private sealed class Recorder : INativeKeyProvider
    {
        public ConcurrentQueue<(string Verb, object Argument)> Calls { get; } = new();
        public string? Fail { get; set; }
        public string Kind => "recording";
        public NativeCapabilities Capabilities { get; set; } = new(PerCredentialKeys: true, ModelScope: true, Limits: true, Suspend: true, DerivedKeyPrefix: "rec_");

        private Task Note(string verb, object argument)
        {
            switch (Fail)
            {
                case "http": throw new HttpRequestException("the gateway is away");
                case "null": throw new NullReferenceException();
                case "format": throw new FormatException("not a number");
                case "capacity": throw new NativeKeyUnavailableException("The model service holds as many keys as it may.", capacityExhausted: true);
            }
            Calls.Enqueue((verb, argument));
            return Task.CompletedTask;
        }

        public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
        {
            await Note("ensure", request);
            return new NativeKey("native-" + request.CredentialId, Shared);
        }

        public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Note("suspend", key);
        public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Note("resume", key);
        public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) => Note("revoke", key);
        public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NativeUsage>?>(null);
    }

    // ---- compliance-affecting members on a fake-gateway upstream and a kind-fake upstream ----

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_baseline_holds_on_a_fake_gateway_and_operator_rules_reach_a_fake_upstream(string dataPlane)
    {
        var seed = Seed(dataPlane, FakeGatewayNative)
            .Replace("{ \"id\": \"fake\", \"kind\": \"fake\" }", "{ \"id\": \"fake\", \"kind\": \"fake\", \"requestFields\": { \"temperature\": { \"action\": \"refuse\", \"reason\": \"Tangkraft fixes sampling\" } } }");
        var (_, c) = Platform(seed);
        var (_, key, _) = await RegisterAllAsync(c);
        Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(string path, JsonObject body) =>
            SendAsync(c, HttpMethod.Post, path, null, body, r =>
            {
                if (path.StartsWith("/anthropic")) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
                else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            });
        JsonArray Hej() => new(new JsonObject { ["role"] = "user", ["content"] = "Hej" });

        var before = _gw.Seen.Count;
        foreach (var (path, body, field) in new (string, JsonObject, string)[]
        {
            ("/openai/v1/chat/completions", new JsonObject { ["model"] = "gw-chat", ["store"] = true, ["messages"] = Hej() }, "store"),
            ("/openai/v1/chat/completions", new JsonObject { ["model"] = "gw-chat", ["service_tier"] = "priority", ["messages"] = Hej() }, "service_tier"),
            ("/anthropic/v1/messages", new JsonObject { ["model"] = "gw-chat", ["max_tokens"] = 16, ["speed"] = "fast", ["messages"] = Hej() }, "speed"),
            ("/openai/v1/chat/completions", new JsonObject { ["model"] = "chat-a", ["temperature"] = 0.1, ["messages"] = Hej() }, "temperature"),
        })
        {
            var answer = await Post(path, body);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Contains(field + ":", answer.Body!.ToJsonString());
        }
        Assert.Equal(before, _gw.Seen.Count);
        Assert.Equal(HttpStatusCode.OK, (await Post("/openai/v1/chat/completions", new JsonObject { ["model"] = "gw-chat", ["store"] = false, ["messages"] = Hej() })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post("/openai/v1/chat/completions", new JsonObject { ["model"] = "chat-a", ["messages"] = Hej() })).Status);
    }
}
