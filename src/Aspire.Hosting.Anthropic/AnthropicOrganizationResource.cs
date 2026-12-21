using System.Globalization;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// An Anthropic organisation as an AppHost sees it: one origin (<c>https://api.anthropic.com</c>) serving the
/// Messages API, user profiles and the Admin API, and its keys. A logical resource: under <c>aspire publish</c>/
/// <c>deploy</c>, and under <c>aspire start</c> without <c>RunAsEmulator</c>, it is the real API with the keys as secret
/// parameters (<c>{name}-key</c>, and <c>{name}-admin-key</c> and <c>{name}-key-{pool}</c> when asked for). With
/// <c>RunAsEmulator</c> in run mode a local emulator (<c>{name}-emulator</c>) answers instead, with seeded keys in
/// those parameters.
/// </summary>
[AspireExport]
public sealed class AnthropicOrganizationResource : Resource, IResourceWithWaitSupport
{
    /// <summary>The real API's origin. The Anthropic SDKs take this as their base URL and add <c>/v1/…</c>.</summary>
    public const string ApiOrigin = "https://api.anthropic.com";

    /// <summary>The emulator's one endpoint: the API, user profiles and the Admin API, as on the real origin.</summary>
    public const string EndpointName = "api";

    internal AnthropicOrganizationResource(string name) : base(name) { }

    /// <summary>The inference key (<c>sk-ant-api03-…</c>), sent as <c>x-api-key</c>.</summary>
    public ParameterResource ApiKey { get; internal set; } = null!;

    /// <summary>The Admin API key (<c>sk-ant-admin01-…</c>): the Admin API only, it cannot serve a request. Null in real
    /// mode until <c>WithAdminKey</c>; always seeded under the emulator.</summary>
    public ParameterResource? AdminKey { get; internal set; }

    /// <summary>Further inference keys by name (<c>WithPoolKey</c>), for a platform that spreads requests over a pool.</summary>
    public IReadOnlyDictionary<string, ParameterResource> PoolKeys => PoolKeyMap;

    internal Dictionary<string, ParameterResource> PoolKeyMap { get; } = new(StringComparer.Ordinal);

    /// <summary>Every parameter this resource ever held, to its role (<c>""</c> the key, <c>"admin"</c>, or a pool name):
    /// lets a verb that captured a parameter before <c>RunAsEmulator</c> replaced it find the current one.</summary>
    internal Dictionary<ParameterResource, string> Roles { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The parameter that now plays the role <paramref name="stale"/> played, or <paramref name="stale"/>
    /// itself when it was never this resource's.</summary>
    public ParameterResource Current(ParameterResource stale) => Roles.TryGetValue(stale, out var role)
        ? role switch { "" => ApiKey, "admin" => AdminKey ?? stale, _ => PoolKeyMap.GetValueOrDefault(role, stale) }
        : stale;

    /// <summary>The emulator, under <c>RunAsEmulator</c> in run mode; otherwise null.</summary>
    public AnthropicOrganizationEmulator? Emulator { get; internal set; }

    /// <summary>True when <c>AddAnthropicOrganization</c> created the key parameters, false when the AppHost passed its own.</summary>
    internal bool OwnsParameters { get; set; }

    /// <summary>The parameters this package created (and may replace under the emulator); the AppHost's own stay.</summary>
    internal HashSet<ParameterResource> Owned { get; } = new(ReferenceEqualityComparer.Instance);

    public bool IsEmulated => Emulator is not null;

    /// <summary>The origin, without <c>/v1</c>: what <c>ANTHROPIC_BASE_URL</c> holds for an Anthropic SDK.</summary>
    public ReferenceExpression Url => Emulator is { } e ? e.Root : ReferenceExpression.Create($"{ApiOrigin}");

    /// <summary><c>{origin}/v1</c>: the base URL of an OpenAI client on the compatibility endpoint.</summary>
    public ReferenceExpression ApiUrl => ReferenceExpression.Create($"{Url}/v1");

    /// <summary><c>{origin}/v1/organizations</c>: the Admin API.</summary>
    public ReferenceExpression AdminUrl => ReferenceExpression.Create($"{Url}/v1/organizations");

    /// <summary>The origin as a plain string: the real one, or the emulator's on a pinned port
    /// (<see cref="AnthropicOrganizationEmulatorBuilder.WithPort"/>). Null for an emulator on a dynamic port.</summary>
    public string? UrlLiteral => Emulator is null ? ApiOrigin
        : Emulator.Settings.Port is { } p ? $"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}" : null;
}

/// <summary>The emulator behind an <see cref="AnthropicOrganizationResource"/> in this run.</summary>
public sealed class AnthropicOrganizationEmulator
{
    internal AnthropicOrganizationEmulator(IResourceBuilder<IResourceWithEndpoints> runner, AnthropicOrganizationEmulatorBuilder settings,
        string dataDir, bool container)
    {
        Runner = runner;
        Settings = settings;
        DataDir = dataDir;
        IsContainer = container;
    }

