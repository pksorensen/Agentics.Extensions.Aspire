using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// One git repo per project behind the platform (port contract P§4.1-P§4.2, P§7.1): a pks-agent-git
/// container next to the emulator. Clients only ever see the platform's git proxy at
/// <c>{platform}/x/agentics/git/{project}.git</c>; the git host's own address, its admin token and
/// the per-repo tokens stay inside the AppHost and the platform.
/// </summary>
public static class AIGatewayGitExtensions
{
    internal const string ContainerUserData = "/app/user-data";
    internal const int ContainerPort = 8080;

    /// <summary>
    /// Adds the git host as container <c>{gateway}-git</c> and wires the platform to it: every project
    /// created on the platform gets a repo, and the platform serves git smart HTTP for it. The host is
    /// built from a pks-agent-git checkout (<see cref="AIGitOptions.DockerfileContext"/>) or pulled
    /// from <see cref="AIGitOptions.Image"/>; there is no default image yet.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithGit(this IResourceBuilder<AIGatewayResource> gateway,
        Action<AIGitOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (gateway.Resource.Git is not null)
            throw new InvalidOperationException($"WithGit was already called on '{gateway.Resource.Name}'.");
        var options = new AIGitOptions();
        configure?.Invoke(options);
        var app = gateway.ApplicationBuilder;
        var name = gateway.Resource.Name;

        IResourceBuilder<ContainerResource> container;
        if (!string.IsNullOrWhiteSpace(options.DockerfileContext))
        {
            var context = Path.GetFullPath(Path.IsPathRooted(options.DockerfileContext)
                ? options.DockerfileContext
                : Path.Combine(app.AppHostDirectory, options.DockerfileContext));
            if (app.ExecutionContext.IsRunMode && !File.Exists(Path.Combine(context, options.Dockerfile)))
                throw new DistributedApplicationException(
                    $"WithGit on '{name}': no {options.Dockerfile} in '{context}'. Point DockerfileContext at a pks-agent-git checkout.");
            container = app.AddDockerfile($"{name}-git", context, options.Dockerfile);
        }
        else if (!string.IsNullOrWhiteSpace(options.Image))
        {
            container = app.AddContainer($"{name}-git", options.Image, options.Tag ?? "latest");
        }
        else
        {
            throw new DistributedApplicationException(
                $"WithGit on '{name}' needs DockerfileContext (a pks-agent-git checkout) or Image: no public git host image is published yet.");
        }

        var adminToken = ParameterResourceBuilderExtensions.CreateGeneratedParameter(app, $"{name}-git-admin", secret: true,
            new GenerateParameterDefault { MinLength = 32, Special = false });
        var reader = ParameterResourceBuilderExtensions.CreateGeneratedParameter(app, $"{name}-git-reader", secret: true,
            new GenerateParameterDefault { MinLength = 32, Special = false, Upper = true, Lower = true, Numeric = true });

        var publicUrl = options.HostPort is { } port ? $"http://localhost:{port}" : null;
        container
            .WithHttpEndpoint(port: options.HostPort, targetPort: ContainerPort, name: AIGatewayResource.HttpEndpointName,
                isProxied: options.HostPort is null)
            .WithHttpHealthCheck("/_mgmt/health", endpointName: AIGatewayResource.HttpEndpointName)
            .WithEnvironment("GIT_ADMIN_TOKEN", adminToken)
            .WithParentRelationship(gateway.Resource)
            .ExcludeFromManifest();
        if (publicUrl is not null) container.WithEnvironment("GIT_PUBLIC_URL", publicUrl);
        else container.WithEnvironment("GIT_PUBLIC_URL", container.GetEndpoint(AIGatewayResource.HttpEndpointName));
        var volume = options.Volume ?? $"{name}-git";
        if (volume.Length > 0) container.WithVolume(volume, ContainerUserData);

