using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AIPlatform.Emulator;

/// <summary>
/// The document handed over in <c>AIP_EMULATOR_JSON</c> (or a file named by
/// <c>AIP_EMULATOR_CONFIG</c>). Shape: contracts C§3.4.
/// </summary>
public sealed class EmulatorConfig
{
    public const string JsonKey = "AIP_EMULATOR_JSON";
    public const string FileKey = "AIP_EMULATOR_CONFIG";

    public string? PublicUrl { get; set; }
    public string? DataDir { get; set; }
    public PlatformInfo Platform { get; set; } = new();
    public List<string> AllowedOrigins { get; set; } = [];
    public bool SelfServiceProjects { get; set; } = true;
    public string DefaultTier { get; set; } = "experiment";
    public bool DemoApproval { get; set; } = true;
    public List<UserConfig> Users { get; set; } = [];
    public List<ClientConfig> Clients { get; set; } = [];
    public Dictionary<string, TierConfig> Tiers { get; set; } = [];
    public List<UpstreamConfig> Upstreams { get; set; } = [];
    public List<PlanConfig> Plans { get; set; } = [];
    public Dictionary<string, JsonObject> PlanProfiles { get; set; } = [];
    public string PlanStorage { get; set; } = "file";
    public List<ModelConfig> Models { get; set; } = [];

    /// <summary>The <c>anthropic-beta</c> values the platform allows (spec §9.1); null: the default list of
    /// <c>AIPlatform.Emulator.AnthropicBetas.Default</c>, empty: none.</summary>
    public List<string>? AnthropicBetas { get; set; }
    public Dictionary<string, string> TierDefaults { get; set; } = [];
    public ProjectPolicyConfig ProjectPolicy { get; set; } = new();
    public List<SeedProjectConfig> SeedProjects { get; set; } = [];
    public int MirrorIntervalSeconds { get; set; } = 10;

    /// <summary>The most live keys a registration and a developer may hold (spec §8.8.1, upstream credential
    /// quotas): a mint over either is <c>429 too_many_credentials</c>. Null: the defaults of
    /// <see cref="CredentialLimitsConfig"/>, which apply only when an upstream keeps a key per platform credential.</summary>
    public CredentialLimitsConfig? CredentialLimits { get; set; }

    /// <summary>The prefix of the keys this platform mints (discovery <c>credentials.keyPrefix</c>, spec §9.2).
    /// Change it only when an upstream with <c>native.keys: caller</c> demands a prefix of its own for key values.</summary>
    public string KeyPrefix { get; set; } = "aip_";

    /// <summary>The key the upstream credentials in <c>state.json</c> are sealed with, from <c>AIP_STATE_KEY</c>
    /// (<see cref="StateSecrets"/>). Never part of the document: the dashboard shows <c>AIP_EMULATOR_JSON</c>.</summary>
    [JsonIgnore]
    public string? StateKey { get; set; }

    /// <summary>False with <c>AIP_STATE_SEAL=off</c>: the secrets are written in plain, for a rollback to a release
    /// that does not open sealed values (<see cref="StateSecrets"/>).</summary>
    [JsonIgnore]
    public bool SealState { get; set; } = true;

    /// <summary>
    /// Brokered sign-in against an external identity provider (spec §7.2, contracts C§3.5b). When set,
    /// people authenticate at that provider, the platform runs the device flow for it, and L2 accepts
    /// the provider's own tokens. When null, the built-in identity source at <c>/idp</c> is used.
    /// </summary>
    public SignInConfig? SignIn { get; set; }

    /// <summary>The Agent Setup Protocol beside this one (spec §8.22). On by default; served only while somebody can sign
    /// in through it (<see cref="AgentSetupRedirectUris"/>).</summary>
    public AgentSetupConfig AgentSetup { get; set; } = new();

    /// <summary>Geographies the platform may expose at all (discovery <c>dataBoundary.max</c>).</summary>
    public List<string>? DataBoundaryMax { get; set; }

    /// <summary>The look of the platform's own pages (the device verification, the callback, the
    /// built-in picker), contracts C§3.4. Null keeps the neutral look.</summary>
    public PageBrandingConfig? Branding { get; set; }

    /// <summary>The git host behind <c>/x/agentics/git</c> (port contract P§4.1-P§4.2). Filled from the
    /// <c>AIPLATFORM_GIT_*</c> environment variables, which win over the document. Disabled when no URL.</summary>
    public GitConfig Git { get; set; } = new();

    /// <summary>The portal MCP server behind <c>/x/agentics/mcp</c> (port contract P§4.4, P§8.2). Served only
    /// when the first upstream is a Foundry emulator, which is where the server lives.</summary>
    public McpConfig Mcp { get; set; } = new();

    /// <summary>Departments for project attributes, the directory and usage by department (P§4.7, P§8.2).</summary>
    public List<DepartmentConfig> Departments { get; set; } = [];

    /// <summary>Blueprints, initiatives, data products and rules (P§4.8). Null: no catalogue endpoints.</summary>
    public CatalogueConfig? Catalogue { get; set; }

    /// <summary>Activity lines written once into a fresh state, dated relative to the first start (P§4.9).</summary>
    public List<SeedActivityConfig> SeedActivity { get; set; } = [];

    /// <summary>The tool catalog implementation the platform delegates its tool paths and <c>/mcp</c> to
    /// (toolgate contract T§7, T§10.1). Null or without a URL and key: off, and the platform behaves as without it.</summary>
    public ToolCatalogConfig? ToolCatalog { get; set; }

    /// <summary>A tool catalog is wired: its URL and the shared key are both known.</summary>
    public bool ToolCatalogOn => ToolCatalog is { Url.Length: > 0, Key.Length: > 0 };

    public DepartmentConfig? FindDepartment(string? key) =>
        key is null ? null : Departments.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The upstream that serves MCP: the first Foundry emulator with an address.</summary>
    public UpstreamConfig? McpUpstream => FoundryUpstreams.FirstOrDefault();

    /// <summary>Foundry emulators with an address: the upstreams that get mirrored keys (contracts C§3.7).</summary>
    public IEnumerable<UpstreamConfig> FoundryUpstreams => Upstreams.Where(u => u.IsFoundry && !string.IsNullOrWhiteSpace(u.BaseUrl));

