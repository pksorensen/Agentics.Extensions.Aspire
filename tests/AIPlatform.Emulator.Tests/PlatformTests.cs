using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

[Collection(nameof(PlatformCollection))]
public sealed class DiscoveryAndSignInTests(PlatformFixture fx)
{
    private readonly HttpClient _c = fx.Client;

    [Fact]
    public async Task Discovery_matches_the_contract_and_is_cacheable()
    {
        var (status, body, response) = await SendAsync(_c, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("max-age=300", response.Headers.CacheControl?.ToString());
        Assert.NotNull(response.Headers.ETag);
        Assert.Equal("ai-platform/1", body!["contract"]!.GetValue<string>());
        Assert.Equal("platform", body["conformance"]!.GetValue<string>());
        Assert.Equal(PlatformUrl, body["platform"]!["id"]!.GetValue<string>());
        Assert.Equal(PortalOrigin, body["platform"]!["portal"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/idp", body["auth"]!["issuer"]!.GetValue<string>());
        Assert.False(body["auth"]!["brokered"]!.GetValue<bool>());
        Assert.Equal(PlatformUrl, body["auth"]!["audience"]!.GetValue<string>());
        Assert.Equal($"pks ai login {PlatformUrl}", body["auth"]!["cli"]!["login"]!.GetValue<string>());
        Assert.Null(body["auth"]!["tokenExchange"]);
        Assert.Equal(PlatformUrl + "/api/v1", body["controlPlane"]!["url"]!.GetValue<string>());
        Assert.Equal(["dev"], body["controlPlane"]!["stages"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("PT12H", body["controlPlane"]!["stages"]!["dev"]!["developerKeyTtl"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/openai/v1", body["inference"]!["openai"]!["baseUrl"]!.GetValue<string>());
        // D6.3-1: no model here speaks anthropic.messages, so the member is left out, not pointed at a 404.
        Assert.DoesNotContain("anthropic.messages", body["models"]!["protocols"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(body["inference"]!.AsObject().ContainsKey("anthropic"));
        Assert.True(body["inference"]!.AsObject().ContainsKey("mcp"));
        Assert.Null(body["inference"]!["mcp"]);
        Assert.Equal(["authorization", "x-api-key", "api-key"], body["credentials"]!["keyHeaders"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("aip_", body["credentials"]!["keyPrefix"]!.GetValue<string>());
        Assert.Equal(["chat", "chat-small", "code"], body["models"]!["wellKnownRoles"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["openai.chat", "openai.responses"], body["models"]!["protocols"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Matches("^\"c-[0-9a-f]{12}\"$", body["models"]!["catalogEtag"]!.GetValue<string>());
        Assert.Equal("ai-platform-geography", body["dataBoundary"]!["servedGeographyHeader"]!.GetValue<string>());
        Assert.Equal("ai-platform-", body["callerContext"]!["headerPrefix"]!.GetValue<string>());
        Assert.Equal("/x/agentics", body["extensions"]!["agentics"]!["prefix"]!.GetValue<string>());

        // Built from the configured URL, never from the Host header.
        var spoofed = await SendAsync(_c, HttpMethod.Get, "/.well-known/ai-platform", tweak: r => r.Headers.Host = "evil.test");
        Assert.Equal(PlatformUrl, spoofed.Body!["platform"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Issuer_metadata_offers_the_device_grant_and_a_key()
    {
        var (_, meta, _) = await SendAsync(_c, HttpMethod.Get, "/idp/.well-known/openid-configuration");
        Assert.Equal(PlatformUrl + "/idp", meta!["issuer"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/idp/device/code", meta["device_authorization_endpoint"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/idp/token", meta["token_endpoint"]!.GetValue<string>());
        Assert.Contains("S256", meta["code_challenge_methods_supported"]!.AsArray().Select(n => n!.GetValue<string>()));
        var (_, jwks, _) = await SendAsync(_c, HttpMethod.Get, "/idp/jwks");
        var key = jwks!["keys"]![0]!;
        Assert.Equal("RS256", key["alg"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{8}$", key["kid"]!.GetValue<string>());
    }

    [Fact]
    public async Task Device_flow_pending_then_approved_then_used()
    {
        var code = await PostFormAsync(_c, "/idp/device/code", new() { ["client_id"] = "aip-cli", ["scope"] = "ai.develop", ["resource"] = PlatformUrl });
        Assert.Equal(HttpStatusCode.OK, code.Status);
        Assert.Matches("^[BCDFGHJKLMNPQRSTVWXZ]{4}-[BCDFGHJKLMNPQRSTVWXZ]{4}$", code.Body["user_code"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/idp/device", code.Body["verification_uri"]!.GetValue<string>());
        Assert.Equal(600, code.Body["expires_in"]!.GetValue<int>());
        Assert.Equal(2, code.Body["interval"]!.GetValue<int>());
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli",
            ["device_code"] = code.Body["device_code"]!.GetValue<string>(), ["resource"] = PlatformUrl,
        };
        var pending = await PostFormAsync(_c, "/idp/token", form);
        Assert.Equal("authorization_pending", pending.Body["error"]!.GetValue<string>());
        var tooFast = await PostFormAsync(_c, "/idp/token", form);
        Assert.Equal("slow_down", tooFast.Body["error"]!.GetValue<string>());

        // The verification page shows the code and one button per fictional person.
        var page = await _c.GetStringAsync("/idp/device?user_code=" + code.Body["user_code"]!.GetValue<string>(), Ct);
        Assert.Contains("Demo sign-in, fictional people only", page);
        Assert.Contains("Mikkel Lund", page);
        // It says who asks for what, and when to stop: neither `iss` nor `resource` protects this grant (spec §17).
        Assert.Contains("<strong>aip-cli</strong> asks to sign in as you", page);
        Assert.Contains("<code>ai.develop</code>", page);
        Assert.Contains("If you did not start a device sign-in yourself, stop here", page);
        // The fallback picker is always light, also in a browser set to dark mode.
        Assert.Contains("color-scheme: light", page);
        Assert.DoesNotContain("prefers-color-scheme: dark", page);

        var approve = await _c.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = code.Body["user_code"]!.GetValue<string>().ToLowerInvariant(), username = Mikkel }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        var token = await PostFormAsync(_c, "/idp/token", form);
        Assert.Equal(HttpStatusCode.OK, token.Status);
        Assert.Equal("Bearer", token.Body["token_type"]!.GetValue<string>());
        Assert.Equal(3600, token.Body["expires_in"]!.GetValue<int>());
        Assert.Equal("ai.develop", token.Body["scope"]!.GetValue<string>());
        Assert.StartsWith("aipr_", token.Body["refresh_token"]!.GetValue<string>());
        Assert.Null(token.Body["id_token"]);

        var claims = JsonNode.Parse(Convert.FromBase64String(Pad(token.Body["access_token"]!.GetValue<string>().Split('.')[1])))!;
        Assert.Equal(PlatformUrl + "/idp", claims["iss"]!.GetValue<string>());
        Assert.Equal(PlatformUrl, claims["aud"]!.GetValue<string>());
        Assert.Equal(Mikkel, claims["preferred_username"]!.GetValue<string>());
        Assert.Equal("1226efe0-ce45-6949-ce97-5c7b19f6fcff", claims["sub"]!.GetValue<string>());
        var header = JsonNode.Parse(Convert.FromBase64String(Pad(token.Body["access_token"]!.GetValue<string>().Split('.')[0])))!;
        Assert.Equal("at+jwt", header["typ"]!.GetValue<string>());

        var again = await PostFormAsync(_c, "/idp/token", form);
        Assert.Equal("invalid_grant", again.Body["error"]!.GetValue<string>());
    }

    private static string Pad(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
    }

    [Fact]
    public async Task Device_flow_checks_the_pkce_verifier_resource_and_denial()
    {
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes("the-right-verifier-the-right-verifier-0123")));
        var code = await PostFormAsync(_c, "/idp/device/code", new()
        {
            ["client_id"] = "aip-cli", ["scope"] = "ai.develop", ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        });
        await _c.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = code.Body["user_code"]!.GetValue<string>(), username = Mikkel }, Ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli",
            ["device_code"] = code.Body["device_code"]!.GetValue<string>(), ["code_verifier"] = "a-wrong-verifier",
        };
        Assert.Equal("invalid_grant", (await PostFormAsync(_c, "/idp/token", form)).Body["error"]!.GetValue<string>());
        form["resource"] = "http://localhost:9999";
        Assert.Equal("invalid_target", (await PostFormAsync(_c, "/idp/token", form)).Body["error"]!.GetValue<string>());

        var denied = await PostFormAsync(_c, "/idp/device/code", new() { ["client_id"] = "aip-cli" });
        await _c.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = denied.Body["user_code"]!.GetValue<string>(), username = Mikkel, decision = "deny" }, Ct);
        var result = await PostFormAsync(_c, "/idp/token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli", ["device_code"] = denied.Body["device_code"]!.GetValue<string>(),
        });
        Assert.Equal("access_denied", result.Body["error"]!.GetValue<string>());

        var unknown = await _c.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = "BBBB-BBBB", username = Mikkel }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var stranger = await PostFormAsync(_c, "/idp/device/code", new() { ["client_id"] = "aip-cli" });
        var badUser = await _c.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = stranger.Body["user_code"]!.GetValue<string>(), username = "nobody@tangkraft.test" }, Ct);
        Assert.Equal((HttpStatusCode)422, badUser.StatusCode);
    }

    [Fact]
    public async Task Scopes_are_the_intersection_of_asked_and_allowed()
    {
        var admin = await SignInAsync(_c, Anders, "ai.develop ai.admin");
        Assert.Equal("ai.admin ai.develop", admin["scope"]!.GetValue<string>());

        var code = await PostFormAsync(_c, "/idp/device/code", new() { ["client_id"] = "aip-cli", ["scope"] = "ai.admin" });
        await _c.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = code.Body["user_code"]!.GetValue<string>(), username = Mikkel }, Ct);
        var refused = await PostFormAsync(_c, "/idp/token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli", ["device_code"] = code.Body["device_code"]!.GetValue<string>(),
        });
        Assert.Equal("invalid_scope", refused.Body["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Refresh_returns_the_same_refresh_token()
    {
        var first = await SignInAsync(_c, Mikkel);
        var refresh = first["refresh_token"]!.GetValue<string>();
        var again = await PostFormAsync(_c, "/idp/token", new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = "aip-cli", ["refresh_token"] = refresh, ["resource"] = PlatformUrl,
        });
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(refresh, again.Body["refresh_token"]!.GetValue<string>());
        var me = await SendAsync(_c, HttpMethod.Get, "/api/v1/me", again.Body["access_token"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, me.Status);

        var bad = await PostFormAsync(_c, "/idp/token", new() { ["grant_type"] = "refresh_token", ["client_id"] = "aip-cli", ["refresh_token"] = "aipr_nope" });
        Assert.Equal("invalid_grant", bad.Body["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Portal_signs_in_with_code_and_pkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var redirect = PortalOrigin + "/callback";
        var query = $"response_type=code&client_id=aip-portal&redirect_uri={Uri.EscapeDataString(redirect)}&scope=ai.develop%20openid&state=s1&code_challenge={challenge}&code_challenge_method=S256&resource={Uri.EscapeDataString(PlatformUrl)}";
        var page = await _c.GetAsync("/idp/authorize?" + query, Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Anders Berg", await page.Content.ReadAsStringAsync(Ct));

        var post = await _c.PostAsync("/idp/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "aip-portal", ["redirect_uri"] = redirect, ["scope"] = "ai.develop openid", ["state"] = "s1",
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["resource"] = PlatformUrl, ["username"] = Mikkel,
        }), Ct);
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        var location = post.Headers.Location!.ToString();
        Assert.StartsWith(redirect + "?code=", location);
        Assert.EndsWith("&state=s1&iss=" + Uri.EscapeDataString(PlatformUrl + "/idp"), location); // RFC 9207
        var code = Uri.UnescapeDataString(location.Split("code=")[1].Split('&')[0]);

        var noVerifier = await PostFormAsync(_c, "/idp/token", new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = "aip-portal", ["code"] = code, ["redirect_uri"] = redirect,
        });
        Assert.Equal("invalid_request", noVerifier.Body["error"]!.GetValue<string>());

        // That attempt consumed nothing it should not have: the code was only checked, then removed. Sign in again.
        post = await _c.PostAsync("/idp/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "aip-portal", ["redirect_uri"] = redirect, ["scope"] = "ai.develop openid", ["state"] = "s2",
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["username"] = Mikkel,
        }), Ct);
        code = Uri.UnescapeDataString(post.Headers.Location!.ToString().Split("code=")[1].Split('&')[0]);
        var token = await PostFormAsync(_c, "/idp/token", new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = "aip-portal", ["code"] = code, ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier, ["resource"] = PlatformUrl,
        });
        Assert.Equal(HttpStatusCode.OK, token.Status);
        Assert.NotNull(token.Body["id_token"]);

        var unregistered = await _c.GetAsync("/idp/authorize?" + query.Replace(Uri.EscapeDataString(redirect), Uri.EscapeDataString("http://evil.test/cb")), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unregistered.StatusCode);
    }

    [Fact]
    public async Task Cors_echoes_the_portal_origin_only()
    {
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/me");
        preflight.Headers.Add("Origin", PortalOrigin);
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization");
        var ok = await _c.SendAsync(preflight, Ct);
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.Equal(PortalOrigin, ok.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("authorization", ok.Headers.GetValues("Access-Control-Allow-Headers").Single());
        Assert.False(ok.Headers.Contains("Access-Control-Allow-Credentials"));

        var other = new HttpRequestMessage(HttpMethod.Get, "/.well-known/ai-platform");
        other.Headers.Add("Origin", "http://evil.test");
        var response = await _c.SendAsync(other, Ct);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));

        var l3 = new HttpRequestMessage(HttpMethod.Get, "/openai/v1/models");
        l3.Headers.Add("Origin", PortalOrigin);
        Assert.False((await _c.SendAsync(l3, Ct)).Headers.Contains("Access-Control-Allow-Origin"));
    }
}

[Collection(nameof(PlatformCollection))]
public sealed class ControlPlaneTests(PlatformFixture fx)
{
    private readonly HttpClient _c = fx.Client;

    [Fact]
    public async Task L2_without_a_token_is_401_problem_json_with_login()
    {
        var (status, body, response) = await SendAsync(_c, HttpMethod.Get, "/api/v1/me");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("https://aip.example/ns/problem/invalid_credential", body!["type"]!.GetValue<string>());
        Assert.Equal("invalid_credential", body["code"]!.GetValue<string>());
        Assert.Equal($"pks ai login {PlatformUrl}", body["login"]!.GetValue<string>());
        Assert.Equal("/api/v1/me", body["instance"]!.GetValue<string>());

        var key = await SendAsync(_c, HttpMethod.Get, "/api/v1/me", "aip_notatoken");
        Assert.Equal(HttpStatusCode.Unauthorized, key.Status);
        var forged = await SendAsync(_c, HttpMethod.Get, "/api/v1/me", "eyJhbGciOiJSUzI1NiJ9.e30.c2lnbmF0dXJl");
        Assert.Equal(HttpStatusCode.Unauthorized, forged.Status);
        // RFC 6750 §3: a Bearer challenge; error="invalid_token" only when a token was sent.
        Assert.Equal($"Bearer realm=\"{PlatformUrl}\"", response.Headers.WwwAuthenticate.ToString());
        Assert.Contains("error=\"invalid_token\"", forged.Response.Headers.WwwAuthenticate.ToString());
        // JSON that is not an object, or claims of the wrong type, are malformed — never a 500 (§5.5).
        foreach (var odd in new[] { "W10.W10.x", "e30.eyJpc3MiOjF9.x", "eyJhbGciOjF9.e30.x", "e30.e30.!!" })
        {
            var malformed = await SendAsync(_c, HttpMethod.Get, "/api/v1/me", odd);
            Assert.Equal(HttpStatusCode.Unauthorized, malformed.Status);
            Assert.Equal("application/problem+json", malformed.Response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("invalid_credential", malformed.Body!["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Projects_create_conflict_visibility_and_me()
    {
        var mikkel = await TokenAsync(_c, Mikkel);
        var created = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "cp-home", displayName = "Home", tier = "experiment" });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("/api/v1/projects/cp-home", created.Response.Headers.Location!.ToString());
        Assert.Equal("owner", created.Body!["members"]![0]!["membership"]!.GetValue<string>());
        Assert.Equal(200000, created.Body["policy"]!["limits"]!["tokensPerMinute"]!.GetValue<long>());
        Assert.Equal(["EU"], created.Body["policy"]!["dataBoundary"]!.AsArray().Select(n => n!.GetValue<string>()));

        var dup = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "cp-home", displayName = "Home" });
        Assert.Equal(HttpStatusCode.Conflict, dup.Status);
        Assert.Equal("conflict", dup.Body!["code"]!.GetValue<string>());

        var badId = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "Not_Valid", displayName = "x" });
        Assert.Equal((HttpStatusCode)422, badId.Status);
        var slugged = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects", mikkel, new { displayName = "Søgaard Øl & Å" });
        Assert.Equal("soegaard-oel-aa", slugged.Body!["id"]!.GetValue<string>());

        var me = await SendAsync(_c, HttpMethod.Get, "/api/v1/me", mikkel);
        Assert.Equal(Mikkel, me.Body!["username"]!.GetValue<string>());
        Assert.Equal("person", me.Body["kind"]!.GetValue<string>());
        Assert.Equal(["develop"], me.Body["scopes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains(me.Body["projects"]!.AsArray(), p => p!["id"]!.GetValue<string>() == "cp-home" && p["membership"]!.GetValue<string>() == "owner");

        var list = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects", mikkel);
        Assert.Contains(list.Body!["projects"]!.AsArray(), p => p!["id"]!.GetValue<string>() == "cp-home" && p["tier"]!.GetValue<string>() == "experiment");

        // A develop caller who is not a member cannot see the project at all: 404, and 403 on writes.
        var anders = await TokenAsync(_c, Anders); // develop only: not an admin token
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/cp-home", anders)).Status);
        var write = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/cp-home/apps/x", anders, new { displayName = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, write.Status);
        Assert.Equal("not_a_member", write.Body!["code"]!.GetValue<string>());
        // An admin token acts as a member of every project (gap G-23).
        var admin = await TokenAsync(_c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/cp-home", admin)).Status);
    }

    [Fact]
    public async Task Models_catalogue_has_an_etag_and_honours_if_none_match()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (status, body, response) = await SendAsync(_c, HttpMethod.Get, "/api/v1/models", token);
        Assert.Equal(HttpStatusCode.OK, status);
        var etag = response.Headers.ETag!.ToString();
        Assert.Equal(etag, body!["etag"]!.GetValue<string>());
        var discovery = await SendAsync(_c, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.Equal(etag, discovery.Body!["models"]!["catalogEtag"]!.GetValue<string>());
        Assert.Equal(["chat-eu", "chat-small-eu", "code-eu", "chat-global"], body["models"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.All(body["models"]!.AsArray(), m => Assert.Null(m!["deployment"]));
        Assert.Empty(body["models"]![0]!["pins"]!.AsArray());
        var cached = await SendAsync(_c, HttpMethod.Get, "/api/v1/models", token, tweak: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag));
        Assert.Equal(HttpStatusCode.NotModified, cached.Status);
    }

    [Fact]
    public async Task Grant_resolves_roles_and_denies_with_reasons()
    {
        var token = await TokenAsync(_c, Mikkel);
        await SendAsync(_c, HttpMethod.Post, "/api/v1/projects", token, new { id = "grants", displayName = "Grants" });
        var app = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex", token, new { displayName = "Codex", source = new { component = "codex" } });
        Assert.Equal(HttpStatusCode.Created, app.Status);
        Assert.Equal(Mikkel, app.Body!["owner"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex", token, new { displayName = "Codex" })).Status);

        var grant = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new
        {
            roles = new object[] { new { name = "chat", kind = "chat" }, new { name = "code", kind = "chat", protocols = new[] { "openai.responses" } } },
            dataBoundary = new[] { "EU" }, recording = false, context = new { projectName = "Grants" }, source = new { component = "codex" }, extensions = new { },
        });
        Assert.Equal(HttpStatusCode.OK, grant.Status);
        var g = grant.Body!;
        Assert.Equal("active", g["status"]!.GetValue<string>());
        Assert.Equal("chat-eu", g["roles"]!["chat"]!["model"]!.GetValue<string>());
        Assert.Equal("code-eu", g["roles"]!["code"]!["model"]!.GetValue<string>());
        Assert.Equal(["SE"], g["roles"]!["chat"]!["geography"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Null(g["approvalUrl"]);
        Assert.Null(g["pendingRevision"]);
        Assert.False(g["suspended"]!.GetValue<bool>());
        Assert.Equal(["key"], g["credentialKinds"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(PlatformUrl + "/openai/v1", g["inference"]!["openai"]!.GetValue<string>());
        Assert.False(g["inference"]!.AsObject().ContainsKey("anthropic"));

        var embed = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new
        {
            roles = new object[] { new { name = "embed", kind = "embedding" } }, dataBoundary = new[] { "EU" },
        });
        Assert.Equal(HttpStatusCode.OK, embed.Status);
        Assert.Equal("denied", embed.Body!["status"]!.GetValue<string>());
        Assert.Equal("protocol.unavailable", embed.Body["reasons"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("role 'embed': no platform model speaks openai.embeddings", embed.Body["reasons"]![0]!["message"]!.GetValue<string>());

        var global = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new
        {
            roles = new object[] { new { name = "chat-global" } }, dataBoundary = new[] { "EU" },
        });
        Assert.Equal("denied", global.Body!["status"]!.GetValue<string>());
        Assert.Equal("boundary.unmeetable", global.Body["reasons"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("role 'chat-global': chat-global is served in unknown, outside EU", global.Body["reasons"]![0]!["message"]!.GetValue<string>());

        var unknown = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new { roles = new object[] { new { name = "summary" } } });
        Assert.Equal("role.unknown", unknown.Body!["reasons"]![0]!["code"]!.GetValue<string>());

        var capped = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new
        {
            roles = new object[] { new { name = "chat" } }, requestedLimits = new { tokensPerMinute = 999999, tokensPerMonth = 1000 },
        });
        Assert.Equal("active", capped.Body!["status"]!.GetValue<string>());
        Assert.Equal("limits.capped", capped.Body["reasons"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(200000, capped.Body["limits"]!["tokensPerMinute"]!.GetValue<long>());
        Assert.Equal(1000, capped.Body["limits"]!["tokensPerMonth"]!.GetValue<long>());

        var stage = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/test", token, new { roles = new object[] { new { name = "chat" } } });
        Assert.Equal(HttpStatusCode.NotFound, stage.Status);
        Assert.Equal("unknown_stage", stage.Body!["code"]!.GetValue<string>());
        var invalid = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new { roles = "chat" });
        Assert.Equal((HttpStatusCode)422, invalid.Status);
        var recording = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/grants/apps/codex/stages/dev", token, new { roles = new object[] { new { name = "chat" } }, recording = true });
        Assert.Equal("recording_not_allowed", recording.Body!["code"]!.GetValue<string>());

        var get = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/grants/apps/codex/stages/dev", token);
        Assert.Equal(HttpStatusCode.OK, get.Status);
        var project = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/grants", token);
        Assert.Equal(["codex"], project.Body!["apps"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Credentials_mint_list_masked_and_revoke()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, id) = await RegisterAsync(_c, token, "creds", "codex");
        Assert.StartsWith("aip_", key);
        Assert.DoesNotContain('.', key);
        Assert.Matches("^cred_[0-9A-HJKMNP-TV-Z]{26}$", id);

        var list = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/creds/apps/codex/stages/dev/credentials", token);
        var entry = list.Body!["credentials"]![0]!;
        Assert.Equal(key[..8] + "…" + key[^4..], entry["masked"]!.GetValue<string>());
        Assert.Equal("developer", entry["holder"]!.GetValue<string>());
        Assert.Equal(Mikkel, entry["developer"]!.GetValue<string>());
        Assert.Equal("live", entry["state"]!.GetValue<string>());
        Assert.DoesNotContain(key, list.Body.ToJsonString());
        var expires = DateTimeOffset.Parse(entry["expiresAt"]!.GetValue<string>()) - DateTimeOffset.Parse(entry["createdAt"]!.GetValue<string>());
        Assert.Equal(TimeSpan.FromHours(12), expires);

        var holder = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects/creds/apps/codex/stages/dev/credentials", token, new { holder = "workload" });
        Assert.Equal("holder_mismatch", holder.Body!["code"]!.GetValue<string>());
        var commit = await SendAsync(_c, HttpMethod.Post, $"/api/v1/projects/creds/apps/codex/stages/dev/credentials/{id}/commit", token);
        Assert.Equal(HttpStatusCode.Forbidden, commit.Status);
        Assert.Equal("scope_required", commit.Body!["code"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "chat")).Status);
        var revoke = await SendAsync(_c, HttpMethod.Delete, $"/api/v1/projects/creds/apps/codex/stages/dev/credentials/{id}", token);
        Assert.Equal(HttpStatusCode.NoContent, revoke.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(_c, key, "chat")).Status);
        // The upstream key is gone too.
        var keys = await fx.Foundry.GetFromJsonAsync<JsonArray>("/_emulator/keys", Ct);
        Assert.DoesNotContain(keys!, k => k!["subscriptionId"]?.GetValue<string>() == id);
    }

    [Fact]
    public async Task Admin_verbs_need_admin_and_the_kill_switch_acts_at_once()
    {
        var mikkel = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, mikkel, "kill", "codex");
        var notAdmin = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects/kill/apps/codex/stages/dev/suspend", mikkel, new { reason = "x" });
        Assert.Equal("scope_required", notAdmin.Body!["code"]!.GetValue<string>());

        var admin = await TokenAsync(_c, Anders, "ai.admin");
        var suspended = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects/kill/apps/codex/stages/dev/suspend", admin, new { reason = "Kill-switch test by Anders Berg" });
        Assert.Equal(HttpStatusCode.OK, suspended.Status);
        Assert.True(suspended.Body!["suspended"]!.GetValue<bool>());
        var blocked = await ChatAsync(_c, key, "chat");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.Status);
        Assert.Equal("registration_suspended", blocked.Body!["error"]!["code"]!.GetValue<string>());
        // §8.10: the models list is not served while suspended either.
        var models = await SendAsync(_c, HttpMethod.Get, "/openai/v1/models", key);
        Assert.Equal(HttpStatusCode.Forbidden, models.Status);
        Assert.Equal("registration_suspended", models.Body!["error"]!["code"]!.GetValue<string>());

        var approve = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects/kill/apps/codex/stages/dev/approve", admin, new { reason = "ok" });
        Assert.Equal(HttpStatusCode.OK, approve.Status);
        var resumed = await SendAsync(_c, HttpMethod.Post, "/api/v1/projects/kill/apps/codex/stages/dev/resume", admin);
        Assert.False(resumed.Body!["suspended"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "chat")).Status);
    }

    [Fact]
    public async Task Deployers_are_stored_and_validated()
    {
        var mikkel = await TokenAsync(_c, Mikkel);
        await SendAsync(_c, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "deploy", displayName = "Deploy" });
        // §8.11 / §7.5: the owner's day-to-day develop token cannot rebind deployers.
        var refused = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/deploy/deployers", mikkel, new
        {
            bindings = new[] { new { issuer = "https://token.actions.githubusercontent.com", subject = "repo:tangkraft/deploy:*", stages = new[] { "dev" } } },
        });
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("scope_required", refused.Body!["code"]!.GetValue<string>());
        Assert.Contains("insufficient_scope", refused.Response.Headers.WwwAuthenticate.ToString());
        var token = await TokenAsync(_c, Anders, "ai.develop ai.admin");
        var put = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/deploy/deployers", token, new
        {
            bindings = new[] { new { issuer = "https://token.actions.githubusercontent.com", subject = "repo:tangkraft/deploy:*", stages = new[] { "dev" } } },
        });
        Assert.Equal(HttpStatusCode.OK, put.Status);
        var get = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/deploy/deployers", token);
        Assert.Equal("repo:tangkraft/deploy:*", get.Body!["bindings"]![0]!["subject"]!.GetValue<string>());
        var unknown = await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/deploy/deployers", token, new
        {
            bindings = new[] { new { issuer = "https://x.test", subject = "s", stages = new[] { "prod" } } },
        });
        Assert.Equal("unknown_stage", unknown.Body!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_c, HttpMethod.Put, "/api/v1/projects/deploy/apps/a/stages/dev/workloads/w", token, new { })).Status);
    }
}

[Collection(nameof(PlatformCollection))]
public sealed class DataPlaneTests(PlatformFixture fx)
{
    private readonly HttpClient _c = fx.Client;

    [Fact]
    public async Task An_apim_subscription_header_is_not_a_credential_and_is_stripped()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, token, "dp-apim", "codex");
        var withApim = await SendAsync(_c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "chat", messages = new[] { new { role = "user", content = "Say hello." } } },
            r =>
            {
                r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                r.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", "real-upstream-key-must-not-leak");
            });
        Assert.Equal(HttpStatusCode.OK, withApim.Status);
        // Alone, it is not accepted (gap G-21).
        var alone = await SendAsync(_c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "chat", messages = new[] { new { role = "user", content = "Say hello." } } },
            r => r.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", key));
        Assert.Equal(HttpStatusCode.Unauthorized, alone.Status);
    }

    [Fact]
    public async Task Chat_with_a_developer_key_echoes_the_role_and_attributes_the_call()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, id) = await RegisterAsync(_c, token, "dp-home", "codex");

        // The upstream holds a derived key, never the platform key.
        var keys = await fx.Foundry.GetFromJsonAsync<JsonArray>("/_emulator/keys", Ct);
        var mirrored = keys!.Single(k => k!["subscriptionId"]?.GetValue<string>() == id)!;
        Assert.Equal("tangkraft-ai", mirrored["customer"]!.GetValue<string>());
        Assert.Equal("dp-home", mirrored["project"]!.GetValue<string>());
        Assert.Equal("dp-home/codex/dev", mirrored["name"]!.GetValue<string>());
        Assert.Equal(Mikkel, mirrored["userPrincipal"]!.GetValue<string>());

        var (status, body, response) = await ChatAsync(_c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("chat", body!["model"]!.GetValue<string>());
        Assert.NotEmpty(body["choices"]!.AsArray());
        Assert.Equal("SE", response.Headers.GetValues("ai-platform-geography").Single());
        Assert.Equal("dp-home", response.Headers.GetValues("ai-platform-project").Single());
        Assert.Equal("codex", response.Headers.GetValues("ai-platform-app").Single());
        Assert.Equal("dev", response.Headers.GetValues("ai-platform-stage").Single());
        Assert.DoesNotContain(response.Headers, h => h.Key.StartsWith("x-foundry", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(response.Headers, h => h.Key.StartsWith("apim-", StringComparison.OrdinalIgnoreCase));

        // §9.6: the models list carries the caller context and a served geography too.
        var list = await SendAsync(_c, HttpMethod.Get, "/openai/v1/models", key);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal("dp-home", list.Response.Headers.GetValues("ai-platform-project").Single());
        Assert.Equal("codex", list.Response.Headers.GetValues("ai-platform-app").Single());
        Assert.Equal("dev", list.Response.Headers.GetValues("ai-platform-stage").Single());
        Assert.NotEmpty(list.Response.Headers.GetValues("ai-platform-geography").Single());

        // §9.2: every credential header of the table is stripped before the upstream, accepted or not.
        foreach (var h in new[] { "Authorization", "x-api-key", "api-key", "Ocp-Apim-Subscription-Key", "Cookie" })
            Assert.Contains(h, AIPlatform.Emulator.DataPlane.CredentialHeaders);

        // Other key headers work too.
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "chat-eu", header: "api-key")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "code", header: "x-api-key")).Status);

