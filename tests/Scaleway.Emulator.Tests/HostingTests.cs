using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Scaleway;

namespace Scaleway.Emulator.Tests;

/// <summary>What <c>AddScaleway(...).RunAsEmulator()</c> puts in the AppHost model. Nothing is started; the port
/// literals are never bound.</summary>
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

    private static ScalewaySeed Seed(Dictionary<string, object> env) =>
        JsonSerializer.Deserialize<ScalewaySeed>((string)env["SCALEWAY_EMULATOR_JSON"])!;

    [Fact]
    public void The_real_service_has_two_secret_parameters_and_its_own_url()
    {
        var builder = DistributedApplication.CreateBuilder();
        var scaleway = builder.AddScaleway("scaleway");
        var r = scaleway.Resource;
        Assert.False(r.IsEmulated);
        Assert.Equal(("scaleway-access-key", "scaleway-secret-key"), (r.AccessKey.Name, r.SecretKey.Name));
        Assert.True(r.AccessKey.Secret && r.SecretKey.Secret);
        Assert.Equal("https://api.scaleway.ai/v1", r.BaseUrlLiteral);
        Assert.Null(r.ProjectId);
        scaleway.WithProjectId();
        Assert.Equal("scaleway-project-id", r.ProjectId!.Name);
        Assert.Null(r.BaseUrlLiteral);                        // a parameter: known only at start
        Assert.Equal("scaleway-secret-key-2", scaleway.AddKey("2").Resource.Name);
    }

    [Fact]
    public async Task RunAsEmulator_seeds_the_emulator_and_replaces_the_real_parameters()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var scaleway = builder.AddScaleway("scaleway").RunAsEmulator(e => e
                .WithRequestsPerMinute(30).WithTokensPerMinute(5000).WithLockedModels().WithUserBudget("mistral-small-3.2-24b-instruct-2506", 1000)
                .WithReroute("tangkraft-old-1", "tangkraft-havn-1")
                .WithModel("tangkraft-havn-1", legacyErrors: true).WithStreaming(4, 10)
                .WithPort(7772).WithDataDir(dir));
            var resource = scaleway.Resource;
            Assert.True(resource.IsEmulated);
            Assert.Equal("http://localhost:7772", resource.RootUrlLiteral);
            Assert.Equal("http://localhost:7772/v1", await resource.BaseUrl.GetValueAsync(Ct));

            var access = await resource.AccessKey.GetValueAsync(Ct);
            var secret = await resource.SecretKey.GetValueAsync(Ct);
            Assert.Matches("^SCW[A-Z0-9]{17}$", access!);
            Assert.True(Guid.TryParse(secret, out _));
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "scaleway-secret-key");

            var runner = Assert.Single(builder.Resources, r => r.Name == "scaleway-emulator");
            var env = await Environment(runner);
            var seed = Seed(env);
            var seeded = Assert.Single(seed.Keys!);
            Assert.Equal(("default", access, secret), (seeded.Name, seeded.AccessKey, seeded.SecretKey));
            var b = seed.Behaviour!;
            Assert.Equal((30, 5000, true, 4, 10), (b.RequestsPerMinute, b.TokensPerMinute, b.Locked, b.ChunkSize, b.ChunkDelayMs));
            Assert.True(Assert.Single(b.Models!).LegacyErrors);
            Assert.Equal(1000L, b.UserBudgets!["mistral-small-3.2-24b-instruct-2506"]);
            Assert.Equal("tangkraft-havn-1", b.Reroutes!["tangkraft-old-1"]);
            Assert.Equal("/data", env["SCALEWAY_DATA_DIR"]);
            Assert.Equal("http://+:8080", env["ASPNETCORE_URLS"]);
            Assert.Contains(resource.Annotations, a => a is EmulatorResourceAnnotation);
            var container = Assert.IsType<ContainerResource>(runner);
            Assert.Equal("ghcr.io/pksorensen/scaleway-emulator", container.Annotations.OfType<ContainerImageAnnotation>().Single().Image);

            // The same keys on the next run: a developer's copied key keeps working.
            var again = DistributedApplication.CreateBuilder().AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal(secret, await again.Resource.SecretKey.GetValueAsync(Ct));
            Assert.Equal(access, await again.Resource.AccessKey.GetValueAsync(Ct));
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task AddKey_and_WithProjectId_before_or_after_RunAsEmulator_are_seeded()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var scaleway = builder.AddScaleway("scaleway");
            var before = scaleway.AddKey("2");
            scaleway.WithProjectId();
            scaleway.RunAsEmulator(e => e.WithDataDir(dir));
            var after = scaleway.AddKey("3");

            Assert.Equal(["2", "3"], scaleway.Resource.Keys.Keys.Order());
            Assert.NotSame(before.Resource, scaleway.Resource.Keys["2"]);
            Assert.DoesNotContain(builder.Resources, r => ReferenceEquals(r, before.Resource));
            Assert.Same(after.Resource, scaleway.Resource.Keys["3"]);
            var project = await scaleway.Resource.ProjectId!.GetValueAsync(Ct);
            Assert.True(Guid.TryParse(project, out _));

            var seed = Seed(await Environment(builder.Resources.Single(r => r.Name == "scaleway-emulator")));
            Assert.Equal(["default", "2", "3"], seed.Keys!.Select(k => k.Name));
            Assert.Equal(project, seed.ProjectId);
            Assert.Equal(3, seed.Keys!.Select(k => k.SecretKey).Distinct().Count());
            Assert.Throws<InvalidOperationException>(() => scaleway.AddKey("2"));
            Assert.Throws<InvalidOperationException>(() => scaleway.WithProjectId());
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task AddAdminKey_before_or_after_RunAsEmulator_is_seeded_as_an_IAM_key_never_a_data_plane_key()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var scaleway = builder.AddScaleway("scaleway");
            var real = scaleway.AddAdminKey();
            Assert.Equal("scaleway-admin-secret-key", real.Resource.Name);
            Assert.True(real.Resource.Secret);
            Assert.Equal(ScalewayResource.RealAdminRootUrl, scaleway.Resource.AdminRootUrlLiteral);
            Assert.Throws<InvalidOperationException>(() => scaleway.AddAdminKey());

            scaleway.RunAsEmulator(e => e.WithDataDir(dir).WithPort(7773).WithKeyPropagation(0.5).WithRevocationLag(2));
            var admin = scaleway.Resource.AdminKey!;
            Assert.NotSame(real.Resource, admin);
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "scaleway-admin-secret-key");
            Assert.Equal("http://localhost:7773", scaleway.Resource.AdminRootUrlLiteral);
            var value = await admin.GetValueAsync(Ct);
            Assert.True(Guid.TryParse(value, out _));

            var seed = Seed(await Environment(builder.Resources.Single(r => r.Name == "scaleway-emulator")));
            Assert.Equal(value, Assert.Single(seed.AdminKeys!).SecretKey);
            Assert.DoesNotContain(seed.Keys!, k => k.SecretKey == value);
            Assert.Equal((0.5, 2.0), (seed.Behaviour!.PropagationSeconds, seed.Behaviour.RevocationLagSeconds));

            // Added after RunAsEmulator: seeded all the same, and the same value on the next run.
            var b2 = DistributedApplication.CreateBuilder();
            var s2 = b2.AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(dir));
            var after = s2.AddAdminKey();
            Assert.Equal(value, await after.Resource.GetValueAsync(Ct));
            Assert.Equal(value, Assert.Single(Seed(await Environment(b2.Resources.Single(r => r.Name == "scaleway-emulator"))).AdminKeys!).SecretKey);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public async Task Parameters_the_AppHost_declared_stay_and_its_Project_is_the_seeded_one()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            builder.Configuration["Parameters:my-project"] = "11111111-2222-4333-8444-555555555555";
            var access = builder.AddParameter("my-access", secret: true);
            var secret = builder.AddParameter("my-secret", secret: true);
            var scaleway = builder.AddScaleway("scaleway", access, secret).WithProjectId(builder.AddParameter("my-project")).RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Contains(builder.Resources, r => ReferenceEquals(r, secret.Resource));
            Assert.Equal("scaleway-emulator-secret-key", scaleway.Resource.SecretKey.Name);
            var seed = Seed(await Environment(builder.Resources.Single(r => r.Name == "scaleway-emulator")));
            Assert.Equal("11111111-2222-4333-8444-555555555555", seed.ProjectId);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void A_user_budget_is_per_model_and_never_negative()
    {
        var builder = DistributedApplication.CreateBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddScaleway("scaleway").RunAsEmulator(e => e.WithUserBudget("mistral-small-3.2-24b-instruct-2506", -1)));
        Assert.ThrowsAny<ArgumentException>(() => builder.AddScaleway("scaleway-2").RunAsEmulator(e => e.WithUserBudget(" ", 1)));
    }

    [Fact]
    public async Task WithReference_gives_a_consumer_the_openai_settings_and_Scaleways_own()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var scaleway = builder.AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(dir).WithPort(7772)).WithProjectId();
            var app = builder.AddContainer("app", "tangkraft/app").WithReference(scaleway);
            var env = await Environment(app.Resource);
            Assert.Same(scaleway.Resource.SecretKey, env["SCALEWAY_API_KEY"]);
            Assert.Same(scaleway.Resource.SecretKey, env["SCW_SECRET_KEY"]);
            Assert.Same(scaleway.Resource.AccessKey, env["SCW_ACCESS_KEY"]);
            Assert.Same(scaleway.Resource.ProjectId, env["SCW_DEFAULT_PROJECT_ID"]);
            Assert.Equal("true", env["SCALEWAY_EMULATOR"]);
            var url = await ((ReferenceExpression)env["SCALEWAY_BASE_URL"]).GetValueAsync(Ct);
            Assert.Equal($"http://localhost:7772/{await scaleway.Resource.ProjectId!.GetValueAsync(Ct)}/v1", url);
        }
        finally { Clean(dir); }
    }

    [Fact]
    public void Under_publish_RunAsEmulator_does_nothing()
    {
        var builder = DistributedApplication.CreateBuilder(["--publisher", "manifest", "--output-path", Path.Combine(AppContext.BaseDirectory, "manifest-" + Guid.NewGuid().ToString("n"))]);
        var scaleway = builder.AddScaleway("scaleway").RunAsEmulator();
        Assert.False(scaleway.Resource.IsEmulated);
        Assert.DoesNotContain(builder.Resources, r => r.Name == "scaleway-emulator");
    }
}