    internal static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static EmulatorConfig Load(IConfiguration configuration)
    {
        var json = configuration[JsonKey];
        if (string.IsNullOrWhiteSpace(json) && configuration[FileKey] is { Length: > 0 } path)
            json = File.ReadAllText(path);
        var config = string.IsNullOrWhiteSpace(json)
            ? new EmulatorConfig()
            : JsonSerializer.Deserialize<EmulatorConfig>(json, ReadOptions) ?? throw new InvalidOperationException($"{JsonKey} is invalid.");
        config.Normalise(configuration);
        return config;
    }

    /// <summary>Fills the defaults a hand-run emulator needs, so an empty config still boots.</summary>
    private void Normalise(IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(PublicUrl))
        {
            var port = configuration["AIP_HOST_PORT"] ?? "8080";
            PublicUrl = $"http://localhost:{port}";
        }
        PublicUrl = Origin.Canonical(PublicUrl!);
        DataDir = configuration["AIP_DATA_DIR"] is { Length: > 0 } envDir && string.IsNullOrWhiteSpace(DataDir) ? envDir : DataDir;
        if (string.IsNullOrWhiteSpace(DataDir)) DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-platform");
        StateKey = configuration[StateSecrets.KeyVariable] is { Length: > 0 } stateKey ? stateKey : null;
        SealState = !string.Equals(configuration[StateSecrets.SealVariable], "off", StringComparison.OrdinalIgnoreCase);

        foreach (var upstream in Upstreams) upstream.Normalise(configuration);
        if (SignIn is not null) SignIn.Normalise(PublicUrl!);
        if (Users.Count == 0 && SignIn is null)
        {
            Users.Add(new UserConfig { Username = "mikkel.lund@tangkraft.test", Name = "Mikkel Lund" });
            Users.Add(new UserConfig { Username = "anders.berg@tangkraft.test", Name = "Anders Berg", Admin = true });
        }
        if (Clients.Count == 0)
            Clients.Add(new ClientConfig
            {
                ClientId = "aip-cli", Grants = ["device_code", "authorization_code", "refresh_token"],
                RedirectUris = [.. ClientConfig.DefaultLoopbackRedirectUris],
            });
        AgentSetup ??= new AgentSetupConfig(); // "agentSetup": null in the document
        if (Tiers.Count == 0)
            Tiers["experiment"] = new TierConfig { TokensPerMinute = 200_000, TokensPerMonth = 5_000_000 };
        if (!Tiers.ContainsKey(DefaultTier)) DefaultTier = Tiers.Keys.First();
        if (Platform.Portal is { Length: > 0 } portal && !AllowedOrigins.Contains(Origin.Canonical(portal), StringComparer.OrdinalIgnoreCase))
            AllowedOrigins.Add(Origin.Canonical(portal));
        AllowedOrigins = AllowedOrigins.Select(Origin.Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (MirrorIntervalSeconds <= 0) MirrorIntervalSeconds = 10;
        if (string.IsNullOrWhiteSpace(KeyPrefix)) KeyPrefix = "aip_";
        DataBoundaryMax ??= ["EU", "global"];
        // Spec §12.1 (Draft 3) [D9.6-6]: no model's geography is `global`; where nothing is pinned it is `unknown`.
        // A Draft 2 configuration's `global` means the same and is read as `unknown`.
        foreach (var model in Models) model.Geography = Geo.Normalise(model.Geography);
        if (AnthropicBetas is not null) AnthropicBetas = global::AIPlatform.Emulator.AnthropicBetas.Normalise(AnthropicBetas);
        Git.Normalise(configuration, Platform.Name);
        NormaliseToolCatalog(configuration);
    }

    private void NormaliseToolCatalog(IConfiguration configuration)
    {
        var url = configuration[ToolCatalogConfig.UrlKey];
        var key = configuration[ToolCatalogConfig.KeyKey];
        if (ToolCatalog is null && string.IsNullOrWhiteSpace(url)) return;
        ToolCatalog ??= new ToolCatalogConfig();
        if (!string.IsNullOrWhiteSpace(url)) ToolCatalog.Url = url;
        if (!string.IsNullOrWhiteSpace(key)) ToolCatalog.Key = key;
        ToolCatalog.Url = string.IsNullOrWhiteSpace(ToolCatalog.Url) ? null : ToolCatalog.Url.Trim().TrimEnd('/');
        ToolCatalog.Key = string.IsNullOrWhiteSpace(ToolCatalog.Key) ? null : ToolCatalog.Key.Trim();
        // The claims the identity source actually emits (T§10.1): brokered, the tenant's roles; built-in,
        // roles, plus groups when a configured person has any.
        if (ToolCatalog.Claims is null || ToolCatalog.Claims.Count == 0)
        {
            ToolCatalog.Claims = ["roles"];
            if (SignIn is null && Users.Any(u => u.Groups.Count > 0)) ToolCatalog.Claims.Add("groups");
        }
        ToolCatalog.Claims = ToolCatalog.Claims.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.Ordinal).ToList();
    }

    public bool Brokered => SignIn is not null;
    public string Issuer => SignIn?.Issuer ?? PublicUrl + "/idp";
    public string Audience => SignIn?.Audience ?? PublicUrl!;
    public string CliClientId => SignIn?.ClientId ?? "aip-cli";

    /// <summary>The loopback redirect URIs <c>auth.clientId</c> is registered with for the code grant, as the exact strings
    /// registered. A client may not guess one, so without any nobody can sign in through agent setup.</summary>
    public IReadOnlyList<string> AgentSetupRedirectUris
    {
        get
        {
            if (!AgentSetup.Enabled) return [];
            if (SignIn is not null) return SignIn.LoopbackRedirectUris;
            return FindClient(CliClientId) is { } cli && cli.Allows("authorization_code") ? cli.RedirectUris.Where(IsLoopback).ToList() : [];
        }
    }

    /// <summary>Agent setup is advertised and served (spec §8.22).</summary>
    public bool AgentSetupOn => AgentSetupRedirectUris.Count > 0;

    /// <summary><c>http</c> on this machine, with a port written out (Agent Setup Protocol, Discovery §4).</summary>
    internal static bool IsLoopback(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttp && u.IsLoopback
        && uri.StartsWith($"http://{u.Host}:{u.Port}", StringComparison.OrdinalIgnoreCase);

    /// <summary>The wire value of an abstract scope (<c>develop</c>, <c>deploy</c>, <c>admin</c>):
    /// <c>ai.develop</c> on the built-in source, <c>{audience}/ai.develop</c> when brokered.</summary>
    public string ScopeValue(string name) => SignIn is null ? "ai." + name : $"{SignIn.Audience}/ai.{name}";
    public string ControlPlane => PublicUrl + "/api/v1";
    public string OpenAIBase => PublicUrl + "/openai/v1";
    public string AnthropicBase => PublicUrl + "/anthropic";
    public string LoginHint => $"pks ai login {PublicUrl}";

    public UserConfig? FindUser(string? username) =>
        username is null ? null : Users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

    public ClientConfig? FindClient(string? clientId) =>
        clientId is null ? null : Clients.FirstOrDefault(c => c.ClientId == clientId);

    public ModelConfig? FindModel(string? id) =>
        id is null ? null : Models.FirstOrDefault(m => m.Id == id);

    public UpstreamConfig? FindUpstream(string? id) =>
        Upstreams.FirstOrDefault(u => u.Id == id) ?? (id is null ? Upstreams.FirstOrDefault() : null);
}

