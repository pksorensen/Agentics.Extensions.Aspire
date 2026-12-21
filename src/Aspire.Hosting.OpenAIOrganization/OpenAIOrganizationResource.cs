using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.OpenAIOrganization.Emulator;

namespace Aspire.Hosting;

/// <summary>
/// An OpenAI API organisation as an AppHost sees it: one base URL (<c>…/v1</c>, where the data plane and the Admin
/// API both live) and two credentials, a project key and an organisation admin key. A logical resource: under
/// <c>aspire publish</c>/<c>deploy</c>, and under <c>aspire start</c> without <c>RunAsEmulator</c>, it is the real API
/// (<see cref="ApiUrl"/>) with the keys as the secret parameters <c>{name}-key</c> and <c>{name}-admin-key</c>. With
/// <c>RunAsEmulator</c> in run mode a local emulator (<c>{name}-emulator</c>) answers instead, with a seeded project
/// key and admin key in those parameters.
/// </summary>
/// <remarks>Named "organisation" so it never meets Microsoft's <c>Aspire.Hosting.OpenAI</c> (<c>AddOpenAI</c>,
/// <c>OpenAIResource</c>) in the same AppHost: that one is a model client; this one is the organisation a platform
/// administers (projects, service accounts, keys, spend limits, usage).</remarks>
[AspireExport]
public sealed class OpenAIOrganizationResource : Resource, IResourceWithWaitSupport
{
    /// <summary>The real API: Chat Completions, Responses, Embeddings, Models, and the Admin API under <c>/organization</c>.</summary>
    public const string ApiUrl = "https://api.openai.com/v1";

    public const string EndpointName = "http";

    internal OpenAIOrganizationResource(string name) : base(name) { }

    /// <summary>A project key (<c>sk-proj-…</c>): <c>Authorization: Bearer</c> on the data plane.</summary>
    public ParameterResource ApiKey { get; internal set; } = null!;

    /// <summary>An organisation admin key (<c>sk-admin-…</c>): <c>Authorization: Bearer</c> on the Admin API.</summary>
    public ParameterResource AdminKey { get; internal set; } = null!;

    /// <summary>The emulator, under <c>RunAsEmulator</c> in run mode; otherwise null.</summary>
    public OpenAIOrganizationEmulator? Emulator { get; internal set; }

    /// <summary>True when <c>AddOpenAIOrganization</c> created the two parameters, false when the AppHost passed its own.</summary>
    internal bool OwnsParameters { get; set; }

    public bool IsEmulated => Emulator is not null;

    /// <summary>The base URL, ending in <c>/v1</c>: the emulator's, or <see cref="ApiUrl"/>.</summary>
    public ReferenceExpression Url => Emulator is { } e
        ? ReferenceExpression.Create($"{e.Root}/v1")
        : ReferenceExpression.Create($"{ApiUrl}");

    /// <summary>The base URL as a plain string, for APIs that take one: the real URL, or the emulator's when its port
    /// is pinned (<see cref="OpenAIOrganizationEmulatorBuilder.WithPort"/>). Null for an emulator on a dynamic port.</summary>
    public string? UrlLiteral => Emulator is null ? ApiUrl
        : Emulator.Settings.Port is { } p ? $"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}/v1" : null;
}

/// <summary>The emulator behind an <see cref="OpenAIOrganizationResource"/> in this run.</summary>
public sealed class OpenAIOrganizationEmulator
{
    internal OpenAIOrganizationEmulator(IResourceBuilder<IResourceWithEndpoints> runner, OpenAIOrganizationEmulatorBuilder settings, string dataDir, bool container)
    {
        Runner = runner;
        Settings = settings;
        DataDir = dataDir;
        IsContainer = container;
    }

    public IResourceBuilder<IResourceWithEndpoints> Runner { get; }
    public OpenAIOrganizationEmulatorBuilder Settings { get; }

    /// <summary>Where the emulator keeps the organisation (<c>state.json</c>) and the seeded credentials.</summary>
    public string DataDir { get; }
    public bool IsContainer { get; }

    public EndpointReference Endpoint => Runner.GetEndpoint(OpenAIOrganizationResource.EndpointName);

