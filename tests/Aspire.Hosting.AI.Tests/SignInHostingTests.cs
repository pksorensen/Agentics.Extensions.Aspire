using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;

namespace Aspire.Hosting.AI.Tests;

/// <summary>WithSignIn: brokered sign-in against the MicrosoftTenant emulator (contracts C§3.5b).</summary>
public sealed class SignInHostingTests
{
    private const string TenantId = "7c1e0000-0000-4000-8000-000000000001";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai, IResourceBuilder<MicrosoftTenantResource> Tenant,
        IResourceBuilder<ExecutableResource> Home) Sample(Action<AIPlatformSignInOptions>? configure = null, string? pageNote = null)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var foundry = builder.AddExecutable("foundry", "true", ".").WithHttpEndpoint(port: 7381, name: "http", isProxied: false);
        var tenant = builder.AddMicrosoftTenant("tangkraft.test", TenantId, o => o.HostPort = 7365, name: "tangkraft-id")
            .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Developer", [])
            .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Platform owner", ["Platform.Admin"]);
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.Name = "Tangkraft AI";
                o.PageNote = pageNote;
                o.SourceProject = FakeEmulatorProject();
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-signin");
            })
            .WithFoundry(foundry.GetEndpoint("http"), "tangkraft-se", "key", m => m.Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"]).Default("chat", "chat-eu"));
        var home = builder.AddExecutable("home", "bash", ".", "scripts/home-dev.sh", ".")
            .WithHttpEndpoint(port: 7373, name: "http", isProxied: false, env: "PORT");
        ai.WithPortal(home);
        ai.WithSignIn(tenant, configure); // after WithPortal on purpose: the portal's client id is read at start
        return (builder, ai, tenant, home);
    }

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResource resource)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static void Allocate(IResource resource, int port)
    {
        foreach (var e in resource.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", port);
    }

    [Fact]
    public void Registers_two_public_apps_and_waits_for_the_tenant()
    {
        var (_, ai, tenant, _) = Sample();
        Assert.Equal(2, tenant.Resource.Applications.Count);
        Assert.All(tenant.Resource.Applications, a => Assert.True(a.AllowPublicClient));
        Assert.All(tenant.Resource.Applications, a => Assert.True(Guid.TryParse(a.ClientId, out _)));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource == tenant.Resource);

        // Stable across AppHost runs, so a cached login keeps its client id.
        var (_, _, again, _) = Sample();
        Assert.Equal(tenant.Resource.Applications.Select(a => a.ClientId), again.Resource.Applications.Select(a => a.ClientId));
    }

    [Fact]
    public async Task Emulator_gets_the_sign_in_block_and_the_tenant_people()
    {
        var (_, ai, tenant, home) = Sample(o => o.DisplayName = "Tangkraft sign-in");
        Allocate(ai.Resource.Emulator!, 7300);
        Allocate(home.Resource, 7373);
        Allocate(ai.Resource.FoundryBindings["foundry"].Endpoint.Resource, 7381);
        var env = await EnvironmentAsync(ai.Resource.Emulator!);
        var raw = env[AIGatewayHostingExtensions.EnvConfig];
        var json = raw as string ?? await ((IValueProvider)raw).GetValueAsync();
        var config = JsonNode.Parse(json!)!.AsObject();

        var signIn = config["signIn"]!;
        Assert.Equal($"http://localhost:7365/{TenantId}/v2.0", signIn["issuer"]!.GetValue<string>());
        Assert.Equal("Platform.Admin", signIn["adminRole"]!.GetValue<string>());
        Assert.Equal("Tangkraft sign-in", signIn["displayName"]!.GetValue<string>());
        var ids = tenant.Resource.Applications.Select(a => a.ClientId).ToList();
        Assert.Contains(signIn["clientId"]!.GetValue<string>(), ids);
        Assert.Contains(signIn["portalClientId"]!.GetValue<string>(), ids);
        Assert.Null(signIn["loopbackRedirectUris"]); // nothing says they are registered at the tenant

        var users = config["users"]!.AsArray();
        Assert.Equal(["mikkel.lund@tangkraft.test", "anders.berg@tangkraft.test"], users.Select(u => u!["username"]!.GetValue<string>()));
        Assert.Equal([false, true], users.Select(u => u!["admin"]!.GetValue<bool>()));

        var portalEnv = await EnvironmentAsync(home.Resource);
        Assert.Equal(signIn["portalClientId"]!.GetValue<string>(), portalEnv["AIP_PORTAL_CLIENT_ID"]);
    }

    [Fact]
    public async Task Loopback_redirect_uris_reach_the_emulator_as_written_and_must_be_loopback()
    {
        var (_, ai, _, home) = Sample(o => o.LoopbackRedirectUris.Add("http://localhost:51789"));
        Allocate(ai.Resource.Emulator!, 7300);
        Allocate(home.Resource, 7373);
        Allocate(ai.Resource.FoundryBindings["foundry"].Endpoint.Resource, 7381);
        var raw = (await EnvironmentAsync(ai.Resource.Emulator!))[AIGatewayHostingExtensions.EnvConfig];
        var config = JsonNode.Parse((raw as string ?? await ((IValueProvider)raw).GetValueAsync())!)!;
        Assert.Equal(["http://localhost:51789"], config["signIn"]!["loopbackRedirectUris"]!.AsArray().Select(u => u!.GetValue<string>()));

        foreach (var bad in new[] { "https://localhost:51789", "http://tools.tangkraft.test:51789", "http://localhost", "localhost:51789" })
            Assert.Contains(bad, Assert.Throws<ArgumentException>(() => Sample(o => o.LoopbackRedirectUris.Add(bad))).Message);
    }

    [Fact]
    public async Task The_platform_pages_take_the_tenant_branding_and_the_page_note()
    {
        var (_, ai, tenant, home) = Sample(pageNote: "Fictional demo");
        // After WithSignIn on purpose: the branding is read at start.
        tenant.WithCompanyBranding(b => { b.AccentColor = "#0b6a0b"; b.BackgroundColor = "#123456"; });
        Allocate(ai.Resource.Emulator!, 7300);
        Allocate(home.Resource, 7373);
        Allocate(ai.Resource.FoundryBindings["foundry"].Endpoint.Resource, 7381);
        var env = await EnvironmentAsync(ai.Resource.Emulator!);
        var raw = env[AIGatewayHostingExtensions.EnvConfig];
        var config = JsonNode.Parse((raw as string ?? await ((IValueProvider)raw).GetValueAsync())!)!.AsObject();

        var branding = config["branding"]!;
        Assert.Equal("#0b6a0b", branding["accentColor"]!.GetValue<string>());
        Assert.Equal("#123456", branding["backgroundColor"]!.GetValue<string>());
        Assert.Equal("Fictional demo", branding["note"]!.GetValue<string>());
        Assert.Equal(["Tangkraft AI · developer tools", "Tangkraft AI · Home"], tenant.Resource.Applications.Select(a => a.DisplayName));
    }

    [Fact]
    public void WithUser_and_WithSignIn_do_not_mix()
    {
        var (_, ai, _, _) = Sample();
        var error = Assert.Throws<InvalidOperationException>(() => ai.WithUser("x@tangkraft.test", "X"));
        Assert.Contains("AddUser", error.Message);
    }

    [Fact]
    public void A_tenant_without_a_fixed_address_is_refused()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var tenant = builder.AddMicrosoftTenant("tangkraft.test", TenantId);
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o => { o.HostPort = 7300; o.SourceProject = FakeEmulatorProject(); });
        Assert.Throws<InvalidOperationException>(() => ai.WithSignIn(tenant));
    }

    [Fact]
    public void Explicit_client_ids_must_be_guids()
    {
        Assert.Throws<ArgumentException>(() => Sample(o => o.CliClientId = "aip-cli"));
    }
}