/// <summary>
/// The external identity provider people sign in at when the platform brokers (contracts C§3.5b).
/// Written for Entra (and the MicrosoftTenant emulator): app-URI scopes, <c>scp</c> and <c>roles</c> claims.
/// </summary>
public sealed class SignInConfig
{
    /// <summary>The provider's issuer, e.g. <c>http://localhost:7365/{tenant}/v2.0</c>. Its
    /// <c>/.well-known/openid-configuration</c> names the authorize, token and key endpoints.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>Public client for developer tools and for the platform's own server-side code
    /// redemption (discovery <c>auth.clientId</c>).</summary>
    public string ClientId { get; set; } = "";

    /// <summary>Public client the browser portal signs in with (code + PKCE, straight at the provider).</summary>
    public string? PortalClientId { get; set; }

    /// <summary>Application ID URI of the platform's API: the <c>aud</c> of L2 tokens, and the prefix
    /// of the three scopes. Default <c>api://{platform host}/ai</c>.</summary>
    public string? Audience { get; set; }

    /// <summary>The app role that makes a person a platform admin (spec §7.5 <c>admin</c>).</summary>
    public string AdminRole { get; set; } = "Platform.Admin";

    /// <summary>Display name of the provider on the platform's own pages.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Where the platform itself reaches the provider, when that differs from the issuer's
    /// address: a platform in a container cannot call <c>localhost:7365</c>. Server-side calls to the
    /// issuer's origin go here instead, with the issuer's <c>Host</c>, so the provider still answers as
    /// itself. Browsers keep the issuer's address. Unset means the issuer's address.</summary>
    public string? Backchannel { get; set; }

    /// <summary>The loopback redirect URIs registered for <see cref="ClientId"/> at the provider, for the code grant with
    /// PKCE (spec §8.22). The platform cannot register them there, so it is empty until the operator says that they
    /// are, and agent setup is not advertised before.</summary>
    public List<string> LoopbackRedirectUris { get; set; } = [];

    internal void Normalise(string publicUrl)
    {
        LoopbackRedirectUris ??= [];
        if (LoopbackRedirectUris.FirstOrDefault(u => !EmulatorConfig.IsLoopback(u)) is { } bad)
            throw new InvalidOperationException($"signIn.loopbackRedirectUris: '{bad}' is not an http loopback address with a port, e.g. {ClientConfig.DefaultLoopbackRedirectUris[0]}.");
        Issuer = Issuer.Trim().TrimEnd('/');
        Backchannel = string.IsNullOrWhiteSpace(Backchannel) ? null : Backchannel.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(Issuer)) throw new InvalidOperationException("signIn.issuer is required.");
        if (string.IsNullOrWhiteSpace(ClientId)) throw new InvalidOperationException("signIn.clientId is required.");
        if (string.IsNullOrWhiteSpace(Audience))
            Audience = "api://" + new Uri(publicUrl).Authority + "/ai";
        Audience = Audience!.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(AdminRole)) AdminRole = "Platform.Admin";
    }
}

/// <summary>
/// The platform's own pages sit between a terminal and the sign-in page, so they wear the same look:
/// accent, wordmark and background, usually copied from the sign-in tenant by the hosting package.
/// Every value lands in HTML or CSS, so anything that does not validate is ignored, never written.
/// </summary>
public sealed class PageBrandingConfig
{
    /// <summary>CSS colour of buttons and links.</summary>
    public string? AccentColor { get; set; }

    /// <summary>CSS colour behind the card (and behind <see cref="BackgroundImage"/>).</summary>
    public string? BackgroundColor { get; set; }

    /// <summary><c>data:image/...;base64,</c> URI drawn full-bleed behind the card.</summary>
    public string? BackgroundImage { get; set; }

    /// <summary><c>data:image/...;base64,</c> URI of a wordmark shown at the top of the card.</summary>
    public string? Logo { get; set; }

    /// <summary>One line under the card on every page, e.g. a marker that the platform is a demo.</summary>
    public string? Note { get; set; }

    private static readonly System.Text.RegularExpressions.Regex SafeColor =
        new(@"^(#[0-9a-fA-F]{3,8}|[a-zA-Z]+|[a-zA-Z]+\([0-9a-zA-Z.,%/\s+-]*\))$");
    private static readonly System.Text.RegularExpressions.Regex SafeImage =
        new(@"^data:image/(svg\+xml|png|jpeg|gif|webp);base64,[A-Za-z0-9+/=]+$");

    internal static string? Color(string? value) =>
        value is { Length: > 0 and <= 64 } v && SafeColor.IsMatch(v.Trim()) ? v.Trim() : null;

    internal static string? Image(string? value) =>
        value is not null && SafeImage.IsMatch(value) ? value : null;
}