        gateway.Resource.Git = new AIGatewayResource.GitHost(container.Resource,
            string.IsNullOrWhiteSpace(options.Owner) ? AIPlatformIds.Slug(name) ?? name : options.Owner!,
            adminToken, reader);
        gateway.Resource.Dependencies.Add(container.Resource);
        if (gateway.Resource.Emulator is { } emulator)
            emulator.Annotations.Add(new WaitAnnotation(container.Resource, WaitType.WaitUntilHealthy));
        return gateway;
    }

    /// <summary>
    /// Gives a resource read access to every project's repo through the platform:
    /// <c>AIPLATFORM_GIT_URL_BASE</c> (<c>{platform}/x/agentics/git</c>) and <c>AIPLATFORM_GIT_READER</c>
    /// (the reader secret R, which opens fetch and nothing else). Use it with
    /// <c>git -c "http.extraHeader=Authorization: Bearer $AIPLATFORM_GIT_READER" clone $AIPLATFORM_GIT_URL_BASE/{p}.git</c>.
    /// </summary>
    public static IResourceBuilder<T> WithGitReader<T>(this IResourceBuilder<T> resource, IResourceBuilder<AIGatewayResource> platform)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(platform);
        var gateway = platform.Resource;
        var container = resource.Resource.IsContainer();
        resource.WithEnvironment(async ctx =>
        {
            var git = gateway.Git ?? throw new DistributedApplicationException(
                $"'{resource.Resource.Name}' reads git through '{gateway.Name}', which has no git: call WithGit() on it.");
            var url = gateway.FixedPlatformUrl
                ?? AIPlatformTokenCache.Canonicalize((await gateway.Endpoint.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false))!);
            if (container) url = AIPlatformBinding.ForContainer(url);
            ctx.EnvironmentVariables["AIPLATFORM_GIT_URL_BASE"] = url + "/x/agentics/git";
            ctx.EnvironmentVariables["AIPLATFORM_GIT_READER"] = git.ReaderValue;
        });
        return resource;
    }

    /// <summary>The emulator's half: where the git host is and the secrets it shares with it.</summary>
    internal static void AddEmulatorEnvironment(AIGatewayResource gateway, EnvironmentCallbackContext ctx)
    {
        if (gateway.Git is not { } git) return;
        ctx.EnvironmentVariables["AIPLATFORM_GIT_URL"] = new EndpointReference(git.Container, AIGatewayResource.HttpEndpointName);
        ctx.EnvironmentVariables["AIPLATFORM_GIT_ADMIN_TOKEN"] = git.AdminToken;
        ctx.EnvironmentVariables["AIPLATFORM_GIT_OWNER"] = git.Owner;
        ctx.EnvironmentVariables["AIPLATFORM_GIT_READER"] = git.ReaderValue;
    }
}

/// <summary>Options for <see cref="AIGatewayGitExtensions.WithGit"/>.</summary>
public sealed class AIGitOptions
{
    /// <summary>A fixed host port for the git host, unproxied (container port 8080). Only for
    /// looking at it directly: clients use the platform's proxy.</summary>
    public int? HostPort { get; set; }

    /// <summary>Build the git host from a pks-agent-git checkout (the directory holding its <c>Dockerfile</c>).
    /// Relative paths are resolved against the AppHost directory.</summary>
    public string? DockerfileContext { get; set; }

    /// <summary>The Dockerfile inside <see cref="DockerfileContext"/>. Default <c>Dockerfile</c>.</summary>
    public string Dockerfile { get; set; } = "Dockerfile";

    /// <summary>A git host image to pull instead of building one.</summary>
    public string? Image { get; set; }

    /// <summary>Image tag. Default <c>latest</c>.</summary>
    public string? Tag { get; set; }

    /// <summary>The owner segment every project repo lives under on the git host. Default: the gateway name.</summary>
    public string? Owner { get; set; }

    /// <summary>Docker volume for the repos (mounted at <c>/app/user-data</c>). Default <c>{gateway}-git</c>;
    /// empty for none (repos then vanish with the container).</summary>
    public string? Volume { get; set; }
}
