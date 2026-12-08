using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// A git host as an Aspire resource, in the Azure-integration idiom: the real provider by default
/// (<see cref="GitHub"/>, <see cref="AzureDevOps"/>), and a local stand-in under <c>aspire start</c>
/// (<see cref="RunAsEmulator"/>), so the same AppHost runs on a laptop and deploys against the real host.
/// <code>
/// var git = builder.AddGitHost("git")
///     .GitHub("tangkraft")                       // deploy: repos in github.com/tangkraft, token as parameter git-github-token
///     .RunAsEmulator(o => o.HostPort = 7691);    // aspire start: a pks-agent-git container instead
/// builder.AddProject&lt;Projects.Api&gt;("api").WithReference(git);
/// </code>
/// </summary>
public static class GitHostExtensions
{
    /// <summary>The image <see cref="RunAsEmulator"/> pulls by default: pks-agent-git, published as a public
    /// image from closed source (diagnostic AGXGIT001).</summary>
    public const string DefaultImage = "registry.agentics.dk/agentics/pks-agent-git";

    /// <summary>The tag pulled when <see cref="GitEmulatorOptions.Tag"/> is not set.</summary>
    public const string DefaultTag = "1.1.0";

    /// <summary>Whether <see cref="DefaultImage"/> is pullable.</summary>
    internal static bool DefaultImagePublished { get; set; } = true;

    internal const string ContainerUserData = "/app/user-data";
    internal const int ContainerPort = 8080;

