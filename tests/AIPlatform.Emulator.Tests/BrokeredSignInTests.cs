using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.MicrosoftTenant;
using Aspire.Hosting.MicrosoftTenant.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// Brokered sign-in (spec §7.2, contracts C§3.5b) against the real MicrosoftTenant emulator on a
/// TestServer: the platform runs the device flow, the person signs in at the tenant, and the
/// tenant's own tokens work on L2.
/// </summary>
public sealed class BrokeredSignInTests : IAsyncLifetime
{
    private const string TenantUrl = "http://localhost:7365";
    private const string TenantId = "7c1e0000-0000-4000-8000-000000000001";
    private const string CliClient = "7c1e0000-0000-4000-8000-0000000000c1";
    private const string PortalClient = "7c1e0000-0000-4000-8000-0000000000c2";
    private const string Issuer = TenantUrl + "/" + TenantId + "/v2.0";
    private const string Audience = "api://localhost:7300/ai";
    private const string Develop = Audience + "/ai.develop";
    private const string Admin = Audience + "/ai.admin";

    private readonly PlatformFixture _fixture = new();
    private WebApplication? _tenant;
    private WebApplicationFactory<Program> _platform = null!;
    private WebApplicationFactory<Program>? _second;
    private JsonObject _seed = null!;
    private HttpClient _client = null!;
    private HttpClient _tenantClient = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["MICROSOFT_TENANT_PUBLIC_URL"] = TenantUrl;
        builder.Configuration["MICROSOFT_TENANT_ALLOW_UNKNOWN_USERS"] = "false";
        builder.Configuration["MICROSOFT_TENANT_SEED_JSON"] = JsonSerializer.Serialize(new MicrosoftTenantSeed("tangkraft.test", TenantId,
            [new("Tangkraft AI · developer tools", CliClient, null) { AllowPublicClient = true },
             new("Tangkraft AI · Home", PortalClient, null) { AllowPublicClient = true }],
            [new(MicrosoftTenantState.ObjectIdFor(Mikkel), "Mikkel Lund", Mikkel, []),
             new(MicrosoftTenantState.ObjectIdFor(Anders), "Anders Berg", Anders, ["Platform.Admin"])]));
        builder.Services.AddMicrosoftTenantEmulator(builder.Configuration);
        _tenant = builder.Build();
        _tenant.UseMicrosoftTenantBrowserAccess();
        _tenant.MapMicrosoftTenantEmulator();
        await _tenant.StartAsync();
        _tenantClient = _tenant.GetTestClient();

