using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant.Emulator;

namespace Fabric.Emulator.Tests;

/// <summary>AddFabric: the emulator under aspire start, api.powerbi.com with id parameters under publish.</summary>
public sealed class HostingTests : IDisposable
{
    private readonly string _appHost = Path.Combine(AppContext.BaseDirectory, ".local", "fabric-hosting", Guid.NewGuid().ToString("n"));

    public HostingTests()
    {
        Directory.CreateDirectory(Path.Combine(_appHost, "models", "sales.SemanticModel", "definition"));
        File.WriteAllText(Path.Combine(_appHost, "models", "sales.pbip"), "{}");
        Directory.CreateDirectory(Path.Combine(_appHost, "models", "sales-data"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_appHost, recursive: true); } catch (IOException) { }
    }

    private IDistributedApplicationBuilder Builder(bool publish = false) =>
        DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            DisableDashboard = true,
            ProjectDirectory = _appHost,
            Args = publish ? ["--publisher", "manifest", "--output-path", Path.Combine(_appHost, "publish")] : [],
        });

    private static async Task<Dictionary<string, object>> EnvironmentOf(IResource resource,
        DistributedApplicationOperation operation = DistributedApplicationOperation.Run)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(operation), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        return env;
    }

    private static async Task<string?> ResolveAsync(object value) => value switch
    {
        string s => s,
        IValueProvider p => await p.GetValueAsync(),
        _ => value.ToString(),
    };

    [Fact]
    public async Task Run_mode_starts_the_emulator_with_the_models_mounted_and_the_app_pointed_at_it()
    {
        var builder = Builder();
        var fabric = builder.AddFabric("fabric").RunAsEmulator(o => { o.HostPort = 7480; o.Image = "registry.example.test/fabric"; o.Tag = "1.2.3"; });
        var workspace = fabric.AddWorkspace("Sales Analytics").WithMember("anne.holm@tangkraft.test", FabricRoles.Admin);
        var sales = workspace.AddSemanticModel("sales", "models/sales.pbip").WithSeedData("models/sales-data").WithGeneratedRows(5000, seed: 7);
        var kpi = builder.AddExecutable("kpi", "true", ".").WithReference(sales);

        Assert.Equal("fabric-sales-analytics", workspace.Resource.Name);
        Assert.DoesNotContain(builder.Resources, r => r is ParameterResource);

        var container = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "fabric-emulator"));
        Assert.Equal("1.2.3", Assert.Single(container.Annotations.OfType<ContainerImageAnnotation>()).Tag);
        var endpoint = Assert.Single(container.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal((7480, 8080, false), (endpoint.Port, endpoint.TargetPort, endpoint.IsProxied));
        var mounts = container.Annotations.OfType<ContainerMountAnnotation>().ToDictionary(m => m.Target, m => m.Source);
        Assert.Equal(Path.Combine(_appHost, ".local", "fabric", "fabric"), mounts["/data"]);
        Assert.Equal(Path.Combine(_appHost, "models"), mounts["/models/sales/src"]);
        Assert.Equal(Path.Combine(_appHost, "models", "sales-data"), mounts["/models/sales/data"]);
        Assert.True(container.TryGetAnnotationsOfType<ManifestPublishingCallbackAnnotation>(out _), "the emulator never reaches a manifest");

        var emulatorEnv = await EnvironmentOf(container);
        var config = JsonNode.Parse(await ResolveAsync(emulatorEnv["FABRIC_EMULATOR_JSON"]) ?? "")!;
        var ws = config["workspaces"]![0]!;
        Assert.Equal(workspace.Resource.EmulatedId, (string?)ws["id"]);
        Assert.Equal("Sales Analytics", (string?)ws["name"]);
        Assert.Equal(MicrosoftTenantState.ObjectIdFor("anne.holm@tangkraft.test"), (string?)ws["members"]![0]!["objectId"]);
        var model = ws["models"]![0]!;
        Assert.Equal("/models/sales/src/sales.pbip", (string?)model["source"]);
        Assert.Equal("/models/sales/data", (string?)model["seedData"]);
        Assert.Equal((5000, 7), ((int)model["generatedRows"]!, (int)model["seed"]!));
        Assert.Equal("/data", await ResolveAsync(emulatorEnv["FABRIC_EMULATOR_DATA_DIR"]));
        Assert.False(emulatorEnv.ContainsKey("FABRIC_EMULATOR_TENANT_AUTHORITY"));

        var env = await EnvironmentOf(kpi.Resource);
        Assert.Equal("http://localhost:7480/v1.0/myorg", await ResolveAsync(env["POWERBI_API_URL"]));
        Assert.Equal("http://localhost:7480/v1", await ResolveAsync(env["FABRIC_API_URL"]));
        Assert.Equal(workspace.Resource.EmulatedId, await ResolveAsync(env["POWERBI_WORKSPACE_ID"]));
        Assert.Equal(sales.Resource.EmulatedId, await ResolveAsync(env["POWERBI_DATASET_ID"]));
        Assert.Equal("https://analysis.windows.net/powerbi/api/.default", await ResolveAsync(env["POWERBI_SCOPE"]));
        Assert.True(kpi.Resource.TryGetAnnotationsOfType<WaitAnnotation>(out var waits) && waits.Any(w => w.Resource == container));
    }

    [Fact]
    public void Ids_are_stable_across_runs()
    {
        static (string, string) Ids(HostingTests t)
        {
            var b = t.Builder();
            var m = b.AddFabric("fabric").RunAsEmulator().AddWorkspace("Sales Analytics").AddSemanticModel("sales", "models/sales.pbip");
            return (m.Resource.Parent.EmulatedId, m.Resource.EmulatedId);
        }
        Assert.Equal(Ids(this), Ids(this));
    }

    [Fact]
    public async Task Publish_mode_has_no_emulator_and_hands_out_the_real_service_with_id_parameters()
    {
        var builder = Builder(publish: true);
        builder.Configuration["Parameters:fabric-sales-analytics-id"] = "aaaa0000-0000-4000-8000-000000000001";
        builder.Configuration["Parameters:sales-dataset-id"] = "aaaa0000-0000-4000-8000-000000000002";
        var sales = builder.AddFabric("fabric").RunAsEmulator(o => o.HostPort = 7480)
            .AddWorkspace("Sales Analytics").AddSemanticModel("sales", "models/sales.pbip").WithGeneratedRows(5000);
        var kpi = builder.AddExecutable("kpi", "true", ".").WithReference(sales);

        Assert.DoesNotContain(builder.Resources, r => r.Name == "fabric-emulator");
        Assert.Contains(builder.Resources, r => r is ParameterResource { Name: "fabric-sales-analytics-id" });
        Assert.Contains(builder.Resources, r => r is ParameterResource { Name: "sales-dataset-id" });

        var env = await EnvironmentOf(kpi.Resource, DistributedApplicationOperation.Publish);
        Assert.Equal("https://api.powerbi.com/v1.0/myorg", await ResolveAsync(env["POWERBI_API_URL"]));
        Assert.Equal("https://api.fabric.microsoft.com/v1", await ResolveAsync(env["FABRIC_API_URL"]));
        Assert.IsType<ParameterResource>(env["POWERBI_WORKSPACE_ID"]);
        Assert.Equal("aaaa0000-0000-4000-8000-000000000002", await ResolveAsync(env["POWERBI_DATASET_ID"]));
        Assert.False(env.ContainsKey("POWERBI_EMULATOR"));
    }

    [Fact]
    public async Task WithTenant_registers_power_bi_and_fabric_and_a_sign_in_app()
    {
        var builder = Builder();
        var tenant = builder.AddMicrosoftTenant("tangkraft.test", "11111111-2222-4333-8444-555555555555");
        var fabric = builder.AddFabric("fabric").RunAsEmulator(o => o.HostPort = 7480).WithTenant(tenant);

        var powerBi = Assert.Single(tenant.Resource.Apis, a => a.ClientId == FabricExtensions.PowerBiAppId);
        Assert.Equal("https://analysis.windows.net/powerbi/api", powerBi.AppIdUri);
        Assert.True(powerBi.AppIdUriAudience);
        Assert.Contains(tenant.Resource.Apis, a => a.AppIdUri == "https://api.fabric.microsoft.com" && a.AppIdUriAudience);
        Assert.Contains(tenant.Resource.Applications, a => a.DisplayName.StartsWith("Fabric emulator"));

        var container = builder.Resources.Single(r => r.Name == "fabric-emulator");
        foreach (var e in tenant.Resource.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 7460);
        var env = await EnvironmentOf(container);
        Assert.EndsWith("/11111111-2222-4333-8444-555555555555", await ResolveAsync(env["FABRIC_EMULATOR_TENANT_AUTHORITY"]));
        Assert.NotNull(await ResolveAsync(env["FABRIC_EMULATOR_CLIENT_SECRET"]));
        // In a container the browser's localhost is not the tenant: keys and codes go over Aspire's network.
        Assert.IsType<ContainerResource>(container);
        Assert.IsType<ReferenceExpression>(env["FABRIC_EMULATOR_TENANT_BACKCHANNEL"]);
    }

    [Fact]
    public void A_pbix_source_is_refused_at_build_time()
    {
        var builder = Builder();
        var workspace = builder.AddFabric("fabric").RunAsEmulator().AddWorkspace("Sales Analytics");
        var e = Assert.Throws<ArgumentException>(() => workspace.AddSemanticModel("sales", "models/sales.pbix"));
        Assert.Contains(".pbip", e.Message);
    }
}
