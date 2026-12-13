using System.Globalization;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// Hetzner's Inference API as an AppHost sees it: two base URLs and two credentials. A logical resource: under
/// <c>aspire publish</c>/<c>deploy</c>, and under <c>aspire start</c> without <c>RunAsEmulator</c>, it is the real
/// service (<see cref="InferenceApiUrl"/>, <see cref="ManagementApiUrl"/>) with the key and API token as secret
/// parameters <c>{name}-key</c> and <c>{name}-api-token</c>. With <c>RunAsEmulator</c> in run mode a local emulator
/// (<c>{name}-emulator</c>) answers on both surfaces, with a seeded key and API token in those parameters instead.
/// </summary>
[AspireExport]
public sealed class HetznerResource : Resource, IResourceWithWaitSupport
{
    /// <summary>The real inference surface: OpenAI Chat Completions, Responses, Embeddings and Anthropic Messages.</summary>
    public const string InferenceApiUrl = "https://inference.hetzner.com/v1";

    /// <summary>The real management API, where inference tokens are created, listed, capped and deleted.</summary>
    public const string ManagementApiUrl = "https://api.hetzner.com/v1";

    public const string InferenceEndpointName = "inference";
    public const string ManagementEndpointName = "management";

    internal HetznerResource(string name) : base(name) { }

    /// <summary>The inference key (<c>hit_…</c>): <c>Authorization: Bearer</c> on the inference surface.</summary>
    public ParameterResource InferenceKey { get; internal set; } = null!;

    /// <summary>The Hetzner API token: <c>Authorization: Bearer</c> on the management API.</summary>
    public ParameterResource ApiToken { get; internal set; } = null!;

    /// <summary>The emulator, under <c>RunAsEmulator</c> in run mode; otherwise null.</summary>
    public HetznerEmulator? Emulator { get; internal set; }

    /// <summary>True when <c>AddHetzner</c> created the two parameters, false when the AppHost passed its own.</summary>
    internal bool OwnsParameters { get; set; }

    public bool IsEmulated => Emulator is not null;

    /// <summary>The inference base URL, ending in <c>/v1</c>: the emulator's, or <see cref="InferenceApiUrl"/>.</summary>
    public ReferenceExpression InferenceUrl => Emulator is { } e
        ? ReferenceExpression.Create($"{e.InferenceRoot}/v1")
        : ReferenceExpression.Create($"{InferenceApiUrl}");

    /// <summary>The management base URL, ending in <c>/v1</c>: the emulator's, or <see cref="ManagementApiUrl"/>.</summary>
    public ReferenceExpression ManagementUrl => Emulator is { } e
        ? ReferenceExpression.Create($"{e.ManagementRoot}/v1")
        : ReferenceExpression.Create($"{ManagementApiUrl}");

    /// <summary>The inference base URL as a plain string, for APIs that take one (the AI gateway's
    /// <c>WithOpenAICompatible</c>): the real URL, or the emulator's when its inference port is pinned
    /// (<see cref="HetznerEmulatorBuilder.WithInferencePort"/>). Null for an emulator on a dynamic port.</summary>
    public string? InferenceUrlLiteral => Emulator is null ? InferenceApiUrl
        : Emulator.Settings.InferencePort is { } p ? $"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}/v1" : null;

    /// <summary>The management base URL as a plain string; null for an emulator on a dynamic port.</summary>
    public string? ManagementUrlLiteral => Emulator is null ? ManagementApiUrl
        : Emulator.Settings.ManagementPort is { } p ? $"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}/v1" : null;
}

/// <summary>The emulator behind a <see cref="HetznerResource"/> in this run.</summary>
public sealed class HetznerEmulator
{
    internal HetznerEmulator(IResourceBuilder<IResourceWithEndpoints> runner, HetznerEmulatorBuilder settings, string dataDir, bool container)
    {
        Runner = runner;
        Settings = settings;
        DataDir = dataDir;
        IsContainer = container;
    }

    public IResourceBuilder<IResourceWithEndpoints> Runner { get; }
    public HetznerEmulatorBuilder Settings { get; }

    /// <summary>Where the emulator keeps its tokens and usage (<c>state.json</c>) and the seeded credentials.</summary>
    public string DataDir { get; }
    public bool IsContainer { get; }

    public EndpointReference InferenceEndpoint => Runner.GetEndpoint(HetznerResource.InferenceEndpointName);
    public EndpointReference ManagementEndpoint => Runner.GetEndpoint(HetznerResource.ManagementEndpointName);

    internal ReferenceExpression InferenceRoot => Settings.InferencePort is { } p
        ? ReferenceExpression.Create($"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{InferenceEndpoint}");

    internal ReferenceExpression ManagementRoot => Settings.ManagementPort is { } p
        ? ReferenceExpression.Create($"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{ManagementEndpoint}");

    /// <summary>The inference key and API token this run seeds, in plain text: a local emulator's.</summary>
    internal HetznerSeededCredentials Credentials { get; set; } = null!;
}

internal sealed record HetznerSeededTokenCredential(string Name, string Key, decimal CostCap, string? Scenario);

internal sealed record HetznerSeededCredentials(string ApiToken, List<HetznerSeededTokenCredential> Tokens);

