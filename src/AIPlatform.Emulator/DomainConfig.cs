using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>A department (P§8.2 <c>departments[]</c>).</summary>
public sealed class DepartmentConfig
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary><c>catalogue</c> (P§8.2): what the portal lists besides projects.</summary>
public sealed class CatalogueConfig
{
    public List<BlueprintConfig> Blueprints { get; set; } = [];
    public List<InitiativeConfig> Initiatives { get; set; } = [];
    public List<DataProductConfig> DataProducts { get; set; } = [];
    public List<RuleConfig> Rules { get; set; } = [];

    /// <summary>A project's <c>status</c> attribute → initiative stage (<c>pilot</c> or <c>production</c>).
    /// The kit knows no status words of its own; the AppHost names them.</summary>
    public Dictionary<string, string> StageByStatus { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public BlueprintConfig? FindBlueprint(string? id) => id is null ? null : Blueprints.FirstOrDefault(b => b.Id == id);
    public DataProductConfig? FindDataProduct(string? id) => id is null ? null : DataProducts.FirstOrDefault(d => d.Id == id);
}

public sealed class BlueprintConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public JsonNode? YouGet { get; set; }
    public string? SuggestedPrompt { get; set; }
}

public sealed class InitiativeConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Department { get; set; }
    public List<string>? Departments { get; set; }
    public bool CompanyWide { get; set; }
    public string? Origin { get; set; }
    public string? BlueprintId { get; set; }
    public string? ProjectId { get; set; }
    public List<string>? Projects { get; set; }
    public bool Builtin { get; set; }
    public string? Href { get; set; }
}

public sealed class DataProductConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Kind { get; set; }
    public string? Owner { get; set; }
    public string? Department { get; set; }
    public string? Description { get; set; }
    public string? Sensitivity { get; set; }
    /// <summary><c>granted</c> (open to every project) or <c>requestable</c>.</summary>
    public string Access { get; set; } = "requestable";
    public List<string> Tags { get; set; } = [];
    /// <summary>People who may decide access requests for this product, besides admins.</summary>
    public List<string> OwnerUsernames { get; set; } = [];
    /// <summary>Path of the snapshot relative to the data directory, e.g. <c>snapshots/x.json</c>.</summary>
    public string? Snapshot { get; set; }
    /// <summary>The global <c>snapshot.js</c> assigns: <c>window.&lt;jsGlobal&gt; = …;</c>.</summary>
    public string? JsGlobal { get; set; }

    public bool OpenToAll => string.Equals(Access, "granted", StringComparison.OrdinalIgnoreCase);
}

public sealed class RuleConfig
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class SeedActivityConfig
{
    public string Text { get; set; } = "";
    public string? Link { get; set; }
    public string? Project { get; set; }
    public double HoursAgo { get; set; }
    public string? Actor { get; set; }
}

public sealed class SeedDisplayConfig
{
    public long? LiveTokensPerMinute { get; set; }
    public double? LastActiveHoursAgo { get; set; }
}

/// <summary>One generated usage series (P§8.2 <c>seedUsage[]</c>): one row per day, ending yesterday.</summary>
public sealed class SeedUsageConfig
{
    public string App { get; set; } = "";
    public string Stage { get; set; } = "dev";
    public string? Developer { get; set; }
    public string PlatformModel { get; set; } = "";
    public int Days { get; set; } = 30;
    public long DailyInputTokens { get; set; }
    public long DailyOutputTokens { get; set; }
    public long DailyRequests { get; set; }
    public double CachedRatio { get; set; }
    public int RandomSeed { get; set; }
}
