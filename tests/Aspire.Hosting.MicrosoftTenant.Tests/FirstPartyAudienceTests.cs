using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;
using Aspire.Hosting.MicrosoftTenant.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Aspire.Hosting.MicrosoftTenant.Tests;

/// <summary>
/// An API registered with <c>appIdUriAudience</c> gets tokens whose <c>aud</c> is its
/// application ID URI — the shape of Microsoft's first-party APIs such as Power BI —
/// through every grant: client credentials, managed identity and a user's code flow.
/// Registrations without it keep <c>aud</c> = client id.
/// </summary>
public sealed class FirstPartyAudienceTests
{
    private const string TenantId = "11111111-2222-4333-8444-555555555555";
    private const string PowerBi = "https://analysis.windows.net/powerbi/api";
    private const string PowerBiAppId = "00000009-0000-0000-c000-000000000000";
    private const string AppId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string AppSecret = "local-only-secret";

    [Fact]
    public async Task Client_credentials_for_an_https_default_scope_get_the_uri_as_audience()
    {
        using var server = await StartAsync();
        var token = await PostTokenAsync(server, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = AppId,
            ["client_secret"] = AppSecret,
            ["scope"] = PowerBi + "/.default",
        });
        var claims = Claims(token);
        Assert.Equal(PowerBi, (string?)claims["aud"]);
        Assert.Equal(AppId, (string?)claims["appid"]);
        Assert.Equal("app", (string?)claims["idtyp"]);
    }

    [Fact]
    public async Task An_unregistered_https_scope_still_gets_the_opaque_token()
    {
        using var server = await StartAsync();
        var token = await PostTokenAsync(server, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = AppId,
            ["client_secret"] = AppSecret,
            ["scope"] = "https://graph.microsoft.com/.default",
        });
        Assert.DoesNotContain('.', token);
    }

    [Fact]
    public async Task A_managed_identity_gets_the_uri_as_audience()
    {
        var tenant = NewTenant();
        var identity = tenant.AddManagedIdentity("api", "cccccccc-bbbb-4ccc-8ddd-eeeeeeeeeeee", "dddddddd-bbbb-4ccc-8ddd-eeeeeeeeeeee");
        using var server = await StartAsync(tenant);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/msi/token?resource={Uri.EscapeDataString(PowerBi)}&api-version=2019-08-01");
        request.Headers.Add("X-IDENTITY-HEADER", identity.IdentityHeader);
        var response = await server.CreateClient().SendAsync(request);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var claims = Claims((string)body["access_token"]!);
        Assert.Equal(PowerBi, (string?)claims["aud"]);
        Assert.Equal(identity.ObjectId, (string?)claims["oid"]);
    }

    [Fact]
    public async Task A_user_scope_under_the_uri_gets_the_uri_as_audience_and_the_bare_scope_names()
    {
        using var server = await StartAsync();
        var client = server.CreateClient();
        var authorize = $"/{TenantId}/oauth2/v2.0/authorize?client_id={AppId}&response_type=code"
            + $"&redirect_uri={Uri.EscapeDataString("http://localhost/cb")}"
            + $"&scope={Uri.EscapeDataString($"openid {PowerBi}/Dataset.Read.All")}";
        var submit = await client.PostAsync(authorize, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["subject"] = MicrosoftTenantState.ObjectIdFor("anne.holm@contoso.test"),
        }));
        var location = submit.Headers.Location?.ToString() ?? "";
        var code = location.Split("code=")[1].Split('&')[0];

        var token = await PostTokenAsync(server, new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = AppId,
            ["client_secret"] = AppSecret,
            ["code"] = Uri.UnescapeDataString(code),
            ["redirect_uri"] = "http://localhost/cb",
        });
        var claims = Claims(token);
        Assert.Equal(PowerBi, (string?)claims["aud"]);
        Assert.Equal("Dataset.Read.All", (string?)claims["scp"]);
    }

    [Fact]
    public async Task Without_the_flag_the_audience_stays_the_client_id()
    {
        var tenant = DistributedApplication.CreateBuilder().AddMicrosoftTenant("contoso.test", TenantId)
            .AddAppRegistration("Contoso API client", AppId, AppSecret)
            .AddApiRegistration("Skills API", "eeeeeeee-bbbb-4ccc-8ddd-eeeeeeeeeeee", "api://skills.test/skills-api", ["Read"], assignmentRequired: false);
        using var server = await StartAsync(tenant);
        var token = await PostTokenAsync(server, new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = AppId,
            ["client_secret"] = AppSecret,
            ["scope"] = "api://skills.test/skills-api/.default",
        });
        Assert.Equal("eeeeeeee-bbbb-4ccc-8ddd-eeeeeeeeeeee", (string?)Claims(token)["aud"]);
    }

    // ------------------------------------------------------------------

    private static IResourceBuilder<MicrosoftTenantResource> NewTenant() =>
        DistributedApplication.CreateBuilder()
            .AddMicrosoftTenant("contoso.test", TenantId)
            .AddAppRegistration("Contoso API client", AppId, AppSecret)
            .AddUser("anne.holm@contoso.test", "Anne Holm")
            .AddApiRegistration("Power BI Service", PowerBiAppId, PowerBi, ["Tenant.Read.All"],
                assignmentRequired: false, appIdUriAudience: true);

    private static async Task<string> PostTokenAsync(TestServer server, Dictionary<string, string> form)
    {
        var response = await server.CreateClient().PostAsync($"/{TenantId}/oauth2/v2.0/token", new FormUrlEncodedContent(form));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.True(response.IsSuccessStatusCode, body.ToJsonString());
        return (string)body["access_token"]!;
    }

    private static JsonObject Claims(string jwt)
    {
        var part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        part = part.PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
        return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(part)))!.AsObject();
    }

    private static Task<TestServer> StartAsync() => StartAsync(NewTenant());

    private static async Task<TestServer> StartAsync(IResourceBuilder<MicrosoftTenantResource> tenant)
    {
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));
        foreach (var callback in tenant.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        var environment = new Dictionary<string, string?>();
        foreach (var (key, value) in context.EnvironmentVariables)
            environment[key] = value switch { string s => s, IValueProvider p => await p.GetValueAsync(), _ => value?.ToString() };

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
