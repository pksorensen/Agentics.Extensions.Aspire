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
    public List<ModelConfig> Models { get; set; } = [];
    public Dictionary<string, string> TierDefaults { get; set; } = [];
    public ProjectPolicyConfig ProjectPolicy { get; set; } = new();
    public List<SeedProjectConfig> SeedProjects { get; set; } = [];
    public int MirrorIntervalSeconds { get; set; } = 10;

    /// <summary>Geographies the platform may expose at all (discovery <c>dataBoundary.max</c>).</summary>
    public List<string>? DataBoundaryMax { get; set; }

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

        if (Users.Count == 0)
        {
            Users.Add(new UserConfig { Username = "mikkel.lund@tangkraft.test", Name = "Mikkel Lund" });
            Users.Add(new UserConfig { Username = "anders.berg@tangkraft.test", Name = "Anders Berg", Admin = true });
        }
        if (Clients.Count == 0)
            Clients.Add(new ClientConfig { ClientId = "aip-cli", Grants = ["device_code", "refresh_token"] });
        if (Tiers.Count == 0)
            Tiers["experiment"] = new TierConfig { TokensPerMinute = 200_000, TokensPerMonth = 5_000_000 };
        if (!Tiers.ContainsKey(DefaultTier)) DefaultTier = Tiers.Keys.First();
        if (Platform.Portal is { Length: > 0 } portal && !AllowedOrigins.Contains(Origin.Canonical(portal), StringComparer.OrdinalIgnoreCase))
            AllowedOrigins.Add(Origin.Canonical(portal));
        AllowedOrigins = AllowedOrigins.Select(Origin.Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (MirrorIntervalSeconds <= 0) MirrorIntervalSeconds = 10;
        DataBoundaryMax ??= ["EU", "global"];
    }

    public string Issuer => PublicUrl + "/idp";
    public string Audience => PublicUrl!;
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
}

public sealed class ClientConfig
{
    public string ClientId { get; set; } = "";
    public List<string> Grants { get; set; } = [];
    public List<string> RedirectUris { get; set; } = [];

    public bool Allows(string grant) => Grants.Contains(grant, StringComparer.Ordinal);
}

public sealed class TierConfig
{
    public long TokensPerMinute { get; set; }
    public long TokensPerMonth { get; set; }
}

public sealed class UpstreamConfig
{
    public string Id { get; set; } = "foundry";
    public string Kind { get; set; } = "foundry-emulator";
    public string BaseUrl { get; set; } = "";
    public string Account { get; set; } = "";
    public string AccountKey { get; set; } = "";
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
