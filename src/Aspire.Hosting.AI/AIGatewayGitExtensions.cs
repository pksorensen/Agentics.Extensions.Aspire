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
        var hookSecret = ParameterResourceBuilderExtensions.CreateGeneratedParameter(app, $"{name}-git-hook", secret: true,
            new GenerateParameterDefault { MinLength = 32, Special = false });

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
            adminToken, reader, hookSecret);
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

    /// <summary>
    /// DEMO → PROD for one project (port contract P§4.3, P§7.1): where DEMO and PROD answer, shown by
    /// <c>GET /x/agentics/projects/{project}/pipeline</c>. The pipeline itself needs <see cref="WithGit"/>;
    /// a project without <c>WithPipeline</c> still has one, with null addresses.
    /// <code>ai.WithPipeline("home", p => p.Demo(home.GetEndpoint("http")).Prod(home.GetEndpoint("http")));</code>
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithPipeline(this IResourceBuilder<AIGatewayResource> gateway,
        string project, Action<AIPipelineBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(configure);
        if (project is null || !AIPlatformIds.IsValidId(project))
            throw new ArgumentException($"'{project}' is not a project id (lowercase letters, digits and dashes).", nameof(project));
        var builder = gateway.Resource.Pipelines.TryGetValue(project, out var existing) ? existing : new AIPipelineBuilder();
        configure(builder);
        gateway.Resource.Pipelines[project] = builder;
        return gateway;
    }

    /// <summary>
    /// The upstream's git read (port contract P§4.5): the Foundry emulator's <c>show_pipeline</c> fetches the
    /// project's <c>gitRemote</c> (the Codex-facing <c>{platform}/x/agentics/git/{p}.git</c>) with R, through
    /// <c>GIT_CONFIG_*</c> variables. A Foundry container gets an <c>insteadOf</c> rewrite to
    /// <c>host.docker.internal</c>, and the header is written for the rewritten prefix: git matches
    /// <c>http.&lt;url&gt;.extraHeader</c> after the rewrite (O-24, checked with git 2.39). Added once per
    /// upstream resource, from either <c>WithFoundry</c> overload; a no-op until <see cref="WithGit"/> is called.
    /// </summary>
    internal static void AddUpstreamGitRead(AIGatewayResource gateway, IResource upstream)
    {
        if (upstream is not IResourceWithEnvironment) return;
        if (upstream.Annotations.OfType<UpstreamGitReadAnnotation>().Any(a => ReferenceEquals(a.Gateway, gateway))) return;
        upstream.Annotations.Add(new UpstreamGitReadAnnotation(gateway));
        var container = upstream.IsContainer();
        upstream.Annotations.Add(new EnvironmentCallbackAnnotation(async ctx =>
        {
            if (gateway.Git is not { } git) return;
            var url = gateway.FixedPlatformUrl
                ?? AIPlatformTokenCache.Canonicalize((await gateway.Endpoint.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false))!);
            var reach = container ? AIPlatformBinding.ForContainer(url) : url;
            ctx.EnvironmentVariables["GIT_CONFIG_KEY_0"] = $"http.{reach}/x/agentics/git/.extraHeader";
            ctx.EnvironmentVariables["GIT_CONFIG_VALUE_0"] = ReferenceExpression.Create($"Authorization: Bearer {git.ReaderValue}");
            if (reach != url)
            {
                ctx.EnvironmentVariables["GIT_CONFIG_KEY_1"] = $"url.{reach}/x/agentics/git/.insteadOf";
                ctx.EnvironmentVariables["GIT_CONFIG_VALUE_1"] = $"{url}/x/agentics/git/";
                ctx.EnvironmentVariables["GIT_CONFIG_COUNT"] = "2";
            }
            else
            {
                ctx.EnvironmentVariables["GIT_CONFIG_COUNT"] = "1";
            }
        }));
    }

    private sealed class UpstreamGitReadAnnotation(AIGatewayResource gateway) : IResourceAnnotation
    {
        public AIGatewayResource Gateway { get; } = gateway;
    }

    /// <summary>
    /// The portal MCP server's card theme (port contract P§4.4, P§7.2): colours and words for the
    /// <c>ui://home/*</c> cards the platform proxies from the Foundry emulator at <c>/x/agentics/mcp</c>.
    /// <code>ai.WithMcp(o => o.CardTheme = AIMcpCardTheme.Load("seed/mcp-card-theme.json"));</code>
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithMcp(this IResourceBuilder<AIGatewayResource> gateway,
        Action<AIMcpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AIMcpOptions { CardTheme = gateway.Resource.CardTheme };
        configure(options);
        gateway.Resource.CardTheme = options.CardTheme;
        return gateway;
    }

    /// <summary>The emulator's half: where the git host is and the secrets it shares with it.</summary>
    internal static async Task AddEmulatorEnvironmentAsync(AIGatewayResource gateway, EnvironmentCallbackContext ctx, bool container)
    {
        if (gateway.Git is not { } git) return;
        ctx.EnvironmentVariables["AIPLATFORM_GIT_URL"] = new EndpointReference(git.Container, AIGatewayResource.HttpEndpointName);
        ctx.EnvironmentVariables["AIPLATFORM_GIT_ADMIN_TOKEN"] = git.AdminToken;
        ctx.EnvironmentVariables["AIPLATFORM_GIT_OWNER"] = git.Owner;
        ctx.EnvironmentVariables["AIPLATFORM_GIT_READER"] = git.ReaderValue;
        // Only a platform container shares the git host's network; a host process is reached by the poll alone.
        if (container && gateway.Emulator is { } emulator)
        {
            ctx.EnvironmentVariables["AIPLATFORM_GIT_HOOK_URL"] = $"http://{emulator.Name}:8080/x/agentics/hooks/git";
            ctx.EnvironmentVariables["AIPLATFORM_GIT_HOOK_SECRET"] = git.HookSecret;
        }
        if (gateway.Pipelines.Count > 0)
        {
            var map = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
            foreach (var (project, p) in gateway.Pipelines)
                map[project] = new Dictionary<string, string?>
                {
                    ["demo"] = await p.ResolveAsync(p.DemoTarget, ctx.CancellationToken).ConfigureAwait(false),
                    ["prod"] = await p.ResolveAsync(p.ProdTarget, ctx.CancellationToken).ConfigureAwait(false),
                };
            ctx.EnvironmentVariables["AIPLATFORM_PIPELINE_JSON"] = System.Text.Json.JsonSerializer.Serialize(map);
        }
    }
}

