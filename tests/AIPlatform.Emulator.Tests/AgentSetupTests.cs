using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using AIPlatform.Emulator.Native;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The Agent Setup Protocol beside this one (spec §8.22): a client that knows only that protocol gets from the host
/// name to a model answer, and the credential URL refuses where a mint on L2 would, plus where the setup application
/// has no usable grant.
/// </summary>
[Collection(nameof(PlatformCollection))]
public sealed partial class AgentSetupTests(PlatformFixture fixture)
{
    private const string ServiceDocument = "/.well-known/agent-setup";
    private const string Metadata = "/.well-known/oauth-protected-resource";
    private const string Profiles = "/agent-setup/v1/profiles";
    private static readonly string[] Loopback = [.. ClientConfig.DefaultLoopbackRedirectUris];

    private static string CredentialUrl(string project) => $"/agent-setup/v1/{project}/credential";

    private const string ServiceDesk = """[ { "id": "service-desk", "displayName": "Service desk", "owner": "anders.berg@tangkraft.test", "members": ["mikkel.lund@tangkraft.test"] } ]""";

    private sealed record Platform(WebApplicationFactory<Program> Factory, HttpClient Client, string DataDir)
    {
        public PlatformStore Store => Factory.Services.GetRequiredService<PlatformStore>();

        public List<CredentialRecord> LiveKeys()
        {
            var store = Store;
            lock (store.Gate) return store.Doc.Credentials.Where(c => c.IsLive(DateTimeOffset.UtcNow)).ToList();
        }

        public RegistrationRecord? Setup(string project)
        {
            var store = Store;
            lock (store.Gate) return store.Registration(project, "agent-setup", "dev");
        }
    }

