using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

public sealed class GitHostingTests
{
    /// <summary>A directory that looks like a pks-agent-git checkout (only its Dockerfile is checked).</summary>
    private static string FakeGitCheckout()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-agent-git");
        Directory.CreateDirectory(dir);
        var dockerfile = Path.Combine(dir, "Dockerfile");
        if (!File.Exists(dockerfile)) File.WriteAllText(dockerfile, "FROM scratch\n");
        return dir;
    }

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator-git");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static async Task<Dictionary<string, object>> RunEnvironmentAsync(IResource resource)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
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

    private static void Allocate(IResource resource, int port)
    {
        foreach (var e in resource.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", port);
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai) Platform(bool gitFirst)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai");
        void Git() => ai.WithGit(o =>
        {
            o.HostPort = 7391;
            o.DockerfileContext = FakeGitCheckout();
            o.Owner = "tangkraft";
            o.Volume = "tangkraft-git";
        });
        if (gitFirst) Git();
        ai.RunAsEmulator(o =>
        {
            o.HostPort = 7300;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "git-ai-data");
        });
        if (!gitFirst) Git();
        ai.WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
            .WithSeedProject("service-answers", "Service Answers", p => p.Repo())
            .WithSeedProject("parts-lookup", "Parts Lookup");
        return (builder, ai);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithGit_adds_the_git_container_and_wires_the_emulator(bool gitFirst)
    {
        var (builder, ai) = Platform(gitFirst);
        var git = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "ai-git"));
        Assert.True(git.TryGetAnnotationsOfType<DockerfileBuildAnnotation>(out var build));
        Assert.Equal(FakeGitCheckout(), Assert.Single(build).ContextPath);
        var endpoint = Assert.Single(git.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal((7391, 8080, false), (endpoint.Port, endpoint.TargetPort, endpoint.IsProxied));
        Assert.Contains(git.Annotations.OfType<HealthCheckAnnotation>(), _ => true);
        var volume = Assert.Single(git.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal(("tangkraft-git", "/app/user-data"), (volume.Source, volume.Target));

        var gitEnv = await RunEnvironmentAsync(git);
        Assert.Equal("http://localhost:7391", await ResolveAsync(gitEnv["GIT_PUBLIC_URL"]));
        var adminToken = await ResolveAsync(gitEnv["GIT_ADMIN_TOKEN"]);
        Assert.True(adminToken!.Length >= 32);

        var emulator = ai.Resource.Emulator!;
        Assert.Contains(emulator.Annotations.OfType<WaitAnnotation>(), w => w.Resource == git);
        Allocate(git, 7391);
        Allocate(emulator, 7300);
        var env = await RunEnvironmentAsync(emulator);
        Assert.Equal("http://localhost:7391", await ResolveAsync(env["AIPLATFORM_GIT_URL"]));
        Assert.Equal(adminToken, await ResolveAsync(env["AIPLATFORM_GIT_ADMIN_TOKEN"]));
        Assert.Equal("tangkraft", await ResolveAsync(env["AIPLATFORM_GIT_OWNER"]));
        var reader = await ResolveAsync(env["AIPLATFORM_GIT_READER"]);
        Assert.Matches("^aipgr_[A-Za-z0-9]{32,}$", reader!);
        Assert.NotEqual(adminToken, reader!["aipgr_".Length..]);

        var config = JsonNode.Parse((await ResolveAsync(env[AIGatewayHostingExtensions.EnvConfig]))!)!;
        var seeds = config["seedProjects"]!.AsArray();
        Assert.True(seeds.Single(s => s!["id"]!.GetValue<string>() == "service-answers")!["repo"]!.GetValue<bool>());
        Assert.False(seeds.Single(s => s!["id"]!.GetValue<string>() == "parts-lookup")!["repo"]!.GetValue<bool>());
        // Secrets never go into the JSON document, which the dashboard shows whole.
        Assert.DoesNotContain(adminToken, config.ToJsonString());
    }

    [Fact]
    public async Task WithGitReader_gives_the_proxy_base_and_the_reader_secret()
    {
        var (builder, ai) = Platform(gitFirst: false);
        var worker = builder.AddExecutable("serve", "true", ".").WithGitReader(ai);
        var box = builder.AddContainer("box", "alpine").WithGitReader(ai);
        Allocate(ai.Resource.Emulator!, 7300);
        var emulatorReader = await ResolveAsync((await RunEnvironmentAsync(ai.Resource.Emulator!))["AIPLATFORM_GIT_READER"]);

        var env = await RunEnvironmentAsync(worker.Resource);
        Assert.Equal("http://localhost:7300/x/agentics/git", await ResolveAsync(env["AIPLATFORM_GIT_URL_BASE"]));
        Assert.Equal(emulatorReader, await ResolveAsync(env["AIPLATFORM_GIT_READER"]));
        var boxEnv = await RunEnvironmentAsync(box.Resource);
        Assert.Equal("http://host.docker.internal:7300/x/agentics/git", await ResolveAsync(boxEnv["AIPLATFORM_GIT_URL_BASE"]));
    }

    [Fact]
    public async Task Without_WithGit_the_emulator_gets_no_git_and_a_reader_is_a_clear_error()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o => { o.HostPort = 7300; o.SourceProject = FakeEmulatorProject(); });
        Allocate(ai.Resource.Emulator!, 7300);
        var env = await RunEnvironmentAsync(ai.Resource.Emulator!);
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("AIPLATFORM_GIT", StringComparison.Ordinal));
        var worker = builder.AddExecutable("serve", "true", ".").WithGitReader(ai);
        await Assert.ThrowsAsync<DistributedApplicationException>(() => RunEnvironmentAsync(worker.Resource));
    }

    [Fact]
    public void WithGit_needs_a_checkout_or_an_image_and_only_once()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai");
        var none = Assert.Throws<DistributedApplicationException>(() => ai.WithGit());
        Assert.Contains("DockerfileContext", none.Message);
        var missing = Assert.Throws<DistributedApplicationException>(() =>
            ai.WithGit(o => o.DockerfileContext = Path.Combine(AppContext.BaseDirectory, ".local", "no-such-checkout")));
        Assert.Contains("Dockerfile", missing.Message);

        ai.WithGit(o => { o.Image = "registry.example.test/agent-git"; o.Tag = "1.4.0"; o.Volume = ""; });
        var git = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "ai-git"));
        var image = Assert.Single(git.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("1.4.0", image.Tag);
        Assert.Empty(git.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Throws<InvalidOperationException>(() => ai.WithGit(o => o.Image = "x"));
    }

    [Fact]
    public async Task WithPipeline_hands_the_emulator_browser_addresses_and_source_mode_gets_no_hook()
    {
        var (builder, ai) = Platform(gitFirst: true);
        var home = builder.AddExecutable("home", "true", ".").WithHttpEndpoint(port: 7373, name: "http");
        ai.WithPipeline("service-answers", p => p.Demo(home.GetEndpoint("http")).Prod("http://localhost:7374/"))
            .WithPipeline("parts-lookup", p => p.Demo("http://localhost:7375"));
        Assert.Throws<ArgumentException>(() => ai.WithPipeline("Not An Id", p => p.Demo("http://x")));
        Allocate(ai.Resource.Emulator!, 7300);
        Allocate(builder.Resources.Single(r => r.Name == "ai-git"), 7391);
        var env = await RunEnvironmentAsync(ai.Resource.Emulator!);
        var map = JsonNode.Parse((await ResolveAsync(env["AIPLATFORM_PIPELINE_JSON"]))!)!;
        Assert.Equal("http://localhost:7373", map["service-answers"]!["demo"]!.GetValue<string>());
        Assert.Equal("http://localhost:7374", map["service-answers"]!["prod"]!.GetValue<string>());
        Assert.Equal("http://localhost:7375", map["parts-lookup"]!["demo"]!.GetValue<string>());
        Assert.Null(map["parts-lookup"]!["prod"]);
        // A host process is not on the git container's network: the poll is its only path.
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("AIPLATFORM_GIT_HOOK", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_platform_container_gets_the_push_webhook_address_and_secret()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.Image = "registry.example.test/aip-emulator";
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "git-ai-data-container");
            })
            .WithGit(o => { o.Image = "registry.example.test/agent-git"; o.HostPort = 7391; });
        Allocate(ai.Resource.Emulator!, 7300);
        Allocate(builder.Resources.Single(r => r.Name == "ai-git"), 7391);
        var env = await RunEnvironmentAsync(ai.Resource.Emulator!);
        Assert.Equal("http://ai-emulator:8080/x/agentics/hooks/git", await ResolveAsync(env["AIPLATFORM_GIT_HOOK_URL"]));
        var secret = await ResolveAsync(env["AIPLATFORM_GIT_HOOK_SECRET"]);
        Assert.True(secret!.Length >= 32);
        Assert.NotEqual(secret, await ResolveAsync(env["AIPLATFORM_GIT_ADMIN_TOKEN"]));
        Assert.False(env.ContainsKey("AIPLATFORM_PIPELINE_JSON"));
    }
}