/// <summary>
/// pks-agent-git (or anything with its <c>/_mgmt</c> API and smart HTTP) that holds one repo per
/// project. The admin token and every repo token stay inside the platform: never in a response, a log
/// line or the upstream key mirror.
/// </summary>
public sealed class GitConfig
{
    public const string UrlKey = "AIPLATFORM_GIT_URL";
    public const string AdminTokenKey = "AIPLATFORM_GIT_ADMIN_TOKEN";
    public const string OwnerKey = "AIPLATFORM_GIT_OWNER";
    public const string ReaderKey = "AIPLATFORM_GIT_READER";
    public const string HookUrlKey = "AIPLATFORM_GIT_HOOK_URL";
    public const string HookSecretKey = "AIPLATFORM_GIT_HOOK_SECRET";
    public const string PipelineKey = "AIPLATFORM_PIPELINE_JSON";
    public const string ProviderKey = "AIPLATFORM_GIT_PROVIDER";
    public const string TokenKey = "AIPLATFORM_GIT_TOKEN";
    public const string GitHubApiKey = "AIPLATFORM_GIT_GITHUB_API";
    public const string GitHubWebKey = "AIPLATFORM_GIT_GITHUB_WEB";
    public const string GitHubAppIdKey = "AIPLATFORM_GIT_GITHUB_APP_ID";
    public const string GitHubInstallationIdKey = "AIPLATFORM_GIT_GITHUB_INSTALLATION_ID";
    public const string GitHubPrivateKeyKey = "AIPLATFORM_GIT_GITHUB_PRIVATE_KEY";
    public const string GitHubUserAccountKey = "AIPLATFORM_GIT_GITHUB_USER_ACCOUNT";
    public const string GitHubPrivateReposKey = "AIPLATFORM_GIT_GITHUB_PRIVATE";
    public const string AdoUrlKey = "AIPLATFORM_GIT_ADO_URL";
    public const string AdoOrganizationKey = "AIPLATFORM_GIT_ADO_ORGANIZATION";

    public const string AgentGit = "agent-git";
    public const string GitHub = "github";
    public const string AzureDevOps = "azure-devops";

    /// <summary>Which git host: <c>agent-git</c> (pks-agent-git behind the platform's proxy, the default),
    /// <c>github</c> or <c>azure-devops</c> (the real host: repos created through its API, no proxy).</summary>
    public string Provider { get; set; } = AgentGit;
    /// <summary>The real provider's credential: a GitHub token or an Azure DevOps PAT. Never in a response.</summary>
    public string? Token { get; set; }
    public string GitHubApi { get; set; } = "https://api.github.com";
    public string GitHubWeb { get; set; } = "https://github.com";
    public string? GitHubAppId { get; set; }
    public string? GitHubInstallationId { get; set; }
    public string? GitHubPrivateKey { get; set; }
    public bool GitHubUserAccount { get; set; }
    public bool GitHubPrivateRepos { get; set; } = true;
    public string AdoUrl { get; set; } = "https://dev.azure.com";
    public string? AdoOrganization { get; set; }
    private bool _ownerGiven;

    /// <summary>Where the platform reaches the git host, e.g. <c>http://localhost:5991</c>.</summary>
    public string? Url { get; set; }
    public string? AdminToken { get; set; }
    /// <summary>The git host's owner segment every project repo lives under.</summary>
    public string? Owner { get; set; }
    /// <summary>R: the read-only secret (<c>aipgr_…</c>) that may fetch any project's repo, and nothing else.</summary>
    public string? Reader { get; set; }
    /// <summary>The branch clients are told to push. The git host itself accepts any.</summary>
    public string Branch { get; set; } = "main";
    /// <summary>How often projects whose repo could not be created are retried.</summary>
    public int ReconcileSeconds { get; set; } = 10;
    /// <summary>Where the git host can reach this platform's <c>/x/agentics/hooks/git</c>. Set by hosting
    /// only when the platform runs as a container on the same network; otherwise the poll is the only path.</summary>
    public string? HookUrl { get; set; }
    /// <summary>The HMAC secret the git host signs push webhooks with.</summary>
    public string? HookSecret { get; set; }
    /// <summary>Seconds DEMO shows <c>deploying</c> after a commit when no deployer reports (P§4.3).</summary>
    public int DeploySeconds { get; set; } = 20;
    /// <summary>project → the DEMO and PROD addresses (P§7.1 <c>WithPipeline</c>), from <c>AIPLATFORM_PIPELINE_JSON</c>.</summary>
    public Dictionary<string, PipelineUrls> Pipelines { get; set; } = new(StringComparer.Ordinal);

    public bool HookEnabled => Proxied && !string.IsNullOrWhiteSpace(HookSecret);

    public bool GitHubApp => GitHubAppId is not null && GitHubInstallationId is not null && GitHubPrivateKey is not null;

    /// <summary>Git is wired: every project gets a repo on the provider.</summary>
    public bool Enabled => Provider switch
    {
        GitHub => _ownerGiven && (Token is not null || GitHubApp),
        AzureDevOps => _ownerGiven && AdoOrganization is not null && Token is not null,
        _ => !string.IsNullOrWhiteSpace(Url),
    };

    /// <summary>Clients reach the repos through this platform's <c>/x/agentics/git</c> proxy (agent-git only).</summary>
    public bool Proxied => Enabled && Provider == AgentGit;

    /// <summary>How often the reconcile and pipeline loops run: the configured interval for the local
    /// server, at least a minute against a real provider's rate limit.</summary>
    public int PollSeconds => Provider == AgentGit ? ReconcileSeconds : Math.Max(ReconcileSeconds, 60);

    /// <summary>The remote a client clones and pushes: the platform's proxy, or the real host's address.</summary>
    public string RemoteFor(string? publicUrl, string project) => Provider switch
    {
        GitHub => $"{GitHubWeb}/{Owner}/{project}.git",
        AzureDevOps => $"{AdoUrl}/{Uri.EscapeDataString(AdoOrganization!)}/{Uri.EscapeDataString(Owner!)}/_git/{project}",
        _ => $"{publicUrl}/x/agentics/git/{project}.git",
    };

