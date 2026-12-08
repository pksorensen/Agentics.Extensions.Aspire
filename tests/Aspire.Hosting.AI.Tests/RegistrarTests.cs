using System.Text.Json.Nodes;
using Aspire.Hosting.AI;

namespace Aspire.Hosting.AI.Tests;

public sealed class RegistrarTests : IAsyncLifetime
{
    private FakePlatform _platform = null!;
    private AIPlatformTokenCache _cache = null!;
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, ".local", "reg-" + Guid.NewGuid().ToString("N")[..8]);

    public async ValueTask InitializeAsync()
    {
        _platform = await FakePlatform.StartAsync();
        _cache = new AIPlatformTokenCache(_root);
    }

    public async ValueTask DisposeAsync()
    {
        await _platform.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private AIPlatformRegistrar Registrar() => new(_platform.Client, _cache);

    internal static RegistrationSpec Spec(Action<AIRegistrationBuilder>? configure = null, string project = "home", string resource = "home")
    {
        var b = new AIRegistrationBuilder();
        configure?.Invoke(b);
        return new RegistrationSpec(resource, project, b.AppId ?? AIPlatformIds.Slug(resource)!, b.StageId, b.BindingName,
            b.EffectiveRoles, b.EffectiveDefaultRole, b.EffectiveFamilies, b);
    }

    private Task SignInAsync(string accessToken = "at-valid", DateTimeOffset? expiresAt = null) =>
        _cache.UpdateAsync(FakePlatform.Origin, d =>
        {
            d["pinned"] = new JsonObject { ["issuer"] = $"{FakePlatform.Origin}/idp", ["audience"] = FakePlatform.Origin, ["clientId"] = "aip-cli" };
            d["login"] = new JsonObject
            {
                ["username"] = "mikkel.lund@tangkraft.test",
                ["name"] = "Mikkel Lund",
                ["scope"] = "ai.develop",
                ["accessToken"] = accessToken,
                ["accessTokenExpiresAt"] = AIPlatformTokenCache.Format(expiresAt ?? DateTimeOffset.UtcNow.AddHours(1)),
                ["refreshToken"] = "aipr_ok",
                ["obtainedAt"] = AIPlatformTokenCache.Format(DateTimeOffset.UtcNow),
            };
        });

    [Fact]
    public async Task No_sign_in_is_login_required_with_the_exact_command()
    {
        var outcome = await Registrar().RegisterAsync("http://localhost:7300/", Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.LoginRequired, outcome.Status);
        Assert.Equal("Sign in: pks ai login http://localhost:7300", outcome.Message);
        Assert.DoesNotContain(_platform.Calls, c => c.Contains("/api/v1"));
    }

    [Fact]
    public async Task Missing_project_waits_with_the_create_command()
    {
        await SignInAsync();
        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.ProjectMissing, outcome.Status);
        Assert.Equal("Create the project: pks ai project create \"Home\" --id home", outcome.Message);
    }

    [Fact]
    public async Task Active_grant_mints_once_caches_and_reuses_the_key()
    {
        await SignInAsync();
        _platform.Projects.Add("home");
        var spec = Spec(r => r.Role("chat").Role("chat-small"));

        var first = await Registrar().RegisterAsync(FakePlatform.Origin, spec, TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Active, first.Status);
        Assert.Equal("home/home (dev): chat → chat-eu, chat-small → chat-small-eu", first.Message);
        Assert.False(first.Result!.KeyReused);
        Assert.Equal("http://localhost:7373", first.Result.Portal);
        Assert.Equal(1, _platform.Mints);

        // The request bodies of contracts C§6 steps 2–3.
        Assert.Equal("home", _platform.LastAppRequest!["displayName"]!.GetValue<string>());
        Assert.Equal("home", _platform.LastAppRequest["source"]!["component"]!.GetValue<string>());
        var stage = _platform.LastStageRequest!;
        Assert.Equal(["chat", "chat-small"], stage["roles"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()));
        Assert.Equal("EU", stage["dataBoundary"]![0]!.GetValue<string>());
        Assert.False(stage["recording"]!.GetValue<bool>());
        Assert.Equal("Home", stage["context"]!["projectName"]!.GetValue<string>());

        var cached = AIPlatformTokenCache.GetKey(_cache.Read(FakePlatform.Origin), "home/home/dev");
        Assert.Equal(first.Result.Key, cached!.Key);

        var second = await Registrar().RegisterAsync(FakePlatform.Origin, spec, TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Active, second.Status);
        Assert.True(second.Result!.KeyReused);
        Assert.Equal(first.Result.Key, second.Result.Key);
        Assert.Equal(1, _platform.Mints);
    }

    [Fact]
    public async Task A_rejected_cached_key_is_replaced()
    {
        await SignInAsync();
        _platform.Projects.Add("home");
        var first = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        _platform.RevokedKeys.Add(first.Result!.Key);

        var second = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Active, second.Status);
        Assert.NotEqual(first.Result.Key, second.Result!.Key);
        Assert.Equal(2, _platform.Mints);
    }

    [Fact]
    public async Task An_expiring_token_is_refreshed_and_written_back()
    {
        await SignInAsync("at-stale", DateTimeOffset.UtcNow.AddSeconds(30));
        _platform.Projects.Add("home");

        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Active, outcome.Status);
        Assert.Equal(1, _platform.Refreshes);
        var login = AIPlatformTokenCache.GetLogin(_cache.Read(FakePlatform.Origin))!;
        Assert.Equal("at-refreshed-1", login.AccessToken);
        Assert.Equal("aipr_ok", login.RefreshToken); // not rotated (gap G-17)
        Assert.True(login.AccessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(50));
    }

    [Fact]
    public async Task A_revoked_token_and_failed_refresh_is_login_required()
    {
        await SignInAsync("at-revoked");
        _platform.RefreshToken = "aipr_other";
        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.LoginRequired, outcome.Status);
        Assert.Equal("Sign-in expired: pks ai login http://localhost:7300", outcome.Message);
    }

    [Fact]
    public async Task A_202_active_grant_with_a_pending_revision_is_active_and_names_the_approval()
    {
        await SignInAsync();
        _platform.Projects.Add("home");
        _platform.PendingRevision = new JsonObject { ["revision"] = 2, ["approvalUrl"] = $"{FakePlatform.Origin}/approve/2" };
        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Active, outcome.Status);
        Assert.Contains("waits for approval: http://localhost:7300/approve/2", outcome.Message);
        Assert.NotNull(outcome.Result);
    }

    [Fact]
    public async Task Discovery_redirect_contract_major_resource_and_cleartext_are_refused()
    {
        await SignInAsync();
        _platform.Projects.Add("home");
        var ct = TestContext.Current.CancellationToken;

        _platform.DiscoveryRedirect = "http://localhost:9999/.well-known/ai-platform";
        var redirected = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), ct);
        Assert.Equal(RegistrationStatus.Failed, redirected.Status);
        Assert.Contains("redirected", redirected.Message);
        _platform.DiscoveryRedirect = null;

        _platform.ContractOverride = "ai-platform/10";
        Assert.Equal(RegistrationStatus.Failed, (await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), ct)).Status);
        _platform.ContractOverride = "ai-platform/1.2";
        Assert.Equal(RegistrationStatus.Active, (await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), ct)).Status);
        _platform.ContractOverride = "ai-platform/1";

        _platform.AuthResourceOverride = "http://evil.test";
        var resource = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), ct);
        Assert.Equal(RegistrationStatus.Failed, resource.Status);
        Assert.Contains("auth.resource", resource.Message);
        _platform.AuthResourceOverride = null;

        var cleartext = await Registrar().RegisterAsync("http://ai.tangkraft.test", Spec(), ct);
        Assert.Equal(RegistrationStatus.Failed, cleartext.Status);
        Assert.Contains("http is only allowed for loopback", cleartext.Message);
        Assert.Equal("http://127.0.0.1:7300", AIPlatformTokenCache.RequireSecureOrLoopback("http://127.0.0.1:7300/"));
        Assert.Equal("https://ai.tangkraft.test", AIPlatformTokenCache.RequireSecureOrLoopback("https://ai.tangkraft.test"));
    }

    [Fact]
    public async Task Denied_and_pending_grants_are_reported()
    {
        await SignInAsync();
        _platform.Projects.Add("home");

        _platform.GrantStatus = "denied";
        var denied = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(r => r.Role("chat-global")), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Denied, denied.Status);
        Assert.Contains("outside EU", denied.Message);

        _platform.GrantStatus = "pending";
        var pending = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Pending, pending.Status);
        Assert.Equal("Waiting for approval: http://localhost:7300/approve/1", pending.Message);
        Assert.Equal(0, _platform.Mints);
    }

    [Fact]
    public async Task Anthropic_without_a_messages_role_is_denied()
    {
        await SignInAsync();
        _platform.Projects.Add("home");
        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(r => r.Families("openai", "anthropic")), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Denied, outcome.Status);
        Assert.Equal("anthropic.messages is not offered by this platform.", outcome.Message);
    }

    [Fact]
    public async Task Azure_on_http_is_denied()
    {
        await SignInAsync();
        _platform.Projects.Add("home");
        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(r => r.Families("azure")), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Denied, outcome.Status);
    }

    [Fact]
    public async Task A_platform_id_that_is_not_the_fetched_origin_is_refused()
    {
        _platform.PlatformIdOverride = "http://evil.test";
        await SignInAsync();
        var outcome = await Registrar().RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.Failed, outcome.Status);
        Assert.Contains("not the fetched origin", outcome.Message);
    }

    [Fact]
    public async Task An_unreachable_platform_is_waiting()
    {
        var registrar = new AIPlatformRegistrar(new HttpClient(new RefusingHandler()), _cache);
        var outcome = await registrar.RegisterAsync(FakePlatform.Origin, Spec(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistrationStatus.WaitingForPlatform, outcome.Status);
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused (localhost:7300)");
    }
}