    /// <summary>Adds a git host. Give it a real provider with <see cref="GitHub"/> or <see cref="AzureDevOps"/>,
    /// and a local server under <c>aspire start</c> with <see cref="RunAsEmulator"/>.</summary>
    public static IResourceBuilder<GitHostResource> AddGitHost(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var resource = new GitHostResource(name);
        return builder.AddResource(resource)
            .ExcludeFromManifest()
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "GitHost",
                State = new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info),
                Properties = [],
            })
            .OnInitializeResource((r, e, ct) =>
            {
                _ = Task.Run(() => PublishStateAsync(r, e.Notifications, e.Logger, ct), ct);
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// GitHub as the real provider: one repo per name under <paramref name="owner"/> (an organisation, or a
    /// user with <see cref="GitHubOptions.UserAccount"/>). Without a token or a GitHub App in
    /// <paramref name="configure"/>, a secret parameter <c>{name}-github-token</c> is added: set it in user
    /// secrets, or answer the deploy prompt.
    /// </summary>
    public static IResourceBuilder<GitHostResource> GitHub(this IResourceBuilder<GitHostResource> git, string owner,
        Action<GitHubOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        EnsureNoRealProvider(git.Resource);
        var options = new GitHubOptions();
        configure?.Invoke(options);
        var app = options.AppId ?? options.InstallationId ?? options.PrivateKey;
        if (app is not null && (options.AppId is null || options.InstallationId is null || options.PrivateKey is null))
            throw new ArgumentException($"Git host '{git.Resource.Name}': a GitHub App needs AppId, InstallationId and PrivateKey together.");
        if (app is not null && options.Token is not null)
            throw new ArgumentException($"Git host '{git.Resource.Name}': give a Token or a GitHub App, not both.");
        if (app is not null && options.UserAccount)
            throw new ArgumentException($"Git host '{git.Resource.Name}': a GitHub App installation cannot create user repos; use a Token with UserAccount.");

        var settings = new GitHubProviderSettings(owner)
        {
            ApiUrl = options.ApiUrl,
            WebUrl = options.WebUrl,
            UserAccount = options.UserAccount,
            PrivateRepositories = options.PrivateRepositories,
            AppId = options.AppId?.Resource,
            InstallationId = options.InstallationId?.Resource,
            PrivateKey = options.PrivateKey?.Resource,
            Token = options.Token?.Resource
                ?? (app is null ? Generated(git, $"{git.Resource.Name}-github-token") : null),
        };
        git.Resource.GitHub = settings;
        return git;
    }

    private static ParameterResource Generated(IResourceBuilder<GitHostResource> git, string name)
    {
        var parameter = git.ApplicationBuilder.AddParameter(name, secret: true).Resource;
        git.Resource.GeneratedParameters.Add(parameter);
        if (git.Resource.Emulator is not null) git.ApplicationBuilder.Resources.Remove(parameter);
        return parameter;
    }

    /// <summary>
    /// Azure DevOps as the real provider: repos in <paramref name="project"/> of <paramref name="organization"/>.
    /// Without a token in <paramref name="configure"/>, a secret parameter <c>{name}-ado-token</c> is added.
    /// The AI platform emulator does not create Azure DevOps repos yet (see the README).
    /// </summary>
    public static IResourceBuilder<GitHostResource> AzureDevOps(this IResourceBuilder<GitHostResource> git, string organization,
        string project, Action<AzureDevOpsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        EnsureNoRealProvider(git.Resource);
        var options = new AzureDevOpsOptions();
        configure?.Invoke(options);
        git.Resource.AzureDevOps = new AzureDevOpsProviderSettings(organization, project)
        {
            Url = options.Url,
            Token = options.Token?.Resource ?? Generated(git, $"{git.Resource.Name}-ado-token"),
        };
        return git;
    }

    /// <summary>
    /// Under <c>aspire start</c>, runs a local pks-agent-git server (<c>{name}-emulator</c>) in place of the
    /// real provider: repos, smart HTTP and the <c>/_mgmt</c> API, with a generated admin token. Under
    /// <c>aspire publish</c>/<c>deploy</c> this does nothing, so the real provider stays in charge.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("AGXGIT001", UrlFormat = "https://github.com/pksorensen/Agentics.Extensions.Aspire/blob/main/docs/diagnostics/{0}.md")]
    public static IResourceBuilder<GitHostResource> RunAsEmulator(this IResourceBuilder<GitHostResource> git,
        Action<GitEmulatorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        var app = git.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return git;
        if (git.Resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{git.Resource.Name}'.");
        var options = new GitEmulatorOptions();
        configure?.Invoke(options);
        var name = git.Resource.Name;
        var owner = !string.IsNullOrWhiteSpace(options.Owner) ? options.Owner!
            : git.Resource.GitHub?.Owner ?? git.Resource.AzureDevOps?.Project.ToLowerInvariant() ?? name;
        var container = AddEmulatorContainer(app, $"{name}-emulator", $"{name}-admin", options, git.Resource, $"RunAsEmulator on '{name}'",
            defaultVolume: $"{name}-data");
        git.Resource.Emulator = new GitEmulatorSettings(container.Resource, owner, AdminTokenOf(container.Resource), options.HostPort);
        // The emulator stands in for the provider under aspire start: a credential parameter this package
        // added on its own would only show as "value missing" there, so it leaves the run-mode model.
        foreach (var generated in git.Resource.GeneratedParameters) app.Resources.Remove(generated);
        container.WithUrlForEndpoint(GitHostResource.HttpEndpointName, u => u.DisplayText = "git host");
        return git;
    }

    /// <summary>
    /// Gives an app the git host: <c>{PREFIX}_PROVIDER</c> (<c>emulator</c>, <c>github</c>, <c>azure-devops</c>),
    /// <c>{PREFIX}_URL</c> (the repository base; a repo is <c>{URL}/{repo}.git</c>, on Azure DevOps <c>{URL}/{repo}</c>),
    /// <c>{PREFIX}_API</c>, <c>{PREFIX}_OWNER</c> and the credential: <c>{PREFIX}_TOKEN</c> (the emulator's admin
    /// token, the GitHub token or the Azure DevOps PAT), or <c>{PREFIX}_GITHUB_APP_ID</c>,
    /// <c>{PREFIX}_GITHUB_INSTALLATION_ID</c> and <c>{PREFIX}_GITHUB_PRIVATE_KEY</c> for a GitHub App.
    /// The prefix defaults to <c>GIT</c>.
    /// </summary>
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<GitHostResource> git,
        string envPrefix = "GIT")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(git);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var host = git.Resource;
        builder.WithReferenceRelationship(host);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            switch (host.Provider)
            {
                case GitProviderKind.Emulator:
                    var e = host.Emulator!;
                    env[$"{envPrefix}_PROVIDER"] = "emulator";
                    // The endpoint resolves for the consumer: localhost for a process, the container network for a container.
                    env[$"{envPrefix}_URL"] = ReferenceExpression.Create($"{e.Endpoint}/{e.Owner}");
                    env[$"{envPrefix}_API"] = ReferenceExpression.Create($"{e.Endpoint}/_mgmt");
                    env[$"{envPrefix}_OWNER"] = e.Owner;
                    env[$"{envPrefix}_TOKEN"] = e.AdminToken;
                    break;
                case GitProviderKind.GitHub:
                    var gh = host.GitHub!;
                    env[$"{envPrefix}_PROVIDER"] = "github";
                    env[$"{envPrefix}_URL"] = $"{gh.WebUrl.TrimEnd('/')}/{gh.Owner}";
                    env[$"{envPrefix}_API"] = gh.ApiUrl.TrimEnd('/');
                    env[$"{envPrefix}_OWNER"] = gh.Owner;
                    if (gh.Token is { } token) env[$"{envPrefix}_TOKEN"] = token;
                    if (gh.UsesApp)
                    {
                        env[$"{envPrefix}_GITHUB_APP_ID"] = gh.AppId!;
                        env[$"{envPrefix}_GITHUB_INSTALLATION_ID"] = gh.InstallationId!;
                        env[$"{envPrefix}_GITHUB_PRIVATE_KEY"] = gh.PrivateKey!;
                    }
                    break;
                case GitProviderKind.AzureDevOps:
                    var ado = host.AzureDevOps!;
                    env[$"{envPrefix}_PROVIDER"] = "azure-devops";
                    env[$"{envPrefix}_URL"] = $"{ado.Url.TrimEnd('/')}/{ado.Organization}/{ado.Project}/_git";
                    env[$"{envPrefix}_API"] = $"{ado.Url.TrimEnd('/')}/{ado.Organization}";
                    env[$"{envPrefix}_OWNER"] = ado.Project;
                    env[$"{envPrefix}_TOKEN"] = ado.Token!;
                    break;
                default:
                    throw host.NoProvider();
            }
        });
        return builder;
    }

    // ------------------------------------------------------------------

    private static void EnsureNoRealProvider(GitHostResource host)
    {
        if (host.GitHub is not null || host.AzureDevOps is not null)
            throw new InvalidOperationException($"Git host '{host.Name}' already has a provider; a git host has one.");
    }

    internal static ParameterResource AdminTokenOf(ContainerResource container) =>
        container.Annotations.OfType<GitAdminTokenAnnotation>().Single().Token;

    private sealed class GitAdminTokenAnnotation(ParameterResource token) : IResourceAnnotation
    {
        public ParameterResource Token { get; } = token;
    }

    /// <summary>
    /// The pks-agent-git container: built from a checkout or pulled, one HTTP endpoint (container port 8080),
    /// <c>/_mgmt/health</c>, a generated admin token and a volume for the repos. Shared by
    /// <see cref="RunAsEmulator"/> and the AI platform's <c>WithGit(o =&gt; …)</c> shorthand, which names
    /// the container and the parameter as it always has (<c>{gateway}-git</c>, <c>{gateway}-git-admin</c>).
    /// </summary>
    internal static IResourceBuilder<ContainerResource> AddEmulatorContainer(IDistributedApplicationBuilder app, string containerName,
        string adminParameterName, GitEmulatorOptions options, IResource parent, string caller, string defaultVolume)
    {
        IResourceBuilder<ContainerResource> container;
        if (!string.IsNullOrWhiteSpace(options.DockerfileContext))
        {
            var context = Path.GetFullPath(Path.IsPathRooted(options.DockerfileContext)
                ? options.DockerfileContext
                : Path.Combine(app.AppHostDirectory, options.DockerfileContext));
            if (app.ExecutionContext.IsRunMode && !File.Exists(Path.Combine(context, options.Dockerfile)))
                throw new DistributedApplicationException(
                    $"{caller}: no {options.Dockerfile} in '{context}'. Point DockerfileContext at a pks-agent-git checkout.");
            container = app.AddDockerfile(containerName, context, options.Dockerfile);
        }
        else if (!string.IsNullOrWhiteSpace(options.Image))
        {
            container = app.AddContainer(containerName, options.Image, options.Tag ?? "latest");
        }
        else if (DefaultImagePublished)
        {
            container = app.AddContainer(containerName, DefaultImage, options.Tag ?? DefaultTag);
        }
        else
        {
            throw new DistributedApplicationException(
                $"{caller} needs DockerfileContext (a pks-agent-git checkout) or Image: no public git host image is published yet " +
                $"({DefaultImage} is reserved for it).");
        }

        var adminToken = ParameterResourceBuilderExtensions.CreateGeneratedParameter(app, adminParameterName, secret: true,
            new GenerateParameterDefault { MinLength = 32, Special = false });

        container
            .WithHttpEndpoint(port: options.HostPort, targetPort: ContainerPort, name: GitHostResource.HttpEndpointName,
                isProxied: options.HostPort is null)
            .WithHttpHealthCheck("/_mgmt/health", endpointName: GitHostResource.HttpEndpointName)
            .WithEnvironment("GIT_ADMIN_TOKEN", adminToken)
            .WithAnnotation(new GitAdminTokenAnnotation(adminToken))
            .WithParentRelationship(parent)
            .ExcludeFromManifest();
        var publicUrl = options.HostPort is { } port ? $"http://localhost:{port}" : null;
        if (publicUrl is not null) container.WithEnvironment("GIT_PUBLIC_URL", publicUrl);
        else container.WithEnvironment("GIT_PUBLIC_URL", container.GetEndpoint(GitHostResource.HttpEndpointName));
        var volume = options.Volume ?? defaultVolume;
        if (volume.Length > 0) container.WithVolume(volume, ContainerUserData);
        return container;
    }

    /// <summary>The logical resource's dashboard state: the emulator's, mirrored, or the real provider's address.</summary>
    private static async Task PublishStateAsync(GitHostResource host, ResourceNotificationService notifications, ILogger logger,
        CancellationToken ct)
    {
        try
        {
            if (host.Emulator is not { } emulator)
            {
                if (host.Provider == GitProviderKind.None)
                {
                    await notifications.PublishUpdateAsync(host, s => s with
                    {
                        State = new ResourceStateSnapshot("No provider", KnownResourceStateStyles.Error),
                    }).ConfigureAwait(false);
                    logger.LogError("{Error}", host.NoProvider().Message);
                    return;
                }
                var url = await host.RepositoryBase.GetValueAsync(ct).ConfigureAwait(false);
                await notifications.PublishUpdateAsync(host, s => s with
                {
                    ResourceType = host.Provider == GitProviderKind.GitHub ? "GitHub" : "Azure DevOps",
                    State = new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success),
                    StartTimeStamp = DateTime.UtcNow,
                    Properties = [.. s.Properties, new("git.owner", host.Owner)],
                    Urls = url is null ? [] : [new UrlSnapshot("Repositories", url, IsInternal: false)],
                }).ConfigureAwait(false);
                return;
            }

            string? last = null;
            await notifications.PublishUpdateAsync(host, s => s with { ResourceType = "GitHost (emulated)" }).ConfigureAwait(false);
            await foreach (var evt in notifications.WatchAsync(ct).ConfigureAwait(false))
            {
                if (!ReferenceEquals(evt.Resource, emulator.Container)) continue;
                var state = evt.Snapshot.State?.Text;
                ResourceStateSnapshot mirrored = state == KnownResourceStates.Running && evt.Snapshot.HealthStatus == HealthStatus.Healthy
                    ? new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success)
                    : state is { } s && KnownResourceStates.TerminalStates.Contains(s)
                        ? new ResourceStateSnapshot(s, KnownResourceStateStyles.Error)
                        : new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info);
                if (mirrored.Text == last) continue;
                last = mirrored.Text;
                var urls = ImmutableArray<UrlSnapshot>.Empty;
                if (mirrored.Text == KnownResourceStates.Running)
                    urls = [new UrlSnapshot("Repositories", (await emulator.Url.GetValueAsync(ct).ConfigureAwait(false)) + "/" + emulator.Owner, IsInternal: false)];
                await notifications.PublishUpdateAsync(host, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "git.owner"), new("git.owner", emulator.Owner)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Publishing the state of git host '{Name}' failed.", host.Name);
        }
    }
}

