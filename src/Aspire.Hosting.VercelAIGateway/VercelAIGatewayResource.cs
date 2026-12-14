using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.VercelAIGateway;

namespace Aspire.Hosting;

/// <summary>
/// Vercel AI Gateway as an AppHost sees it: one root URL and one or more AI Gateway keys. A logical resource: under
/// <c>aspire publish</c>/<c>deploy</c>, and under <c>aspire start</c> without <c>RunAsEmulator</c>, it is the real
/// gateway (<see cref="RealRootUrl"/>) with its key as the secret parameter <c>{name}-key</c>. With
/// <c>RunAsEmulator</c> in run mode a local emulator (<c>{name}-emulator</c>) answers instead, and the parameters
/// hold keys seeded into it.
/// </summary>
[AspireExport]
public sealed class VercelAIGatewayResource : Resource, IResourceWithWaitSupport
{
    /// <summary>The real gateway's root. OpenAI-compatible routes are under <c>/v1</c>; Anthropic Messages is
    /// <c>/v1/messages</c>, so an Anthropic client takes the root as its base URL.</summary>
    public const string RealRootUrl = "https://ai-gateway.vercel.sh";

    public const string HttpEndpointName = "http";

    /// <summary>Vercel's account API: where AI Gateway keys are minted, budgeted and deleted (<c>/v1/api-keys</c>).</summary>
    public const string RealAccountApiUrl = "https://api.vercel.com";

    internal VercelAIGatewayResource(string name) : base(name) { }

    /// <summary>The AI Gateway key (<c>vck_…</c>): <c>Authorization: Bearer</c>, or <c>x-api-key</c> on Messages.</summary>
    public ParameterResource ApiKey { get; internal set; } = null!;

    /// <summary>More keys of the same team, by name (<see cref="VercelAIGatewayHostingExtensions.AddKey"/>): what a
    /// platform's key pool spreads load over.</summary>
    public IReadOnlyDictionary<string, ParameterResource> Keys => ExtraKeys;

    internal Dictionary<string, ParameterResource> ExtraKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>A Vercel account access token (<see cref="VercelAIGatewayHostingExtensions.WithAccountToken"/>): what
    /// mints, budgets and deletes AI Gateway keys. Not an AI Gateway key. Null until asked for.</summary>
    public ParameterResource? AccountToken { get; internal set; }

    /// <summary>True when <c>WithAccountToken</c> created <c>{name}-account-token</c>, false when the AppHost passed its own.</summary>
    internal bool OwnsAccountToken { get; set; }

    /// <summary>The account API's root as a plain string: the real one, or the emulator's (the same host as the
    /// gateway) when its port is pinned. Null for an emulator on a dynamic port.</summary>
    public string? AccountApiUrlLiteral => Emulator is null ? RealAccountApiUrl : RootUrlLiteral;

    /// <summary>The emulator, under <c>RunAsEmulator</c> in run mode; otherwise null.</summary>
    public VercelAIGatewayEmulator? Emulator { get; internal set; }

    /// <summary>True when <c>AddVercelAIGateway</c> created <c>{name}-key</c>, false when the AppHost passed its own.</summary>
    internal bool OwnsParameters { get; set; }

    public bool IsEmulated => Emulator is not null;

    /// <summary>The root, without <c>/v1</c>: the emulator's, or <see cref="RealRootUrl"/>.</summary>
    public ReferenceExpression RootUrl => Emulator is { } e ? e.Root : ReferenceExpression.Create($"{RealRootUrl}");

    /// <summary>The OpenAI-compatible base URL, ending in <c>/v1</c>.</summary>
    public ReferenceExpression BaseUrl => Emulator is { } e
        ? ReferenceExpression.Create($"{e.Root}/v1")
        : ReferenceExpression.Create($"{RealRootUrl}/v1");

    /// <summary>The root as a plain string: the real one, or the emulator's when its port is pinned
    /// (<see cref="VercelAIGatewayEmulatorBuilder.WithPort"/>). Null for an emulator on a dynamic port.</summary>
    public string? RootUrlLiteral => Emulator is null ? RealRootUrl
        : Emulator.Settings.Port is { } p ? $"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}" : null;
}

/// <summary>The emulator behind a <see cref="VercelAIGatewayResource"/> in this run.</summary>
public sealed class VercelAIGatewayEmulator
{
    internal VercelAIGatewayEmulator(IResourceBuilder<IResourceWithEndpoints> runner, VercelAIGatewayEmulatorBuilder settings, string dataDir, bool container)
    {
        Runner = runner;
        Settings = settings;
        DataDir = dataDir;
        IsContainer = container;
    }

    public IResourceBuilder<IResourceWithEndpoints> Runner { get; }
    public VercelAIGatewayEmulatorBuilder Settings { get; }

    /// <summary>Where the emulator keeps its spend (<c>state.json</c>) and the seeded keys (<c>credentials.json</c>).</summary>
    public string DataDir { get; }
    public bool IsContainer { get; }