/// <summary>How the Hetzner emulator runs under <c>RunAsEmulator</c>. Every method returns the builder.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class HetznerEmulatorBuilder
{
    internal HetznerEmulatorBuilder() { }

    internal string? ScenarioDirectory { get; private set; }
    internal int TokenLimit { get; private set; } = 20;
    internal decimal Vat { get; private set; }
    internal int RequestsPerMinute { get; private set; } = 100;
    internal int PropagationDelayMs { get; private set; }
    internal int ChunkSize { get; private set; } = 24;
    internal int ChunkDelayMs { get; private set; }
    internal Dictionary<string, string> ModelScenarios { get; } = new(StringComparer.Ordinal);
    internal List<(string Name, decimal CostCap, string? Scenario)> ExtraTokens { get; } = [];
    internal decimal DefaultCostCap { get; private set; } = 10.00m;
    internal string? DefaultScenario { get; private set; }
    internal int? InferencePort { get; private set; }
    internal int? ManagementPort { get; private set; }
    internal string? DataDirectory { get; private set; }
    internal bool Persist { get; private set; } = true;
    internal string? SourceProject { get; private set; }
    internal string? DockerfileContext { get; private set; }
    internal string DockerfilePath { get; private set; } = "src/Hetzner.Emulator/Dockerfile";
    internal string Image { get; private set; } = HetznerHostingExtensions.DefaultImage;
    internal string? Tag { get; private set; }

    /// <summary>A folder of playback scenarios (<c>*.yaml</c>, <c>*.json</c>) in the Foundry emulator's format.
    /// Relative to the AppHost.</summary>
    public HetznerEmulatorBuilder WithScenarios(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ScenarioDirectory = path;
        return this;
    }

    /// <summary>Plays <paramref name="scenario"/> for every request to <paramref name="model"/> (canonical id or alias)
    /// that names no scenario itself.</summary>
    public HetznerEmulatorBuilder WithModelScenario(string model, string scenario)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(scenario);
        ModelScenarios[model] = scenario;
        return this;
    }

    /// <summary>How many inference tokens the account may hold; one more is <c>403 resource_limit_exceeded</c>. Default 20.</summary>
    public HetznerEmulatorBuilder WithTokenLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        TokenLimit = limit;
        return this;
    }

    /// <summary>The VAT rate the management API adds to net prices and usage to give gross. Default 0,
    /// as a business account billed with reverse charge sees it (gross == net, measured).</summary>
    public HetznerEmulatorBuilder WithVat(double rate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rate);
        Vat = (decimal)rate;
        return this;
    }

    /// <summary>Requests per minute per model per key before <c>429</c>. Default 100, as Hetzner.</summary>
    public HetznerEmulatorBuilder WithRequestsPerMinute(int requests)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requests, 1);
        RequestsPerMinute = requests;
        return this;
    }

    /// <summary>How long a newly created key answers <c>401</c> before it works, as a real key takes a moment to propagate.</summary>
    public HetznerEmulatorBuilder WithPropagationDelay(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        PropagationDelayMs = milliseconds;
        return this;
    }

    /// <summary>Characters per streamed delta and the pause between deltas. Default 24 and 0.</summary>
    public HetznerEmulatorBuilder WithStreaming(int chunkSize, int delayMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(delayMs);
        ChunkSize = chunkSize;
        ChunkDelayMs = delayMs;
        return this;
    }

    /// <summary>The seeded key's <c>cost_cap</c> in EUR (net), and optionally a scenario it always plays.</summary>
    public HetznerEmulatorBuilder WithDefaultToken(double costCap = 10.00, string? scenario = null)
    {
        DefaultCostCap = CostCap(costCap);
        DefaultScenario = scenario;
        return this;
    }

    /// <summary>Seeds one more inference token. Its key is generated once and kept in the data directory; read it from
    /// the management API or <c>GET /_emulator/tokens</c> (prefix only) — or use the <c>{name}-key</c> parameter for the default one.</summary>
    public HetznerEmulatorBuilder WithToken(string name, double costCap = 10.00, string? scenario = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ExtraTokens.Add((name, CostCap(costCap), scenario));
        return this;
    }

    /// <summary>A fixed host port for the inference surface, published without the Aspire proxy. Needed when
    /// the inference URL must be a plain string at AppHost build time (<see cref="HetznerResource.InferenceUrlLiteral"/>).</summary>
    public HetznerEmulatorBuilder WithInferencePort(int port)
    {
        InferencePort = port;
        return this;
    }

    /// <summary>A fixed host port for the management surface.</summary>
    public HetznerEmulatorBuilder WithManagementPort(int port)
    {
        ManagementPort = port;
        return this;
    }

    /// <summary>Where tokens, usage and the seeded credentials are kept. Default <c>.local/hetzner/{name}</c> beside the AppHost.</summary>
    public HetznerEmulatorBuilder WithDataDir(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        DataDirectory = path;
        return this;
    }

    /// <summary>Keeps tokens and usage in memory only: every run starts with the seeded tokens and no usage.
    /// The seeded credentials are still kept, so the key does not change between runs.</summary>
    public HetznerEmulatorBuilder WithInMemoryState()
    {
        Persist = false;
        return this;
    }

    /// <summary>Runs <c>Hetzner.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
    public HetznerEmulatorBuilder FromSource(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        SourceProject = project;
        return this;
    }

    /// <summary>Builds the image from a checkout of this repository instead of pulling it.</summary>
    public HetznerEmulatorBuilder FromDockerfile(string context, string dockerfile = "src/Hetzner.Emulator/Dockerfile")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        DockerfileContext = context;
        DockerfilePath = dockerfile;
        return this;
    }

    /// <summary>The image to pull. Default <c>ghcr.io/pksorensen/hetzner-emulator</c> at this package's version.</summary>
    public HetznerEmulatorBuilder WithImage(string image, string? tag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        Image = image;
        Tag = tag;
        return this;
    }

    private static decimal CostCap(double value)
    {
        var cap = Math.Round((decimal)value, 2);
        if (cap is < 1.00m or > 20000.00m)
            throw new ArgumentOutOfRangeException(nameof(value), "Hetzner takes a cost_cap from 1.00 to 20000.00 EUR.");
        return cap;
    }
}