/// <summary>Options for <see cref="GitHostExtensions.GitHub"/>. Credentials are Aspire parameters.</summary>
public sealed class GitHubOptions
{
    /// <summary>A token that may create repos under the owner. Default: a new secret parameter <c>{name}-github-token</c>.</summary>
    public IResourceBuilder<ParameterResource>? Token { get; set; }

    /// <summary>A GitHub App instead of a token: its id, the installation id under the owner, and its private key (PEM).</summary>
    public IResourceBuilder<ParameterResource>? AppId { get; set; }
    public IResourceBuilder<ParameterResource>? InstallationId { get; set; }
    public IResourceBuilder<ParameterResource>? PrivateKey { get; set; }

    /// <summary>REST API base. Default <c>https://api.github.com</c>.</summary>
    public string ApiUrl { get; set; } = "https://api.github.com";

    /// <summary>Clone base. Default <c>https://github.com</c>.</summary>
    public string WebUrl { get; set; } = "https://github.com";

    /// <summary>The owner is a user, not an organisation. Token only.</summary>
    public bool UserAccount { get; set; }

    /// <summary>Create repos private. Default true.</summary>
    public bool PrivateRepositories { get; set; } = true;
}

/// <summary>Options for <see cref="GitHostExtensions.AzureDevOps"/>.</summary>
public sealed class AzureDevOpsOptions
{
    /// <summary>A PAT with Code (read, write &amp; manage). Default: a new secret parameter <c>{name}-ado-token</c>.</summary>
    public IResourceBuilder<ParameterResource>? Token { get; set; }

