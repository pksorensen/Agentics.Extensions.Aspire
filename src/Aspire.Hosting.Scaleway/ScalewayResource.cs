using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Scaleway;

namespace Aspire.Hosting;

/// <summary>
/// Scaleway Generative APIs as an AppHost sees it: one root URL, an IAM API key (access key and secret key) and,
/// optionally, the Project the key's policy is scoped to. A logical resource: under <c>aspire publish</c>/<c>deploy</c>,
/// and under <c>aspire start</c> without <c>RunAsEmulator</c>, it is the real service (<see cref="RealRootUrl"/>) with
/// its keys as the secret parameters <c>{name}-access-key</c> and <c>{name}-secret-key</c>. With <c>RunAsEmulator</c> in
/// run mode a local emulator (<c>{name}-emulator</c>) answers instead, and the parameters hold keys seeded into it.
/// </summary>
[AspireExport]
public sealed class ScalewayResource : Resource, IResourceWithWaitSupport
{
    /// <summary>The real service's root. OpenAI-compatible routes are under <c>/v1</c>, or under
    /// <c>/{project_id}/v1</c> for a key whose policy is scoped to one Project. There is no Anthropic Messages API.</summary>
    public const string RealRootUrl = "https://api.scaleway.ai";

    public const string HttpEndpointName = "http";

    /// <summary>The real IAM and Account APIs' root (<c>X-Auth-Token</c>).</summary>
    public const string RealAdminRootUrl = "https://api.scaleway.com";

    internal ScalewayResource(string name) : base(name) { }

    /// <summary>The IAM API key's access key (<c>SCW…</c>): an identifier. The data plane does not read it; Scaleway's
    /// SDKs and CLI do (<c>SCW_ACCESS_KEY</c>).</summary>
    public ParameterResource AccessKey { get; internal set; } = null!;

    /// <summary>The IAM API key's secret key (a UUID): <c>Authorization: Bearer</c> on every Generative APIs call.</summary>
    public ParameterResource SecretKey { get; internal set; } = null!;

    /// <summary>The Project, when the key's policy is scoped to one (<see cref="ScalewayHostingExtensions.WithProjectId"/>):
    /// requests go to <c>/{project_id}/v1</c>. Null: <c>/v1</c>, the key's default Project.</summary>
    public ParameterResource? ProjectId { get; internal set; }

    /// <summary>More secret keys, by name (<see cref="ScalewayHostingExtensions.AddKey"/>): what a platform's key pool
    /// spreads load over. Each is another IAM API key with the same access to Generative APIs.</summary>
    public IReadOnlyDictionary<string, ParameterResource> Keys => ExtraKeys;

    internal Dictionary<string, ParameterResource> ExtraKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>An IAM API key that may create IAM applications, groups, policies and API keys in the Organization
    /// (<see cref="ScalewayHostingExtensions.AddAdminKey"/>): what a platform that mints a key per registration holds.
    /// Null when none was added.</summary>
    public ParameterResource? AdminKey { get; internal set; }

    /// <summary>True when <c>AddAdminKey()</c> created <c>{name}-admin-secret-key</c>.</summary>
    internal bool OwnsAdminParameter { get; set; }

    /// <summary>The IAM and Account APIs' root: the emulator's (it serves both surfaces), or
    /// <see cref="RealAdminRootUrl"/>.</summary>
    public ReferenceExpression AdminRootUrl => Emulator is { } e ? e.Root : ReferenceExpression.Create($"{RealAdminRootUrl}");

    /// <summary>The admin root as a plain string, like <see cref="RootUrlLiteral"/>.</summary>
    public string? AdminRootUrlLiteral => Emulator is null ? RealAdminRootUrl : RootUrlLiteral;

    /// <summary>The emulator, under <c>RunAsEmulator</c> in run mode; otherwise null.</summary>
    public ScalewayEmulator? Emulator { get; internal set; }

    /// <summary>True when <c>AddScaleway</c> created the key parameters, false when the AppHost passed its own.</summary>
    internal bool OwnsParameters { get; set; }

    /// <summary>True when <c>WithProjectId()</c> created <c>{name}-project-id</c>.</summary>
    internal bool OwnsProjectParameter { get; set; }

    public bool IsEmulated => Emulator is not null;

    /// <summary>The root, without <c>/v1</c>: the emulator's, or <see cref="RealRootUrl"/>.</summary>
    public ReferenceExpression RootUrl => Emulator is { } e ? e.Root : ReferenceExpression.Create($"{RealRootUrl}");