    internal void Normalise(IConfiguration configuration, string platformName)
    {
        if (configuration[UrlKey] is { Length: > 0 } url) Url = url;
        if (configuration[AdminTokenKey] is { Length: > 0 } admin) AdminToken = admin;
        if (configuration[OwnerKey] is { Length: > 0 } owner) Owner = owner;
        if (configuration[ReaderKey] is { Length: > 0 } reader) Reader = reader;
        if (configuration[HookUrlKey] is { Length: > 0 } hookUrl) HookUrl = hookUrl;
        if (configuration[HookSecretKey] is { Length: > 0 } hookSecret) HookSecret = hookSecret;
        if (configuration[ProviderKey] is { Length: > 0 } provider) Provider = provider;
        if (configuration[TokenKey] is { Length: > 0 } token) Token = token;
        if (configuration[GitHubApiKey] is { Length: > 0 } api) GitHubApi = api;
        if (configuration[GitHubWebKey] is { Length: > 0 } web) GitHubWeb = web;
        if (configuration[GitHubAppIdKey] is { Length: > 0 } appId) GitHubAppId = appId;
        if (configuration[GitHubInstallationIdKey] is { Length: > 0 } installation) GitHubInstallationId = installation;
        if (configuration[GitHubPrivateKeyKey] is { Length: > 0 } key) GitHubPrivateKey = key;
        if (configuration[GitHubUserAccountKey] is { Length: > 0 } user) GitHubUserAccount = bool.TryParse(user, out var u) && u;
        if (configuration[GitHubPrivateReposKey] is { Length: > 0 } priv) GitHubPrivateRepos = !bool.TryParse(priv, out var pr) || pr;
        if (configuration[AdoUrlKey] is { Length: > 0 } adoUrl) AdoUrl = adoUrl;
        if (configuration[AdoOrganizationKey] is { Length: > 0 } org) AdoOrganization = org;
        Provider = Provider?.Trim().ToLowerInvariant() switch
        {
            GitHub => GitHub,
            AzureDevOps or "ado" or "azuredevops" => AzureDevOps,
            _ => AgentGit,
        };
        Token = string.IsNullOrWhiteSpace(Token) ? null : Token.Trim();
        GitHubApi = GitHubApi.Trim().TrimEnd('/');
        GitHubWeb = GitHubWeb.Trim().TrimEnd('/');
        AdoUrl = AdoUrl.Trim().TrimEnd('/');
        GitHubAppId = string.IsNullOrWhiteSpace(GitHubAppId) ? null : GitHubAppId.Trim();
        GitHubInstallationId = string.IsNullOrWhiteSpace(GitHubInstallationId) ? null : GitHubInstallationId.Trim();
        // A PEM in an environment variable often arrives with literal \n.
        GitHubPrivateKey = string.IsNullOrWhiteSpace(GitHubPrivateKey) ? null : GitHubPrivateKey.Replace("\\n", "\n").Trim();
        AdoOrganization = string.IsNullOrWhiteSpace(AdoOrganization) ? null : AdoOrganization.Trim();
        _ownerGiven = !string.IsNullOrWhiteSpace(Owner);
        if (configuration[PipelineKey] is { Length: > 0 } pipelines)
            Pipelines = new Dictionary<string, PipelineUrls>(
                JsonSerializer.Deserialize<Dictionary<string, PipelineUrls>>(pipelines, EmulatorConfig.ReadOptions) ?? [], StringComparer.Ordinal);
        if (DeploySeconds < 0) DeploySeconds = 20;
        HookSecret = string.IsNullOrWhiteSpace(HookSecret) ? null : HookSecret.Trim();
        HookUrl = string.IsNullOrWhiteSpace(HookUrl) ? null : HookUrl.Trim();
        Url = string.IsNullOrWhiteSpace(Url) ? null : Url.Trim().TrimEnd('/');
        Reader = string.IsNullOrWhiteSpace(Reader) ? null : Reader.Trim();
        if (string.IsNullOrWhiteSpace(Owner)) Owner = Ids.Slug(platformName) ?? "ai-platform";
        if (string.IsNullOrWhiteSpace(Branch)) Branch = "main";
        if (ReconcileSeconds <= 0) ReconcileSeconds = 10;
    }
}

/// <summary>Where a project's DEMO and PROD answer. Either may be null.</summary>
public sealed class PipelineUrls
{
    public string? Demo { get; set; }
    public string? Prod { get; set; }
}

public sealed class PlatformInfo
{
    public string Name { get; set; } = "AI Platform";
    public string Operator { get; set; } = "IT";
    public string Instance { get; set; } = "twin";
    public string? Portal { get; set; }
}

public sealed class UserConfig
{
    public string Username { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Admin { get; set; }
    /// <summary>Directory profile (P§4.7): a department key, a job title and a site. All optional.</summary>
    public string? Department { get; set; }
    public string? JobTitle { get; set; }
    public string? Site { get; set; }

    public bool HasProfile => Department is not null || JobTitle is not null || Site is not null;

    /// <summary>App roles the built-in source puts in the person's access token (<c>roles</c>), only when a
    /// tool catalog is wired (T§10.1). Brokered: the identity provider decides.</summary>
    public List<string> Roles { get; set; } = [];

    /// <summary>Group ids the built-in source puts in the person's access token (<c>groups</c>), only when a
    /// tool catalog is wired.</summary>
    public List<string> Groups { get; set; } = [];
}

/// <summary><c>toolCatalog</c> in the config (toolgate contract T§10.1). The key is never in the document
/// the hosting package writes: it arrives as <c>AIPLATFORM_TOOLGATE_KEY</c>.</summary>
public sealed class ToolCatalogConfig
{
    public const string UrlKey = "AIPLATFORM_TOOLGATE_URL";
    public const string KeyKey = "AIPLATFORM_TOOLGATE_KEY";

    /// <summary>Where the platform reaches the implementation's internal API, e.g. <c>http://localhost:5992</c>.</summary>
    public string? Url { get; set; }
    /// <summary>The shared secret sent as <c>Toolgate-Platform-Key</c>. Never in a response or a log line.</summary>
    public string? Key { get; set; }
    /// <summary>Claims the identity provider emits that membership rules may use. Null: derived from the sign-in config.</summary>
    public List<string>? Claims { get; set; }
    /// <summary>Serve the protected-resource metadata for <c>/mcp</c> and challenge credential-less calls (feature <c>mcpOAuth</c>).</summary>
    public bool McpOAuth { get; set; }
}

/// <summary><c>agentSetup</c>: the Agent Setup Protocol (spec §8.22).</summary>
public sealed class AgentSetupConfig
{
    /// <summary>False: neither advertised nor served. Everything else is unchanged.</summary>
    public bool Enabled { get; set; } = true;
}

public sealed class ClientConfig
{
    /// <summary>Where the developer tools' client listens for the code grant. The hosting packages write the same list
    /// (<c>AIPlatformClient.Cli</c>).</summary>
    internal static readonly string[] DefaultLoopbackRedirectUris =
        ["http://127.0.0.1:51789/callback", "http://127.0.0.1:51790/callback", "http://127.0.0.1:51791/callback"];

