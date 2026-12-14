using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.VercelAIGateway;

namespace VercelAIGateway.Emulator.Tests;

/// <summary>What <c>AddVercelAIGateway(...).RunAsEmulator()</c> puts in the AppHost model. Nothing is started; the
/// port literals are never bound.</summary>
public sealed class HostingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Dictionary<string, object>> Environment(IResource resource, DistributedApplicationOperation operation = DistributedApplicationOperation.Run)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(operation), env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        return env;
    }

    private static string TempDir() => Path.Combine(AppContext.BaseDirectory, "apphost-" + Guid.NewGuid().ToString("N"));

    private static void Clean(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task RunAsEmulator_seeds_the_emulator_and_replaces_the_real_parameter()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var gateway = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e
                .WithBalance(2.5).WithRequestsPerMinutePerModel(0).WithPaidOnlyModels("mistral/mistral-small").WithSpendReport()
                .WithModel("tangkraft/havn-chat", regions: "eu").WithGenerationLookupDelay(2000).WithKeyBudget("default", 1)
                .WithPort(7772).WithDataDir(dir));
            var resource = gateway.Resource;
            Assert.True(resource.IsEmulated);
            Assert.Equal("http://localhost:7772", resource.RootUrlLiteral);
            Assert.Equal("http://localhost:7772/v1", await resource.BaseUrl.GetValueAsync(Ct));
            Assert.Equal("http://localhost:7772", await resource.RootUrl.GetValueAsync(Ct));

            var key = await resource.ApiKey.GetValueAsync(Ct);
            Assert.Matches("^vck_[A-Za-z0-9]{48}$", key!);
            Assert.True(resource.ApiKey.Secret);
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "vercel-key");

            var runner = Assert.Single(builder.Resources, r => r.Name == "vercel-emulator");
            var env = await Environment(runner);
            var seed = JsonSerializer.Deserialize<VercelAIGatewaySeed>((string)env["VERCEL_AI_GATEWAY_EMULATOR_JSON"])!;
            var seeded = Assert.Single(seed.Keys!);
            Assert.Equal(("default", key, 1m), (seeded.Name, seeded.Key, seeded.BudgetUsd));
            var b = seed.Behaviour!;
            Assert.Equal((2.5m, 0, true, 2000), (b.BalanceUsd, b.RequestsPerMinutePerModel, b.SpendReport, b.GenerationLookupDelayMs));
            Assert.Equal(["mistral/mistral-small"], b.PaidOnlyModels!);
            Assert.Equal(["eu"], Assert.Single(b.Models!).Regions!);
            Assert.Equal("/data", env["VERCEL_AI_GATEWAY_DATA_DIR"]);
            Assert.Equal("http://+:8080", env["ASPNETCORE_URLS"]);
            Assert.Contains(resource.Annotations, a => a is EmulatorResourceAnnotation);

            // The same key on the next run: a developer's copied key keeps working.
            var again = DistributedApplication.CreateBuilder().AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal(key, await again.Resource.ApiKey.GetValueAsync(Ct));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task AddKey_before_or_after_RunAsEmulator_seeds_one_more_key_of_the_same_team()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var gateway = builder.AddVercelAIGateway("vercel");
            var before = gateway.AddKey("pool-a");
            gateway.RunAsEmulator(e => e.WithDataDir(dir).WithKeyBudget("pool-a", 0.5));
            var after = gateway.AddKey("pool-b");

            Assert.Equal(["pool-a", "pool-b"], gateway.Resource.Keys.Keys.Order());
            var a = gateway.Resource.Keys["pool-a"];
            Assert.Equal("vercel-key-pool-a", a.Name);
            Assert.NotSame(before.Resource, a);                         // the real one was replaced by the seeded one
            Assert.DoesNotContain(builder.Resources, r => ReferenceEquals(r, before.Resource));
            Assert.Same(after.Resource, gateway.Resource.Keys["pool-b"]);
            var keys = new[] { gateway.Resource.ApiKey, a, after.Resource };
            var values = new List<string>();
            foreach (var p in keys) values.Add((await p.GetValueAsync(Ct))!);
            Assert.All(values, v => Assert.StartsWith("vck_", v));
            Assert.Equal(3, values.Distinct().Count());

            var seed = JsonSerializer.Deserialize<VercelAIGatewaySeed>((string)(await Environment(builder.Resources.Single(r => r.Name == "vercel-emulator")))["VERCEL_AI_GATEWAY_EMULATOR_JSON"])!;
            Assert.Equal(["default", "pool-a", "pool-b"], seed.Keys!.Select(k => k.Name));
            Assert.Equal(0.5m, seed.Keys!.Single(k => k.Name == "pool-a").BudgetUsd);
            Assert.Throws<InvalidOperationException>(() => gateway.AddKey("pool-a"));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task A_budget_on_a_key_that_does_not_exist_fails_when_the_emulator_is_configured()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithKeyBudget("nope", 1).WithDataDir(dir));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Environment(builder.Resources.Single(r => r.Name == "vercel-emulator")));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task A_key_whose_AddKey_was_removed_is_no_longer_seeded_though_credentials_json_remembers_it()
    {
        var dir = TempDir();
        try
        {
            var first = DistributedApplication.CreateBuilder();
            var gateway = first.AddVercelAIGateway("vercel");
            gateway.AddKey("retired");
            gateway.RunAsEmulator(e => e.WithDataDir(dir));
            var defaultKey = await gateway.Resource.ApiKey.GetValueAsync(Ct);

            var second = DistributedApplication.CreateBuilder();
            var again = second.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal(defaultKey, await again.Resource.ApiKey.GetValueAsync(Ct));   // the cache keeps the default key stable
            var seed = JsonSerializer.Deserialize<VercelAIGatewaySeed>((string)(await Environment(second.Resources.Single(r => r.Name == "vercel-emulator")))["VERCEL_AI_GATEWAY_EMULATOR_JSON"])!;
            Assert.Equal(["default"], seed.Keys!.Select(k => k.Name));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task FromSource_runs_the_thin_host_as_a_project_with_the_host_data_directory()
    {
        var dir = TempDir();
        try
        {
            Directory.CreateDirectory(dir);
            var csproj = Path.Combine(dir, "VercelAIGateway.Emulator.csproj");
            File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
            var builder = DistributedApplication.CreateBuilder();
            builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.FromSource(csproj).WithDataDir(Path.Combine(dir, "data")));
            var runner = builder.Resources.Single(r => r.Name == "vercel-emulator");
            Assert.IsType<Aspire.Hosting.Dotnet.DotnetProjectResource>(runner, exactMatch: false);
            var env = await Environment(runner);
            Assert.Equal(Path.Combine(dir, "data"), env["VERCEL_AI_GATEWAY_DATA_DIR"]);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task FromDockerfile_builds_the_emulator_image_from_the_repository_and_mounts_data()
    {
        var dir = TempDir();
        try
        {
            Directory.CreateDirectory(dir);
            var builder = DistributedApplication.CreateBuilder();
            builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.FromDockerfile(dir).WithDataDir(Path.Combine(dir, "data")));
            var container = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "vercel-emulator"), exactMatch: false);
            var build = container.Annotations.OfType<DockerfileBuildAnnotation>().Single();
            Assert.Equal(Path.GetFullPath(dir), Path.GetFullPath(build.ContextPath));
            Assert.EndsWith(Path.Combine("src", "VercelAIGateway.Emulator", "Dockerfile"), build.DockerfilePath);
            Assert.Contains(container.Annotations.OfType<ContainerMountAnnotation>(), m => m.Target == "/data");
            Assert.Equal("/data", (await Environment(container))["VERCEL_AI_GATEWAY_DATA_DIR"]);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task WithReference_gives_the_key_the_v1_base_url_and_the_root_for_anthropic_clients()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var gateway = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithPort(7773).WithDataDir(dir));
            var app = builder.AddContainer("app", "busybox").WithReference(gateway);
            var env = await Environment(app.Resource);
            Assert.Same(gateway.Resource.ApiKey, env["AI_GATEWAY_API_KEY"]);
            Assert.Equal("http://localhost:7773/v1", await ((ReferenceExpression)env["AI_GATEWAY_BASE_URL"]).GetValueAsync(Ct));
            Assert.Equal("http://localhost:7773", await ((ReferenceExpression)env["AI_GATEWAY_ANTHROPIC_BASE_URL"]).GetValueAsync(Ct));
            Assert.Equal("true", env["AI_GATEWAY_EMULATOR"]);
            Assert.Contains(app.Resource.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "vercel-emulator");
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task Without_the_emulator_it_is_the_real_gateway_with_a_secret_parameter()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = ["--publisher", "manifest"] });
        var gateway = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithBalance(1));
        var pool = gateway.AddKey("pool-a");
        Assert.False(gateway.Resource.IsEmulated);
        Assert.Equal("https://ai-gateway.vercel.sh", gateway.Resource.RootUrlLiteral);
        Assert.Equal("https://ai-gateway.vercel.sh/v1", await gateway.Resource.BaseUrl.GetValueAsync(Ct));
        Assert.Equal("vercel-key", gateway.Resource.ApiKey.Name);
        Assert.True(gateway.Resource.ApiKey.Secret);
        Assert.True(pool.Resource.Secret);
        Assert.DoesNotContain(builder.Resources, r => r.Name == "vercel-emulator");
    }

    [Fact]
    public async Task An_existing_key_parameter_is_kept_and_the_emulator_seeds_its_own()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var key = builder.AddParameter("vercel-key", secret: true);
            var gateway = builder.AddVercelAIGateway("vercel", key).RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Contains(builder.Resources, r => ReferenceEquals(r, key.Resource));
            Assert.Equal("vercel-emulator-key", gateway.Resource.ApiKey.Name);
            Assert.StartsWith("vck_", await gateway.Resource.ApiKey.GetValueAsync(Ct));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void The_default_emulator_is_the_image_tagged_with_the_package_version()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithDataDir(dir));
            var container = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "vercel-emulator"), exactMatch: false);
            var image = container.Annotations.OfType<ContainerImageAnnotation>().Single();
            Assert.Equal(("ghcr.io/pksorensen/vercel-ai-gateway-emulator", VercelAIGatewayHostingExtensions.PackageVersion), (image.Image, image.Tag));
            Assert.DoesNotContain('+', VercelAIGatewayHostingExtensions.PackageVersion);
        }
        finally { Clean(dir); }
    }
}