    /// <summary>Service base. Default <c>https://dev.azure.com</c>.</summary>
    public string Url { get; set; } = "https://dev.azure.com";
}

/// <summary>Options for <see cref="GitHostExtensions.RunAsEmulator"/>: how the local pks-agent-git server runs.</summary>
public sealed class GitEmulatorOptions
{
    /// <summary>A fixed host port, unproxied (container port 8080).</summary>
    public int? HostPort { get; set; }

    /// <summary>Build the server from a pks-agent-git checkout (the directory holding its <c>Dockerfile</c>).
    /// Relative paths are resolved against the AppHost directory.</summary>
    public string? DockerfileContext { get; set; }

    /// <summary>The Dockerfile inside <see cref="DockerfileContext"/>. Default <c>Dockerfile</c>.</summary>
    public string Dockerfile { get; set; } = "Dockerfile";

    /// <summary>An image to pull instead of building one. <see cref="GitHostExtensions.DefaultImage"/> is not published yet.</summary>
    public string? Image { get; set; }

    /// <summary>Image tag. Default <c>latest</c>.</summary>
    public string? Tag { get; set; }

    /// <summary>The owner segment repos live under. Default: the GitHub owner, the Azure DevOps project
    /// (lowercased), or the resource name.</summary>
    public string? Owner { get; set; }

    /// <summary>Docker volume for the repos (at <c>/app/user-data</c>). Default <c>{name}-data</c>; empty for none.</summary>
    public string? Volume { get; set; }
}