    private Platform Start(string? projects = null, Action<JsonObject>? edit = null)
    {
        var seed = JsonNode.Parse(Seed(extraSeedProjects: projects ?? ServiceDesk))!.AsObject();
        edit?.Invoke(seed);
        var dir = NewDataDir();
        var factory = fixture.CreatePlatform(seed.ToJsonString(), dir);
        return new Platform(factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }), dir);
    }

    private static async Task<JsonObject> ProfilesAsync(HttpClient c, string token)
    {
        var (status, body, _) = await SendAsync(c, HttpMethod.Get, Profiles, token);
        Assert.Equal(HttpStatusCode.OK, status);
        return body!.AsObject();
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> CredentialAsync(HttpClient c, string token, string project) =>
        SendAsync(c, HttpMethod.Post, CredentialUrl(project), token, new { });

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> RespondAsync(HttpClient c, string key, string model) =>
        SendAsync(c, HttpMethod.Post, "/openai/v1/responses", key, new { model, input = "Say hello." });

    private static string[] Ids(JsonNode? profiles) => profiles!["profiles"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();

    private static string[] Strings(JsonNode? array) => array!.AsArray().Select(x => x!.GetValue<string>()).ToArray();

    private static string Detail((HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response) answer, HttpStatusCode status, string code)
    {
        Assert.Equal(status, answer.Status);
        Assert.Equal("application/problem+json", answer.Response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(code, answer.Body!["code"]!.GetValue<string>());
        var detail = answer.Body["detail"]!.GetValue<string>();
        Assert.NotEmpty(detail);
        return detail;
    }

    // ---- Test A ----

    /// <summary>Every request of the client, so that the test can say what it did not use.</summary>
    private sealed class Seen : DelegatingHandler
    {
        public ConcurrentQueue<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            return base.SendAsync(request, ct);
        }
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenField();

    /// <summary>The person's part of a code grant at the built-in sign-in: open the page, press their own button. Returns
    /// where the browser is sent.</summary>
    private static async Task<Uri> PickAsync(HttpClient browser, string authorizeUrl, string username)
    {
        using var page = await browser.GetAsync(authorizeUrl, Ct);
        if (page.StatusCode == HttpStatusCode.Redirect) return page.Headers.Location!;
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Ct);
        var form = html.Split("<form").Single(f => f.Contains($"data-username=\"{username}\""));
        var fields = HiddenField().Matches(form).ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));
        using var picked = await browser.PostAsync(authorizeUrl, new FormUrlEncodedContent(fields), Ct);
        Assert.Equal(HttpStatusCode.Redirect, picked.StatusCode);
        return picked.Headers.Location!;
    }

    private static string AuthorizeUrl(string endpoint, string clientId, string redirectUri, string scope, string resource, string challenge) =>
        endpoint + "?" + string.Join("&", new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirectUri, ["scope"] = scope,
            ["resource"] = resource, ["state"] = "s-1", ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        }.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    [Fact]
    public async Task AClientThatKnowsOnlyAsp_GetsAnAnswer()
    {
        var platform = Start();
        var seen = new Seen();
        var http = platform.Factory.CreateDefaultClient(seen);

        async Task<JsonObject> Get(string url, string? bearer = null)
        {
            var (status, body, response) = await SendAsync(http, HttpMethod.Get, url, bearer);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
            return body!.AsObject();
        }

        // The person typed a host. Everything below comes out of the documents.
        var service = await Get(PlatformUrl + "/.well-known/agent-setup");
        Assert.Equal(1, service["v"]!.GetValue<int>());
        Assert.Equal("Tangkraft AI", service["platform"]!["name"]!.GetValue<string>());
        Assert.Contains("codex", Strings(service["tools"]));
        Assert.True(service["publishes_provider"]!.GetValue<bool>());
        var profilesUrl = service["profiles"]!.GetValue<string>();
        var origin = new Uri(profilesUrl).GetLeftPart(UriPartial.Authority);

        var metadata = await Get(service["authorization"]!.GetValue<string>());
        Assert.StartsWith(origin + "/", service["authorization"]!.GetValue<string>());
        Assert.Equal(origin, new Uri(metadata["resource"]!.GetValue<string>()).GetLeftPart(UriPartial.Authority));
        var issuer = metadata["authorization_servers"]![0]!.GetValue<string>();
        var clientId = metadata["client_id"]!.GetValue<string>();
        var scopes = string.Join(' ', Strings(metadata["scopes_supported"]));
        var resource = metadata["resource"]!.GetValue<string>();

        var server = await Get(issuer + "/.well-known/openid-configuration");
        Assert.Equal(issuer, server["issuer"]!.GetValue<string>());
        Assert.Contains("S256", Strings(server["code_challenge_methods_supported"]));
        var redirectUri = Strings(service["loopback_redirect_uris"])[0];
        Assert.True(new Uri(redirectUri).IsLoopback);
        var (verifier, challenge) = Pkce();
        var callback = await PickAsync(http, AuthorizeUrl(server["authorization_endpoint"]!.GetValue<string>(), clientId, redirectUri, scopes, resource, challenge), Mikkel);
        Assert.StartsWith(redirectUri + "?", callback.ToString());
        var answer = HttpUtility.ParseQueryString(callback.Query);
        Assert.Equal("s-1", answer["state"]);
        // RFC 9207. A client that was sent here by another platform's sign-in address can tell only by this.
        Assert.True(server["authorization_response_iss_parameter_supported"]!.GetValue<bool>());
        Assert.Equal(issuer, answer["iss"]);
        var (tokenStatus, tokens) = await PostFormAsync(http, server["token_endpoint"]!.GetValue<string>(), new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = answer["code"]!,
            ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier, ["resource"] = resource,
        });
        Assert.Equal(HttpStatusCode.OK, tokenStatus);
        Assert.NotNull(tokens["refresh_token"]);
        var access = tokens["access_token"]!.GetValue<string>();

        var document = await Get(profilesUrl, access);
        Assert.Equal(origin, document["source"]!["origin"]!.GetValue<string>());
        Assert.Equal(Mikkel, document["subject"]!["handle"]!.GetValue<string>());
        var profile = document["profiles"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == document["default"]!.GetValue<string>())!;
        Assert.Equal("responses", profile["provider"]!["wire_api"]!.GetValue<string>());
        Assert.Null(profile["provider"]!["auth"]!["header"]); // so: a bearer token
        var label = profile["provider"]!["auth"]!["env_var"]!.GetValue<string>();
        foreach (var name in new[] { document["source"]!["id"]!.GetValue<string>(), profile["id"]!.GetValue<string>(), label })
            Assert.Matches("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", name);
        Assert.StartsWith(origin + "/", profile["credential"]!.GetValue<string>());
        // The only thing that makes a client that still has a good key look again, and find a project withdrawn.
        Assert.InRange(DateTimeOffset.Parse(profile["expires_at"]!.GetValue<string>()), DateTimeOffset.UtcNow.AddMinutes(1), DateTimeOffset.UtcNow.AddMinutes(10));

        var (status, credential, response) = await SendAsync(http, HttpMethod.Post, profile["credential"]!.GetValue<string>(), access, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.True(DateTimeOffset.Parse(credential!["expires_at"]!.GetValue<string>()) > DateTimeOffset.UtcNow.AddHours(1));

        var (modelStatus, said, _) = await SendAsync(http, HttpMethod.Post, profile["provider"]!["base_url"]!.GetValue<string>() + "/responses",
            credential["value"]!.GetValue<string>(), new { model = profile["model"]!["default"]!.GetValue<string>(), input = "Say hello." });
        Assert.Equal(HttpStatusCode.OK, modelStatus);
        Assert.Equal("completed", said!["status"]!.GetValue<string>());

        Assert.DoesNotContain(seen.Paths, p => p.StartsWith("/api/v1") || p.StartsWith("/x/") || p == "/.well-known/ai-platform");
        Assert.Equal(9, seen.Paths.Count);
    }

    // ---- advertising it, and turning it off ----

    [Fact]
    public async Task The_documents_agree_with_discovery_and_name_no_privileged_scope()
    {
        var c = Start().Client;
        var discovery = (await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        Assert.Equal(PlatformUrl + ServiceDocument, discovery["agentSetup"]!["url"]!.GetValue<string>());

        var service = (await SendAsync(c, HttpMethod.Get, ServiceDocument)).Body!;
        Assert.Equal(discovery["platform"]!["name"]!.GetValue<string>(), service["platform"]!["name"]!.GetValue<string>());
        Assert.Equal(discovery["platform"]!["portal"]!.GetValue<string>(), service["platform"]!["documentation"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + Profiles, service["profiles"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + Metadata, service["authorization"]!.GetValue<string>());
        Assert.Equal(Loopback, Strings(service["loopback_redirect_uris"]));

        var auth = discovery["auth"]!;
        var metadata = (await SendAsync(c, HttpMethod.Get, Metadata)).Body!;
        Assert.Equal(discovery["platform"]!["id"]!.GetValue<string>(), metadata["resource"]!.GetValue<string>());
        Assert.Equal([auth["issuer"]!.GetValue<string>()], Strings(metadata["authorization_servers"]));
        Assert.Equal(auth["clientId"]!.GetValue<string>(), metadata["client_id"]!.GetValue<string>());
        Assert.Equal([auth["scopes"]!["develop"]!.GetValue<string>(), "offline_access"], Strings(metadata["scopes_supported"]));

        var token = await TokenAsync(c, Mikkel);
        var profile = (await ProfilesAsync(c, token))["profiles"]![0]!;
        Assert.Equal(discovery["inference"]!["openai"]!["baseUrl"]!.GetValue<string>(), profile["provider"]!["base_url"]!.GetValue<string>());
        Assert.False(profile.AsObject().ContainsKey("mcp_servers")); // discovery's inference.mcp is null
        Assert.Contains("authorization", Strings(discovery["credentials"]!["keyHeaders"]));
        var link = profile["ai_platform"]!;
        Assert.Equal((PlatformUrl, "service-desk", "agent-setup", "dev"), (link["platform"]!.GetValue<string>(), link["project"]!.GetValue<string>(),
            link["app"]!.GetValue<string>(), link["stage"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("switched-off")]
    [InlineData("device-only-client")]
    [InlineData("no-loopback-uri")]
    public async Task Off_or_without_a_way_to_sign_in_it_is_neither_advertised_nor_served(string why)
    {
        var c = Start(edit: seed =>
        {
            var cli = seed["clients"]![0]!;
            switch (why)
            {
                case "switched-off": seed["agentSetup"] = new JsonObject { ["enabled"] = false }; break;
                case "device-only-client": cli["grants"] = new JsonArray("device_code", "refresh_token"); break;
                case "no-loopback-uri": cli["redirectUris"] = new JsonArray("https://tools.tangkraft.test/callback"); break;
            }
        }).Client;
        var discovery = (await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform")).Body!.AsObject();
        Assert.False(discovery.ContainsKey("agentSetup"));
        var token = await TokenAsync(c, Mikkel);
        foreach (var path in new[] { ServiceDocument, Metadata, Profiles })
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, HttpMethod.Get, path, token)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await CredentialAsync(c, token, "service-desk")).Status);
        // The rest of the platform does not notice.
        await RegisterAsync(c, token, "service-desk", "app");
    }

    [Fact]
    public async Task An_emulator_without_configuration_serves_it()
    {
        // The definition a hand-run emulator falls back to, not the one of the test seed.
        var c = Start(edit: seed => { seed.Remove("clients"); seed["agentSetup"] = null; }).Client;
        Assert.Equal(Loopback, Strings((await SendAsync(c, HttpMethod.Get, ServiceDocument)).Body!["loopback_redirect_uris"]));
        foreach (var uri in Loopback)
            Assert.StartsWith(uri + "?code=", (await PickAsync(c, AuthorizeUrl("/idp/authorize", "aip-cli", uri, "ai.develop", PlatformUrl, Pkce().Challenge), Mikkel)).ToString());
    }

    // ---- the client's code grant ----

    [Fact]
    public async Task The_developer_client_uses_the_code_grant_on_exactly_its_registered_addresses()
    {
        var c = Start().Client;
        foreach (var uri in Loopback)
            Assert.StartsWith(uri + "?code=", (await PickAsync(c, AuthorizeUrl("/idp/authorize", "aip-cli", uri, "ai.develop", PlatformUrl, Pkce().Challenge), Mikkel)).ToString());
        foreach (var uri in new[] { Loopback[0] + "/", "http://localhost:51789/callback", "http://127.0.0.1:51792/callback" })
        {
            using var refused = await c.GetAsync(AuthorizeUrl("/idp/authorize", "aip-cli", uri, "ai.develop", PlatformUrl, Pkce().Challenge), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
    }

    [Fact]
    public async Task The_code_grant_gives_the_developer_client_no_admin_or_deploy_scope()
    {
        var c = Start().Client;
        foreach (var scope in new[] { "ai.develop ai.admin", "ai.deploy" })
        {
            var url = AuthorizeUrl("/idp/authorize", "aip-cli", Loopback[0], scope, PlatformUrl, Pkce().Challenge);
            // The page does not even ask who it is, and a decision posted past the page is refused as well.
            var page = await PickAsync(c, url, Anders);
            var form = HttpUtility.ParseQueryString(new Uri("http://x/" + url).Query);
            using var decision = await c.PostAsync("/idp/authorize", new FormUrlEncodedContent(
                form.AllKeys.Append("username").ToDictionary(k => k!, k => k == "username" ? Anders : form[k]!)), Ct);
            Assert.Equal(HttpStatusCode.Redirect, decision.StatusCode);
            foreach (var to in new[] { page, decision.Headers.Location! })
            {
                Assert.StartsWith(Loopback[0] + "?", to.ToString());
                Assert.Equal("invalid_scope", HttpUtility.ParseQueryString(to.Query)["error"]);
                Assert.Equal(PlatformUrl + "/idp", HttpUtility.ParseQueryString(to.Query)["iss"]);
            }
        }
        // The portal keeps the admin scope, and so does the developer client's device sign-in, whose page names it.
        var portal = await PickAsync(c, AuthorizeUrl("/idp/authorize", "aip-portal", PortalOrigin + "/callback", "ai.develop ai.admin", PlatformUrl, Pkce().Challenge), Anders);
        Assert.StartsWith(PortalOrigin + "/callback?code=", portal.ToString());
        Assert.Contains("ai.admin", (await SignInAsync(c, Anders, "ai.develop ai.admin"))["scope"]!.GetValue<string>());
        var device = await PostFormAsync(c, "/idp/device/code", new() { ["client_id"] = "aip-cli", ["scope"] = "ai.develop ai.admin", ["resource"] = PlatformUrl });
        var html = await c.GetStringAsync("/idp/device?user_code=" + device.Body["user_code"]!.GetValue<string>(), Ct);
        Assert.Contains("<code>ai.develop ai.admin</code>", html);
        Assert.Contains("stop here", html);
    }

    // ---- profiles ----

    [Fact]
    public async Task Listing_the_profiles_creates_nothing()
    {
        var platform = Start();
        var token = await TokenAsync(platform.Client, Mikkel);
        var state = Path.Combine(platform.DataDir, "state.json");
        var before = await File.ReadAllBytesAsync(state, Ct);
        var profile = (await ProfilesAsync(platform.Client, token))["profiles"]![0]!;
        Assert.Equal(["chat", "chat-small", "code"], Strings(profile["model"]!["allow"]));
        Assert.Equal("code", profile["model"]!["default"]!.GetValue<string>());
        Assert.Equal(before, await File.ReadAllBytesAsync(state, Ct));
        Assert.Null(platform.Setup("service-desk"));
        Assert.Null(platform.Store.App("service-desk", "agent-setup"));
    }

    [Fact]
    public async Task One_role_that_cannot_be_granted_does_not_take_the_others_with_it()
    {
        // `code` is mapped to a model of unknown geography, outside the project boundary: asked for, it would deny all.
        var platform = Start("""
            [ { "id": "service-desk", "displayName": "Service desk", "owner": "mikkel.lund@tangkraft.test", "roleMapping": { "code": "chat-global", "triage": "chat-small-eu" } } ]
            """);
        var token = await TokenAsync(platform.Client, Mikkel);
        var profile = (await ProfilesAsync(platform.Client, token))["profiles"]![0]!;
        Assert.Equal(["chat", "chat-small", "triage"], Strings(profile["model"]!["allow"]));
        Assert.Equal("chat", profile["model"]!["default"]!.GetValue<string>());

        var credential = await CredentialAsync(platform.Client, token, "service-desk");
        Assert.Equal(HttpStatusCode.OK, credential.Status);
        Assert.Equal(["chat", "chat-small", "triage"], platform.Setup("service-desk")!.Roles.Keys.Order());
        Assert.Equal(HttpStatusCode.OK, (await RespondAsync(platform.Client, credential.Body!["value"]!.GetValue<string>(), "triage")).Status);
    }

    [Fact]
    public async Task A_person_sees_their_own_projects_and_only_those_with_a_model()
    {
        var platform = Start("""
            [ { "id": "alpha", "displayName": "Alpha", "owner": "mikkel.lund@tangkraft.test" },
              { "id": "beta", "displayName": "Beta", "owner": "anders.berg@tangkraft.test", "members": ["mikkel.lund@tangkraft.test"] },
              { "id": "gamma", "displayName": "Gamma", "owner": "anders.berg@tangkraft.test" },
              { "id": "bare", "displayName": "Bare", "owner": "mikkel.lund@tangkraft.test", "roleMapping": { "chat": "chat-global", "chat-small": "chat-global", "code": "chat-global" } } ]
            """);
        var token = await TokenAsync(platform.Client, Mikkel);
        var document = await ProfilesAsync(platform.Client, token);
        Assert.Equal(["alpha", "beta"], Ids(document));
        Assert.False(document.ContainsKey("default")); // more than one: the platform does not guess
        var me = (await SendAsync(platform.Client, HttpMethod.Get, "/api/v1/me", token)).Body!;
        Assert.Equal(["alpha", "bare", "beta"], me["projects"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()));

        Detail(await CredentialAsync(platform.Client, token, "bare"), HttpStatusCode.Forbidden, "model_not_allowed");
        Assert.Null(platform.Setup("bare"));
        Assert.Null(platform.Store.App("bare", "agent-setup"));
        // A project of somebody else and one that does not exist look the same.
        foreach (var hidden in new[] { "gamma", "nowhere", "Not%20an%20id" })
            Detail(await CredentialAsync(platform.Client, token, hidden), HttpStatusCode.NotFound, "not_found");
        Assert.Empty(platform.LiveKeys());
    }

    [Fact]
    public async Task A_person_without_projects_gets_an_empty_list()
    {
        var c = Start("[]").Client;
        Assert.Empty(Ids(await ProfilesAsync(c, await TokenAsync(c, Mikkel))));
    }

    // ---- credentials ----

    [Fact]
    public async Task The_first_call_registers_and_the_next_reuses_it_without_touching_the_older_key()
    {
        var platform = Start();
        var token = await TokenAsync(platform.Client, Mikkel);
        var first = await CredentialAsync(platform.Client, token, "service-desk");
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(["value", "expires_at"], first.Body!.AsObject().Select(m => m.Key));

        // What L2 says about it: an app and a registration like any other.
        const string stage = "/api/v1/projects/service-desk/apps/agent-setup/stages/dev";
        var grant = (await SendAsync(platform.Client, HttpMethod.Get, stage, token)).Body!;
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        Assert.Equal(["chat", "chat-small", "code"], grant["roles"]!.AsObject().Select(r => r.Key));
        var updated = platform.Setup("service-desk")!.UpdatedAt;

        var second = await CredentialAsync(platform.Client, await TokenAsync(platform.Client, Anders), "service-desk");
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal(updated, platform.Setup("service-desk")!.UpdatedAt);
        foreach (var key in new[] { first, second })
            Assert.Equal(HttpStatusCode.OK, (await RespondAsync(platform.Client, key.Body!["value"]!.GetValue<string>(), "chat")).Status);
        Assert.Equal([Mikkel, Anders], platform.LiveKeys().OrderBy(k => k.CreatedAt).Select(k => k.Developer));
        var listed = (await SendAsync(platform.Client, HttpMethod.Get, stage + "/credentials", token)).Body!["credentials"]!.AsArray();
        Assert.Equal("developer", Assert.Single(listed)!["holder"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_registration_an_owner_changed_decides_the_models_and_is_not_changed_back()
    {
        var platform = Start();
        var token = await TokenAsync(platform.Client, Mikkel);
        await RegisterWithoutKeyAsync(platform.Client, token, "service-desk", "agent-setup",
            new { roles = new object[] { new { name = "chat-small" } }, dataBoundary = new[] { "EU" } });
        var profile = (await ProfilesAsync(platform.Client, token))["profiles"]![0]!;
        Assert.Equal(["chat-small"], Strings(profile["model"]!["allow"]));
        Assert.Equal("chat-small", profile["model"]!["default"]!.GetValue<string>());
        var key = (await CredentialAsync(platform.Client, token, "service-desk")).Body!["value"]!.GetValue<string>();
        Assert.Equal(["chat-small"], platform.Setup("service-desk")!.Roles.Keys);
        Assert.Equal(HttpStatusCode.Forbidden, (await RespondAsync(platform.Client, key, "code")).Status);
    }

    [Fact]
    public async Task A_pending_registration_gets_no_key_and_a_link()
    {
        var platform = Start();
        var token = await TokenAsync(platform.Client, Mikkel);
        await RegisterWithoutKeyAsync(platform.Client, token, "service-desk", "agent-setup");
        // `dev` never needs approval on this twin, so the state is set.
        lock (platform.Store.Gate) platform.Setup("service-desk")!.Status = "pending";

        var refused = await CredentialAsync(platform.Client, token, "service-desk");
        var detail = Detail(refused, HttpStatusCode.Forbidden, "registration_pending");
        var approval = refused.Body!["approvalUrl"]!.GetValue<string>();
        Assert.Equal(PortalOrigin, approval);
        Assert.Contains(approval, detail);
        Assert.Empty(platform.LiveKeys());
        Assert.Equal(["service-desk"], Ids(await ProfilesAsync(platform.Client, token))); // still listed, with its provider
    }

    [Fact]
    public async Task A_denied_registration_gets_no_key_and_stays_as_it_is()
    {
        var platform = Start();
        var token = await TokenAsync(platform.Client, Mikkel);
        await RegisterWithoutKeyAsync(platform.Client, token, "service-desk", "agent-setup",
            new { roles = new object[] { new { name = "chat" }, new { name = "chat-global" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal("denied", platform.Setup("service-desk")!.Status);
        Assert.Contains("chat-global", Detail(await CredentialAsync(platform.Client, token, "service-desk"), HttpStatusCode.Forbidden, "model_not_allowed"));
        Assert.Equal("denied", platform.Setup("service-desk")!.Status);
        Assert.Empty(platform.LiveKeys());
        Assert.Empty(Ids(await ProfilesAsync(platform.Client, token)));
    }

    [Fact]
    public async Task A_suspended_registration_gets_no_key_until_it_is_resumed()
    {
        var platform = Start();
        var c = platform.Client;
        var token = await TokenAsync(c, Mikkel);
        Assert.Equal(HttpStatusCode.OK, (await CredentialAsync(c, token, "service-desk")).Status);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        const string stage = "/api/v1/projects/service-desk/apps/agent-setup/stages/dev";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, stage + "/suspend", admin, new { reason = "cost audit" })).Status);

        Assert.Contains("cost audit", Detail(await CredentialAsync(c, token, "service-desk"), HttpStatusCode.Forbidden, "registration_suspended"));
        Assert.Single(platform.LiveKeys());
        Assert.Equal(["service-desk"], Ids(await ProfilesAsync(c, token)));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, stage + "/resume", admin, new { })).Status);
        Assert.Equal(HttpStatusCode.OK, (await CredentialAsync(c, token, "service-desk")).Status);
    }

    [Fact]
    public async Task A_withdrawn_project_is_gone_from_the_list_and_answers_404()
    {
        var platform = Start();
        var c = platform.Client;
        var token = await TokenAsync(c, Mikkel);
        var key = (await CredentialAsync(c, token, "service-desk")).Body!["value"]!.GetValue<string>();
        var owner = await TokenAsync(c, Anders);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/x/agentics/projects/service-desk/members/{Mikkel}", owner)).Status);

        Detail(await CredentialAsync(c, token, "service-desk"), HttpStatusCode.NotFound, "not_found"); // not `not_a_member`
        Assert.Empty(Ids(await ProfilesAsync(c, token)));
        Assert.Empty(platform.LiveKeys());
        Assert.Equal(HttpStatusCode.Unauthorized, (await RespondAsync(c, key, "chat")).Status);
    }

    [Theory]
    [InlineData("perDeveloper")]
    [InlineData("perRegistration")]
    public async Task At_the_cap_it_says_when_there_is_room_and_revokes_nothing(string cap)
    {
        var platform = Start(edit: seed => seed["credentialLimits"] = new JsonObject { [cap] = 2 });
        var token = await TokenAsync(platform.Client, Mikkel);
        var first = await CredentialAsync(platform.Client, token, "service-desk");
        var second = await CredentialAsync(platform.Client, token, "service-desk");
        var third = await CredentialAsync(platform.Client, token, "service-desk");
        var detail = Detail(third, HttpStatusCode.TooManyRequests, "too_many_credentials");
        Assert.Contains($"Your next key expires at {first.Body!["expires_at"]!.GetValue<string>()}", detail);
        Assert.Null(third.Response.Headers.RetryAfter);
        Assert.Equal(2, platform.LiveKeys().Count);
        foreach (var key in new[] { first, second })
            Assert.Equal(HttpStatusCode.OK, (await RespondAsync(platform.Client, key.Body!["value"]!.GetValue<string>(), "chat")).Status);
    }

    [Fact]
    public async Task A_cap_reached_elsewhere_leaves_no_registration_behind()
    {
        var platform = Start(edit: seed => seed["credentialLimits"] = new JsonObject { ["perDeveloper"] = 1 });
        var token = await TokenAsync(platform.Client, Mikkel);
        await RegisterAsync(platform.Client, token, "service-desk", "app");
        Detail(await CredentialAsync(platform.Client, token, "service-desk"), HttpStatusCode.TooManyRequests, "too_many_credentials");
        Assert.Null(platform.Setup("service-desk"));
        Assert.Null(platform.Store.App("service-desk", "agent-setup"));
    }

    [Fact]
    public async Task Models_that_became_unmeetable_after_the_list_leave_no_registration_behind()
    {
        var platform = Start();
        var token = await TokenAsync(platform.Client, Mikkel);
        Assert.Equal(["service-desk"], Ids(await ProfilesAsync(platform.Client, token)));
        lock (platform.Store.Gate)
            foreach (var role in new[] { "chat", "chat-small", "code" })
                platform.Store.Project("service-desk")!.RoleMapping[role] = JsonValue.Create("chat-global");
        Detail(await CredentialAsync(platform.Client, token, "service-desk"), HttpStatusCode.Forbidden, "model_not_allowed");
        Assert.Null(platform.Setup("service-desk"));
        Assert.Null(platform.Store.App("service-desk", "agent-setup"));
        Assert.Empty(platform.LiveKeys());
    }

    [Fact]
    public async Task A_token_for_another_audience_opens_nothing()
    {
        var platform = Start();
        // An ID token: same person, same issuer, same signing key; its audience is the client, not the platform.
        var signIn = await SignInAsync(platform.Client, Mikkel, "openid ai.develop");
        var foreign = signIn["id_token"]!.GetValue<string>();
        var key = (await CredentialAsync(platform.Client, signIn["access_token"]!.GetValue<string>(), "service-desk")).Body!["value"]!.GetValue<string>();
        foreach (var bearer in new[] { foreign, key, null })
            foreach (var answer in new[]
            {
                await SendAsync(platform.Client, HttpMethod.Get, Profiles, bearer),
                await SendAsync(platform.Client, HttpMethod.Post, CredentialUrl("service-desk"), bearer, new { }),
            })
            {
                var detail = Detail(answer, HttpStatusCode.Unauthorized, "invalid_credential");
                if (bearer == foreign) Assert.Contains("audience", detail);
                Assert.Contains("Bearer", answer.Response.Headers.WwwAuthenticate.ToString());
            }
        Assert.Single(platform.LiveKeys());
    }

    // ---- an upstream that keeps a key of its own per credential ----

    /// <summary>A provider whose new keys work a while after they were made, and an upstream that refuses them before.</summary>
    private sealed class SlowUpstream : HttpMessageHandler, INativeKeyProvider
    {
        private readonly ConcurrentDictionary<string, DateTimeOffset> _ready = new();
        public ConcurrentQueue<NativeKeyRequest> Made { get; } = new();
        public ConcurrentQueue<string> Revoked { get; } = new();
        public TimeSpan Delay { get; set; }
        public string? Fail { get; set; }
        /// <summary>Set while a key is being made; the caller decides what happens in the meantime.</summary>
        public TaskCompletionSource Making { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Hang { get; set; }

        public string Kind => "slow";
        public NativeCapabilities Capabilities { get; } = new(PerCredentialKeys: true, ModelScope: true, Limits: true, Suspend: true, DerivedKeyPrefix: "slow_");

        public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
        {
            if (Fail is not null) throw new NativeKeyUnavailableException("The model service gave no key.", capacityExhausted: Fail == "capacity");
            Made.Enqueue(request);
            var ready = DateTimeOffset.UtcNow + Delay;
            _ready["secret-" + request.CredentialId] = ready;
            Making.TrySetResult();
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            return new NativeKey("native-" + request.CredentialId, "secret-" + request.CredentialId, ready);
        }

        public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

        public Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Revoked.Enqueue(key.CredentialId);
            return Task.CompletedTask;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var works = request.Headers.Authorization?.Parameter is { } key && _ready.TryGetValue(key, out var ready) && DateTimeOffset.UtcNow >= ready;
            return Task.FromResult(new HttpResponseMessage(works ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                Content = JsonContent.Create(new { id = "resp_1", @object = "response", status = "completed", model = "slow", output = Array.Empty<object>(), usage = new { input_tokens = 1, output_tokens = 1, total_tokens = 2 } }),
            });
        }
    }

    private Platform StartSlow(SlowUpstream upstream)
    {
        var seed = JsonNode.Parse(Seed(extraSeedProjects: ServiceDesk))!.AsObject();
        seed["upstreams"] = new JsonArray(JsonNode.Parse("""
            { "id": "slow", "kind": "openai-compatible", "baseUrl": "http://slow.test/v1", "native": { "kind": "slow" } }
            """));
        seed["models"] = new JsonArray(JsonNode.Parse("""
            { "id": "slow-eu", "family": "slow", "protocols": ["openai.responses"], "geography": ["SE"], "attestation": "declared", "upstream": "slow", "deployment": "slow" }
            """));
        seed["tierDefaults"] = new JsonObject { ["chat"] = "slow-eu" };
        var dir = NewDataDir();
        var factory = fixture.CreatePlatform(seed.ToJsonString(), dir).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => upstream);
            s.AddSingleton<INativeKeyProvider>(upstream);
        }));
        return new Platform(factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }), dir);
    }

    /// <summary>Waits until the setup key of the test is dead here and at the upstream.</summary>
    private static async Task<CredentialRecord> ReleasedAsync(Platform platform, SlowUpstream upstream, bool upstreamKey = true)
    {
        for (var i = 0; ; i++)
        {
            lock (platform.Store.Gate)
                if (platform.Store.Doc.Credentials is [{ RevokedAt: not null } dead] && (!upstreamKey || upstream.Revoked.Contains(dead.Id)))
                    return dead;
            Assert.True(i < 100, "the key is still live, or its upstream key was not released");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task It_answers_when_the_key_works_and_not_before()
    {
        var upstream = new SlowUpstream { Delay = TimeSpan.FromSeconds(3) };
        var platform = StartSlow(upstream);
        var token = await TokenAsync(platform.Client, Mikkel);
        var asked = DateTimeOffset.UtcNow;
        var credential = await CredentialAsync(platform.Client, token, "service-desk");
        Assert.Equal(HttpStatusCode.OK, credential.Status);
        Assert.True(DateTimeOffset.UtcNow - asked >= TimeSpan.FromSeconds(3));
        Assert.Equal(["value", "expires_at"], credential.Body!.AsObject().Select(m => m.Key));
        var answer = await RespondAsync(platform.Client, credential.Body["value"]!.GetValue<string>(), "chat");
        Assert.True(answer.Status == HttpStatusCode.OK, $"{answer.Status} {answer.Body}");
        Assert.Empty(upstream.Revoked);

        // The same mint on L2 answers at once and says when.
        var mint = await MintAsync(platform.Client, token, "service-desk", "agent-setup");
        Assert.Equal(HttpStatusCode.Created, mint.Status);
        Assert.True(DateTimeOffset.Parse(mint.Body!["readyAt"]!.GetValue<string>()) > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task The_upstream_is_asked_for_the_same_key_as_by_a_registration_and_a_mint_on_l2()
    {
        var viaSetup = new SlowUpstream();
        var one = StartSlow(viaSetup);
        Assert.Equal(HttpStatusCode.OK, (await CredentialAsync(one.Client, await TokenAsync(one.Client, Mikkel), "service-desk")).Status);

        var viaL2 = new SlowUpstream();
        var two = StartSlow(viaL2);
        await RegisterAsync(two.Client, await TokenAsync(two.Client, Mikkel), "service-desk", "agent-setup",
            new { roles = new object[] { new { name = "chat", protocols = new[] { "openai.responses" } } } });

        // One call each, equal but for what is random or a time.
        static string Shape(NativeKeyRequest request)
        {
            var node = System.Text.Json.JsonSerializer.SerializeToNode(request)!.AsObject();
            foreach (var varies in new[] { "CredentialId", "Key", "ExpiresAt" }) node.Remove(varies);
            return node.ToJsonString();
        }
        Assert.Equal(Shape(Assert.Single(viaL2.Made)), Shape(Assert.Single(viaSetup.Made)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_goes_away_leaves_no_key(bool whileTheUpstreamMakesIt)
    {
        var upstream = new SlowUpstream { Delay = TimeSpan.FromMinutes(5), Hang = whileTheUpstreamMakesIt };
        var platform = StartSlow(upstream);
        var token = await TokenAsync(platform.Client, Mikkel);
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var request = new HttpRequestMessage(HttpMethod.Post, CredentialUrl("service-desk")) { Content = JsonContent.Create(new { }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var call = platform.Client.SendAsync(request, gone.Token);
        await upstream.Making.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // Past the upstream's answer, into the wait for readyAt.
        if (!whileTheUpstreamMakesIt) await Task.Delay(300, Ct);
        Assert.Single(platform.LiveKeys());
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        await ReleasedAsync(platform, upstream, upstreamKey: !whileTheUpstreamMakesIt);
        Assert.Empty(platform.LiveKeys());
        Assert.Equal("active", platform.Setup("service-desk")!.Status); // the grant is fine, only the key went
    }

    [Theory]
    [InlineData("suspend", HttpStatusCode.Forbidden, "registration_suspended")]
    [InlineData("leave", HttpStatusCode.NotFound, "not_found")]
    [InlineData("remove", HttpStatusCode.ServiceUnavailable, "credential_not_ready")]
    [InlineData("revoke", HttpStatusCode.ServiceUnavailable, "credential_not_ready")]
    public async Task What_changes_during_the_wait_is_seen_before_the_key_is_handed_out(string what, HttpStatusCode status, string code)
    {
        var upstream = new SlowUpstream { Delay = TimeSpan.FromSeconds(5) };
        var platform = StartSlow(upstream);
        var c = platform.Client;
        var token = await TokenAsync(c, Mikkel);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var call = CredentialAsync(c, token, "service-desk");
        await upstream.Making.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        const string stage = "/api/v1/projects/service-desk/apps/agent-setup/stages/dev";
        var change = what switch
        {
            "suspend" => await SendAsync(c, HttpMethod.Post, stage + "/suspend", admin, new { reason = "test" }),
            "leave" => await SendAsync(c, HttpMethod.Delete, $"/x/agentics/projects/service-desk/members/{Mikkel}", admin),
            "revoke" => await SendAsync(c, HttpMethod.Delete, $"{stage}/credentials/{Assert.Single(upstream.Made).CredentialId}", admin),
            _ => await SendAsync(c, HttpMethod.Delete, stage, admin),
        };
        Assert.True(change.Response.IsSuccessStatusCode);
        var answer = await call;
        Detail(answer, status, code);
        await ReleasedAsync(platform, upstream);
        // Only what a new call can put right says when to come back, and then it does.
        var retry = status == HttpStatusCode.ServiceUnavailable;
        Assert.Equal(retry, answer.Response.Headers.RetryAfter is not null);
        if (!retry) return;
        upstream.Delay = TimeSpan.Zero;
        Assert.Equal(HttpStatusCode.OK, (await CredentialAsync(c, token, "service-desk")).Status);
    }

    [Theory]
    [InlineData("error", HttpStatusCode.BadGateway, "upstream_unavailable")]
    [InlineData("capacity", HttpStatusCode.ServiceUnavailable, "upstream_capacity_exhausted")]
    public async Task An_upstream_that_gives_no_key_is_the_answer_and_nothing_stays_live(string fail, HttpStatusCode status, string code)
    {
        var platform = StartSlow(new SlowUpstream { Fail = fail });
        var answer = await CredentialAsync(platform.Client, await TokenAsync(platform.Client, Mikkel), "service-desk");
        Detail(answer, status, code);
        Assert.Equal(fail == "capacity", answer.Response.Headers.RetryAfter is not null);
        Assert.Empty(platform.LiveKeys());
    }
}
