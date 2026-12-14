namespace Aspire.Hosting.Scaleway.Emulator;

/// <summary>
/// The models the emulator serves by default: a subset of Scaleway's "Generative APIs supported models" page (models
/// available in Serverless, as of 2026-12-14). Which of them answer on <c>/v1/responses</c>, and which use the legacy
/// error shape, follows the documentation's examples (Llama 3.3 and Gemma 3 named as legacy); it was not measured,
/// because the live key had no Generative APIs permission.
/// </summary>
internal static class ScalewayCatalog
{
    public static readonly IReadOnlyList<ScalewayModelSeed> BuiltIn =
    [
        new("mistral-small-3.2-24b-instruct-2506"),
        new("gpt-oss-120b"),
        new("qwen3-235b-a22b-instruct-2507"),
        new("qwen3-coder-30b-a3b-instruct"),
        new("devstral-2-123b-instruct-2512"),
        new("mistral-medium-3.5-128b"),
        new("llama-3.3-70b-instruct", Responses: false, LegacyErrors: true),
        new("gemma-3-27b-it", Responses: false, LegacyErrors: true),
        new("pixtral-12b-2409", Responses: false),
        new("bge-multilingual-gemma2", "embedding", Dimensions: 3584, Responses: false),
        new("qwen3-embedding-8b", "embedding", Dimensions: 4096, Responses: false),
    ];

    public static List<ScalewayModelSeed> Build(ScalewayBehaviour behaviour)
    {
        var added = behaviour.Models ?? [];
        if (behaviour.ReplaceModels) return [.. added];
        var list = BuiltIn.Where(m => added.All(a => a.Id != m.Id)).ToList();
        list.AddRange(added);
        return list;
    }
}
