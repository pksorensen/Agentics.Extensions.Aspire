using System.Net;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;
using Aspire.Hosting.MicrosoftTenant.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Hosting.MicrosoftTenant.Tests;

/// <summary>
/// The sign-in page in its three branding modes, rendered by the real emulator
/// endpoints from the environment the real resource builder produces.
/// </summary>
public sealed class SignInPageTests
{
    private const string TenantId = "11111111-2222-4333-8444-555555555555";
    private const string ClientId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string Domain = "contoso.test";
    private static readonly string LogoPath = Path.Combine(AppContext.BaseDirectory, "branding", "logo.svg");

    [Fact]
    public async Task Default_branding_shows_the_agentics_mark_and_footer()
    {
        var html = await RenderAsync(_ => { });

        Assert.Contains("<title>Sign in — Entra ID Emulator</title>", html);
        Assert.Contains("<h1>Pick an account</h1>", html);
        Assert.Contains("<footer class=\"foot\">", html);
        Assert.Contains("Agentics</span>", html);
        Assert.Contains("aria-label=\"Agentics\"", html);
        Assert.Contains(Domain, html);
        Assert.Contains("Emulated sign-in · no password", html);
        Assert.Contains("No MFA, no consent — local development only.", html);
        // The layout is Entra's; the brand never is.
        Assert.DoesNotContain("microsoft", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Company_branding_shows_the_logo_colours_and_text_and_keeps_the_footer()
    {
        var html = await RenderAsync(tenant => tenant.WithCompanyBranding(b =>
        {
            b.Logo = LogoPath;
            b.AccentColor = "#081632";
            b.BackgroundColor = "#f1f5f9";
            b.SignInText = "Use your <work> account";
        }));

        var logo = $"data:image/svg+xml;base64,{Convert.ToBase64String(File.ReadAllBytes(LogoPath))}";
        Assert.Contains($"<div class=\"banner\"><img class=\"logo\" src=\"{logo}\"", html);
        Assert.Contains("--accent: #081632;", html);
        Assert.Contains("background: #f1f5f9;", html);
        Assert.Contains("<p class=\"signin-text\">Use your &lt;work&gt; account</p>", html);
        // The company logo replaces the header mark; the footer stays.
        Assert.DoesNotContain("<span class=\"product\">", html);
        Assert.Contains("<footer class=\"foot\">", html);
        Assert.Contains("Emulated sign-in · no password", html);
    }

    [Fact]
    public async Task A_dark_background_gets_a_light_footer()
    {
        var html = await RenderAsync(tenant => tenant.WithCompanyBranding(b =>
        {
            b.BackgroundColor = "#081632";
            b.BackgroundImage = LogoPath;
        }));

        Assert.Contains("<footer class=\"foot on-dark\">", html);
        Assert.Contains("background: #081632 url(\"data:image/svg+xml;base64,", html);
    }

    [Fact]
    public async Task Without_agentics_branding_has_no_agentics_anywhere_but_keeps_the_safety_line()
    {
        var html = await RenderAsync(tenant => tenant.WithoutAgenticsBranding());

        Assert.DoesNotContain("agentics", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("class=\"banner\"", html);
        Assert.DoesNotContain("<footer", html);
        Assert.Contains("Emulated sign-in · no password", html);
        Assert.Contains("<h1>Pick an account</h1>", html);
    }

    [Fact]
    public async Task Without_agentics_branding_keeps_a_company_logo()
    {
        var html = await RenderAsync(tenant => tenant
            .WithCompanyBranding(b => b.Logo = LogoPath)
            .WithoutAgenticsBranding());

        Assert.DoesNotContain("agentics", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<img class=\"logo\" src=\"data:image/svg+xml;base64,", html);
        Assert.Contains("Emulated sign-in · no password", html);
    }

    [Fact]
    public async Task Signed_out_page_follows_the_branding_too()
    {
        using var server = await StartAsync(tenant => tenant.WithoutAgenticsBranding());
        var html = await server.CreateClient().GetStringAsync($"/{TenantId}/oauth2/v2.0/logout");

        Assert.DoesNotContain("agentics", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Emulated sign-in · no password", html);
    }

    [Fact]
    public async Task Every_test_hook_other_repositories_drive_is_still_rendered()
    {
        var html = await RenderAsync(_ => { });

        Assert.Contains("data-testid=\"sign-in-as\" data-email=\"anne.holm@contoso.test\"", html);
        Assert.Contains("data-testid=\"sign-in-as\" data-email=\"bo.berg@contoso.test\"", html);
        Assert.Contains("<span class=\"title\" data-testid=\"sign-in-as-title\">Platform owner</span>", html);
        Assert.Contains("name=\"subject\"", html);
        Assert.Contains("data-testid=\"sign-in-other\"", html);
        Assert.Contains("name=\"email\" data-testid=\"other-email\"", html);
        Assert.Contains("name=\"displayName\" data-testid=\"other-name\"", html);
        Assert.Contains("name=\"roles\" value=\"Platform.Admin\" data-testid=\"other-role\" data-role=\"Platform.Admin\"", html);
        Assert.Contains("data-testid=\"sign-in-other-submit\"", html);
        // Served open; only the page script closes it, and not under automation —
        // suites fill other-email without clicking the row first.
        Assert.Contains("<details class=\"another\" open>", html);
        // Forms post to the page's own address, query included.
        Assert.DoesNotContain("action=", html);
        // Roles moved off the card into the row's tooltip.
        Assert.Contains("title=\"Directory roles: Platform.Admin\"", html);
        Assert.Contains("title=\"No directory roles\"", html);
    }

    [Fact]
    public async Task A_submit_without_a_person_shows_the_error()
    {
        using var server = await StartAsync(_ => { });
        var response = await server.CreateClient().PostAsync(AuthorizeUrl, new FormUrlEncodedContent([]));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("data-testid=\"signin-error\">Pick a person, or type an email address.</p>", html);
        // An error keeps "Use another account" open for the retry.
        Assert.Contains("<details class=\"another\" open data-keep-open>", html);
    }

    [Fact]
    public async Task Without_unknown_users_there_is_no_other_account_row()
    {
        var html = await RenderAsync(_ => { }, allowUnknownUsers: false);

        Assert.DoesNotContain("sign-in-other", html);
        Assert.DoesNotContain("Use another account", html);
        Assert.Contains("data-testid=\"sign-in-as\"", html);
    }

    [Fact]
    public void A_colour_that_is_not_a_colour_is_refused()
    {
        var tenant = NewTenant();
        Assert.Throws<ArgumentException>(() =>
            tenant.WithCompanyBranding(b => b.AccentColor = "red; } body { display: none"));
    }

    [Fact]
    public void A_missing_logo_fails_at_build_time()
    {
        var tenant = NewTenant();
        Assert.Throws<FileNotFoundException>(() =>
            tenant.WithCompanyBranding(b => b.Logo = "branding/does-not-exist.svg"));
    }

    [Fact]
    public void Default_branding_adds_no_environment_variable()
    {
        Assert.False(Environment(NewTenant()).ContainsKey("MICROSOFT_TENANT_BRANDING_JSON"));
        Assert.True(Environment(NewTenant().WithoutAgenticsBranding()).ContainsKey("MICROSOFT_TENANT_BRANDING_JSON"));
    }

    // ------------------------------------------------------------------

    private static string AuthorizeUrl =>
        $"/{TenantId}/oauth2/v2.0/authorize?client_id={ClientId}&redirect_uri=http%3A%2F%2Flocalhost%2Fcb&response_type=code";

    private static async Task<string> RenderAsync(
        Action<IResourceBuilder<MicrosoftTenantResource>> brand,
        bool allowUnknownUsers = true)
    {
        using var server = await StartAsync(brand, allowUnknownUsers);
        return await server.CreateClient().GetStringAsync(AuthorizeUrl);
    }

    private static IResourceBuilder<MicrosoftTenantResource> NewTenant(bool allowUnknownUsers = true)
    {
        var builder = DistributedApplication.CreateBuilder();
        return builder.AddMicrosoftTenant(Domain, TenantId, o => o.AllowUnknownUsers = allowUnknownUsers)
            .AddPublicAppRegistration("Contoso Portal", ClientId)
            .AddUser("anne.holm@contoso.test", "Anne Holm", "Platform owner", ["Platform.Admin"])
            .AddUser("bo.berg@contoso.test", "Bo Berg");
    }

    /// <summary>The container environment, as the resource's callbacks produce it.</summary>
    private static Dictionary<string, string?> Environment(IResourceBuilder<MicrosoftTenantResource> tenant)
    {
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));
        foreach (var callback in tenant.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            callback.Callback(context).GetAwaiter().GetResult();
        return context.EnvironmentVariables.ToDictionary(kv => kv.Key, kv => kv.Value as string);
    }

    private static async Task<TestServer> StartAsync(
        Action<IResourceBuilder<MicrosoftTenantResource>> brand,
        bool allowUnknownUsers = true)
    {
        var tenant = NewTenant(allowUnknownUsers);
        brand(tenant);
        var environment = Environment(tenant);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(environment);
        builder.Services.AddMicrosoftTenantEmulator(builder.Configuration);
        var app = builder.Build();
        app.MapMicrosoftTenantEmulator();
        await app.StartAsync();
        return app.GetTestServer();
    }
}