        var seed = JsonNode.Parse(Seed(dataDir: NewDataDir()))!.AsObject();
        seed["signIn"] = new JsonObject
        {
            ["issuer"] = Issuer, ["clientId"] = CliClient, ["portalClientId"] = PortalClient,
            ["adminRole"] = "Platform.Admin", ["displayName"] = "Tangkraft sign-in",
        };
        seed["branding"] = new JsonObject
        {
            ["accentColor"] = "#0b6a0b", ["backgroundColor"] = "red;}body{display:none",
            ["logo"] = "data:image/svg+xml;base64,PHN2Zy8+", ["backgroundImage"] = "javascript:alert(1)",
            ["note"] = "Fictional demo <b>only</b>",
        };
        _seed = seed;
        _platform = Platform(seed);
        _client = _platform.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private WebApplicationFactory<Program> Platform(JsonObject seed)
    {
        var tenantHandler = _tenant!.GetTestServer().CreateHandler();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed.ToJsonString());
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _fixture.FoundryHandler);
                s.AddHttpClient("signin").ConfigurePrimaryHttpMessageHandler(() => tenantHandler);
            });
            b.ConfigureLogging(l => l.ClearProviders());
        });
    }

    public async ValueTask DisposeAsync()
    {
        _platform.Dispose();
        _second?.Dispose();
        if (_tenant is not null) await _tenant.DisposeAsync();
        await _fixture.DisposeAsync();
    }

    private async Task<(JsonObject Code, string Verifier)> DeviceCodeAsync(string scope = Develop)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await PostFormAsync(_client, "/oauth/device/code", new()
        {
            ["client_id"] = CliClient, ["scope"] = scope, ["resource"] = PlatformUrl,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        });
        Assert.Equal(HttpStatusCode.OK, code.Status);
        return (code.Body, verifier);
    }

    private Task<(HttpStatusCode Status, JsonObject Body)> PollAsync(JsonObject code, string verifier) =>
        PostFormAsync(_client, "/oauth/token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = CliClient,
            ["device_code"] = code["device_code"]!.GetValue<string>(), ["resource"] = PlatformUrl, ["code_verifier"] = verifier,
        });

    private async Task<JsonObject> SignInHeadlessAsync(string username, string scope = Develop)
    {
        var (code, verifier) = await DeviceCodeAsync(scope);
        var approve = await _client.PostAsJsonAsync("/x/agentics/demo/device/approve",
            new { userCode = code["user_code"]!.GetValue<string>(), username }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        var token = await PollAsync(code, verifier);
        Assert.Equal(HttpStatusCode.OK, token.Status);
        return token.Body;
    }

    private static JsonObject Claims(string jwt) => JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(Pad(jwt.Split('.')[1]))))!.AsObject();

    private static string Pad(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
    }

    [Fact]
    public async Task Discovery_states_the_brokered_shape_and_the_built_in_source_is_gone()
    {
        var (status, body, _) = await SendAsync(_client, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.Equal(HttpStatusCode.OK, status);
        var auth = body!["auth"]!;
        Assert.Equal(Issuer, auth["issuer"]!.GetValue<string>());
        Assert.True(auth["brokered"]!.GetValue<bool>());
        Assert.Equal(PlatformUrl + "/oauth/device/code", auth["deviceAuthorizationEndpoint"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/oauth/token", auth["tokenEndpoint"]!.GetValue<string>());
        Assert.Equal(CliClient, auth["clientId"]!.GetValue<string>());
        Assert.Equal(Audience, auth["audience"]!.GetValue<string>());
        Assert.Equal(PlatformUrl, auth["resource"]!.GetValue<string>());
        Assert.Equal(Develop, auth["scopes"]!["develop"]!.GetValue<string>());
        Assert.Equal(Admin, auth["scopes"]!["admin"]!.GetValue<string>());

        using var idp = await _client.GetAsync("/idp/.well-known/openid-configuration", Ct);
        Assert.Equal(HttpStatusCode.NotFound, idp.StatusCode);
    }

    [Fact]
    public async Task Headless_approval_signs_in_at_the_tenant_and_the_tenant_token_works_on_L2()
    {
        var tokens = await SignInHeadlessAsync(Mikkel);
        var access = tokens["access_token"]!.GetValue<string>();
        var claims = Claims(access);
        Assert.Equal(Issuer, claims["iss"]!.GetValue<string>()); // the provider's own token (§7.2)
        Assert.Equal(Audience, claims["aud"]!.GetValue<string>());
        Assert.Equal("ai.develop", claims["scp"]!.GetValue<string>());
        Assert.NotNull(tokens["refresh_token"]);

        var (status, me, _) = await SendAsync(_client, HttpMethod.Get, "/api/v1/me", access);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Mikkel, me!["username"]!.GetValue<string>());
        Assert.Equal("Mikkel Lund", me["name"]!.GetValue<string>());
        Assert.Equal(Issuer, me["issuer"]!.GetValue<string>());
        Assert.Equal(["develop"], me["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));

        // The same token is spent once.
        var (code, verifier) = await DeviceCodeAsync();
        Assert.Equal("authorization_pending", (await PollAsync(code, verifier)).Body["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Admin_needs_the_scope_and_the_tenant_role()
    {
        var anders = (await SignInHeadlessAsync(Anders, $"{Develop} {Admin}"))["access_token"]!.GetValue<string>();
        var (_, me, _) = await SendAsync(_client, HttpMethod.Get, "/api/v1/me", anders);
        Assert.Equal(["admin", "develop"], me!["scopes"]!.AsArray().Select(s => s!.GetValue<string>()));

        var (code, verifier) = await DeviceCodeAsync($"{Develop} {Admin}");
        var refused = await _client.PostAsJsonAsync("/x/agentics/demo/device/approve",
            new { userCode = code["user_code"]!.GetValue<string>(), username = Mikkel }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("access_denied", (await PollAsync(code, verifier)).Body["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Refresh_goes_through_the_broker_and_keeps_the_refresh_token()
    {
        var tokens = await SignInHeadlessAsync(Mikkel);
        var refresh = tokens["refresh_token"]!.GetValue<string>();
        var (status, body) = await PostFormAsync(_client, "/oauth/token", new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = CliClient, ["refresh_token"] = refresh, ["resource"] = PlatformUrl,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(refresh, body["refresh_token"]!.GetValue<string>());
        var (meStatus, _, _) = await SendAsync(_client, HttpMethod.Get, "/api/v1/me", body["access_token"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, meStatus);

        var (bad, error) = await PostFormAsync(_client, "/oauth/token", new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = CliClient, ["refresh_token"] = "nope", ["resource"] = PlatformUrl,
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Equal("invalid_grant", error["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_browser_path_goes_verification_page_tenant_callback()
    {
        var (code, verifier) = await DeviceCodeAsync();
        var userCode = code["user_code"]!.GetValue<string>();
        Assert.Equal(PlatformUrl + "/oauth/device?user_code=" + userCode, code["verification_uri_complete"]!.GetValue<string>());

        using var page = await _client.GetAsync($"/oauth/device?user_code={userCode}", Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Contains(userCode, html);
        Assert.Contains("Continue to Tangkraft sign-in", html);
        // Who asks for what, and when to stop, before the person is sent on to the tenant (spec §8.22).
        Assert.Contains($"<strong>{CliClient}</strong> asks to sign in as you", html);
        Assert.Contains(Develop, html);
        Assert.Contains("If you did not start a device sign-in yourself, stop here", html);
        Assert.Contains("color-scheme: light", html);
        Assert.DoesNotContain("prefers-color-scheme: dark", html);
        // The page wears the configured branding, and drops what would not be safe in CSS or HTML.
        Assert.Contains("--accent:#0b6a0b", html);
        Assert.Contains("src=\"data:image/svg+xml;base64,PHN2Zy8+\"", html);
        Assert.Contains("Fictional demo &lt;b&gt;only&lt;/b&gt;", html);
        Assert.DoesNotContain("display:none", html);
        Assert.DoesNotContain("javascript:", html);

        using var go = await _client.PostAsync("/oauth/device", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_code"] = userCode, ["decision"] = "continue",
        }), Ct);
        Assert.Equal(HttpStatusCode.Redirect, go.StatusCode);
        var authorize = go.Headers.Location!;
        Assert.StartsWith($"{TenantUrl}/{TenantId}/oauth2/v2.0/authorize?", authorize.ToString());
        Assert.Contains("client_id=" + CliClient, authorize.Query);

        // The person at the tenant's own sign-in page.
        var local = authorize.PathAndQuery;
        using var tenantPage = await _tenantClient.GetAsync(local, Ct);
        Assert.Contains("data-email=\"" + Mikkel + "\"", await tenantPage.Content.ReadAsStringAsync(Ct));
        using var picked = await _tenantClient.PostAsync(local, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["subject"] = MicrosoftTenantState.ObjectIdFor(Mikkel),
        }), Ct);
        Assert.Equal(HttpStatusCode.Redirect, picked.StatusCode);
        var callback = picked.Headers.Location!;
        Assert.StartsWith(PlatformUrl + "/oauth/callback?", callback.ToString());

        using var done = await _client.GetAsync(callback.PathAndQuery, Ct);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Contains("Mikkel Lund", await done.Content.ReadAsStringAsync(Ct));

        var token = await PollAsync(code, verifier);
        Assert.Equal(HttpStatusCode.OK, token.Status);
        Assert.Equal(Mikkel, Claims(token.Body["access_token"]!.GetValue<string>())["preferred_username"]!.GetValue<string>());
    }

    [Fact]
    public async Task Agent_setup_waits_for_the_operators_loopback_addresses_and_then_uses_the_tenants_tokens()
    {
        // The test tenant's platform lists none: nobody knows whether the tenant has any registered.
        Assert.False((await SendAsync(_client, HttpMethod.Get, "/.well-known/ai-platform")).Body!.AsObject().ContainsKey("agentSetup"));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_client, HttpMethod.Get, "/.well-known/agent-setup")).Status);

        var seed = _seed.DeepClone().AsObject();
        seed["dataDir"] = NewDataDir();
        seed["signIn"]!["loopbackRedirectUris"] = new JsonArray("http://localhost:51789");
        seed["seedProjects"] = JsonNode.Parse($$"""[ { "id": "service-desk", "displayName": "Service desk", "owner": "{{Mikkel}}" } ]""");
        _second = Platform(seed);
        var client = _second.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var service = (await SendAsync(client, HttpMethod.Get, "/.well-known/agent-setup")).Body!;
        var redirectUri = Assert.Single(service["loopback_redirect_uris"]!.AsArray())!.GetValue<string>();
        Assert.Equal("http://localhost:51789", redirectUri);
        var metadata = (await SendAsync(client, HttpMethod.Get, "/.well-known/oauth-protected-resource")).Body!;
        Assert.Equal([Issuer], metadata["authorization_servers"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(CliClient, metadata["client_id"]!.GetValue<string>());
        Assert.Equal([Develop, "offline_access"], metadata["scopes_supported"]!.AsArray().Select(x => x!.GetValue<string>()));

        // The code grant at the tenant itself, with the resource indicator an Agent Setup client sends.
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var authorize = $"/{TenantId}/oauth2/v2.0/authorize?client_id={CliClient}&response_type=code&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + $"&scope={Uri.EscapeDataString(Develop + " offline_access")}&resource={Uri.EscapeDataString(PlatformUrl)}"
            + $"&code_challenge={Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))}&code_challenge_method=S256";
        using var picked = await _tenantClient.PostAsync(authorize, new FormUrlEncodedContent(new Dictionary<string, string> { ["email"] = Mikkel }), Ct);
        var token = await PostFormAsync(_tenantClient, $"/{TenantId}/oauth2/v2.0/token", new()
        {
            ["grant_type"] = "authorization_code", ["client_id"] = CliClient, ["code"] = System.Web.HttpUtility.ParseQueryString(picked.Headers.Location!.Query)["code"]!,
            ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier, ["resource"] = PlatformUrl,
        });
        Assert.Equal(HttpStatusCode.OK, token.Status);
        var access = token.Body["access_token"]!.GetValue<string>();

        var profiles = (await SendAsync(client, HttpMethod.Get, "/agent-setup/v1/profiles", access)).Body!;
        Assert.Equal("service-desk", profiles["default"]!.GetValue<string>());
        var credential = await SendAsync(client, HttpMethod.Post, "/agent-setup/v1/service-desk/credential", access, new { });
        Assert.Equal(HttpStatusCode.OK, credential.Status);
        var answer = await SendAsync(client, HttpMethod.Post, "/openai/v1/responses", credential.Body!["value"]!.GetValue<string>(), new { model = "code", input = "Say hello." });
        Assert.Equal(HttpStatusCode.OK, answer.Status);
    }

    [Fact]
    public void Loopback_addresses_that_are_not_loopback_stop_the_platform_at_start()
    {
        var owned = new List<IDisposable>();
        var error = StartFailure(() =>
        {
            var seed = _seed.DeepClone().AsObject();
            seed["dataDir"] = NewDataDir();
            seed["signIn"]!["loopbackRedirectUris"] = new JsonArray("http://tools.tangkraft.test:51789");
            return Platform(seed);
        }, owned);
        foreach (var o in owned) o.Dispose();
        Assert.Contains("signIn.loopbackRedirectUris", error.ToString());
    }

    [Fact]
    public async Task Tokens_for_another_audience_or_from_the_built_in_source_are_refused()
    {
        // A tenant token for Microsoft Graph, not for the platform's API.
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorize = $"/{TenantId}/oauth2/v2.0/authorize?client_id={CliClient}&response_type=code&redirect_uri=http%3A%2F%2Flocalhost%3A9%2Fcb&scope=openid%20User.Read&code_challenge={challenge}&code_challenge_method=S256";
        using var picked = await _tenantClient.PostAsync(authorize, new FormUrlEncodedContent(new Dictionary<string, string> { ["email"] = Mikkel }), Ct);
        var code = System.Web.HttpUtility.ParseQueryString(picked.Headers.Location!.Query)["code"]!;
        using var redeem = await _tenantClient.PostAsync($"/{TenantId}/oauth2/v2.0/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = CliClient, ["code"] = code,
            ["redirect_uri"] = "http://localhost:9/cb", ["code_verifier"] = verifier,
        }), Ct);
        var graph = JsonNode.Parse(await redeem.Content.ReadAsStringAsync(Ct))!["access_token"]!.GetValue<string>();
        var (status, problem, _) = await SendAsync(_client, HttpMethod.Get, "/api/v1/me", graph);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains("audience", problem!["detail"]!.GetValue<string>());

        // A token from an unbrokered platform's /idp is signed with a key the provider does not publish.
        var builtIn = await TokenAsync(_fixture.Client, Mikkel);
        (status, _, _) = await SendAsync(_client, HttpMethod.Get, "/api/v1/me", builtIn);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task The_tenant_token_endpoint_answers_a_browser()
    {
        using var preflight = new HttpRequestMessage(HttpMethod.Options, $"/{TenantId}/oauth2/v2.0/token");
        preflight.Headers.Add("Origin", "http://localhost:7373");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        using var answer = await _tenantClient.SendAsync(preflight, Ct);
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.Equal("http://localhost:7373", answer.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Unknown_scopes_and_clients_are_refused_at_device_code()
    {
        var (status, body) = await PostFormAsync(_client, "/oauth/device/code", new() { ["client_id"] = CliClient, ["scope"] = "ai.develop", ["resource"] = PlatformUrl });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_scope", body["error"]!.GetValue<string>());
        (status, body) = await PostFormAsync(_client, "/oauth/device/code", new() { ["client_id"] = "aip-cli", ["scope"] = Develop, ["resource"] = PlatformUrl });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("invalid_client", body["error"]!.GetValue<string>());
    }
}
