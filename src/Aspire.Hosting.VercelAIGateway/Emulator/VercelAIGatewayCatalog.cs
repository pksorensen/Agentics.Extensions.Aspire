using System.Globalization;
using System.Text.Json.Nodes;

namespace Aspire.Hosting.VercelAIGateway.Emulator;

/// <summary>
/// The models the emulator lists by default: a handful of real <c>creator/model</c> ids with the catalogue fields
/// measured from the public <c>GET /v1/models</c> on 2026-12-13 (534 models then). Enough for a platform to adopt a
/// catalogue against: language and embedding models, models with and without <c>regions</c>, a <c>zdr: some</c>
/// model, and two that a free-tier account may not use.
/// </summary>
public static class VercelAIGatewayCatalog
{
    private static readonly string[] ChatTags = ["file-input", "implicit-caching", "reasoning", "tool-use", "vision", "web-search", "structured-output"];

    /// <summary>The built-in catalogue.</summary>
    public static IReadOnlyList<VercelAIGatewayModelSeed> Defaults { get; } =
    [
        new("openai/gpt-5-mini", ContextWindow: 400000, MaxTokens: 128000, InputPrice: "0.00000025", OutputPrice: "0.000002", Tags: ChatTags),
        new("openai/gpt-5-nano", ContextWindow: 400000, MaxTokens: 128000, InputPrice: "0.00000005", OutputPrice: "0.0000004", Tags: ChatTags),
        new("mistral/mistral-small", ContextWindow: 262144, MaxTokens: 4000, InputPrice: "0.00000015", OutputPrice: "0.0000006",
            Tags: ["tool-use", "vision", "structured-output", "open-weights"]),
        new("google/gemini-2.5-flash", Regions: ["eu", "us"], ContextWindow: 1000000, MaxTokens: 65535, InputPrice: "0.0000003", OutputPrice: "0.0000025", Tags: ChatTags),
        // Measured: 403 "Free tier users do not have access to this model" on chat and messages.
        new("anthropic/claude-haiku-5.5", Regions: ["au", "eu", "jp", "us"], ContextWindow: 1000000, MaxTokens: 128000, InputPrice: "0.0000001", OutputPrice: "0.0000005",
            Tags: ["explicit-caching", "file-input", "reasoning", "tool-use", "vision", "web-search", "structured-output"], PaidOnly: true),
        new("mistral/mistral-embed", "embedding", ContextWindow: 0, MaxTokens: 0, InputPrice: "0.0000001", OutputPrice: null),
        // Measured: 403 on the free tier as well.
        new("openai/text-embedding-3-small", "embedding", Regions: ["eu", "us"], Zdr: "some", ContextWindow: 0, MaxTokens: 0, InputPrice: "0.00000002", OutputPrice: null, PaidOnly: true),
    ];

    /// <summary>The catalogue a behaviour describes: the defaults with <see cref="VercelAIGatewayBehaviour.Models"/> added or
    /// replaced by id, or only those when <see cref="VercelAIGatewayBehaviour.ReplaceCatalogue"/>.</summary>
    public static List<VercelAIGatewayModelSeed> Build(VercelAIGatewayBehaviour behaviour)
    {
        var models = behaviour.ReplaceCatalogue ? [] : Defaults.ToList();
        foreach (var model in behaviour.Models ?? [])
        {
            var at = models.FindIndex(m => m.Id == model.Id);
            if (at >= 0) models[at] = model;
            else models.Add(model);
        }
        if (behaviour.PaidOnlyModels is { } paid)
            models = models.Select(m => m with { PaidOnly = paid.Contains(m.Id, StringComparer.Ordinal) }).ToList();
        return models;
    }

    /// <summary>Who the gateway says served the model: the creator, except OpenAI's models (measured: <c>azure</c>).</summary>
    public static string ProviderOf(VercelAIGatewayModelSeed model)
    {
        if (model.Provider is { Length: > 0 } p) return p;
        var creator = model.Id[..model.Id.IndexOf('/')];
        return creator == "openai" ? "azure" : creator;
    }

    /// <summary>One entry of <c>GET /v1/models</c>, in the measured member order. <c>regions</c> and <c>tags</c> are left
    /// out when absent, as the real catalogue does.</summary>
    internal static JsonObject Entry(VercelAIGatewayModelSeed m)
    {
        var slash = m.Id.IndexOf('/');
        var o = new JsonObject
        {
            ["id"] = m.Id, ["object"] = "model", ["created"] = 1755815280, ["released"] = 1754524800, ["owned_by"] = m.Id[..slash],
            ["name"] = m.Id[(slash + 1)..], ["description"] = "A model in the Vercel AI Gateway emulator's catalogue.",
            ["context_window"] = m.ContextWindow, ["max_tokens"] = m.MaxTokens, ["type"] = m.Type, ["zdr"] = m.Zdr, ["no_training"] = m.NoTraining,
        };
        if (m.Tags is { Count: > 0 } tags) o["tags"] = new JsonArray(tags.Select(t => (JsonNode)t).ToArray());
        if (m.Regions is { Count: > 0 } regions) o["regions"] = new JsonArray(regions.Select(r => (JsonNode)r).ToArray());
        o["supported_specifications"] = new JsonArray("v2", "v3", "v4");
        o["modalities"] = new JsonObject { ["input"] = new JsonArray("text"), ["output"] = new JsonArray("text") };
        var pricing = new JsonObject { ["input"] = m.InputPrice };
        if (m.OutputPrice is not null) pricing["output"] = m.OutputPrice;
        o["pricing"] = pricing;
        return o;
    }

    internal static decimal Price(string? value) =>
        value is not null && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    /// <summary>The USD cost of a call before any attribution surcharge.</summary>
    internal static decimal Cost(VercelAIGatewayModelSeed model, long input, long output) =>
        input * Price(model.InputPrice) + output * Price(model.OutputPrice);
}
