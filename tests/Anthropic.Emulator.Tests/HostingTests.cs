using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.AnthropicOrganization.Emulator;
using Aspire.Hosting.ApplicationModel;

namespace Anthropic.Emulator.Tests;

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

    private static void Cleanup(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task RunAsEmulator_seeds_keys_admin_key_and_pool_keys_and_replaces_the_real_parameters()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var anthropic = builder.AddAnthropicOrganization("anthropic").WithAdminKey().WithPoolKey("b")
                .RunAsEmulator(e => e.WithReportingLag(120).WithCreditBalance(5).WithPort(7775).WithDataDir(dir)
                    .WithKey("tangkraft-reader", role: "user").WithProfile("seeded@tangkraft.test")
                    .WithSeatPlan(new AnthropicSeatPlan("enterprise", Seats: [new("pilot@seat.test", "Test Pilot")]))
                    .WithModel("claude-test-1", 1, 2, 0.1));
            var resource = anthropic.Resource;
            Assert.True(resource.IsEmulated);
            Assert.Equal("http://localhost:7775", resource.UrlLiteral);
            Assert.Equal("http://localhost:7775/v1/organizations", await resource.AdminUrl.GetValueAsync(Ct));

            var key = await resource.ApiKey.GetValueAsync(Ct);
            var admin = await resource.AdminKey!.GetValueAsync(Ct);
            var pool = await resource.PoolKeys["b"].GetValueAsync(Ct);
            Assert.StartsWith(AnthropicState.KeyPrefix, key);
            Assert.StartsWith(AnthropicState.AdminKeyPrefix, admin);
            Assert.NotEqual(key![..14] + key[^4..], pool![..14] + pool[^4..]);
            Assert.True(resource.ApiKey.Secret && resource.AdminKey.Secret && resource.PoolKeys["b"].Secret);
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "anthropic-key");
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "anthropic-admin-key");
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "anthropic-key-b");

            var runner = Assert.Single(builder.Resources, r => r.Name == "anthropic-emulator");
            var env = await Environment(runner);
            var seed = JsonSerializer.Deserialize<AnthropicSeed>((string)env[AnthropicEmulatorExtensions.SeedKey])!;
            Assert.Equal(["aspire-anthropic", "aspire-anthropic-b", "tangkraft-reader"], seed.Keys!.Select(k => k.Name));
            Assert.Equal(key, seed.Keys![0].Secret);
            Assert.Equal("user", seed.Keys[2].Role);
            Assert.Equal([admin!], seed.AdminKeys!);
            Assert.Equal(120, seed.Behaviour!.ReportingLagSeconds);
            Assert.Equal(500, seed.Behaviour.CreditBalanceCents);
            Assert.Contains(seed.Models!, m => m.Id == "claude-test-1");
            Assert.Contains(seed.Models!, m => m.Id == "claude-opus-5-5");
            Assert.Equal("seeded@tangkraft.test", seed.Profiles!.Single().ReferenceId);
            Assert.Equal("enterprise", seed.SeatPlan!.PlanType);
            Assert.Equal("pilot@seat.test", Assert.Single(seed.SeatPlan.Seats!).Email);
            Assert.Equal("/data", env["ANTHROPIC_DATA_DIR"]);

            // The same keys on the next run: a developer's copied key keeps working.
            var again = DistributedApplication.CreateBuilder().AddAnthropicOrganization("anthropic").WithPoolKey("b").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal(key, await again.Resource.ApiKey.GetValueAsync(Ct));
            Assert.Equal(pool, await again.Resource.PoolKeys["b"].GetValueAsync(Ct));
            Assert.Equal(admin, await again.Resource.AdminKey!.GetValueAsync(Ct));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task WithReference_gives_origin_and_keys_as_the_anthropic_sdk_reads_them()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithPort(7776).WithDataDir(dir));
            var api = builder.AddContainer("api", "busybox").WithReference(anthropic);
            var env = await Environment(api.Resource);
            Assert.Equal("http://localhost:7776", await ((ReferenceExpression)env["ANTHROPIC_BASE_URL"]).GetValueAsync(Ct));
            Assert.Same(anthropic.Resource.ApiKey, env["ANTHROPIC_API_KEY"]);
            Assert.Same(anthropic.Resource.AdminKey, env["ANTHROPIC_ADMIN_KEY"]);
            Assert.Equal("http://localhost:7776/v1/organizations", await ((ReferenceExpression)env["ANTHROPIC_ADMIN_URL"]).GetValueAsync(Ct));
            Assert.Equal("true", env["ANTHROPIC_EMULATOR"]);
            Assert.Contains(api.Resource.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "anthropic-emulator");
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Without_RunAsEmulator_it_is_the_real_api_with_parameters_and_no_admin_key_unless_asked()
    {
        var builder = DistributedApplication.CreateBuilder();
        var anthropic = builder.AddAnthropicOrganization("anthropic");
        Assert.False(anthropic.Resource.IsEmulated);
        Assert.Null(anthropic.Resource.AdminKey);
        Assert.Equal(AnthropicOrganizationResource.ApiOrigin, anthropic.Resource.UrlLiteral);
        var api = builder.AddContainer("api", "busybox").WithReference(anthropic);
        var env = await Environment(api.Resource);
        Assert.Equal("https://api.anthropic.com", await ((ReferenceExpression)env["ANTHROPIC_BASE_URL"]).GetValueAsync(Ct));
        Assert.False(env.ContainsKey("ANTHROPIC_ADMIN_KEY"));
        Assert.False(env.ContainsKey("ANTHROPIC_EMULATOR"));
        anthropic.WithAdminKey();
        Assert.Equal("anthropic-admin-key", anthropic.Resource.AdminKey!.Name);
    }

    [Fact]
    public void RunAsEmulator_does_nothing_under_publish()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = ["--publisher", "manifest"] });
        var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator();
        Assert.False(anthropic.Resource.IsEmulated);
        Assert.DoesNotContain(builder.Resources, r => r.Name == "anthropic-emulator");
    }

    [Fact]
    public async Task Parameters_the_apphost_declared_are_kept_and_the_seeded_ones_get_emulator_names()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var key = builder.AddParameter("my-anthropic-key", secret: true);
            var admin = builder.AddParameter("my-anthropic-admin", secret: true);
            var anthropic = builder.AddAnthropicOrganization("anthropic", key).WithAdminKey(admin).RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Contains(builder.Resources, r => ReferenceEquals(r, key.Resource));
            Assert.Contains(builder.Resources, r => ReferenceEquals(r, admin.Resource));
            Assert.Equal("anthropic-emulator-key", anthropic.Resource.ApiKey.Name);
            Assert.Equal("anthropic-emulator-admin-key", anthropic.Resource.AdminKey!.Name);
            Assert.StartsWith(AnthropicState.KeyPrefix, await anthropic.Resource.ApiKey.GetValueAsync(Ct));
            Assert.Same(anthropic.Resource.ApiKey, anthropic.Resource.Current(key.Resource));
            Assert.Same(anthropic.Resource.AdminKey, anthropic.Resource.Current(admin.Resource));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task A_pool_key_added_after_RunAsEmulator_is_seeded_too()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithDataDir(dir)).WithPoolKey("late");
            var late = await anthropic.Resource.PoolKeys["late"].GetValueAsync(Ct);
            Assert.StartsWith(AnthropicState.KeyPrefix, late);
            var runner = Assert.Single(builder.Resources, r => r.Name == "anthropic-emulator");
            var seed = JsonSerializer.Deserialize<AnthropicSeed>((string)(await Environment(runner))[AnthropicEmulatorExtensions.SeedKey])!;
            Assert.Contains(seed.Keys!, k => k.Name == "aspire-anthropic-late" && k.Secret == late);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void The_emulator_image_tag_defaults_to_the_package_version()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithDataDir(dir));
            var runner = Assert.Single(builder.Resources, r => r.Name == "anthropic-emulator");
            var image = runner.Annotations.OfType<ContainerImageAnnotation>().Single();
            Assert.Equal(AnthropicOrganizationHostingExtensions.DefaultImage, image.Image);
            Assert.Equal(AnthropicOrganizationHostingExtensions.PackageVersion, image.Tag);
            Assert.DoesNotContain("+", image.Tag);
        }
        finally { Cleanup(dir); }
    }
}