    public IResourceBuilder<IResourceWithEndpoints> Runner { get; }
    public AnthropicOrganizationEmulatorBuilder Settings { get; }

    /// <summary>Where the emulator keeps its keys, profiles and usage (<c>state.json</c>) and the seeded credentials.</summary>
    public string DataDir { get; }
    public bool IsContainer { get; }

    public EndpointReference Endpoint => Runner.GetEndpoint(AnthropicOrganizationResource.EndpointName);

    internal ReferenceExpression Root => Settings.Port is { } p
        ? ReferenceExpression.Create($"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{Endpoint}");

    /// <summary>The keys this run seeds, in plain text: a local emulator's.</summary>
    internal AnthropicSeededCredentials Credentials { get; set; } = null!;
}

internal sealed record AnthropicSeededKey(string Name, string Key);

internal sealed record AnthropicSeededCredentials(string AdminKey, List<AnthropicSeededKey> Keys);

/// <summary>How the Anthropic emulator runs under <c>RunAsEmulator</c>. Every method returns the builder.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class AnthropicOrganizationEmulatorBuilder
{
    internal AnthropicOrganizationEmulatorBuilder() { }

    internal int ReportingLagSeconds { get; private set; }
    internal long? CreditBalanceCents { get; private set; }
    internal int ChunkSize { get; private set; } = 24;
    internal int ChunkDelayMs { get; private set; }
    internal Dictionary<string, AnthropicModelSeed> Models { get; } =
        AnthropicCatalogDefaults.Models.ToDictionary(m => m.Id, StringComparer.Ordinal);
    internal List<(string Name, string Role, string Status)> ExtraKeys { get; } = [];
    internal List<string> Profiles { get; } = [];
    internal AnthropicSeatPlan? SeatPlan { get; private set; }
    internal int? Port { get; private set; }
    internal string? DataDirectory { get; private set; }
    internal bool Persist { get; private set; } = true;
    internal string? SourceProject { get; private set; }
    internal string? DockerfileContext { get; private set; }
    internal string DockerfilePath { get; private set; } = "src/Anthropic.Emulator/Dockerfile";
    internal string Image { get; private set; } = AnthropicOrganizationHostingExtensions.DefaultImage;
    internal string? Tag { get; private set; }

    /// <summary>How far the usage and cost reports run behind. Default 0 (the real API was 30–70 minutes behind
    /// when measured): usage younger than this is not reported yet.</summary>
    public AnthropicOrganizationEmulatorBuilder WithReportingLag(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        ReportingLagSeconds = seconds;
        return this;
    }

    /// <summary>Prepaid credit in USD. Once spent, every inference request of the organisation is <c>402 billing_error</c>.
    /// Default: unlimited.</summary>
    public AnthropicOrganizationEmulatorBuilder WithCreditBalance(double usd)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usd);
        CreditBalanceCents = (long)Math.Round(usd * 100);
        return this;
    }

    /// <summary>Characters per streamed delta and the pause between deltas. Default 24 and 0.</summary>
    public AnthropicOrganizationEmulatorBuilder WithStreaming(int chunkSize, int delayMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(delayMs);
        ChunkSize = chunkSize;
        ChunkDelayMs = delayMs;
        return this;
    }

    /// <summary>Adds a model to the catalogue (or replaces one of the same id), at list prices in USD per million tokens.</summary>
    public AnthropicOrganizationEmulatorBuilder WithModel(string id, double inputUsdPerMTok, double outputUsdPerMTok,
        double cacheReadUsdPerMTok = 0, string? displayName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Models[id] = new AnthropicModelSeed(id, displayName ?? id, (decimal)inputUsdPerMTok, (decimal)outputUsdPerMTok, (decimal)cacheReadUsdPerMTok);
        return this;
    }

    /// <summary>Seeds one more API key that is no parameter: for a test of a key the platform does not hold, of a
    /// <c>user</c>-role key (which cannot make profiles) or of an <c>inactive</c> one.</summary>
    public AnthropicOrganizationEmulatorBuilder WithKey(string name, string role = "developer", string status = "active")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (status is not ("active" or "inactive" or "archived")) throw new ArgumentOutOfRangeException(nameof(status), "active, inactive or archived");
        ExtraKeys.Add((name, role, status));
        return this;
    }

    /// <summary>Add a fictional seat to this vendor emulator, discovered by the platform through traffic.</summary>
    public AnthropicOrganizationEmulatorBuilder WithSeat(string email, string displayName)
    {
        var plan = SeatPlan ?? new AnthropicSeatPlan();
        SeatPlan = plan with { Seats = [.. plan.Seats ?? [], new AnthropicSeatSeed(email, displayName)] };
        return this;
    }

    /// <summary>Seeds a user profile with this reference id (one, however often the emulator starts).</summary>
    public AnthropicOrganizationEmulatorBuilder WithProfile(string referenceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(referenceId);
        Profiles.Add(referenceId);
        return this;
    }

    /// <summary>Seeds a Claude Team or Enterprise subscription and its seats.</summary>
    [AspireExportIgnore(Reason = "C# only, takes an AnthropicSeatPlan record.")]
    public AnthropicOrganizationEmulatorBuilder WithSeatPlan(AnthropicSeatPlan plan)
    {
        SeatPlan = plan;
        return this;
    }

    /// <summary>A fixed host port, published without the Aspire proxy. Needed when the origin must be a plain string at
    /// AppHost build time (<see cref="AnthropicOrganizationResource.UrlLiteral"/>).</summary>
    public AnthropicOrganizationEmulatorBuilder WithPort(int port)
    {
        Port = port;
        return this;
    }

    /// <summary>Where keys, profiles, usage and the seeded credentials are kept. Default <c>.local/anthropic/{name}</c> beside the AppHost.</summary>
    public AnthropicOrganizationEmulatorBuilder WithDataDir(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        DataDirectory = path;
        return this;
    }

    /// <summary>Keeps keys, profiles and usage in memory only. The seeded credentials are still kept, so the keys do
    /// not change between runs.</summary>
    public AnthropicOrganizationEmulatorBuilder WithInMemoryState()
    {
        Persist = false;
        return this;
    }

    /// <summary>Runs <c>Anthropic.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
    public AnthropicOrganizationEmulatorBuilder FromSource(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        SourceProject = project;
        return this;
    }

    /// <summary>Builds the image from a checkout of this repository instead of pulling it.</summary>
    public AnthropicOrganizationEmulatorBuilder FromDockerfile(string context, string dockerfile = "src/Anthropic.Emulator/Dockerfile")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        DockerfileContext = context;
        DockerfilePath = dockerfile;
        return this;
    }

    /// <summary>The image to pull. Default <c>ghcr.io/pksorensen/anthropic-emulator</c> at this package's version.</summary>
    public AnthropicOrganizationEmulatorBuilder WithImage(string image, string? tag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        Image = image;
        Tag = tag;
        return this;
    }
}