/// <summary>Where a project's DEMO and PROD answer (<see cref="AIGatewayGitExtensions.WithPipeline"/>).
/// Addresses are browser-facing: an endpoint resolves to its host-side URL, never a container one.</summary>
public sealed class AIPipelineBuilder
{
    internal object? DemoTarget { get; private set; }
    internal object? ProdTarget { get; private set; }

    public AIPipelineBuilder Demo(EndpointReference endpoint) { DemoTarget = endpoint; return this; }
    public AIPipelineBuilder Demo(string url) { DemoTarget = url; return this; }
    public AIPipelineBuilder Prod(EndpointReference endpoint) { ProdTarget = endpoint; return this; }
    public AIPipelineBuilder Prod(string url) { ProdTarget = url; return this; }

    internal async Task<string?> ResolveAsync(object? target, CancellationToken ct) => target switch
    {
        string url => url.TrimEnd('/'),
        EndpointReference e => await AIGatewayHostingExtensions.HostOriginAsync(e.Resource, e.EndpointName, ct).ConfigureAwait(false),
        _ => null,
    };
}

/// <summary>Options for <see cref="AIGatewayGitExtensions.WithMcp"/>.</summary>
public sealed class AIMcpOptions
{
    /// <summary>The card theme; null leaves the cards as the Foundry emulator serves them.</summary>
    public AIMcpCardTheme? CardTheme { get; set; }
}

/// <summary>
/// The MCP card theme (P§8.2): CSS custom properties for light and dark, the mark's colours, and literal
/// text replacements (<c>from → to</c>) applied to the card HTML.
/// </summary>
public sealed record AIMcpCardTheme
{
    public IReadOnlyDictionary<string, string> CssVars { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Dark { get; init; } = new Dictionary<string, string>();
    public AIMcpCardMark? Mark { get; init; }
    public IReadOnlyDictionary<string, string> Words { get; init; } = new Dictionary<string, string>();

    /// <summary>Reads a theme from a JSON file in the P§8.2 shape (<c>{cssVars, dark, mark: {bg, fg}, words}</c>).
    /// A relative path is resolved against the current directory, which is the AppHost's under Aspire.</summary>
    public static AIMcpCardTheme Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = File.ReadAllText(path);
        return System.Text.Json.JsonSerializer.Deserialize<AIMcpCardTheme>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new DistributedApplicationException($"'{path}' holds no card theme.");
    }
}

public sealed record AIMcpCardMark(string? Bg, string? Fg);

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
