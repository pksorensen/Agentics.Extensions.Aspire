using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>Which git host a <see cref="GitHostResource"/> stands for in the current run.</summary>
public enum GitProviderKind
{
    /// <summary>No provider yet: call <c>GitHub</c>, <c>AzureDevOps</c> or <c>RunAsEmulator</c>.</summary>
    None,
    /// <summary>A local pks-agent-git server (<c>RunAsEmulator</c>, run mode only).</summary>
    Emulator,
    /// <summary>GitHub (or GitHub Enterprise Server): repos under one organisation or user.</summary>
    GitHub,
    /// <summary>Azure DevOps Services: repos in one project of one organisation.</summary>
    AzureDevOps,
}

/// <summary>
/// A git host: where an AppHost's repositories live. A logical resource: under <c>aspire deploy</c> and
/// <c>aspire publish</c> it is the real provider (<see cref="GitHub"/> or <see cref="AzureDevOps"/>), and
/// under <c>aspire start</c> with <c>RunAsEmulator</c> a local pks-agent-git container answers in its
/// place. The container is a child resource (<c>{name}-emulator</c>); this resource mirrors its state.
/// </summary>
public sealed class GitHostResource : Resource, IResourceWithWaitSupport
{
    /// <summary>The emulator container's HTTP endpoint name.</summary>
    public const string HttpEndpointName = "http";

    public GitHostResource(string name) : base(name) { }

    /// <summary>The provider that answers in this run: the emulator if one runs, else the real one.</summary>
    public GitProviderKind Provider =>
        Emulator is not null ? GitProviderKind.Emulator
        : GitHub is not null ? GitProviderKind.GitHub
        : AzureDevOps is not null ? GitProviderKind.AzureDevOps
        : GitProviderKind.None;

    /// <summary>True when a local pks-agent-git server answers for this host (<c>RunAsEmulator</c>, run mode).</summary>
    public bool IsEmulated => Emulator is not null;

    /// <summary>The real GitHub provider, set by <c>GitHub(owner)</c>. Kept in run mode under an emulator,
    /// so the same AppHost deploys against it.</summary>
    public GitHubProviderSettings? GitHub { get; internal set; }

    /// <summary>The real Azure DevOps provider, set by <c>AzureDevOps(organization, project)</c>.</summary>
    public AzureDevOpsProviderSettings? AzureDevOps { get; internal set; }

    /// <summary>The local server; null unless <see cref="IsEmulated"/>.</summary>
    public GitEmulatorSettings? Emulator { get; internal set; }

    /// <summary>The namespace repos are created under for the provider in use: the emulator's owner
    /// segment, the GitHub owner, or the Azure DevOps project.</summary>
    internal List<ParameterResource> GeneratedParameters { get; } = [];

    public string? Owner => Provider switch
    {
        GitProviderKind.Emulator => Emulator!.Owner,
        GitProviderKind.GitHub => GitHub!.Owner,
        GitProviderKind.AzureDevOps => AzureDevOps!.Project,
        _ => null,
    };

    /// <summary>The address repos are cloned from, without the repo: <c>{base}/{repo}.git</c> (emulator and
    /// GitHub) or <c>{base}/{repo}</c> (Azure DevOps). For the emulator this is the host-side address.</summary>
    public ReferenceExpression RepositoryBase => Provider switch
    {
        GitProviderKind.Emulator => ReferenceExpression.Create($"{Emulator!.Url}/{Emulator.Owner}"),
        GitProviderKind.GitHub => ReferenceExpression.Create($"{GitHub!.WebUrl.TrimEnd('/')}/{GitHub.Owner}"),
        GitProviderKind.AzureDevOps => ReferenceExpression.Create(
            $"{AzureDevOps!.Url.TrimEnd('/')}/{AzureDevOps.Organization}/{AzureDevOps.Project}/_git"),
        _ => throw NoProvider(),
    };

    internal DistributedApplicationException NoProvider() => new(
        $"Git host '{Name}' has no provider: call GitHub(owner) or AzureDevOps(organization, project) for deploy, " +
        "and RunAsEmulator() for a local server under aspire start.");
}

/// <summary>GitHub as the git host (<c>GitHub(owner, …)</c>). Credentials are Aspire parameters.</summary>
public sealed class GitHubProviderSettings
{
    internal GitHubProviderSettings(string owner) => Owner = owner;

    /// <summary>The organisation (or, with <see cref="UserAccount"/>, the user) repos are created under.</summary>
    public string Owner { get; }

    /// <summary>A token (PAT or any token that may create repos under <see cref="Owner"/>). Null with a GitHub App.</summary>
    public ParameterResource? Token { get; internal set; }

    /// <summary>GitHub App id, installation id and private key (PEM). All three or none.</summary>
    public ParameterResource? AppId { get; internal set; }
    public ParameterResource? InstallationId { get; internal set; }
    public ParameterResource? PrivateKey { get; internal set; }

    /// <summary>REST API base. Default <c>https://api.github.com</c>; GitHub Enterprise Server: <c>https://{host}/api/v3</c>.</summary>
    public string ApiUrl { get; internal set; } = "https://api.github.com";

    /// <summary>Clone base. Default <c>https://github.com</c>.</summary>
    public string WebUrl { get; internal set; } = "https://github.com";

    /// <summary>Repos are created under a user account (<c>POST /user/repos</c>), not an organisation.
    /// Needs a user token: a GitHub App installation cannot create user repos.</summary>
    public bool UserAccount { get; internal set; }

    /// <summary>Create repos private. Default true.</summary>
    public bool PrivateRepositories { get; internal set; } = true;

    public bool UsesApp => AppId is not null;
}

/// <summary>Azure DevOps as the git host (<c>AzureDevOps(organization, project, …)</c>).</summary>
public sealed class AzureDevOpsProviderSettings
{
    internal AzureDevOpsProviderSettings(string organization, string project)
    {
        Organization = organization;
        Project = project;
    }

    public string Organization { get; }
    public string Project { get; }

    /// <summary>A personal access token with Code (read, write &amp; manage).</summary>
    public ParameterResource? Token { get; internal set; }

    /// <summary>Service base. Default <c>https://dev.azure.com</c>.</summary>
    public string Url { get; internal set; } = "https://dev.azure.com";
}

/// <summary>The local pks-agent-git server behind <c>RunAsEmulator</c>.</summary>
public sealed class GitEmulatorSettings
{
    internal GitEmulatorSettings(ContainerResource container, string owner, ParameterResource adminToken, int? hostPort)
    {
        Container = container;
        Owner = owner;
        AdminToken = adminToken;
        HostPort = hostPort;
    }

    /// <summary>The pks-agent-git container.</summary>
    public ContainerResource Container { get; }

    /// <summary>The owner segment every repo lives under (<c>{url}/{owner}/{repo}.git</c>).</summary>
    public string Owner { get; }

    /// <summary>The server's <c>/_mgmt</c> admin token (generated, secret).</summary>
    public ParameterResource AdminToken { get; }

    public int? HostPort { get; }

    public EndpointReference Endpoint => new(Container, GitHostResource.HttpEndpointName);

    /// <summary>The host-side address: <c>http://localhost:{HostPort}</c> when pinned, else the endpoint.</summary>
    public ReferenceExpression Url => HostPort is { } port
        ? ReferenceExpression.Create($"http://localhost:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{Endpoint}");
}