    /// <summary>The OpenAI-compatible base URL: <c>{root}/v1</c>, or <c>{root}/{project_id}/v1</c>.</summary>
    public ReferenceExpression BaseUrl => ProjectId is { } project
        ? ReferenceExpression.Create($"{RootUrl}/{project}/v1")
        : ReferenceExpression.Create($"{RootUrl}/v1");

    /// <summary>The root as a plain string: the real one, or the emulator's when its port is pinned
    /// (<see cref="ScalewayEmulatorBuilder.WithPort"/>). Null for an emulator on a dynamic port.</summary>
    public string? RootUrlLiteral => Emulator is null ? RealRootUrl
        : Emulator.Settings.Port is { } p ? $"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}" : null;

    /// <summary>The base URL as a plain string, when both the root and the Project are known up front: no Project, or
    /// the emulator's seeded one. Null otherwise (a real Project id is a parameter, read at start).</summary>
    public string? BaseUrlLiteral => RootUrlLiteral is not { } root ? null
        : ProjectId is null ? root + "/v1"
        : Emulator?.ProjectIdValue is { } seeded && ProjectId == Emulator.ProjectParameter ? $"{root}/{seeded}/v1"
        : null;
}

/// <summary>The emulator behind a <see cref="ScalewayResource"/> in this run.</summary>
public sealed class ScalewayEmulator
{
    internal ScalewayEmulator(IResourceBuilder<IResourceWithEndpoints> runner, ScalewayEmulatorBuilder settings, string dataDir, bool container)
    {
        Runner = runner;
        Settings = settings;
        DataDir = dataDir;
        IsContainer = container;
    }

    public IResourceBuilder<IResourceWithEndpoints> Runner { get; }
    public ScalewayEmulatorBuilder Settings { get; }

    /// <summary>Where the emulator keeps its usage (<c>state.json</c>) and the seeded keys (<c>credentials.json</c>).</summary>
    public string DataDir { get; }
    public bool IsContainer { get; }

    public EndpointReference Endpoint => Runner.GetEndpoint(ScalewayResource.HttpEndpointName);

    internal ReferenceExpression Root => Settings.Port is { } p
        ? ReferenceExpression.Create($"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{Endpoint}");

    /// <summary>The seeded keys by key name (<c>default</c> and every <c>AddKey</c>), in plain text: a local emulator's.</summary>
    internal Dictionary<string, ScalewayCredential> Credentials { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The seeded Project id (a UUID), kept with the keys so it does not change between runs.</summary>
    internal string? ProjectIdValue { get; set; }

    /// <summary>The parameter holding <see cref="ProjectIdValue"/>, when the emulator seeded one.</summary>
    internal ParameterResource? ProjectParameter { get; set; }
}

/// <summary>A seeded key pair, as kept in <c>credentials.json</c>.</summary>
internal sealed record ScalewayCredential(string AccessKey, string SecretKey);

/// <summary>How the Scaleway emulator runs under <c>RunAsEmulator</c>. Every method returns the builder. The defaults
/// are an account in good standing with no Project rate limit: every built-in model answers.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class ScalewayEmulatorBuilder
{
    internal ScalewayEmulatorBuilder() { }

    internal int RequestsPerMinute { get; private set; }
    internal int TokensPerMinute { get; private set; }
    internal bool Locked { get; private set; }
    internal List<ScalewayModelSeed> Models { get; } = [];
    internal bool ReplaceModels { get; private set; }
    internal Dictionary<string, long> UserBudgets { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> Reroutes { get; } = new(StringComparer.Ordinal);
    internal int ChunkSize { get; private set; } = 16;
    internal int ChunkDelayMs { get; private set; }
    internal double PropagationSeconds { get; private set; }
    internal double RevocationLagSeconds { get; private set; } = 60;
    internal int? Port { get; private set; }
    internal string? DataDirectory { get; private set; }
    internal bool Persist { get; private set; } = true;
    internal string? SourceProject { get; private set; }
    internal string? DockerfileContext { get; private set; }
    internal string DockerfilePath { get; private set; } = "src/Scaleway.Emulator/Dockerfile";
    internal string Image { get; private set; } = ScalewayHostingExtensions.DefaultImage;
    internal string? Tag { get; private set; }

    /// <summary>A Project rate limit in requests per minute, across keys and models, before 429. Default 0: none.</summary>
    public ScalewayEmulatorBuilder WithRequestsPerMinute(int requests)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requests);
        RequestsPerMinute = requests;
        return this;
    }

    /// <summary>A Project rate limit in tokens (input + output) per minute before 429. Default 0: none.</summary>
    public ScalewayEmulatorBuilder WithTokensPerMinute(int tokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        TokensPerMinute = tokens;
        return this;
    }