    public string ClientId { get; set; } = "";
    public List<string> Grants { get; set; } = [];
    public List<string> RedirectUris { get; set; } = [];

    public bool Allows(string grant) => Grants.Contains(grant, StringComparer.Ordinal);
}

/// <summary>Caps on live platform keys (spec §8.8.1). A value of 0 turns a cap off; null takes the default, which
/// is applied only where an upstream keeps a key per platform credential and an unbounded mint could use up the
/// upstream account's quota for every other registration (§17). An explicit value is applied always.</summary>
public sealed class CredentialLimitsConfig
{
    public const int DefaultPerRegistration = 20;
    public const int DefaultPerDeveloper = 10;

    public int? PerRegistration { get; set; }
    public int? PerDeveloper { get; set; }
}

public sealed class TierConfig
{
    public long TokensPerMinute { get; set; }
    public long TokensPerMonth { get; set; }
    /// <summary>0: no policy limit on requests per minute; a registration may still ask for one.</summary>
    public long RequestsPerMinute { get; set; }
}

/// <summary>
/// One model source. <see cref="Kind"/> is <c>foundry</c> (alias <c>foundry-emulator</c>): a Foundry emulator
/// that gets a mirrored key per credential; <c>openai-compatible</c>: any service that speaks the OpenAI API
/// at <see cref="BaseUrl"/> with a bearer key; or <c>fake</c>: scripted answers made inside the platform, no
/// network and no key. Models name their upstream by <see cref="Id"/>.
/// </summary>
public sealed class UpstreamConfig
{
    public const string Foundry = "foundry";
    public const string OpenAICompatible = "openai-compatible";
    public const string Fake = "fake";

    public string Id { get; set; } = "foundry";
    public string Kind { get; set; } = "foundry-emulator";
    public string BaseUrl { get; set; } = "";
    public string Account { get; set; } = "";
    public string AccountKey { get; set; } = "";

    /// <summary><c>openai-compatible</c>: the name of the environment variable that holds the upstream's key.
    /// The key itself is never in this document, so it does not show where the document does.</summary>
    public string? ApiKeyVariable { get; set; }

    /// <summary><c>openai-compatible</c>: where the upstream serves the Anthropic Messages API
    /// (<c>{AnthropicBaseUrl}/v1/messages</c>), when it does. Null: models on this upstream cannot list
    /// <c>anthropic.messages</c>, because the platform does not translate (spec §10.3).</summary>
    public string? AnthropicBaseUrl { get; set; }

    /// <summary>Send the caller-context headers (spec §9.5) to this upstream. Default: yes for <c>foundry</c> and
    /// <c>fake</c>, no for <c>openai-compatible</c>, so a third-party provider does not learn developer names.</summary>
    public bool? CallerContext { get; set; }

    /// <summary><c>fake</c>: the answer text. <c>{upstream}</c>, <c>{model}</c> (the upstream model id),
    /// <c>{platformModel}</c>, <c>{protocol}</c> and <c>{prompt}</c> (the last user message) are replaced.</summary>
    public string? Reply { get; set; }

    /// <summary>How L3 requests for this upstream's models are served (design note: thin platform).
    /// <c>full</c> (default): the platform parses the request, rewrites it, reads the answer and meters it.
    /// <c>passthrough</c> (<c>openai-compatible</c> only): the platform checks the caller's key, registration and
    /// model, swaps the credential header and, when the route maps it, the model name, and streams everything
    /// else through as bytes. See <see cref="Native.Passthrough"/> for what that gives up.</summary>
    public string DataPlane { get; set; } = FullDataPlane;

    /// <summary>The upstream's own keys (<see cref="Native.INativeKeyProvider"/>). Null: <c>none</c>, one shared
    /// platform key (<see cref="ApiKey"/>).</summary>
    public NativeConfig? Native { get; set; }

    /// <summary>Prefixes of response headers by which this upstream identifies itself (request ids, key ids,
    /// provider addresses). They are removed before the caller sees the response (spec §9.8), beside the
    /// platform's built-in list and the native provider's own.</summary>
    public List<string> UpstreamOnlyHeaders { get; set; } = [];

    /// <summary>The operator's rules for compliance-affecting request members (<c>RequestFields</c>), by
    /// member path (<c>store</c>, <c>providerOptions.gateway</c>, <c>messages[*].content[*].cache_control.ttl</c>,
    /// <c>tools[*]{type=web_search_*}</c>; see <see cref="Native.FieldPath"/>). They replace the protocol's and the provider's rule
    /// of the same path, except a locked one (the platform's own: an attribution id, a region derived from a model's
    /// geography), which stops the platform at start. Example:
    /// <c>{ "speed": { "action": "allow", "values": ["standard", "fast"] }, "prompt_cache_retention": { "action": "pin", "value": "in_memory" } }</c>.</summary>
    public Dictionary<string, RequestFieldConfig>? RequestFields { get; set; }

    /// <summary><see cref="RequestFields"/> as rules, and the paths the operator forwards unchecked.</summary>
    [JsonIgnore] public IReadOnlyList<global::AIPlatform.Emulator.Native.FieldRule> OperatorFieldRules { get; private set; } = [];
    [JsonIgnore] public IReadOnlySet<string> OperatorForwardedFields { get; private set; } = new HashSet<string>();
    [JsonIgnore] public IReadOnlyDictionary<string, IReadOnlySet<string>> OperatorFieldProtocols { get; private set; } = new Dictionary<string, IReadOnlySet<string>>();

    public const string FullDataPlane = "full";
    public const string PassthroughDataPlane = "passthrough";

    [JsonIgnore] public bool IsPassthrough => DataPlane == PassthroughDataPlane;
    [JsonIgnore] public string? ApiKey { get; private set; }
    [JsonIgnore] public bool IsFoundry => Kind is Foundry or "foundry-emulator";
    [JsonIgnore] public bool IsFake => Kind == Fake;
    [JsonIgnore] public bool IsOpenAICompatible => Kind == OpenAICompatible;
    [JsonIgnore] public bool SendsCallerContext => CallerContext ?? !IsOpenAICompatible;

