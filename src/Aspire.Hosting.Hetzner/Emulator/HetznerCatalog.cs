using System.Globalization;

namespace Aspire.Hosting.Hetzner.Emulator;

/// <summary>A model Hetzner serves, with the facts both of its APIs report about it.</summary>
/// <remarks><c>Id</c> is the management API's numeric id. <c>Name</c> is the canonical id: what every response
/// names, whatever alias was asked for. <c>Aliases</c> are the other ids <c>/v1/models</c> lists (Hetzner's
/// lower-case ones). Prices are EUR per million tokens without VAT; <c>CachedPrice</c> and <c>OutputPrice</c>
/// are null for an embedding model.</remarks>
internal sealed record HetznerModel(
    int Id,
    string Name,
    string Description,
    string Quantization,
    string ParameterSize,
    int ContextSize,
    string[] Tasks,
    string Root,
    long Created,
    decimal InputPrice,
    decimal? CachedPrice,
    decimal? OutputPrice,
    string[] Aliases)
{
    public bool IsEmbedding => Tasks.Contains("embedding");

    /// <summary>Kolibri answers the Messages API with a thinking block before its text, always.</summary>
    public bool AlwaysThinks => Name == HetznerCatalog.Kolibri;

    public IEnumerable<string> Ids => Aliases.Prepend(Name);
}

/// <summary>
/// Hetzner's catalogue as measured on 2026-12-13: <c>GET inference.hetzner.com/v1/models</c> and
/// <c>GET api.hetzner.com/v1/inference_models</c>. Prices are the list prices, EUR per million tokens net.
/// </summary>
internal static class HetznerCatalog
{
    public const string GlmFlash = "zai-org/GLM-5.3-Flash";
    public const string Glm = "zai-org/GLM-5.3";
    public const string Kolibri = "Aleph-Alpha/Kolibri-1";
    public const string BgeM3 = "BAAI/bge-m3";

    /// <summary>The largest <c>max_tokens</c> Hetzner honours. A larger value is not an error: it is clamped.</summary>
    public const int MaxOutputTokens = 65_536;

    /// <summary>The largest request body Hetzner accepts: 32 MiB.</summary>
    public const long MaxRequestBytes = 32L * 1024 * 1024;

    /// <summary>bge-m3's embedding width.</summary>
    public const int EmbeddingDimensions = 1024;

    public static readonly IReadOnlyList<HetznerModel> Models =
    [
        new(2, GlmFlash, "GLM 5.3 Flash", "NVFP4", "320B", 1_048_576, ["chat", "code", "vision"], "s3://models/glm-53-flash-nvfp4",
            1793376156, 0.10m, 0.025m, 0.40m, ["z-ai/glm-5.3-flash"]),
        new(3, Glm, "GLM 5.3", "NVFP4", "753B", 1_048_576, ["chat", "code"], "s3://models/glm-53-nvfp4",
            1793376157, 0.63m, 0.158m, 2.52m, ["z-ai/glm-5.3"]),
        new(4, Kolibri, "Kolibri 1", "NVFP4", "78B", 262_144, ["chat"], "s3://models/kolibri-1-nvfp4",
            1793376154, 0.07m, 0.018m, 0.28m, []),
        new(5, BgeM3, "BGE M3", "BF16", "0.57B", 8_192, ["embedding"], "s3://models/baai-bge-m3-safetensors-fp16",
            1793626955, 0.01m, null, null, ["baai/bge-m3"]),
    ];

    private static readonly Dictionary<string, HetznerModel> ById =
        Models.SelectMany(m => m.Ids.Select(id => (id, m))).ToDictionary(x => x.id, x => x.m, StringComparer.Ordinal);

    /// <summary>The model a request's <c>model</c> names: the canonical id or one of its aliases, case as listed.</summary>
    public static HetznerModel? Find(string? id) => id is not null && ById.TryGetValue(id, out var m) ? m : null;

    public static HetznerModel? FindById(int id) => Models.FirstOrDefault(m => m.Id == id);

    /// <summary>Hetzner's money format: four decimals, invariant.</summary>
    public static string Money(decimal value) => value.ToString("0.0000", CultureInfo.InvariantCulture);

    /// <summary>Rounds a cost up to the next ten-thousandth of a euro, as Hetzner reports usage: three bge-m3
    /// tokens (0.00000003 EUR) show as <c>0.0001</c>, and nothing shows as <c>0.0000</c>.</summary>
    public static decimal Ceil4(decimal value) => Math.Ceiling(value * 10_000m) / 10_000m;

    /// <summary>The cost of <paramref name="tokens"/> at <paramref name="pricePerMillion"/>, unrounded.</summary>
    public static decimal Cost(long tokens, decimal pricePerMillion) => tokens * pricePerMillion / 1_000_000m;
}
