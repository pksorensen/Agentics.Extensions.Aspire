using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Hetzner;

namespace Hetzner.Emulator.Tests;

public sealed class HostingTests
{
    private static async Task<Dictionary<string, object>> Environment(IResource resource, DistributedApplicationOperation operation = DistributedApplicationOperation.Run)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(operation), env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        return env;
    }

    private static string TempDir() => Path.Combine(AppContext.BaseDirectory, "apphost-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RunAsEmulator_seeds_the_emulator_and_replaces_the_real_parameters()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var hetzner = builder.AddHetzner("hetzner").RunAsEmulator(e => e
                .WithScenarios(Path.Combine(AppContext.BaseDirectory, "scenarios"))
                .WithTokenLimit(5).WithVat(0.25).WithRequestsPerMinute(50).WithPropagationDelay(250)
                .WithModelScenario("Aleph-Alpha/Kolibri-1", "echo")
                .WithToken("tangkraft-ci", costCap: 2.50)
                .WithInferencePort(17774).WithManagementPort(17775)
                .WithDataDir(dir));
            var resource = hetzner.Resource;
            Assert.True(resource.IsEmulated);
            Assert.Equal("http://localhost:17774/v1", resource.InferenceUrlLiteral);
            Assert.Equal("http://localhost:17775/v1", resource.ManagementUrlLiteral);
            Assert.Equal("http://localhost:17774/v1", await resource.InferenceUrl.GetValueAsync(TestContext.Current.CancellationToken));
            Assert.Equal("http://localhost:17775/v1", await resource.ManagementUrl.GetValueAsync(TestContext.Current.CancellationToken));

            var key = await resource.InferenceKey.GetValueAsync(TestContext.Current.CancellationToken);
            Assert.Matches("^hit_[A-Za-z0-9]{48}$", key!);
            Assert.Equal(64, (await resource.ApiToken.GetValueAsync(TestContext.Current.CancellationToken))!.Length);
            Assert.True(resource.InferenceKey.Secret);
            Assert.True(resource.ApiToken.Secret);
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "hetzner-key");

            var runner = Assert.Single(builder.Resources, r => r.Name == "hetzner-emulator");
            var env = await Environment(runner);
            var seed = JsonSerializer.Deserialize<HetznerSeed>((string)env["HETZNER_EMULATOR_JSON"])!;
            Assert.Equal(key, seed.Tokens![0].Key);
            Assert.Equal("aspire-hetzner", seed.Tokens[0].Name);
            Assert.Equal(2.50m, seed.Tokens[1].CostCap);
            Assert.Equal(5, seed.Behaviour!.TokenLimit);
            Assert.Equal(0.25m, seed.Behaviour.Vat);
            Assert.Equal(50, seed.Behaviour.RequestsPerMinute);
            Assert.Equal(250, seed.Behaviour.PropagationDelayMs);
            Assert.Equal("echo", seed.Behaviour.ModelScenarios!["Aleph-Alpha/Kolibri-1"]);
            Assert.Equal("/data", env["HETZNER_DATA_DIR"]);
            Assert.Equal("/scenarios", env["HETZNER_SCENARIOS_DIR"]);

            // The same key on the next run: a developer's copied key keeps working.
            var again = DistributedApplication.CreateBuilder().AddHetzner("hetzner").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal(key, await again.Resource.InferenceKey.GetValueAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task WithReference_gives_both_base_urls_and_both_credentials()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var hetzner = builder.AddHetzner("hetzner").RunAsEmulator(e => e.WithInferencePort(17776).WithManagementPort(17777).WithDataDir(dir));
            var app = builder.AddContainer("app", "busybox").WithReference(hetzner);
            var env = await Environment(app.Resource);
            Assert.Equal("http://localhost:17776/v1", await ((ReferenceExpression)env["HETZNER_INFERENCE_URL"]).GetValueAsync(TestContext.Current.CancellationToken));
            Assert.Equal("http://localhost:17777/v1", await ((ReferenceExpression)env["HETZNER_API_URL"]).GetValueAsync(TestContext.Current.CancellationToken));
            Assert.Same(hetzner.Resource.InferenceKey, env["HETZNER_INFERENCE_KEY"]);
            Assert.Same(hetzner.Resource.ApiToken, env["HETZNER_API_TOKEN"]);
            Assert.Equal("true", env["HETZNER_EMULATOR"]);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Without_the_emulator_it_is_the_real_service_with_secret_parameters()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = ["--publisher", "manifest"] });
        var hetzner = builder.AddHetzner("hetzner").RunAsEmulator(e => e.WithTokenLimit(3));
        Assert.False(hetzner.Resource.IsEmulated);
        Assert.Equal(HetznerResource.InferenceApiUrl, hetzner.Resource.InferenceUrlLiteral);
        Assert.Equal("https://inference.hetzner.com/v1", await hetzner.Resource.InferenceUrl.GetValueAsync(TestContext.Current.CancellationToken));
        Assert.Equal("https://api.hetzner.com/v1", await hetzner.Resource.ManagementUrl.GetValueAsync(TestContext.Current.CancellationToken));
        Assert.Equal("hetzner-key", hetzner.Resource.InferenceKey.Name);
        Assert.Equal("hetzner-api-token", hetzner.Resource.ApiToken.Name);
        Assert.True(hetzner.Resource.InferenceKey.Secret);
        Assert.DoesNotContain(builder.Resources, r => r.Name == "hetzner-emulator");
    }

    [Fact]
    public async Task Existing_parameters_are_kept_and_the_emulator_seeds_its_own()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var key = builder.AddParameter("hetzner-key", secret: true);
            var token = builder.AddParameter("hetzner-api-token", secret: true);
            var hetzner = builder.AddHetzner("hetzner", key, token).RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Contains(builder.Resources, r => ReferenceEquals(r, key.Resource));
            Assert.Equal("hetzner-emulator-key", hetzner.Resource.InferenceKey.Name);
            Assert.StartsWith("hit_", await hetzner.Resource.InferenceKey.GetValueAsync(TestContext.Current.CancellationToken));

            var real = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = ["--publisher", "manifest"] });
            var realKey = real.AddParameter("hetzner-key", secret: true);
            var h = real.AddHetzner("hetzner", realKey, real.AddParameter("hetzner-api-token", secret: true));
            Assert.Same(realKey.Resource, h.Resource.InferenceKey);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Cost_cap_outside_hetzners_range_fails_at_build_time()
    {
        var builder = DistributedApplication.CreateBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.AddHetzner("hetzner").RunAsEmulator(e => e.WithToken("x", costCap: 0.5).WithDataDir(TempDir())));
    }

    [Fact]
    public void Image_tag_defaults_to_the_package_version()
    {
        var tag = HetznerHostingExtensions.PackageVersion;
        Assert.DoesNotContain('+', tag);
        Assert.NotEqual("latest", tag);
    }
}