    public EndpointReference Endpoint => Runner.GetEndpoint(VercelAIGatewayResource.HttpEndpointName);

    internal ReferenceExpression Root => Settings.Port is { } p
        ? ReferenceExpression.Create($"http://localhost:{p.ToString(CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{Endpoint}");

    /// <summary>The seeded keys by key name (<c>default</c> and every <c>AddKey</c>), in plain text: a local emulator's.</summary>
    internal Dictionary<string, string> Credentials { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>How the Vercel AI Gateway emulator runs under <c>RunAsEmulator</c>. Every method returns the builder.
/// The defaults are a free-tier (hobby) team as measured: 5.00 USD of credit, 5 requests a minute per model,
/// paid-only models refused, and no spend report.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class VercelAIGatewayEmulatorBuilder
{
    internal VercelAIGatewayEmulatorBuilder() { }

    internal decimal Balance { get; private set; } = 5.00m;
    internal bool FreeTier { get; private set; } = true;
    internal int RequestsPerMinutePerModel { get; private set; } = 5;
    internal bool SpendReport { get; private set; }
    internal List<string>? PaidOnlyModels { get; private set; }
    internal List<VercelAIGatewayModelSeed> Models { get; } = [];
    internal bool ReplaceCatalogue { get; private set; }
    internal decimal AttributionWriteCost { get; private set; } = 0.000075m;
    internal int GenerationLookupDelayMs { get; private set; }
    internal int ChunkSize { get; private set; } = 16;
    internal int ChunkDelayMs { get; private set; }
    internal Dictionary<string, decimal> Budgets { get; } = new(StringComparer.Ordinal);
    internal int KeyActivationDelayMs { get; private set; }
    internal int KeyRevocationDelayMs { get; private set; }
    internal int? Port { get; private set; }
    internal string? DataDirectory { get; private set; }
    internal bool Persist { get; private set; } = true;
    internal string? SourceProject { get; private set; }
    internal string? DockerfileContext { get; private set; }
    internal string DockerfilePath { get; private set; } = "src/VercelAIGateway.Emulator/Dockerfile";
    internal string Image { get; private set; } = VercelAIGatewayHostingExtensions.DefaultImage;
    internal string? Tag { get; private set; }

    /// <summary>The team's AI Gateway credit in USD. Default 5.00, a hobby team's grant. At zero every call is 402.</summary>
    public VercelAIGatewayEmulatorBuilder WithBalance(double usd)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usd);
        Balance = Math.Round((decimal)usd, 6);
        return this;
    }

    /// <summary>A team that has bought credit: every model, zero data retention and the spend report are open, and
    /// there is no per-model rate limit.</summary>
    public VercelAIGatewayEmulatorBuilder WithPaidPlan()
    {
        FreeTier = false;
        SpendReport = true;
        RequestsPerMinutePerModel = 0;
        return this;
    }

