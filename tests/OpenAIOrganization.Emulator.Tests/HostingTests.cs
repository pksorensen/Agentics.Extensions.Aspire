using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.OpenAIOrganization.Emulator;

namespace OpenAIOrganization.Emulator.Tests;

/// <summary>The AppHost side: <c>AddOpenAIOrganization</c>, <c>RunAsEmulator</c> and <c>WithReference</c>. Nothing starts
/// and no port is bound; the pinned ports are only written into URLs.</summary>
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

    private static async Task<string?> Value(object value) => value switch
    {
        string s => s,
        IValueProvider p => await p.GetValueAsync(TestContext.Current.CancellationToken),
        _ => value.ToString(),
    };

    [Fact]
    public void AddOpenAIOrganization_is_the_real_api_with_two_secret_parameters()
    {
        var builder = DistributedApplication.CreateBuilder();
        var openai = builder.AddOpenAIOrganization("openai");
        var resource = openai.Resource;
        Assert.False(resource.IsEmulated);
        Assert.Equal("https://api.openai.com/v1", resource.UrlLiteral);
        Assert.Equal("openai-key", resource.ApiKey.Name);
        Assert.Equal("openai-admin-key", resource.AdminKey.Name);
        Assert.True(resource.ApiKey.Secret);
        Assert.True(resource.AdminKey.Secret);
    }

    [Fact]
    public async Task RunAsEmulator_seeds_the_emulator_and_replaces_the_real_parameters()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e => e
                .WithDefaultProject("Tangkraft dev", "EU")
                .WithDefaultKeySpendLimit(500)
                .WithProtectedProject("Tangkraft production", refuseWrites: true)
                .WithUsageLag(900).WithProjectListLag(5700).WithCredit(25).WithStreaming(8)
                .WithAllowListReachingExistingKeys()
                .WithSeatPlan(new("business", Seats: [new("pilot@seat.test", "Test Pilot")]))
                .WithRetiredModel("gpt-5-nano")
                .WithModel("gpt-6.1-terra", 1, 5).WithModel("text-embedding-3-small", 0.02, 0, embedding: true)
                .WithPort(7772)
                .WithDataDir(dir));
            var resource = openai.Resource;
            Assert.True(resource.IsEmulated);
            Assert.Equal("http://localhost:7772/v1", resource.UrlLiteral);
            Assert.Equal("http://localhost:7772/v1", await resource.Url.GetValueAsync(TestContext.Current.CancellationToken));

            var key = await resource.ApiKey.GetValueAsync(TestContext.Current.CancellationToken);
            var admin = await resource.AdminKey.GetValueAsync(TestContext.Current.CancellationToken);
            Assert.StartsWith("sk-proj-", key);
            Assert.StartsWith("sk-admin-", admin);
            Assert.True(resource.ApiKey.Secret);
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "openai-key");
            Assert.Single(builder.Resources.OfType<ParameterResource>(), p => p.Name == "openai-admin-key");
            Assert.True(resource.TryGetLastAnnotation<EmulatorResourceAnnotation>(out _));

            var runner = Assert.Single(builder.Resources, r => r.Name == "openai-emulator");
            Assert.IsType<ContainerResource>(runner);
            var env = await Environment(runner);
            var seed = JsonSerializer.Deserialize<OpenAIEmulatorSeed>((string)env[OpenAIEmulatorExtensions.SeedKey])!;
            Assert.Equal([admin!], seed.AdminKeys!);
            var project = seed.Projects![0];
            Assert.Equal(resource.Emulator!.ProjectId, project.Id);
            Assert.Equal("Tangkraft dev", project.Name);
            Assert.Equal("EU", project.Residency);
            Assert.Equal(key, project.Keys![0].Value);
            Assert.Equal(500, project.Keys[0].SpendLimitCents);
            var protectedProject = seed.Projects[1];
            Assert.True(protectedProject.Protected);
            Assert.Equal(resource.Emulator.ProtectedProjectId, protectedProject.Id);
            Assert.Equal("business", seed.SeatPlan!.PlanType);
            Assert.Equal("pilot@seat.test", Assert.Single(seed.SeatPlan.Seats!).Email);
            var behaviour = seed.Behaviour!;
            Assert.Equal(900, behaviour.UsageLagSeconds);
            Assert.Equal(5700, behaviour.ProjectListLagMs);
            Assert.Equal(25m, behaviour.CreditUsd);
            Assert.Equal(8, behaviour.ChunkSize);
            Assert.True(behaviour.RefuseProtectedWrites);
            Assert.True(behaviour.AllowListReachesExistingKeys);
            Assert.Equal(["gpt-5-nano"], behaviour.RetiredModels!);
            Assert.Equal(2, behaviour.Models!.Count);
            Assert.True(behaviour.Models[1].Embedding);
            Assert.Equal("/data", env["OPENAI_DATA_DIR"]);

            // The same keys and project on the next run: a developer's copied key keeps working.
            var again = DistributedApplication.CreateBuilder().AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal(key, await again.Resource.ApiKey.GetValueAsync(TestContext.Current.CancellationToken));
            Assert.Equal(admin, await again.Resource.AdminKey.GetValueAsync(TestContext.Current.CancellationToken));
            Assert.Equal(resource.Emulator.ProjectId, again.Resource.Emulator!.ProjectId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RunAsEmulator_twice_throws()
    {
        var dir = TempDir();
        try
        {
            var openai = DistributedApplication.CreateBuilder().AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Throws<InvalidOperationException>(() => openai.RunAsEmulator(e => e.WithDataDir(dir)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RunAsEmulator_does_nothing_under_publish()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--publisher", "manifest", "--output-path", TempDir()]);
        var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator();
        Assert.False(openai.Resource.IsEmulated);
        Assert.DoesNotContain(builder.Resources, r => r.Name == "openai-emulator");
    }

    [Fact]
    public async Task Own_parameters_stay_and_the_seeded_ones_get_emulator_names()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var key = builder.AddParameter("tangkraft-openai-key", secret: true);
            var adminKey = builder.AddParameter("tangkraft-openai-admin", secret: true);
            var openai = builder.AddOpenAIOrganization("openai", key, adminKey).RunAsEmulator(e => e.WithDataDir(dir));
            Assert.Equal("openai-emulator-key", openai.Resource.ApiKey.Name);
            Assert.Equal("openai-emulator-admin-key", openai.Resource.AdminKey.Name);
            Assert.Contains(builder.Resources, r => r.Name == "tangkraft-openai-key");
            Assert.StartsWith("sk-proj-", await openai.Resource.ApiKey.GetValueAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task FromSource_runs_the_project_and_in_memory_state_sets_no_data_dir()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/OpenAIOrganization.Emulator/OpenAIOrganization.Emulator.csproj"));
            builder.AddOpenAIOrganization("openai").RunAsEmulator(e => e.FromSource(source).WithInMemoryState().WithDataDir(dir));
            var runner = Assert.Single(builder.Resources, r => r.Name == "openai-emulator");
            Assert.IsNotType<ContainerResource>(runner);
            var env = await Environment(runner);
            Assert.False(env.ContainsKey("OPENAI_DATA_DIR"));
            Assert.True(env.ContainsKey(OpenAIEmulatorExtensions.SeedKey));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task WithReference_gives_the_base_url_and_both_keys_real_and_emulated()
    {
        var dir = TempDir();
        try
        {
            var builder = DistributedApplication.CreateBuilder();
            var real = builder.AddOpenAIOrganization("real");
            var app = builder.AddContainer("tangkraft-api", "tangkraft/api").WithReference(real);
            var env = await Environment(app.Resource);
            Assert.Equal("https://api.openai.com/v1", await Value(env["OPENAI_BASE_URL"]));
            Assert.Same(real.Resource.ApiKey, env["OPENAI_API_KEY"]);
            Assert.Same(real.Resource.AdminKey, env["OPENAI_ADMIN_KEY"]);
            Assert.False(env.ContainsKey("OPENAI_EMULATOR"));

            var emulated = builder.AddOpenAIOrganization("emu").RunAsEmulator(e => e.WithPort(7773).WithDataDir(dir));
            var other = builder.AddContainer("tangkraft-worker", "tangkraft/worker").WithReference(emulated, "LLM");
            var env2 = await Environment(other.Resource);
            Assert.Equal("http://localhost:7773/v1", await Value(env2["LLM_BASE_URL"]));
            Assert.Equal("true", env2["LLM_EMULATOR"]);
            Assert.True(other.Resource.TryGetAnnotationsOfType<WaitAnnotation>(out var waits));
            Assert.Contains(waits, w => w.Resource.Name == "emu-emulator");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