        var deny = await ChatAsync(_c, key, "gpt-4o");
        Assert.Equal(HttpStatusCode.Forbidden, deny.Status);
        Assert.Equal("model_not_allowed", deny.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("model", deny.Body["error"]!["param"]!.GetValue<string>());
        Assert.Equal("Model 'gpt-4o' is not granted to dp-home/codex (dev).", deny.Body["error"]!["message"]!.GetValue<string>());
        var wrong = await ChatAsync(_c, "aip_wrong", "chat");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
        Assert.Equal("invalid_credential", wrong.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(_c, "sk-not-ours", "chat")).Status);

        var models = await SendAsync(_c, HttpMethod.Get, "/openai/v1/models", key);
        var ids = models.Body!["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(["chat", "code", "chat-eu", "code-eu"], ids);
        Assert.Equal(PlatformUrl, models.Body["data"]![0]!["owned_by"]!.GetValue<string>());

        var usage = await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?project=dp-home&groupBy=app,platformModel", token);
        Assert.Equal(HttpStatusCode.OK, usage.Status);
        var rows = usage.Body!["rows"]!.AsArray();
        var chatRow = rows.Single(r => r!["platformModel"]!.GetValue<string>() == "chat-eu")!;
        Assert.Equal("codex", chatRow["app"]!.GetValue<string>());
        Assert.Equal(2, chatRow["requests"]!.GetValue<long>());
        Assert.True(chatRow["inputTokens"]!.GetValue<long>() > 0);
        Assert.Null(chatRow["developer"]);
        Assert.False(chatRow.AsObject().ContainsKey("developer"));
        Assert.Null(usage.Body["next"]);
        Assert.Equal(["app", "platformModel"], usage.Body["groupBy"]!.AsArray().Select(n => n!.GetValue<string>()));

        var mine = await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?project=dp-home&groupBy=developer", token);
        Assert.Equal(Mikkel, mine.Body!["rows"]![0]!["developer"]!.GetValue<string>());
        Assert.Equal((HttpStatusCode)422, (await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?groupBy=app", token)).Status);

        var summary = await SendAsync(_c, HttpMethod.Get, "/x/agentics/portal/summary", token);
        Assert.Equal(HttpStatusCode.OK, summary.Status);
        var p = summary.Body!["projects"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == "dp-home")!;
        Assert.Equal("active", p["apps"]![0]!["stages"]!["dev"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Streamed_chat_drops_the_usage_chunk_it_added_and_records_usage()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, token, "dp-stream", "app");
        var request = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/chat/completions")
        {
            Content = JsonContent.Create(new { model = "chat", stream = true, messages = new[] { new { role = "user", content = "Stream please." } } }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var response = await _c.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var events = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim()).ToList();
        Assert.Equal("data: [DONE]", events[^1]);
        var chunks = events.Where(e => e != "data: [DONE]").Select(e => JsonNode.Parse(e[6..])!).ToList();
        Assert.All(chunks, c => Assert.Equal("chat", c["model"]!.GetValue<string>()));
        Assert.DoesNotContain(chunks, c => c["choices"]!.AsArray().Count == 0);

        var usage = await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?project=dp-stream&groupBy=platformModel", token);
        var row = usage.Body!["rows"]![0]!;
        Assert.Equal(1, row["requests"]!.GetValue<long>());
        Assert.True(row["outputTokens"]!.GetValue<long>() > 0);

        // A caller that asks for usage keeps the chunk.
        var asked = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/chat/completions")
        {
            Content = JsonContent.Create(new { model = "chat", stream = true, stream_options = new { include_usage = true }, messages = new[] { new { role = "user", content = "x" } } }),
        };
        asked.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var withUsage = await (await _c.SendAsync(asked, Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"choices\":[]", withUsage);
    }

    [Fact]
    public async Task Responses_streamed_and_plain_rewrite_the_model_and_capture_usage()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, token, "dp-resp", "codex");
        var plain = await SendAsync(_c, HttpMethod.Post, "/openai/v1/responses", key, new { model = "code", input = "hello" });
        Assert.Equal(HttpStatusCode.OK, plain.Status);
        Assert.Equal("code", plain.Body!["model"]!.GetValue<string>());

        var request = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/responses")
        {
            Content = JsonContent.Create(new { model = "code", input = "hello there", stream = true }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var text = await (await _c.SendAsync(request, Ct)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("event: response.completed", text);
        Assert.DoesNotContain("\"model\":\"gpt-5.1-codex\"", text); // the fallback answer text names the deployment; fields must not
        Assert.Contains("\"model\":\"code\"", text);

        var usage = await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?project=dp-resp&groupBy=platformModel", token);
        var row = usage.Body!["rows"]![0]!;
        Assert.Equal("code-eu", row["platformModel"]!.GetValue<string>());
        Assert.Equal(2, row["requests"]!.GetValue<long>());
        Assert.True(row["inputTokens"]!.GetValue<long>() > 0 && row["outputTokens"]!.GetValue<long>() > 0);
    }

    [Fact]
    public async Task Unserved_surfaces_answer_native_404s()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, token, "dp-404", "app");
        var embeddings = await SendAsync(_c, HttpMethod.Post, "/openai/v1/embeddings", key, new { model = "chat", input = "x" });
        Assert.Equal(HttpStatusCode.NotFound, embeddings.Status);
        Assert.NotNull(embeddings.Body!["error"]);
        var anthropic = await SendAsync(_c, HttpMethod.Post, "/anthropic/v1/messages", key, new { model = "chat" });
        Assert.Equal(HttpStatusCode.NotFound, anthropic.Status);
        Assert.Equal("error", anthropic.Body!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Token_limit_answers_429_with_retry_after()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, token, "dp-tiny", "app", tier: "tiny");
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "chat")).Status);
        var (status, body, response) = await ChatAsync(_c, key, "chat");
        Assert.Equal((HttpStatusCode)429, status);
        Assert.Equal("token_limit_exceeded", body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("rate_limit_error", body["error"]!["type"]!.GetValue<string>());
        Assert.Equal("tokensPerMinute", response.Headers.GetValues("ai-platform-limit").Single());
        Assert.InRange(int.Parse(response.Headers.GetValues("Retry-After").Single()), 1, 60);
    }
}

public sealed class PersistenceTests : IAsyncLifetime
{
    private readonly PlatformFixture _fx = new();

    public ValueTask InitializeAsync() => _fx.InitializeAsync();
    public ValueTask DisposeAsync() => _fx.DisposeAsync();

    [Fact]
    public async Task Logins_projects_and_keys_survive_a_restart_and_seeds_are_create_if_missing()
    {
        const string seeds = """
            [{ "id": "kundeservice", "displayName": "Kundeservice", "tier": "standard", "owner": "anders.berg@tangkraft.test",
               "members": ["mikkel.lund@tangkraft.test"], "roleMapping": { "chat": "chat-small-eu" },
               "apps": [{ "id": "support", "displayName": "Support", "stage": "dev", "request": { "roles": [{ "name": "chat" }], "dataBoundary": ["EU"] } }] }]
            """;
        var dir = PlatformFixture.NewDataDir();
        var first = _fx.CreatePlatform(PlatformFixture.Seed(extraSeedProjects: seeds), dir).CreateClient();
        var login = await SignInAsync(first, Mikkel);
        var token = login["access_token"]!.GetValue<string>();
        var (_, key, _) = await RegisterAsync(first, token, "home", "codex");

        var seeded = await SendAsync(first, HttpMethod.Get, "/api/v1/projects/kundeservice/apps/support/stages/dev", token);
        Assert.Equal(HttpStatusCode.OK, seeded.Status);
        Assert.Equal("chat-small-eu", seeded.Body!["roles"]!["chat"]!["model"]!.GetValue<string>());
        Assert.Equal(60000, seeded.Body["limits"]!["tokensPerMinute"]!.GetValue<long>());
        var me = await SendAsync(first, HttpMethod.Get, "/api/v1/me", token);
        Assert.Contains(me.Body!["projects"]!.AsArray(), p => p!["id"]!.GetValue<string>() == "kundeservice" && p["membership"]!.GetValue<string>() == "member");

        // Runtime change to a seeded project must survive re-seeding.
        var admin = await TokenAsync(first, Anders, "ai.admin");
        await SendAsync(first, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/support/stages/dev/suspend", admin, new { reason = "test" });

        var second = _fx.CreatePlatform(PlatformFixture.Seed(extraSeedProjects: seeds), dir).CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(second, HttpMethod.Get, "/api/v1/me", token)).Status);
        var refreshed = await PostFormAsync(second, "/idp/token", new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = "aip-cli", ["refresh_token"] = login["refresh_token"]!.GetValue<string>(),
        });
        Assert.Equal(HttpStatusCode.OK, refreshed.Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(second, key, "chat")).Status);
        var again = await SendAsync(second, HttpMethod.Get, "/api/v1/projects/kundeservice/apps/support/stages/dev", token);
        Assert.True(again.Body!["suspended"]!.GetValue<bool>());
        Assert.True(File.Exists(Path.Combine(dir, "usage.jsonl")));
        Assert.True(File.Exists(Path.Combine(dir, "signing-key.json")));
    }
}