    internal void Normalise(IConfiguration configuration)
    {
        var kind = (Kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length == 0) kind = "foundry-emulator";
        if (kind == "openai") kind = OpenAICompatible;
        if (kind is not ("foundry-emulator" or Foundry or OpenAICompatible or Fake))
            throw new InvalidOperationException($"Upstream '{Id}' has kind '{Kind}'. Use foundry, openai-compatible or fake.");
        Kind = kind;
        if (IsOpenAICompatible)
        {
            if (string.IsNullOrWhiteSpace(BaseUrl)) throw new InvalidOperationException($"Upstream '{Id}' (openai-compatible) needs a baseUrl.");
            if (ApiKeyVariable is { Length: > 0 } name) ApiKey = configuration[name] is { Length: > 0 } v ? v : null;
        }
        DataPlane = string.IsNullOrWhiteSpace(DataPlane) ? FullDataPlane : DataPlane.Trim().ToLowerInvariant();
        if (DataPlane is not (FullDataPlane or PassthroughDataPlane))
            throw new InvalidOperationException($"Upstream '{Id}' has dataPlane '{DataPlane}'. Use full or passthrough.");
        if (IsPassthrough && !IsOpenAICompatible)
            throw new InvalidOperationException($"Upstream '{Id}' ({Kind}) cannot be passthrough: only an openai-compatible upstream is reached over HTTP with a key the platform can swap.");
        if (Native is not null)
        {
            if (!IsOpenAICompatible) throw new InvalidOperationException($"Upstream '{Id}' ({Kind}) cannot have native keys: only openai-compatible upstreams do.");
            Native.Normalise(Id, configuration);
        }
        NormaliseRequestFields();
    }

    private void NormaliseRequestFields()
    {
        var rules = new List<global::AIPlatform.Emulator.Native.FieldRule>();
        var forwarded = new HashSet<string>(StringComparer.Ordinal);
        var protocols = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var (rawPath, field) in RequestFields ?? [])
        {
            var path = rawPath.Trim();
            var where = $"Upstream '{Id}' requestFields '{path}'";
            global::AIPlatform.Emulator.Native.FieldPath parsed;
            try { parsed = global::AIPlatform.Emulator.Native.FieldPath.Parse(path); }
            catch (FormatException e)
            {
                throw new InvalidOperationException($"{where}: {e.Message} A path is a member (store), a member below one (prompt_cache_options.ttl), "
                    + "every element of an array (include[*], messages[*].content[*].cache_control.ttl), every member of an object (providerOptions.*) "
                    + "or a family of typed elements (tools[*]{type=web_search_*}).");
            }
            if (field is null) throw new InvalidOperationException($"{where}: needs an action.");
            var reason = string.IsNullOrWhiteSpace(field.Reason) ? "the operator's rule for this upstream" : field.Reason.Trim();
            var action = (field.Action ?? "").Trim().ToLowerInvariant();
            // Spec §9.10 rule 2: a location, retention, price or data-access member the caller sent is relayed under a
            // rule or refused, never removed and never relayed unchecked. The baseline's members are all of those
            // classes (its attribution members are locked anyway), so an operator may not strip or forward them.
            if (action is "strip" or "forward" && global::AIPlatform.Emulator.Native.RequestFields.BaselinePaths.Contains(path))
                throw new InvalidOperationException($"{where}: '{action}' would {(action == "strip" ? "silently remove" : "relay without a rule")} a member that changes where a request runs, what is kept or what it costs. Use refuse, allow or pin.");
            // Below the top two levels the platform refuses or allows; it never edits there (FieldRule).
            if (action is "strip" or "pin" && !parsed.IsSimple)
                throw new InvalidOperationException($"{where}: '{action}' is for a member at the top or one level below it; a deeper path is refused or allowed.");
            if (parsed.IsTypeList)
                throw new InvalidOperationException($"{where}: the list of types is the platform's own; allow or refuse one family instead (e.g. tools[*]{{type=web_search_*}}).");
            global::AIPlatform.Emulator.Native.FieldRule rule;
            switch (action)
            {
                case "refuse": rule = global::AIPlatform.Emulator.Native.FieldRule.Refuse(path, reason); break;
                case "strip": rule = global::AIPlatform.Emulator.Native.FieldRule.Strip(path, reason); break;
                // A family of typed elements is allowed as a whole: the list's conditions still apply to it.
                case "allow" when parsed.IsTypeFamily:
                    rule = new global::AIPlatform.Emulator.Native.FieldRule(path, global::AIPlatform.Emulator.Native.FieldAction.Allow, reason);
                    break;
                case "allow":
                    if (field.Values is not { Count: > 0 }) throw new InvalidOperationException($"{where}: allow needs values (use refuse to allow none).");
                    rule = global::AIPlatform.Emulator.Native.FieldRule.Allow(path, reason, [.. field.Values.Select(v => v?.DeepClone())]);
                    break;
                case "pin":
                    if (field.Value is null) throw new InvalidOperationException($"{where}: pin needs a value.");
                    if (path.Contains('.')) throw new InvalidOperationException($"{where}: only a top-level member can be pinned.");
                    rule = global::AIPlatform.Emulator.Native.FieldRule.Pin(path, field.Value.DeepClone(), reason);
                    break;
                case "forward": forwarded.Add(path); continue;
                default: throw new InvalidOperationException($"{where}: action '{field.Action}'. Use refuse, strip, allow, pin or forward.");
            }
            rules.Add(rule);
            if (field.Protocols is { Count: > 0 } only) protocols[path] = new HashSet<string>(only, StringComparer.Ordinal);
        }
        OperatorFieldRules = rules;
        OperatorForwardedFields = forwarded;
        OperatorFieldProtocols = protocols;
    }

    /// <summary>Where the upstream reaches this platform (port contract P§4.5): the base of the
    /// <c>pipelineUrl</c> in the key mirror. Hosting sets it for a Foundry container
    /// (<c>host.docker.internal</c>); null means <see cref="EmulatorConfig.PublicUrl"/>.</summary>
    public string? PlatformUrl { get; set; }
}

/// <summary>One entry of <see cref="UpstreamConfig.RequestFields"/>.</summary>
public sealed class RequestFieldConfig
{
    /// <summary><c>refuse</c> (the platform's 400 when present), <c>strip</c> (removed; refused on the passthrough
    /// plane), <c>allow</c> (only <see cref="Values"/>), <c>pin</c> (exactly <see cref="Value"/>, added when absent) or
    /// <c>forward</c> (no rule: the member goes as it came).</summary>
    public string? Action { get; set; }
    public List<JsonNode?>? Values { get; set; }
    public JsonNode? Value { get; set; }
    /// <summary>Only for these protocols (<c>openai.chat</c>, <c>openai.responses</c>, <c>anthropic.messages</c>); all when absent.</summary>
    public List<string>? Protocols { get; set; }
    /// <summary>Why, as the caller's 400 says it.</summary>
    public string? Reason { get; set; }
}

