using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The platform side of the tool catalog seam (toolgate contract T§7, T§10.1) against a programmable fake
/// implementation: what discovery says, what is forwarded, what the implementation is told about the
/// caller, and what the caller gets when the implementation is gone. Off must be byte-for-byte unchanged (C16).
/// </summary>
[Collection(nameof(PlatformCollection))]
public sealed class ToolCatalogTests
{
    private const string ToolgateUrl = "http://toolgate.test";
    private const string ToolgateKey = "tg-key-0123456789abcdef0123456789abcdef";

    private sealed class FakeToolgate : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Request, string Body)> Seen = [];
        public bool Down { get; set; }
        public bool CapabilitiesDown { get; set; }
        public Func<HttpRequestMessage, string, HttpResponseMessage>? Answer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Seen) Seen.Add((request, body));
            if (Down) throw new HttpRequestException("connection refused");
            if (request.RequestUri!.AbsolutePath == "/v1/capabilities")
            {
                if (CapabilitiesDown) throw new HttpRequestException("connection refused");
                return Json(HttpStatusCode.OK, """
                    {"implementation":"toolgate/0.1","serverName":"tangkraft-tools","kinds":["mcp"],
                     "features":["groups","grants","toolApprovals","accessRequests","activity"],
                     "claims":["roles","groups","department"],"sourceTypes":["mcp"]}
                    """);
            }
            return Answer?.Invoke(request, body) ?? Json(HttpStatusCode.OK, """{"items":[]}""");
        }

        public (HttpRequestMessage Request, string Body) Last(string path)
        {
            lock (Seen) return Seen.Last(s => s.Request.RequestUri!.AbsolutePath == path);
        }

        public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static JsonObject CallerOf(HttpRequestMessage request)
    {
        var raw = request.Headers.GetValues("Toolgate-Caller").Single().Replace('-', '+').Replace('_', '/');
        raw = raw.PadRight(raw.Length + (4 - raw.Length % 4) % 4, '=');
        return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(raw)))!.AsObject();
    }

    private static (WebApplicationFactory<Program> Factory, HttpClient Client, FakeToolgate Toolgate) Platform(
        bool on = true, bool mcpOAuth = false, FakeToolgate? toolgate = null)
    {
        toolgate ??= new FakeToolgate();
        var seed = JsonNode.Parse(Seed())!.AsObject();
        var users = seed["users"]!.AsArray();
        users[0]!["roles"] = new JsonArray("Tangkraft.Service");
        users[0]!["groups"] = new JsonArray("g-service");
        if (on) seed["toolCatalog"] = new JsonObject { ["url"] = ToolgateUrl, ["mcpOAuth"] = mcpOAuth };
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed.ToJsonString());
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            // The key arrives through the environment, never in the config document (T§10.2).
            if (on) b.UseSetting("AIPLATFORM_TOOLGATE_KEY", ToolgateKey);
            b.ConfigureLogging(l => l.ClearProviders());
            b.ConfigureTestServices(s => s.AddHttpClient("toolgate").ConfigurePrimaryHttpMessageHandler(() => toolgate));
        });
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }), toolgate);
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> McpAsync(HttpClient client, string? key, string? bearer, string json) =>
        SendAsync(client, HttpMethod.Post, "/mcp", bearer, null, r =>
        {
            r.Content = new StringContent(json, Encoding.UTF8, "application/json");
            r.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (key is not null) r.Headers.TryAddWithoutValidation("api-key", key);
        });

    [Fact]
    public async Task Off_is_unchanged_discovery_mcp_and_the_new_paths_answer_as_before()
    {
        var (factory, client, toolgate) = Platform(on: false);
        using var _ = factory;
        var discovery = await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.Null(discovery.Body!["inference"]!["mcp"]);
        Assert.False(discovery.Body!.AsObject().ContainsKey("toolCatalog"));
        Assert.Equal(HttpStatusCode.NotFound, (await McpAsync(client, null, null, "{}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, "/.well-known/oauth-protected-resource/mcp")).Status);

        var token = await TokenAsync(client, Mikkel);
        foreach (var path in new[] { "/api/v1/groups", "/api/v1/catalog/x", "/api/v1/tool-activity", "/api/v1/access-requests", "/api/v1/tool-approvals" })
        {
            var r = await SendAsync(client, HttpMethod.Get, path, token);
            Assert.Equal(HttpStatusCode.NotFound, r.Status);
            Assert.Equal("not_found", r.Body!["code"]!.GetValue<string>());
            Assert.Equal($"No control-plane endpoint at {path}.", r.Body!["detail"]!.GetValue<string>());
        }
        // Without a catalog the built-in token carries no roles or groups.
        var payload = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(Pad(token.Split('.')[1]))))!;
        Assert.Null(payload["roles"]);
        Assert.Null(payload["groups"]);
        Assert.Empty(toolgate.Seen);
    }

    [Fact]
    public async Task Discovery_advertises_mcp_and_the_catalog_with_the_claims_the_provider_emits()
    {
        var (factory, client, toolgate) = Platform(mcpOAuth: true);
        using var _ = factory;
        var d = (await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var mcp = d["inference"]!["mcp"]!;
        Assert.Equal(PlatformUrl + "/mcp", mcp["url"]!.GetValue<string>());
        Assert.Equal("streamable-http", mcp["transport"]!.GetValue<string>());
        Assert.Equal("tangkraft-tools", mcp["serverName"]!.GetValue<string>());
        Assert.Equal(["key", "bearer"], mcp["credentials"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(PlatformUrl + "/.well-known/oauth-protected-resource/mcp", mcp["resourceMetadata"]!.GetValue<string>());
        var catalog = d["toolCatalog"]!;
        Assert.Equal(PlatformUrl + "/api/v1/catalog", catalog["url"]!.GetValue<string>());
        // Built-in sign-in with a person who has groups: roles and groups; department is not emitted, so not offered.
        Assert.Equal(["roles", "groups"], catalog["claims"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Contains("mcpOAuth", catalog["features"]!.AsArray().Select(x => x!.GetValue<string>()));
        // Capabilities are fetched with the key and no caller.
        var caps = toolgate.Last("/v1/capabilities").Request;
        Assert.Equal(ToolgateKey, caps.Headers.GetValues("Toolgate-Platform-Key").Single());
        Assert.False(caps.Headers.Contains("Toolgate-Caller"));

        var prm = (await SendAsync(client, HttpMethod.Get, "/.well-known/oauth-protected-resource/mcp")).Body!;
        Assert.Equal(PlatformUrl + "/mcp", prm["resource"]!.GetValue<string>());
        Assert.Equal("ai.develop", prm["scopes_supported"]![0]!.GetValue<string>());
        // The existing home server is untouched.
        Assert.Equal("home", d["extensions"]!["agentics"]!["mcp"]!["serverName"]!.GetValue<string>());
    }

    [Fact]
    public async Task Discovery_leaves_both_members_out_while_the_implementation_cannot_be_read()
    {
        var (factory, client, _) = Platform(toolgate: new FakeToolgate { CapabilitiesDown = true });
        using var _f = factory;
        var d = (await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        Assert.Null(d["inference"]!["mcp"]);
        Assert.False(d.AsObject().ContainsKey("toolCatalog"));
    }

    [Fact]
    public async Task L2_is_forwarded_with_the_key_a_person_caller_and_only_the_listed_headers()
    {
        var (factory, client, toolgate) = Platform();
        using var _ = factory;
        toolgate.Answer = (_, _) =>
        {
            var r = FakeToolgate.Json(HttpStatusCode.Created, """{"id":"service"}""");
            r.Headers.ETag = new EntityTagHeaderValue("\"r-1\"");
            r.Headers.Location = new Uri(PlatformUrl + "/api/v1/groups/service");
            r.Headers.TryAddWithoutValidation("X-Internal", "secret");
            return r;
        };
        var token = await TokenAsync(client, Mikkel);
        var (_, key, _) = await RegisterAsync(client, token, "service-desk", "dispatcher");
        var put = await SendAsync(client, HttpMethod.Put, "/api/v1/groups/service?dryRun=1", token, new { displayName = "Service" }, r =>
        {
            r.Headers.TryAddWithoutValidation("If-None-Match", "*");
            r.Headers.TryAddWithoutValidation("Toolgate-Caller", "forged");
            r.Headers.TryAddWithoutValidation("Toolgate-Platform-Key", "forged");
            r.Headers.TryAddWithoutValidation("Cookie", "a=b");
        });
        Assert.Equal(HttpStatusCode.Created, put.Status);
        Assert.Equal("\"r-1\"", put.Response.Headers.ETag!.ToString());
        Assert.Equal(PlatformUrl + "/api/v1/groups/service", put.Response.Headers.Location!.ToString());
        Assert.False(put.Response.Headers.Contains("X-Internal"));

        var (sent, body) = toolgate.Last("/v1/groups/service");
        Assert.Equal("?dryRun=1", sent.RequestUri!.Query);
        Assert.Equal(HttpMethod.Put, sent.Method);
        Assert.Contains("Service", body);
        Assert.Equal(ToolgateKey, sent.Headers.GetValues("Toolgate-Platform-Key").Single());
        Assert.Equal("*", sent.Headers.GetValues("If-None-Match").Single());
        Assert.Null(sent.Headers.Authorization);
        Assert.False(sent.Headers.Contains("Cookie"));
        Assert.True(sent.Headers.Contains("Toolgate-Request-Id"));
        var caller = CallerOf(sent);
        Assert.Equal("bearer", caller["via"]!.GetValue<string>());
        Assert.Null(caller["workload"]);
        Assert.Equal("ai-platform-", caller["contextPrefix"]!.GetValue<string>());
        var person = caller["person"]!;
        Assert.Equal(Mikkel, person["username"]!.GetValue<string>());
        Assert.Equal(["develop"], person["scopes"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("Tangkraft.Service", person["claims"]!["roles"]![0]!.GetValue<string>());
        Assert.Equal("g-service", person["claims"]!["groups"]![0]!.GetValue<string>());
        Assert.Null(person["claimsObservedAt"]);
        Assert.False(person["claimsOverage"]!.GetValue<bool>());
        var devKey = Assert.Single(person["developerKeys"]!.AsArray());
        Assert.Equal("service-desk", devKey!["project"]!.GetValue<string>());
        Assert.Equal("dispatcher", devKey["app"]!.GetValue<string>());
        Assert.Equal("dev", devKey["stage"]!.GetValue<string>());

        // A key is not a credential on L2: refused by the platform, never forwarded.
        var before = toolgate.Seen.Count;
        var refused = await SendAsync(client, HttpMethod.Get, "/api/v1/groups", key);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Equal(before, toolgate.Seen.Count);
    }

    [Fact]
    public async Task L2_answers_502_upstream_unavailable_when_the_implementation_is_gone()
    {
        var (factory, client, toolgate) = Platform();
        using var _ = factory;
        var token = await TokenAsync(client, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/v1/groups", token)).Status);
        toolgate.Down = true;
        var r = await SendAsync(client, HttpMethod.Get, "/api/v1/groups", token);
        Assert.Equal(HttpStatusCode.BadGateway, r.Status);
        Assert.Equal("upstream_unavailable", r.Body!["code"]!.GetValue<string>());
        Assert.Equal(["admin", "develop"], CallerOf(toolgate.Last("/v1/groups").Request)["person"]!["scopes"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task Agent_setup_publishes_the_mcp_server_and_its_key_carries_the_persons_claims()
    {
        var (factory, client, toolgate) = Platform();
        using var _ = factory;
        toolgate.Answer = (_, _) => FakeToolgate.Json(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}""");
        var token = await TokenAsync(client, Mikkel);
        await SendAsync(client, HttpMethod.Post, "/api/v1/projects", token, new { id = "service-desk", displayName = "Service desk" });
        var mcp = (await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!["inference"]!["mcp"]!;

        var profile = (await SendAsync(client, HttpMethod.Get, "/agent-setup/v1/profiles", token)).Body!["profiles"]![0]!;
        var server = Assert.Single(profile["mcp_servers"]!.AsArray())!;
        Assert.Equal(mcp["serverName"]!.GetValue<string>(), server["name"]!.GetValue<string>());
        Assert.Equal(mcp["url"]!.GetValue<string>(), server["url"]!.GetValue<string>());
        // One label for both, so the one value goes to both.
        Assert.Equal(profile["provider"]!["auth"]!["env_var"]!.GetValue<string>(), server["auth"]!["env_var"]!.GetValue<string>());

        // No L2 call has recorded the claims: a client that knows only agent setup makes none.
        var key = (await SendAsync(client, HttpMethod.Post, "/agent-setup/v1/service-desk/credential", token, new { })).Body!["value"]!.GetValue<string>();
        // As such a client sends it: a bearer token.
        Assert.Equal(HttpStatusCode.OK, (await McpAsync(client, null, key, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")).Status);
        var caller = CallerOf(toolgate.Last("/v1/mcp").Request);
        Assert.Equal("agent-setup", caller["workload"]!["app"]!.GetValue<string>());
        Assert.Equal("Tangkraft.Service", caller["person"]!["claims"]!["roles"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Mcp_with_a_developer_key_tells_the_implementation_the_workload_and_the_observed_claims()
    {
        var (factory, client, toolgate) = Platform();
        using var _ = factory;
        toolgate.Answer = (_, body) => FakeToolgate.Json(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}""");
        var token = await TokenAsync(client, Mikkel);
        var (_, key, credentialId) = await RegisterAsync(client, token, "service-desk", "dispatcher");
        // An L2 call records the claims the key will carry.
        await SendAsync(client, HttpMethod.Get, "/api/v1/groups", token);

        var r = await McpAsync(client, key, null, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal("local", r.Response.Headers.GetValues("ai-platform-geography").Single());
        Assert.Equal("service-desk", r.Response.Headers.GetValues("ai-platform-project").Single());
        Assert.Equal("dispatcher", r.Response.Headers.GetValues("ai-platform-app").Single());
        Assert.Equal("dev", r.Response.Headers.GetValues("ai-platform-stage").Single());

        var (sent, body) = toolgate.Last("/v1/mcp");
        Assert.Contains("tools/list", body);
        Assert.False(sent.Headers.Contains("api-key"));
        var caller = CallerOf(sent);
        Assert.Equal("key", caller["via"]!.GetValue<string>());
        var workload = caller["workload"]!;
        Assert.Equal("service-desk", workload["project"]!.GetValue<string>());
        Assert.Equal("dispatcher", workload["app"]!.GetValue<string>());
        Assert.Equal("dev", workload["stage"]!.GetValue<string>());
        Assert.Equal(credentialId, workload["credentialId"]!.GetValue<string>());
        Assert.Equal("developer", workload["holder"]!.GetValue<string>());
        var person = caller["person"]!;
        Assert.Equal(Mikkel, person["username"]!.GetValue<string>());
        Assert.Empty(person["scopes"]!.AsArray());
        Assert.Equal("Tangkraft.Service", person["claims"]!["roles"]![0]!.GetValue<string>());
        Assert.NotNull(person["claimsObservedAt"]);

        // A person token on /mcp: no workload, no registration headers.
        var b = await McpAsync(client, null, token, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Equal(HttpStatusCode.OK, b.Status);
        Assert.Equal("local", b.Response.Headers.GetValues("ai-platform-geography").Single());
        Assert.False(b.Response.Headers.Contains("ai-platform-project"));
        var bearerCaller = CallerOf(toolgate.Last("/v1/mcp").Request);
        Assert.Equal("bearer", bearerCaller["via"]!.GetValue<string>());
        Assert.Null(bearerCaller["workload"]);
        Assert.False(bearerCaller["person"]!.AsObject().ContainsKey("developerKeys"));
    }

    [Fact]
    public async Task Mcp_refuses_before_forwarding_and_challenges_only_without_any_credential()
    {
        var (factory, client, toolgate) = Platform(mcpOAuth: true);
        using var _ = factory;
        var none = await McpAsync(client, null, null, "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, none.Status);
        Assert.Equal($"Bearer resource_metadata=\"{PlatformUrl}/.well-known/oauth-protected-resource/mcp\"",
            none.Response.Headers.WwwAuthenticate.ToString());
        var badKey = await McpAsync(client, "aip_nope", null, "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, badKey.Status);
        Assert.Empty(badKey.Response.Headers.WwwAuthenticate);
        var junk = await McpAsync(client, null, "not-a-token", "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, junk.Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await SendAsync(client, HttpMethod.Get, "/mcp")).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await SendAsync(client, HttpMethod.Delete, "/mcp")).Status);

        var token = await TokenAsync(client, Mikkel);
        var big = await McpAsync(client, null, token, "{\"x\":\"" + new string('a', 1024 * 1024 + 10) + "\"}");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);
        Assert.DoesNotContain(toolgate.Seen, s => s.Request.RequestUri!.AbsolutePath == "/v1/mcp");

        // The platform's own refusals before JSON-RPC: problem+json with invalid_request (spec §9.9.1, §19.3).
        foreach (var refusal in new[] { (await SendAsync(client, HttpMethod.Get, "/mcp")).Response, big.Response })
        {
            Assert.Equal("application/problem+json", refusal.Content.Headers.ContentType?.MediaType);
            Assert.Equal("invalid_request", JsonNode.Parse(await refusal.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Mcp_passes_the_implementations_400_and_415_refusals_through_unchanged()
    {
        var (factory, client, toolgate) = Platform();
        using var _ = factory;
        var token = await TokenAsync(client, Mikkel);
        toolgate.Answer = (request, _) =>
        {
            var version = request.Headers.TryGetValues("MCP-Protocol-Version", out var v) ? v.Single() : null;
            var (status, title) = version == "2024-01-01" ? (400, "Unsupported MCP protocol version") : (415, "Unsupported media type");
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent($$"""{"type":"about:blank","title":"{{title}}","status":{{status}},"code":"invalid_request"}""",
                    Encoding.UTF8, "application/problem+json"),
            };
        };

        var version = await SendAsync(client, HttpMethod.Post, "/mcp", token, null, r =>
        {
            r.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json");
            r.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2024-01-01");
        });
        Assert.Equal(HttpStatusCode.BadRequest, version.Status);
        Assert.Equal("2024-01-01", toolgate.Last("/v1/mcp").Request.Headers.GetValues("MCP-Protocol-Version").Single());

        var media = await SendAsync(client, HttpMethod.Post, "/mcp", token, null, r =>
            r.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, media.Status);

        foreach (var refusal in new[] { version, media })
        {
            Assert.Equal("application/problem+json", refusal.Response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("invalid_request", refusal.Body!["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Mcp_answers_in_json_rpc_when_the_implementation_is_gone()
    {
        var (factory, client, toolgate) = Platform();
        using var _ = factory;
        var token = await TokenAsync(client, Mikkel);
        toolgate.Down = true;

        var call = await McpAsync(client, null, token, """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"get_machine","arguments":{}}}""");
        Assert.Equal(HttpStatusCode.OK, call.Status);
        Assert.Equal(7, call.Body!["id"]!.GetValue<int>());
        Assert.True(call.Body!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("upstream_unavailable", call.Body!["result"]!["_meta"]!["ai-platform/error"]!["code"]!.GetValue<string>());

        var list = await McpAsync(client, null, token, """{"jsonrpc":"2.0","id":"a","method":"tools/list"}""");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal(-32603, list.Body!["error"]!["code"]!.GetValue<int>());
        Assert.Equal("upstream_unavailable", list.Body!["error"]!["data"]!["code"]!.GetValue<string>());

        var parse = await McpAsync(client, null, token, "{nope");
        Assert.Equal(HttpStatusCode.OK, parse.Status);
        Assert.Equal(-32700, parse.Body!["error"]!["code"]!.GetValue<int>());

        var note = await McpAsync(client, null, token, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(HttpStatusCode.Accepted, note.Status);
    }

    [Fact]
    public async Task Cors_covers_mcp_only_when_the_catalog_is_on()
    {
        foreach (var on in new[] { true, false })
        {
            var (factory, client, _) = Platform(on: on);
            using var _f = factory;
            var r = await SendAsync(client, HttpMethod.Options, "/mcp", null, null, m =>
            {
                m.Headers.TryAddWithoutValidation("Origin", PortalOrigin);
                m.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            });
            if (on)
            {
                Assert.Contains("mcp-protocol-version", r.Response.Headers.GetValues("Access-Control-Allow-Headers").Single());
                Assert.Contains("if-match", r.Response.Headers.GetValues("Access-Control-Allow-Headers").Single());
            }
            else Assert.False(r.Response.Headers.Contains("Access-Control-Allow-Headers"));
        }
    }

    [Fact]
    public void Unavailable_answers_batches_per_message()
    {
        var answer = AIPlatform.Emulator.ToolCatalogProxy.Unavailable(Encoding.UTF8.GetBytes(
            """[{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"x"}},{"jsonrpc":"2.0","method":"notifications/x"},{"jsonrpc":"2.0","id":2,"method":"ping"}]"""))!.AsArray();
        Assert.Equal(2, answer.Count);
        Assert.True(answer[0]!["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(-32603, answer[1]!["error"]!["code"]!.GetValue<int>());
    }

    private static string Pad(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
    }
}