    /// <summary>Requests per model per minute, team-wide, before 429 with <c>Retry-After</c>. Default 5, measured on
    /// the free tier. 0 turns the limit off.</summary>
    public VercelAIGatewayEmulatorBuilder WithRequestsPerMinutePerModel(int requests)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requests);
        RequestsPerMinutePerModel = requests;
        return this;
    }

    /// <summary>The models a free-tier team gets 403 "Free tier users do not have access to this model" on, replacing
    /// the catalogue's own list (<c>anthropic/claude-haiku-5.5</c>, <c>openai/text-embedding-3-small</c>). An empty list
    /// opens every model.</summary>
    public VercelAIGatewayEmulatorBuilder WithPaidOnlyModels(params string[] models)
    {
        ArgumentNullException.ThrowIfNull(models);
        PaidOnlyModels = [.. models];
        return this;
    }

    /// <summary><c>GET /v1/report</c> answers with spend per <c>ai-reporting-user</c> instead of 403 "requires a paid plan".</summary>
    public VercelAIGatewayEmulatorBuilder WithSpendReport(bool enabled = true)
    {
        SpendReport = enabled;
        return this;
    }

    /// <summary>Adds a model to the catalogue, or replaces the built-in one with the same id.</summary>
    /// <param name="id"><c>creator/model</c>.</param>
    /// <param name="type"><c>language</c> or <c>embedding</c>.</param>
    /// <param name="inputPrice">USD per input token.</param>
    /// <param name="outputPrice">USD per output token; ignored for embeddings.</param>
    /// <param name="paidOnly">Refused on the free tier.</param>
    /// <param name="regions">Comma-separated inference regions (<c>eu,us</c>); empty leaves <c>regions</c> out.</param>
    /// <param name="zdr"><c>all</c>, <c>some</c> or <c>none</c>.</param>
    public VercelAIGatewayEmulatorBuilder WithModel(string id, string type = "language", double inputPrice = 0.00000025, double outputPrice = 0.000002,
        bool paidOnly = false, string? regions = null, string zdr = "all")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!id.Contains('/', StringComparison.Ordinal)) throw new ArgumentException("A gateway model id is creator/model.", nameof(id));
        var embedding = type == "embedding";
        Models.Add(new VercelAIGatewayModelSeed(id, type,
            Regions: string.IsNullOrWhiteSpace(regions) ? null : regions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Zdr: zdr, ContextWindow: embedding ? 0 : 128000, MaxTokens: embedding ? 0 : 16384,
            InputPrice: ((decimal)inputPrice).ToString(CultureInfo.InvariantCulture),
            OutputPrice: embedding ? null : ((decimal)outputPrice).ToString(CultureInfo.InvariantCulture),
            PaidOnly: paidOnly));
        return this;
    }

    /// <summary>Lists only the models added with <see cref="WithModel"/>.</summary>
    public VercelAIGatewayEmulatorBuilder WithOnlyAddedModels()
    {
        ReplaceCatalogue = true;
        return this;
    }

    /// <summary>A budget in USD on one key (<c>default</c>, or a name given to <c>AddKey</c>). Once the key has spent
    /// it, its calls are 402 <c>quota_for_entity_exceeded</c>.</summary>
    public VercelAIGatewayEmulatorBuilder WithKeyBudget(string keyName, double usd)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentOutOfRangeException.ThrowIfNegative(usd);
        Budgets[keyName] = Math.Round((decimal)usd, 6);
        return this;
    }

    /// <summary>How long a key minted through the account API (<c>POST /v1/api-keys</c>) answers 401 before it works.
    /// Default 0; measured live 2026-12-14: usable at the first try, 0.9–1.3 s after the mint answered.</summary>
    public VercelAIGatewayEmulatorBuilder WithKeyActivationDelay(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        KeyActivationDelayMs = milliseconds;
        return this;
    }

    /// <summary>How long a key deleted through the account API keeps answering. Default 0; measured live 2026-12-14:
    /// 66–77 s (the key leaves the list at once). Use the live value to test that a platform refuses a revoked
    /// credential itself rather than relying on the delete.</summary>
    public VercelAIGatewayEmulatorBuilder WithKeyRevocationDelay(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        KeyRevocationDelayMs = milliseconds;
        return this;
    }

    /// <summary>What a request carrying <c>ai-reporting-user</c> or <c>ai-reporting-tags</c> adds to its cost. Default
    /// 0.000075 USD, measured.</summary>
    public VercelAIGatewayEmulatorBuilder WithAttributionWriteCost(double usd)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(usd);
        AttributionWriteCost = (decimal)usd;
        return this;
    }

    /// <summary>How long <c>GET /v1/generation?id=</c> answers 404 "Usage event not found" after the call, as the real
    /// gateway records usage a few seconds late. Default 0.</summary>
    public VercelAIGatewayEmulatorBuilder WithGenerationLookupDelay(int milliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
        GenerationLookupDelayMs = milliseconds;
        return this;
    }

    /// <summary>Characters per streamed delta and the pause between deltas. Default 16 and 0.</summary>
    public VercelAIGatewayEmulatorBuilder WithStreaming(int chunkSize, int delayMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(delayMs);
        ChunkSize = chunkSize;
        ChunkDelayMs = delayMs;
        return this;
    }

    /// <summary>A fixed host port, published without the Aspire proxy. Needed when the URL must be a plain string at
    /// AppHost build time (<see cref="VercelAIGatewayResource.RootUrlLiteral"/>).</summary>
    public VercelAIGatewayEmulatorBuilder WithPort(int port)
    {
        Port = port;
        return this;
    }

    /// <summary>Where spend and the seeded keys are kept. Default <c>.local/vercel-ai-gateway/{name}</c> beside the AppHost.</summary>
    public VercelAIGatewayEmulatorBuilder WithDataDir(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        DataDirectory = path;
        return this;
    }

    /// <summary>Keeps spend in memory only: every run starts with the full balance. The seeded keys are still kept,
    /// so they do not change between runs.</summary>
    public VercelAIGatewayEmulatorBuilder WithInMemoryState()
    {
        Persist = false;
        return this;
    }

    /// <summary>Runs <c>VercelAIGateway.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
    public VercelAIGatewayEmulatorBuilder FromSource(string project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        SourceProject = project;
        return this;
    }

    /// <summary>Builds the image from a checkout of this repository instead of pulling it.</summary>
    public VercelAIGatewayEmulatorBuilder FromDockerfile(string context, string dockerfile = "src/VercelAIGateway.Emulator/Dockerfile")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        DockerfileContext = context;
        DockerfilePath = dockerfile;
        return this;
    }

    /// <summary>The image to pull. Default <c>ghcr.io/pksorensen/vercel-ai-gateway-emulator</c> at this package's version.</summary>
    public VercelAIGatewayEmulatorBuilder WithImage(string image, string? tag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        Image = image;
        Tag = tag;
        return this;
    }
}