/// <summary><c>native</c> on an upstream: which <see cref="Native.INativeKeyProvider"/> keeps the upstream's own keys
/// in step with the platform's credentials, and how the two relate.</summary>
public sealed class NativeConfig
{
    public const string Mirrored = "mirrored";
    public const string Caller = "caller";

    /// <summary>The provider, e.g. <c>none</c>. Unknown kinds stop the platform at start.</summary>
    public string Kind { get; set; } = "none";

    /// <summary><c>mirrored</c> (default): each platform credential has a separate native key, which the platform
    /// puts in place of the caller's. <c>caller</c> (zero-rewrite): the platform key itself is registered as the
    /// native key, and the caller's credential header is forwarded untouched.</summary>
    public string Keys { get; set; } = Mirrored;

    /// <summary>Where the provider's key-management API is, when not derivable from the upstream's base URL.</summary>
    public string? AdminUrl { get; set; }

    /// <summary>The environment variable that holds the key for that API. Never the key itself.</summary>
    public string? AdminKeyVariable { get; set; }

    /// <summary>Provider-specific settings, as strings. Each provider documents its own.</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Further upstream keys the operator made by hand (e.g. a pool of console-made keys), each in its own
    /// environment variable. Never the keys themselves. A variable that is unset or empty is left out.</summary>
    public List<string>? PoolKeyVariables { get; set; }

    [JsonIgnore] public string? AdminKey { get; private set; }

    /// <summary>The values of <see cref="PoolKeyVariables"/> that are set, in order.</summary>
    [JsonIgnore] public IReadOnlyList<string> PoolKeys { get; private set; } = [];
    [JsonIgnore] public bool IsCaller => Keys == Caller;

    internal void Normalise(string upstream, IConfiguration configuration)
    {
        Kind = string.IsNullOrWhiteSpace(Kind) ? "none" : Kind.Trim().ToLowerInvariant();
        Keys = string.IsNullOrWhiteSpace(Keys) ? Mirrored : Keys.Trim().ToLowerInvariant();
        if (Keys is not (Mirrored or Caller))
            throw new InvalidOperationException($"Upstream '{upstream}' has native.keys '{Keys}'. Use mirrored or caller.");
        AdminUrl = string.IsNullOrWhiteSpace(AdminUrl) ? null : AdminUrl.Trim().TrimEnd('/');
        if (AdminKeyVariable is { Length: > 0 } name) AdminKey = configuration[name] is { Length: > 0 } v ? v : null;
        Settings = new Dictionary<string, string>(Settings ?? [], StringComparer.OrdinalIgnoreCase);
        PoolKeys = (PoolKeyVariables ?? []).Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => configuration[v.Trim()]).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();
    }
}

/// <summary><c>mcp</c> in the config (P§8.2).</summary>
public sealed class McpConfig
{
    /// <summary>Colours and words for the MCP app cards (<c>ui://home/*</c>). Null leaves them as the upstream serves them.</summary>
    public McpCardTheme? CardTheme { get; set; }
}

/// <summary>
/// The card theme (P§4.4): CSS custom properties for light (<see cref="CssVars"/>) and dark
/// (<see cref="Dark"/>), the mark's colours, and literal text replacements applied to the card HTML.
/// </summary>
public sealed class McpCardTheme
{
    public Dictionary<string, string> CssVars { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Dark { get; set; } = new(StringComparer.Ordinal);
    public McpCardMark? Mark { get; set; }
    public Dictionary<string, string> Words { get; set; } = new(StringComparer.Ordinal);
}

public sealed class McpCardMark
{
    public string? Bg { get; set; }
    public string? Fg { get; set; }
}

public sealed class ModelConfig
{
    public string Id { get; set; } = "";
    public string Family { get; set; } = "";
    public List<string> Kinds { get; set; } = ["chat"];
    public List<string> Protocols { get; set; } = ["openai.chat", "openai.responses"];
    public List<string> Geography { get; set; } = [];
    public string Attestation { get; set; } = "declared";
    public string? Upstream { get; set; }
    public string Deployment { get; set; } = "";
}

public sealed class ProjectPolicyConfig
{
    public List<string> DataBoundary { get; set; } = ["EU"];
    public string AttestationFloor { get; set; } = "declared";
    public RecordingPolicy Recording { get; set; } = new();
}

public sealed class RecordingPolicy
{
    public bool Allowed { get; set; }
    public List<string> Stages { get; set; } = [];
}

public sealed class SeedProjectConfig
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Tier { get; set; }
    public string? Owner { get; set; }
    public List<string> Members { get; set; } = [];
    public Dictionary<string, JsonNode?>? RoleMapping { get; set; }
    public List<SeedAppConfig>? Apps { get; set; }
    /// <summary>Opt in to a git repo for this seeded project (port contract P§8.2). Default: none.</summary>
    public bool Repo { get; set; }
    /// <summary><c>extensions["agentics.project"]</c> without members (P§4.6), applied when the project has none yet.</summary>
    public JsonObject? Attributes { get; set; }
    /// <summary>Data products granted to this project from the start (P§8.2).</summary>
    public List<string>? DataProducts { get; set; }
    /// <summary>Display-only load (O-10): never touches enforcement.</summary>
    public SeedDisplayConfig? Display { get; set; }
    /// <summary>Usage generated deterministically at read time, never written to the ledger (P§4.9).</summary>
    public List<SeedUsageConfig>? SeedUsage { get; set; }
}

public sealed class SeedAppConfig
{
    public string Id { get; set; } = "";
    public string? DisplayName { get; set; }
    public string Stage { get; set; } = "dev";
    public JsonObject? Request { get; set; }
}

/// <summary>Origin canonicalisation, contracts C§4.1: lower-case scheme and host, default port
/// dropped, no path or trailing slash.</summary>
public static class Origin
{
    public static string Canonical(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return url.Trim().TrimEnd('/');
        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6) host = "[" + host.Trim('[', ']') + "]";
        return uri.IsDefaultPort ? $"{scheme}://{host}" : $"{scheme}://{host}:{uri.Port}";
    }
}
