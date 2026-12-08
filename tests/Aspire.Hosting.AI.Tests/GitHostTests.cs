using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>AddGitHost: the real provider under publish, the pks-agent-git emulator under run.</summary>
public sealed class GitHostTests
{
    private static IDistributedApplicationBuilder Builder(bool publish = false) =>
        publish
            ? DistributedApplication.CreateBuilder(["--publisher", "manifest", "--output-path",
                Path.Combine(AppContext.BaseDirectory, ".local", "git-host-publish")])
            : DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });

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

    private static void Allocate(IResource resource, int port)
    {
        foreach (var e in resource.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", port);
    }

    [Fact]
    public async Task Run_mode_RunAsEmulator_starts_pks_agent_git_in_place_of_GitHub()
    {
        var builder = Builder();
        var git = builder.AddGitHost("git")
            .GitHub("tangkraft")
            .RunAsEmulator(o => { o.Image = "registry.example.test/agent-git"; o.Tag = "0.9.0"; o.HostPort = 7691; });

        Assert.Equal(GitProviderKind.Emulator, git.Resource.Provider);
        Assert.NotNull(git.Resource.GitHub); // the deploy provider stays configured
        Assert.Equal("tangkraft", git.Resource.Owner); // the emulator takes the GitHub owner
        // The GitHub token is a deploy-time parameter: under aspire start it would only show "value missing".
        Assert.DoesNotContain(builder.Resources, r => r.Name == "git-github-token");

        var container = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "git-emulator"));
        Assert.Equal("0.9.0", Assert.Single(container.Annotations.OfType<ContainerImageAnnotation>()).Tag);
        Assert.True(container.TryGetAnnotationsOfType<ResourceRelationshipAnnotation>(out var rel)
            && rel.Any(r => r.Resource == git.Resource && r.Type == "Parent"));
        var endpoint = Assert.Single(container.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal((7691, 8080, false), (endpoint.Port, endpoint.TargetPort, endpoint.IsProxied));
        var volume = Assert.Single(container.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal(("git-data", "/app/user-data"), (volume.Source, volume.Target));
        Assert.True(container.TryGetAnnotationsOfType<ManifestPublishingCallbackAnnotation>(out _), "the emulator never reaches a manifest");

        var api = builder.AddExecutable("api", "true", ".").WithReference(git);
        Allocate(container, 7691);
        var env = await EnvironmentOf(api.Resource);
        Assert.Equal("emulator", await ResolveAsync(env["GIT_PROVIDER"]));
        Assert.Equal("http://localhost:7691/tangkraft", await ResolveAsync(env["GIT_URL"]));
        Assert.Equal("http://localhost:7691/_mgmt", await ResolveAsync(env["GIT_API"]));
        Assert.Equal("tangkraft", await ResolveAsync(env["GIT_OWNER"]));
        var containerEnv = await EnvironmentOf(container);
        Assert.Equal(await ResolveAsync(containerEnv["GIT_ADMIN_TOKEN"]), await ResolveAsync(env["GIT_TOKEN"]));
        Assert.Equal("http://localhost:7691", await ResolveAsync(containerEnv["GIT_PUBLIC_URL"]));
    }

    [Fact]
    public async Task Publish_mode_has_no_container_and_hands_out_GitHub_with_the_token_parameter()
    {
        var builder = Builder(publish: true);
        var git = builder.AddGitHost("git")
            .GitHub("tangkraft")
            .RunAsEmulator(o => o.Image = "registry.example.test/agent-git");

        Assert.Equal(GitProviderKind.GitHub, git.Resource.Provider);
        Assert.DoesNotContain(builder.Resources, r => r.Name == "git-emulator");
        Assert.DoesNotContain(builder.Resources, r => r.IsContainer());
        var token = Assert.IsType<ParameterResource>(builder.Resources.Single(r => r.Name == "git-github-token"));
        Assert.True(token.Secret);

        var api = builder.AddContainer("api", "registry.example.test/api").WithReference(git, "SOURCE");
        var env = await EnvironmentOf(api.Resource, DistributedApplicationOperation.Publish);
        Assert.Equal("github", env["SOURCE_PROVIDER"]);
        Assert.Equal("https://github.com/tangkraft", env["SOURCE_URL"]);
        Assert.Equal("https://api.github.com", env["SOURCE_API"]);
        Assert.Same(token, env["SOURCE_TOKEN"]); // a parameter, never a value
        Assert.Equal("https://github.com/tangkraft", await git.Resource.RepositoryBase.GetValueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_GitHub_App_is_three_parameters_and_never_a_token()
    {
        var builder = Builder(publish: true);
        var appId = builder.AddParameter("gh-app-id");
        var installation = builder.AddParameter("gh-installation");
        var key = builder.AddParameter("gh-key", secret: true);
        Assert.Throws<ArgumentException>(() => builder.AddGitHost("half").GitHub("tangkraft", o => o.AppId = appId));
        var git = builder.AddGitHost("git").GitHub("tangkraft", o =>
        {
            o.AppId = appId; o.InstallationId = installation; o.PrivateKey = key;
            o.ApiUrl = "https://git.tangkraft.test/api/v3"; o.WebUrl = "https://git.tangkraft.test";
        });
        Assert.DoesNotContain(builder.Resources, r => r.Name == "git-github-token");
        var env = await EnvironmentOf(builder.AddContainer("api", "x").WithReference(git).Resource, DistributedApplicationOperation.Publish);
        Assert.False(env.ContainsKey("GIT_TOKEN"));
        Assert.Same(appId.Resource, env["GIT_GITHUB_APP_ID"]);
        Assert.Same(installation.Resource, env["GIT_GITHUB_INSTALLATION_ID"]);
        Assert.Same(key.Resource, env["GIT_GITHUB_PRIVATE_KEY"]);
        Assert.Equal("https://git.tangkraft.test/tangkraft", env["GIT_URL"]);
    }

    [Fact]
    public async Task Azure_DevOps_is_the_project_git_base_and_a_PAT_parameter()
    {
        var builder = Builder(publish: true);
        var git = builder.AddGitHost("git").AzureDevOps("tangkraft", "Platform");
        Assert.Throws<InvalidOperationException>(() => git.GitHub("tangkraft"));
        var env = await EnvironmentOf(builder.AddContainer("api", "x").WithReference(git).Resource, DistributedApplicationOperation.Publish);
        Assert.Equal("azure-devops", env["GIT_PROVIDER"]);
        Assert.Equal("https://dev.azure.com/tangkraft/Platform/_git", env["GIT_URL"]);
        Assert.Equal("Platform", env["GIT_OWNER"]);
        Assert.Equal("git-ado-token", Assert.IsType<ParameterResource>(env["GIT_TOKEN"]).Name);
    }

    [Fact]
    public async Task No_provider_is_a_clear_error_and_RunAsEmulator_needs_an_image_or_a_checkout()
    {
        var builder = Builder();
        var bare = builder.AddGitHost("bare");
        var api = builder.AddExecutable("api", "true", ".").WithReference(bare);
        var error = await Assert.ThrowsAsync<DistributedApplicationException>(() => EnvironmentOf(api.Resource));
        Assert.Contains("GitHub(owner)", error.Message);

        // With neither a checkout nor an image, the published default image is pulled at the pinned tag.
        builder.AddGitHost("git").RunAsEmulator();
        var container = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "git-emulator"));
        var image = Assert.Single(container.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal(GitHostExtensions.DefaultImage, image.Image);
        Assert.Equal(GitHostExtensions.DefaultTag, image.Tag);
    }

    [Fact]
    public async Task The_platform_binds_to_an_emulated_host_like_the_shorthand()
    {
        var builder = Builder();
        var git = builder.AddGitHost("git").GitHub("tangkraft").RunAsEmulator(o => { o.Image = "registry.example.test/agent-git"; o.HostPort = 7691; });
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7600;
                o.Image = "registry.example.test/aip-emulator";
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "git-host-ai-data");
            })
            .WithGit(git);
        var emulator = ai.Resource.Emulator!;
        Assert.Contains(emulator.Annotations.OfType<WaitAnnotation>(), w => w.Resource == git.Resource);
        Allocate(emulator, 7600);
        Allocate(git.Resource.Emulator!.Container, 7691);
        var env = await EnvironmentOf(emulator);
        Assert.False(env.ContainsKey("AIPLATFORM_GIT_PROVIDER")); // agent-git is the emulator's default
        Assert.Equal("http://localhost:7691", await ResolveAsync(env["AIPLATFORM_GIT_URL"]));
        Assert.Equal("tangkraft", await ResolveAsync(env["AIPLATFORM_GIT_OWNER"]));
        Assert.Equal("http://ai-emulator:8080/x/agentics/hooks/git", await ResolveAsync(env["AIPLATFORM_GIT_HOOK_URL"]));
        var admin = await ResolveAsync((await EnvironmentOf(git.Resource.Emulator.Container))["GIT_ADMIN_TOKEN"]);
        Assert.Equal(admin, await ResolveAsync(env["AIPLATFORM_GIT_ADMIN_TOKEN"]));
    }

    [Fact]
    public async Task Against_GitHub_the_platform_gets_the_provider_and_readers_get_no_proxy()
    {
        var builder = Builder();
        var token = builder.AddParameter("gh-token", "tangkraft-test-token", secret: true);
        var git = builder.AddGitHost("git").GitHub("tangkraft", o => o.Token = token); // no RunAsEmulator: the real host, even locally
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7600;
                o.Image = "registry.example.test/aip-emulator";
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "git-host-ai-gh");
            })
            .WithGit(git);
        var foundry = builder.AddExecutable("foundry", "true", ".").WithHttpEndpoint(port: 7681, name: "http");
        ai.WithFoundry(foundry.GetEndpoint("http"), "tangkraft-se", "k", m => m.Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"]));
        var reader = builder.AddExecutable("serve", "true", ".").WithGitReader(ai);
        Allocate(ai.Resource.Emulator!, 7600);
        Allocate(foundry.Resource, 7681);

        var env = await EnvironmentOf(ai.Resource.Emulator!);
        Assert.Equal("github", await ResolveAsync(env["AIPLATFORM_GIT_PROVIDER"]));
        Assert.Equal("tangkraft", await ResolveAsync(env["AIPLATFORM_GIT_OWNER"]));
        Assert.Equal("https://api.github.com", await ResolveAsync(env["AIPLATFORM_GIT_GITHUB_API"]));
        Assert.Equal("tangkraft-test-token", await ResolveAsync(env["AIPLATFORM_GIT_TOKEN"]));
        Assert.DoesNotContain(env.Keys, k => k is "AIPLATFORM_GIT_URL" or "AIPLATFORM_GIT_ADMIN_TOKEN" or "AIPLATFORM_GIT_HOOK_URL");
        // The token is an environment variable, never part of the config document the dashboard shows.
        Assert.DoesNotContain("tangkraft-test-token", await ResolveAsync(env[AIGatewayHostingExtensions.EnvConfig]));

        var readerEnv = await EnvironmentOf(reader.Resource);
        Assert.Equal("https://github.com/tangkraft", await ResolveAsync(readerEnv["AIPLATFORM_GIT_URL_BASE"]));
        Assert.False(readerEnv.ContainsKey("AIPLATFORM_GIT_READER"));
        var foundryEnv = await EnvironmentOf(foundry.Resource);
        Assert.DoesNotContain(foundryEnv.Keys, k => k.StartsWith("GIT_CONFIG", StringComparison.Ordinal));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource == git.Resource);
    }
}
