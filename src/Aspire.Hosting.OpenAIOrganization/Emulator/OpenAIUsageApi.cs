using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

/// <summary>
/// <c>GET /v1/organization/usage/{completions|embeddings}</c> and <c>/v1/organization/costs</c>. Measured on
/// 2026-12-13: <c>group_by</c> is a repeated parameter and a comma-joined value is a 400; usage and costs trail the
/// requests by 15 minutes or more and fill in piecemeal. The emulator shows a request after
/// <see cref="OpenAIBehaviour.UsageLagSeconds"/> (default 0), all at once.
/// </summary>
internal static class OpenAIUsageApi
{
    private static readonly string[] CostGroups = ["project_id", "line_item", "user_id", "api_key_id", "api_source", "completion_window"];

    public static IResult Usage(HttpContext http, string api)
    {
        var q = http.Request.Query;
        var state = http.RequestServices.GetState();
        if (!long.TryParse(q["start_time"], out var start)) return Missing(http);
        if (CommaJoined(http, out var refusal, ["project_id", "user_id", "api_key_id", "model", "batch", "service_tier"])) return refusal!;
        var (width, defaultLimit, maxLimit) = q["bucket_width"].ToString() switch { "1m" => (60L, 60, 1440), "1h" => (3600L, 24, 168), "" or "1d" => (86400L, 7, 31), _ => (0L, 0, 0) };
        if (width == 0) return OpenAIErrors.Error(http, 400, "invalid_value", "Invalid value for bucket_width. Supported values are: '1m', '1h' and '1d'.", "bucket_width");
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, maxLimit) : defaultLimit;
        var (projects, keys, models) = (Many(http, "project_ids"), Many(http, "api_key_ids"), Many(http, "models"));
        var groupBy = Many(http, "group_by");

