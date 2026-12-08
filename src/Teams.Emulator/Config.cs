using System.Text.Json.Nodes;

namespace Teams.Emulator;

/// <summary>
/// What the emulator runs with. Written by <c>Aspire.Hosting.TeamsBot</c> as
/// <c>TEAMS_EMULATOR_JSON</c> (plus a few plain variables for values only known at start), or
/// read from a file named by <c>TEAMS_EMULATOR_CONFIG</c> when the emulator runs on its own.
/// </summary>
public sealed class EmulatorConfig
{
    public string Name { get; init; } = "teams";
    public string TenantId { get; init; } = "00000000-0000-4000-8000-0000000000aa";
    public string? PublicUrl { get; init; }
    public string? DataDir { get; init; }
    public SignInConfig? SignIn { get; init; }
    public List<BotApp> Bots { get; } = [];

    public static EmulatorConfig Load(IConfiguration configuration)
    {
        var json = configuration["TEAMS_EMULATOR_JSON"];
        if (string.IsNullOrWhiteSpace(json) && configuration["TEAMS_EMULATOR_CONFIG"] is { Length: > 0 } file)
            json = File.ReadAllText(file);
        var seed = string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json)!.AsObject();

        SignInConfig? signIn = null;
        if (configuration["TEAMS_EMULATOR_TENANT_AUTHORITY"] is { Length: > 0 } authority &&
            configuration["TEAMS_EMULATOR_CLIENT_ID"] is { Length: > 0 } clientId)
            signIn = new SignInConfig(authority.TrimEnd('/'), clientId, configuration["TEAMS_EMULATOR_CLIENT_SECRET"] ?? "");

        var config = new EmulatorConfig
        {
            Name = (string?)seed["name"] ?? "teams",
            TenantId = configuration["TEAMS_EMULATOR_TENANT_ID"] is { Length: > 0 } tid ? tid : (string?)seed["tenantId"] ?? "00000000-0000-4000-8000-0000000000aa",
            PublicUrl = configuration["TEAMS_EMULATOR_PUBLIC_URL"] is { Length: > 0 } pu ? pu.TrimEnd('/') : null,
            DataDir = configuration["TEAMS_EMULATOR_DATA_DIR"] is { Length: > 0 } dd ? dd : null,
            SignIn = signIn,
        };

        var index = 0;
        foreach (var node in seed["bots"]?.AsArray() ?? [])
        {
            var bot = node!.AsObject();
            var endpoint = configuration[$"TEAMS_EMULATOR_BOT_{index}_ENDPOINT"] ?? (string?)bot["endpoint"];
            config.Bots.Add(BotApp.FromManifest(
                bot["manifest"]!.AsObject(),
                (string?)bot["botAppId"],
                endpoint,
                Bytes((string?)bot["colorIcon"]),
                Bytes((string?)bot["outlineIcon"])));
            index++;
        }
        return config;
    }

    private static byte[]? Bytes(string? base64) => string.IsNullOrEmpty(base64) ? null : Convert.FromBase64String(base64);
}

/// <summary>Sign-in through a tenant emulator: OpenID Connect code flow, confidential client.</summary>
public sealed record SignInConfig(string Authority, string ClientId, string ClientSecret);

/// <summary>An installed bot, read from its Teams app manifest the way Teams reads it.</summary>
public sealed class BotApp
{
    public required string BotAppId { get; init; }
    public required string TeamsAppId { get; init; }
    public required string ShortName { get; init; }
    public string FullName { get; init; } = "";
    public string Description { get; init; } = "";
    public string AccentColor { get; init; } = "#5b5fc7";
    public string? MessagingEndpoint { get; set; }
    public byte[]? ColorIcon { get; init; }
    public byte[]? OutlineIcon { get; init; }
    public List<BotCommand> Commands { get; init; } = [];
    public bool Conversational { get; init; }
    public JsonObject Manifest { get; init; } = [];

    public static BotApp FromManifest(JsonObject manifest, string? botAppId, string? endpoint, byte[]? color, byte[]? outline)
    {
        var bot = manifest["bots"]?.AsArray().FirstOrDefault()?.AsObject();
        var id = botAppId ?? (string?)bot?["botId"] ?? throw new InvalidDataException("The manifest declares no bot.");
        var commands = new List<BotCommand>();
        foreach (var list in bot?["commandLists"]?.AsArray() ?? [])
            foreach (var c in list?["commands"]?.AsArray() ?? [])
                if ((string?)c?["title"] is { } title && commands.All(x => x.Title != title))
                    commands.Add(new BotCommand(title, (string?)c?["description"] ?? ""));
        return new BotApp
        {
            BotAppId = id,
            TeamsAppId = (string?)manifest["id"] ?? id,
            ShortName = (string?)manifest["name"]?["short"] ?? "Bot",
            FullName = (string?)manifest["name"]?["full"] ?? "",
            Description = (string?)manifest["description"]?["short"] ?? "",
            AccentColor = (string?)manifest["accentColor"] ?? "#5b5fc7",
            MessagingEndpoint = endpoint,
            ColorIcon = color,
            OutlineIcon = outline,
            Commands = commands,
            // A bot that is not conversational gets no compose box in Teams.
            Conversational = !(bot?["isNotificationOnly"]?.GetValue<bool>() ?? false),
            Manifest = manifest,
        };
    }
}

public sealed record BotCommand(string Title, string Description);