    /// <summary>The seeded default project's id (<c>proj_…</c>), where <see cref="OpenAIOrganizationResource.ApiKey"/> lives.</summary>
    public string ProjectId => Credentials.ProjectId;

    /// <summary>The seeded protected project's id, when <see cref="OpenAIOrganizationEmulatorBuilder.WithProtectedProject"/> was called.</summary>
    public string? ProtectedProjectId => Settings.ProtectedProjectName is null ? null : Credentials.ProtectedProjectId;

    internal ReferenceExpression Root => Settings.Port is { } p
        ? ReferenceExpression.Create($"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{Endpoint}");

    /// <summary>The admin key, project key and project ids this run seeds, in plain text: a local emulator's.</summary>
    internal OpenAISeededCredentials Credentials { get; set; } = null!;
}

internal sealed record OpenAISeededCredentials(string AdminKey, string ProjectId, string ProjectKey, string ProtectedProjectId);

/// <summary>How the OpenAI organisation emulator runs under <c>RunAsEmulator</c>. Every method returns the builder.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class OpenAIOrganizationEmulatorBuilder
{
    internal OpenAIOrganizationEmulatorBuilder() { }

    internal string ProjectName { get; private set; } = "Default project";
    internal string? Residency { get; private set; }
    internal string? ProtectedProjectName { get; private set; }
    internal bool RefuseProtectedWrites { get; private set; }
    internal List<(string Id, bool Reasoning, bool Embedding, int Dimensions, decimal Input, decimal Output)> Models { get; } = [];
    internal List<string> RetiredModels { get; } = [];
    internal bool ReplaceRetired { get; private set; }
    internal int UsageLagSeconds { get; private set; }
    internal int ProjectListLagMs { get; private set; }
    internal bool AllowListReachesExistingKeys { get; private set; }
    internal decimal? CreditUsd { get; private set; }
    internal long? DefaultKeySpendLimitCents { get; private set; }
    internal int ChunkSize { get; private set; } = 16;
    internal OpenAISeatPlan? SeatPlan { get; private set; }
    internal int? Port { get; private set; }
    internal string? DataDirectory { get; private set; }
    internal bool Persist { get; private set; } = true;
    internal string? SourceProject { get; private set; }
    internal string? DockerfileContext { get; private set; }
    internal string DockerfilePath { get; private set; } = "src/OpenAIOrganization.Emulator/Dockerfile";
    internal string Image { get; private set; } = OpenAIOrganizationHostingExtensions.DefaultImage;
    internal string? Tag { get; private set; }

    /// <summary>The seeded project that holds <c>{name}-key</c>. Default "Default project", residency <c>GLOBAL</c>.</summary>
    public OpenAIOrganizationEmulatorBuilder WithDefaultProject(string name, string? residency = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ProjectName = name;
        Residency = residency;
        return this;
    }

    /// <summary>The seeded project key's monthly spend limit in whole US cents (as <c>spend_limit.threshold_amount</c>).</summary>
    public OpenAIOrganizationEmulatorBuilder WithDefaultKeySpendLimit(int cents)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cents, 1);
        DefaultKeySpendLimitCents = cents;
        return this;
    }

    /// <summary>Add a fictional seat to this vendor emulator, discovered by the platform through traffic.</summary>
    public OpenAIOrganizationEmulatorBuilder WithSeat(string email, string displayName)
    {
        var plan = SeatPlan ?? new OpenAISeatPlan("business");
        SeatPlan = plan with { Seats = [.. plan.Seats ?? [], new OpenAISeatSeed(email, displayName)] };
        return this;
    }

    /// <summary>Seeds a project the platform must never touch, e.g. "Tangkraft production": every Admin API write to it
    /// is logged as a warning and recorded (<c>GET /_emulator/protected-writes</c>), and refused with 403 when
    /// <paramref name="refuseWrites"/> is set.</summary>
    public OpenAIOrganizationEmulatorBuilder WithProtectedProject(string name = "Tangkraft production", bool refuseWrites = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ProtectedProjectName = name;
        RefuseProtectedWrites = refuseWrites;
        return this;
    }

    /// <summary>A model the organisation serves, replacing the defaults (gpt-6.1-terra, gpt-6.2-sol,
    /// text-embedding-3-small) once the first one is given. Prices in USD per million tokens.</summary>
    public OpenAIOrganizationEmulatorBuilder WithModel(string id, double inputUsdPerMillion = 1.00, double outputUsdPerMillion = 5.00,
        bool reasoning = true, bool embedding = false, int dimensions = 1536)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Models.Add((id, reasoning && !embedding, embedding, dimensions, (decimal)inputUsdPerMillion, (decimal)outputUsdPerMillion));
        return this;
    }

    /// <summary>A model that answers <c>404 model_not_found</c> "has been deprecated". The first call replaces the
    /// defaults (gpt-5, gpt-5-mini).</summary>
    public OpenAIOrganizationEmulatorBuilder WithRetiredModel(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ReplaceRetired = true;
        RetiredModels.Add(id);
        return this;
    }

    /// <summary>How long a request takes to show in the usage and costs APIs. Default 0; measured 15 minutes or more.</summary>
    public OpenAIOrganizationEmulatorBuilder WithUsageLag(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        UsageLagSeconds = seconds;
        return this;
    }

    /// <summary>How long a new project takes to show in <c>GET /organization/projects</c>. Default 0; measured ~5.7 s.</summary>
    public OpenAIOrganizationEmulatorBuilder WithProjectListLag(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        ProjectListLagMs = milliseconds;
        return this;
    }

    /// <summary>Lets a model allow-list reach keys minted before it. Not what was measured (an existing key kept its
    /// access for 80 s or more); for testing a platform against the stricter case.</summary>
    public OpenAIOrganizationEmulatorBuilder WithAllowListReachingExistingKeys()
    {
        AllowListReachesExistingKeys = true;
        return this;
    }

    /// <summary>The organisation's prepaid credit in USD; past it every inference is <c>429 insufficient_quota</c>.</summary>
    public OpenAIOrganizationEmulatorBuilder WithCredit(double usd)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usd);
        CreditUsd = (decimal)usd;
        return this;
    }

    /// <summary>Characters per streamed delta. Default 16.</summary>
    public OpenAIOrganizationEmulatorBuilder WithStreaming(int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ChunkSize = chunkSize;
        return this;
    }

    /// <summary>Seeds a ChatGPT workspace and its Codex seats.</summary>
    [AspireExportIgnore(Reason = "C# only, takes an OpenAISeatPlan record.")]
    public OpenAIOrganizationEmulatorBuilder WithSeatPlan(OpenAISeatPlan plan)
    {
        SeatPlan = plan;
        return this;
    }

    /// <summary>A fixed host port, published without the Aspire proxy. Needed when the URL must be a plain string at
    /// AppHost build time (<see cref="OpenAIOrganizationResource.UrlLiteral"/>).</summary>
    public OpenAIOrganizationEmulatorBuilder WithPort(int port)
    {
        Port = port;
        return this;
    }

    /// <summary>Where the organisation and the seeded credentials are kept. Default <c>.local/openai/{name}</c> beside the AppHost.</summary>
    public OpenAIOrganizationEmulatorBuilder WithDataDir(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        DataDirectory = path;
        return this;
    }

    /// <summary>Keeps projects, keys and usage in memory only: every run starts with the seeded projects. The seeded
    /// credentials are still kept, so the keys do not change between runs.</summary>
    public OpenAIOrganizationEmulatorBuilder WithInMemoryState()
    {
        Persist = false;
        return this;
    }

    /// <summary>Runs <c>OpenAIOrganization.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
    public OpenAIOrganizationEmulatorBuilder FromSource(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        SourceProject = project;
        return this;
    }

    /// <summary>Builds the image from a checkout of this repository instead of pulling it.</summary>
    public OpenAIOrganizationEmulatorBuilder FromDockerfile(string context, string dockerfile = "src/OpenAIOrganization.Emulator/Dockerfile")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        DockerfileContext = context;
        DockerfilePath = dockerfile;
        return this;
    }

    /// <summary>The image to pull. Default <c>ghcr.io/pksorensen/openai-emulator</c> at this package's version.</summary>
    public OpenAIOrganizationEmulatorBuilder WithImage(string image, string? tag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        Image = image;
        Tag = tag;
        return this;
    }
}