        lock (state.Gate)
        {
            var now = state.Now;
            var end = long.TryParse(q["end_time"], out var e) ? e : now + 1;
            var visible = state.Usage.Where(u => u.Api == api && u.At <= now - state.Behaviour.UsageLagSeconds
                && (projects.Length == 0 || projects.Contains(u.ProjectId)) && (keys.Length == 0 || keys.Contains(u.KeyId)) && (models.Length == 0 || models.Contains(u.Model))).ToList();
            var buckets = Buckets(start, end, width);
            var first = q["page"].ToString() is { Length: > 5 } page && int.TryParse(page[5..], out var index) ? index : 0;
            var data = new JsonArray();
            foreach (var (from, to) in buckets.Skip(first).Take(limit))
            {
                var results = new JsonArray();
                foreach (var g in visible.Where(u => u.At >= from && u.At < to)
                    .GroupBy(u => (Project: groupBy.Contains("project_id") ? u.ProjectId : null, Key: groupBy.Contains("api_key_id") ? u.KeyId : null, Model: groupBy.Contains("model") ? u.Model : null)))
                {
                    var result = new JsonObject
                    {
                        ["object"] = $"organization.usage.{api}.result",
                        ["input_tokens"] = g.Sum(u => u.Input), ["num_model_requests"] = g.Count(),
                        ["project_id"] = g.Key.Project, ["user_id"] = null, ["api_key_id"] = g.Key.Key, ["model"] = g.Key.Model,
                    };
                    if (api == "completions")
                    {
                        result["output_tokens"] = g.Sum(u => u.Output);
                        result["input_cached_tokens"] = g.Sum(u => u.Cached);
                        result["input_audio_tokens"] = 0;
                        result["output_audio_tokens"] = 0;
                        result["batch"] = null;
                        result["service_tier"] = null;
                    }
                    results.Add(result);
                }
                data.Add(new JsonObject { ["object"] = "bucket", ["start_time"] = from, ["end_time"] = to, ["results"] = results });
            }
            var more = first + limit < buckets.Count;
            return Results.Json(new JsonObject { ["object"] = "page", ["data"] = data, ["has_more"] = more, ["next_page"] = more ? $"page_{first + limit}" : null });
        }
    }

    /// <summary>Daily buckets only; <c>amount.value</c> is USD as a number. <c>line_item</c> is "{model}, input" or
    /// "{model}, output", as the real line items name a model and a direction.</summary>
    public static IResult Costs(HttpContext http)
    {
        var q = http.Request.Query;
        var state = http.RequestServices.GetState();
        if (!long.TryParse(q["start_time"], out var start)) return Missing(http);
        if (CommaJoined(http, out var refusal, CostGroups)) return refusal!;
        if (q["bucket_width"].ToString() is { Length: > 0 } w && w != "1d")
            return OpenAIErrors.Error(http, 400, "invalid_value", "Invalid value for bucket_width. Supported values are: '1d'.", "bucket_width");
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, 180) : 7;
        var groupBy = Many(http, "group_by");
        var (projects, keys) = (Many(http, "project_ids"), Many(http, "api_key_ids"));

        lock (state.Gate)
        {
            var now = state.Now;
            var end = long.TryParse(q["end_time"], out var e) ? e : now + 1;
            var visible = state.Usage.Where(u => u.At <= now - state.Behaviour.UsageLagSeconds
                && (projects.Length == 0 || projects.Contains(u.ProjectId)) && (keys.Length == 0 || keys.Contains(u.KeyId))).ToList();
            var lineItems = groupBy.Contains("line_item");
            var rows = visible.SelectMany(u => lineItems
                ? new[] { (u, Line: $"{u.Model}, input", Micro: u.MicroUsdInput), (u, Line: $"{u.Model}, output", Micro: u.MicroUsdOutput) }.Where(x => x.Micro > 0)
                : [(u, Line: (string)null!, Micro: u.MicroUsdInput + u.MicroUsdOutput)]).ToList();
            var buckets = Buckets(start, end, 86400);
            var first = q["page"].ToString() is { Length: > 5 } page && int.TryParse(page[5..], out var index) ? index : 0;
            var data = new JsonArray();
            foreach (var (from, to) in buckets.Skip(first).Take(limit))
            {
                var results = new JsonArray();
                foreach (var g in rows.Where(r => r.u.At >= from && r.u.At < to)
                    .GroupBy(r => (Project: groupBy.Contains("project_id") ? r.u.ProjectId : null, Key: groupBy.Contains("api_key_id") ? r.u.KeyId : null, Line: lineItems ? r.Line : null)))
                    results.Add(new JsonObject
                    {
                        ["object"] = "organization.costs.result",
                        ["amount"] = new JsonObject { ["value"] = (double)(g.Sum(r => r.Micro) / 1_000_000m), ["currency"] = "usd" },
                        ["line_item"] = g.Key.Line, ["project_id"] = g.Key.Project, ["api_key_id"] = g.Key.Key,
                    });
                data.Add(new JsonObject { ["object"] = "bucket", ["start_time"] = from, ["end_time"] = to, ["results"] = results });
            }
            var more = first + limit < buckets.Count;
            return Results.Json(new JsonObject { ["object"] = "page", ["data"] = data, ["has_more"] = more, ["next_page"] = more ? $"page_{first + limit}" : null });
        }
    }

    /// <summary>Buckets on UTC boundaries of the width; the first begins at <paramref name="start"/>.</summary>
    private static List<(long From, long To)> Buckets(long start, long end, long width)
    {
        var buckets = new List<(long, long)>();
        for (var from = start; from < end && buckets.Count < 10_000;)
        {
            var to = Math.Min(end, (from / width + 1) * width);
            buckets.Add((from, to));
            from = to;
        }
        return buckets;
    }

    /// <summary>Measured: one comma-joined <c>group_by</c> is refused, naming the supported values.</summary>
    private static bool CommaJoined(HttpContext http, out IResult? refusal, string[] supported)
    {
        refusal = null;
        var joined = http.Request.Query["group_by"].FirstOrDefault(v => v?.Contains(',') == true);
        if (joined is null) return false;
        var list = string.Join(", ", supported[..^1].Select(s => $"'{s}'")) + $", and '{supported[^1]}'";
        refusal = OpenAIErrors.Error(http, 400, "invalid_value", $"Invalid value: '{joined}'. Supported values are: {list}.", "group_by");
        return true;
    }

    private static string[] Many(HttpContext http, string name) =>
        http.Request.Query[name].Concat(http.Request.Query[name + "[]"]).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToArray();

    private static IResult Missing(HttpContext http) =>
        OpenAIErrors.Error(http, 400, "missing_required_parameter", "Missing required parameter: 'start_time'.", "start_time");
}