    /// <summary>Every model answers 423 "Model Locked", as for an account without a valid payment method or a Project
    /// rate limit of 0.</summary>
    public ScalewayEmulatorBuilder WithLockedModels(bool locked = true)
    {
        Locked = locked;
        return this;
    }

    /// <summary>A user budget in tokens on one model, as Scaleway's console sets it: per Project and model, one value
    /// for every key, each key counting its own use (documented). 0 answers 423 "Model Locked" (documented). What a
    /// key gets once a budget above 0 is used up is not documented; the emulator answers the same 423 (an
    /// assumption).</summary>
    public ScalewayEmulatorBuilder WithUserBudget(string model, long tokens)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        UserBudgets[model] = tokens;
        return this;
    }

    /// <summary>Requests for <paramref name="model"/> are answered by <paramref name="answeredBy"/>, whose id the answer
    /// names: Scaleway documents that it may send a retired id to an alternative model; whether the answer names the
    /// alternative is not documented.</summary>
    public ScalewayEmulatorBuilder WithReroute(string model, string answeredBy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(answeredBy);
        Reroutes[model] = answeredBy;
        return this;
    }

    /// <summary>How long a key minted through the IAM API is refused (403) before it works. Default 0: measured
    /// 2026-12-14, a new key answered on its first call 0.2–0.6 s after the mint.</summary>
    public ScalewayEmulatorBuilder WithKeyPropagation(double seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        PropagationSeconds = seconds;
        return this;
    }

    /// <summary>How long a deleted key (or a key of a deleted IAM application) keeps answering. Default 60: measured
    /// 2026-12-14, the last 200 came 57.8 and 59.5 s after the delete.</summary>
    public ScalewayEmulatorBuilder WithRevocationLag(double seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        RevocationLagSeconds = seconds;
        return this;
    }

    /// <summary>Adds a model, or replaces the built-in one with the same id.</summary>
    /// <param name="id">The model string.</param>
    /// <param name="type"><c>chat</c> or <c>embedding</c>.</param>
    /// <param name="dimensions">Embedding size; ignored for chat.</param>
    /// <param name="responses">Served on <c>/v1/responses</c> too.</param>
    /// <param name="legacyErrors">Errors in the legacy <c>{"object":"error"}</c> shape.</param>
    public ScalewayEmulatorBuilder WithModel(string id, string type = "chat", int dimensions = 1024, bool responses = true, bool legacyErrors = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (type is not ("chat" or "embedding")) throw new ArgumentException("A Scaleway model type is chat or embedding.", nameof(type));
        Models.Add(new ScalewayModelSeed(id, type, type == "embedding" ? dimensions : 0, type == "chat" && responses, legacyErrors));
        return this;
    }

    /// <summary>Lists only the models added with <see cref="WithModel"/>.</summary>
    public ScalewayEmulatorBuilder WithOnlyAddedModels()
    {
        ReplaceModels = true;
        return this;
    }

    /// <summary>Characters per streamed delta and the pause between deltas. Default 16 and 0.</summary>
    public ScalewayEmulatorBuilder WithStreaming(int chunkSize, int delayMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(delayMs);
        ChunkSize = chunkSize;
        ChunkDelayMs = delayMs;
        return this;
    }

    /// <summary>A fixed host port, published without the Aspire proxy. Needed when the URL must be a plain string at
    /// AppHost build time (<see cref="ScalewayResource.RootUrlLiteral"/>).</summary>
    public ScalewayEmulatorBuilder WithPort(int port)
    {
        Port = port;
        return this;
    }

    /// <summary>Where usage and the seeded keys are kept. Default <c>.local/scaleway/{name}</c> beside the AppHost.</summary>
    public ScalewayEmulatorBuilder WithDataDir(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        DataDirectory = path;
        return this;
    }

    /// <summary>Keeps usage in memory only. The seeded keys are still kept, so they do not change between runs.</summary>
    public ScalewayEmulatorBuilder WithInMemoryState()
    {
        Persist = false;
        return this;
    }

    /// <summary>Runs <c>Scaleway.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
    public ScalewayEmulatorBuilder FromSource(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        SourceProject = project;
        return this;
    }

    /// <summary>Builds the image from a checkout of this repository instead of pulling it.</summary>
    public ScalewayEmulatorBuilder FromDockerfile(string context, string dockerfile = "src/Scaleway.Emulator/Dockerfile")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        DockerfileContext = context;
        DockerfilePath = dockerfile;
        return this;
    }

    /// <summary>The image to pull. Default <c>ghcr.io/pksorensen/scaleway-emulator</c> at this package's version.</summary>
    public ScalewayEmulatorBuilder WithImage(string image, string? tag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        Image = image;
        Tag = tag;
        return this;
    }
}
