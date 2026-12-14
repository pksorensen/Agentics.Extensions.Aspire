using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static Aspire.Hosting.AnthropicOrganization.Emulator.AnthropicEmulatorExtensions;

namespace Aspire.Hosting.AnthropicOrganization.Emulator;

/// <summary>
/// The Admin API (<c>/v1/organizations/…</c>, admin key only): API keys (list, get, update status and name — no
/// create, as on the real API), the organisation's rate limits, workspaces, the Usage and Cost Analytics API (beta
/// <c>analytics-usage-cost-2026-08-24</c>, cost in cents) and the legacy usage and cost reports.
/// </summary>
internal static class AnthropicAdmin
{
    public const string AnalyticsBeta = "analytics-usage-cost-2026-08-24";

    /// <summary>The dimensions an analytics row's <c>group</c> carries (measured shape); null unless grouped.</summary>
    private static readonly string[] Dimensions =
    [
        "product", "model", "context_window", "inference_geo", "speed", "slack_channel_id", "slack_conversation_type", "teams_channel_id",
        "claude_tag_category", "claude_tag_user_id", "claude_project_id", "rbac_group_id", "workspace_id", "service_tier", "tags",
        "user_profile_id", "agent_id", "environment_id", "deployment_id", "session_id", "actor", "actor_type", "api_key_id",
    ];

    /// <summary>Dimensions the emulator fills; the others are accepted and stay null.</summary>
    private static readonly HashSet<string> Filled = ["model", "workspace_id", "user_profile_id", "api_key_id", "service_tier", "inference_geo"];

    public static void Map(IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/v1/organizations");
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var state = http.RequestServices.GetService(typeof(AnthropicState)) as AnthropicState ?? throw new InvalidOperationException();
            var (secret, conflict) = Presented(http);
            if (conflict) return Error(http, 401, "authentication_error", TwoCredentials);
            if (secret is null) return Error(http, 401, "authentication_error", "x-api-key header is required");
            // Measured: an inference key (even a service account's) is a 401 here.
            if (!state.IsAdminKey(secret)) return Error(http, 401, "authentication_error", "invalid x-api-key");
            if (http.Request.Headers[AnthropicApi.Version].ToString().Length == 0)
                return Error(http, 400, "invalid_request_error", "anthropic-version: header is required");
            return await next(context);
        });

        admin.MapGet("/api_keys", (HttpContext http, AnthropicState state) => ListKeys(http, state));
        // The API cannot create keys (measured, and the docs' FAQ): there is no such endpoint.
        admin.MapPost("/api_keys", (HttpContext http) => Error(http, 404, "not_found_error", "Not Found"));
        admin.MapGet("/api_keys/{id}", (HttpContext http, AnthropicState state, string id) =>
            state.FindKey(id) is { } k ? Results.Json(KeyJson(state, k), Web) : Error(http, 404, "not_found_error", "api key not found"));
        admin.MapPost("/api_keys/{id}", async (HttpContext http, AnthropicState state, string id) =>
        {
            JsonObject? body;
            try { body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject; }
            catch (System.Text.Json.JsonException) { return Error(http, 400, "invalid_request_error", "The request body is not valid JSON."); }
            if (state.FindKey(id) is not { } k) return Error(http, 404, "not_found_error", "api key not found");
            var status = (string?)body?["status"];
            var name = (string?)body?["name"];
            if (status is not null && status is not ("active" or "inactive" or "archived"))
                return Error(http, 400, "invalid_request_error", "status: Input should be 'active', 'inactive' or 'archived'");
            if (k.Status == "archived" && (status is not null || name is not null))
                return Error(http, 400, "invalid_request_error", "An archived API key cannot be changed.");
            // Takes effect at once: the next request with the key is served or refused accordingly (measured).
            state.SetKey(k, status, name);
            return Results.Json(KeyJson(state, k), Web);
        });

        admin.MapGet("/workspaces", (AnthropicState state) => Results.Json(new JsonObject
        {
            ["data"] = new JsonArray(state.Keys.Select(state.WorkspaceOf).Append(state.Behaviour.WorkspaceId).Distinct(StringComparer.Ordinal)
                .Select(w => (JsonNode)new JsonObject
                {
                    ["id"] = w, ["type"] = "workspace", ["name"] = w == state.Behaviour.WorkspaceId ? "Default" : w,
                    ["created_at"] = "2026-01-01T00:00:00Z", ["archived_at"] = null, ["display_color"] = "#6C5BB9",
                }).ToArray()),
            ["has_more"] = false, ["first_id"] = state.Behaviour.WorkspaceId, ["last_id"] = state.Behaviour.WorkspaceId,
        }, Web));

        admin.MapGet("/rate_limits", (AnthropicState state) => RateLimits(state));
        admin.MapGet("/workspaces/{id}/rate_limits", () => Results.Json(new JsonObject { ["data"] = new JsonArray(), ["next_page"] = null }, Web));

        admin.MapGet("/analytics/usage", (HttpContext http, AnthropicState state) => Analytics(http, state, cost: false));
        admin.MapGet("/analytics/cost", (HttpContext http, AnthropicState state) => Analytics(http, state, cost: true));
        admin.MapGet("/usage_report/messages", (HttpContext http, AnthropicState state) => Legacy(http, state, cost: false));
        admin.MapGet("/cost_report", (HttpContext http, AnthropicState state) => Legacy(http, state, cost: true));
    }

    // ------------------------------------------------------------------ keys

    internal static JsonObject KeyJson(AnthropicState state, AnthropicKey k) => new()
    {
        ["id"] = k.Id,
        ["type"] = "api_key",
        ["key_type"] = "user",
        ["name"] = k.Name,
        ["workspace_id"] = state.WorkspaceOf(k),
        ["scope"] = new JsonObject { ["type"] = "workspace", ["workspace_id"] = state.WorkspaceOf(k) },
        ["created_at"] = AnthropicState.Iso(k.CreatedAt),
        ["created_by"] = new JsonObject { ["id"] = "user_01EmulatorOperator0000000", ["type"] = "user" },
        ["partial_key_hint"] = k.Hint,
        ["status"] = k.Status == "active" && k.ExpiresAt is { } e && e <= state.Now ? "expired" : k.Status,
        ["expires_at"] = k.ExpiresAt is { } at ? AnthropicState.Iso(at) : null,
    };

    private static IResult ListKeys(HttpContext http, AnthropicState state)
    {
        var q = http.Request.Query;
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 20;
        var keys = state.Keys.Where(k =>
                (q["status"].ToString() is not { Length: > 0 } st || k.Status == st)
                && (q["workspace_id"].ToString() is not { Length: > 0 } ws || state.WorkspaceOf(k) == ws))
            .ToList();
        var start = 0;
        if (q["after_id"].ToString() is { Length: > 0 } after) start = keys.FindIndex(k => k.Id == after) + 1;
        else if (q["before_id"].ToString() is { Length: > 0 } before) start = Math.Max(0, keys.FindIndex(k => k.Id == before) - limit);
        var page = keys.Skip(start).Take(limit).ToList();
        return Results.Json(new JsonObject
        {
            ["data"] = new JsonArray(page.Select(k => (JsonNode)KeyJson(state, k)).ToArray()),
            ["has_more"] = start + page.Count < keys.Count,
            ["first_id"] = page.FirstOrDefault()?.Id,
            ["last_id"] = page.LastOrDefault()?.Id,
        }, Web);
    }

    /// <summary>One group per model group of the catalogue, with the limits measured for the 5.5 models, and the batch group.</summary>
    private static IResult RateLimits(AnthropicState state)
    {
        var groups = state.Models.GroupBy(m => m.Group ?? m.DisplayName).Select(g => (JsonNode)new JsonObject
        {
            ["id"] = "rlt_01" + Stable(g.Key),
            ["type"] = "rate_limit",
            ["group_type"] = "model_group",
            ["group"] = new JsonObject { ["type"] = "model_group", ["id"] = "rlg_01" + Stable(g.Key), ["display_name"] = g.Key },
            ["models"] = new JsonArray(g.Select(m => (JsonNode)m.Id).ToArray()),
            ["limits"] = new JsonArray(
                new JsonObject { ["type"] = "input_tokens_per_minute_cache_aware", ["value"] = 10_000_000 },
                new JsonObject { ["type"] = "output_tokens_per_minute", ["value"] = 2_000_000 },
                new JsonObject { ["type"] = "requests_per_minute", ["value"] = 45_000 }),
        }).ToList();
        groups.Add(new JsonObject
        {
            ["id"] = "rlt_01" + Stable("batch"), ["type"] = "rate_limit", ["group_type"] = "batch",
            ["group"] = new JsonObject { ["type"] = "batch", ["id"] = "rlg_01" + Stable("batch") },
            ["models"] = null,
            ["limits"] = new JsonArray(
                new JsonObject { ["type"] = "enqueued_batch_requests", ["value"] = 500_000 },
                new JsonObject { ["type"] = "requests_per_minute", ["value"] = 20_000 }),
        });
        return Results.Json(new JsonObject { ["data"] = new JsonArray([.. groups]), ["next_page"] = null }, Web);
    }

    private static string Stable(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..20];

    // ------------------------------------------------------------------ the Usage and Cost Analytics API

    private static bool TryTime(string? value, out DateTimeOffset at) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);

    private static TimeSpan? Width(string value) => value switch
    {
        "1m" => TimeSpan.FromMinutes(1),
        "1h" => TimeSpan.FromHours(1),
        "1d" => TimeSpan.FromDays(1),
        _ => null,
    };

    private static DateTimeOffset Floor(DateTimeOffset at, TimeSpan width) => new(at.UtcTicks - at.UtcTicks % width.Ticks, TimeSpan.Zero);

    /// <summary>The records a report may see: inside [start, end), matching the list filters, and not younger than the
    /// reporting lag (<see cref="AnthropicBehaviour.ReportingLagSeconds"/>).</summary>
    private static IEnumerable<AnthropicUsageRecord> Visible(AnthropicState state, IQueryCollection q, DateTimeOffset start, DateTimeOffset end)
    {
        HashSet<string> Set(string name) => q[name].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToHashSet(StringComparer.Ordinal);
        var keys = Set("api_key_ids[]");
        var workspaces = Set("workspace_ids[]");
        var models = Set("models[]");
        var profiles = Set("user_profile_ids[]");
        var refreshed = state.RefreshedAt;
        return state.Ledger.Where(r => r.At >= start && r.At < end && r.At <= refreshed
            && (keys.Count == 0 || keys.Contains(r.ApiKeyId))
            && (workspaces.Count == 0 || workspaces.Contains(r.WorkspaceId))
            && (models.Count == 0 || models.Contains(r.Model))
            && (profiles.Count == 0 || (r.UserProfileId is { } p && profiles.Contains(p))));
    }

    private static string? DimensionOf(AnthropicUsageRecord r, string dimension) => dimension switch
    {
        "model" => r.Model,
        "workspace_id" => r.WorkspaceId,
        "user_profile_id" => r.UserProfileId,
        "api_key_id" => r.ApiKeyId,
        "service_tier" => "standard",
        "inference_geo" => "global",
        _ => null,
    };

    private static string Cents(decimal cents) => cents.ToString("0.000000", CultureInfo.InvariantCulture);

    private static IResult Analytics(HttpContext http, AnthropicState state, bool cost)
    {
        if (!http.Request.Headers["anthropic-beta"].ToString().Split(',').Select(b => b.Trim()).Contains(AnalyticsBeta))
            return Error(http, 400, "invalid_request_error", $"This endpoint requires the anthropic-beta header {AnalyticsBeta}.");
        var q = http.Request.Query;
        // Measured: the legacy report's bucket_width is refused here.
        if (q.ContainsKey("bucket_width")) return Error(http, 400, "invalid_request_error", "bucket_width: Extra inputs are not permitted");
        if (!TryTime(q["starting_at"], out var start)) return Error(http, 400, "invalid_request_error", "starting_at: Field required");
        TimeSpan? width = null;
        if (q["time_bucket_width"].ToString() is { Length: > 0 } w && (width = Width(w)) is null)
            return Error(http, 400, "invalid_request_error", "time_bucket_width: Input should be '1m', '1h' or '1d'");
        DateTimeOffset end;
        if (q["ending_at"].ToString() is { Length: > 0 } e)
        {
            if (!TryTime(e, out end)) return Error(http, 400, "invalid_request_error", "ending_at: Input should be a valid datetime");
        }
        else if (width is not null) return Error(http, 400, "invalid_request_error", "ending_at: Field required when time_bucket_width is set");
        else end = state.Now;
        // Both ends round down to a bucket boundary, or to the hour without buckets (docs; measured ending_at on the hour).
        var unit = width ?? TimeSpan.FromHours(1);
        (start, end) = (Floor(start, unit), Floor(end, unit));
        if (end <= start) return Error(http, 400, "invalid_request_error", "ending_at must be after starting_at");

        var grouped = q["group_by[]"].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal).ToList();
        foreach (var g in grouped)
            if (!Dimensions.Contains(g) && !(cost && g is "cost_type" or "token_type"))
                return Error(http, 400, "invalid_request_error", $"group_by: '{g}' is not a dimension of this endpoint");
        if (grouped.Count(g => g is not ("cost_type" or "token_type")) > 5)
            return Error(http, 400, "invalid_request_error", "group_by: at most five dimensions");

        var rows = Visible(state, q, start, end)
            .GroupBy(r => (Bucket: width is { } bw ? Floor(r.At, bw) : start,
                Key: string.Join("\u001f", grouped.Select(g => DimensionOf(r, g) ?? ""))))
            .Select(g =>
            {
                var first = g.First();
                var bucketStart = width is null ? start : g.Key.Bucket;
                var bucketEnd = width is { } bw2 ? bucketStart + bw2 : end;
                var group = new JsonObject();
                foreach (var d in Dimensions) group[d] = grouped.Contains(d) && Filled.Contains(d) ? DimensionOf(first, d) : null;
                if (cost) { group["cost_type"] = null; group["token_type"] = null; }
                var row = new JsonObject { ["starting_at"] = AnthropicState.Iso(bucketStart), ["ending_at"] = AnthropicState.Iso(bucketEnd), ["group"] = group };
                long uncached = g.Sum(r => r.UncachedInputTokens), read = g.Sum(r => r.CacheReadInputTokens), write = g.Sum(r => r.CacheCreation5mInputTokens), output = g.Sum(r => r.OutputTokens);
                var cents = g.Sum(r => r.CostCents);
                if (cost)
                    row["cost"] = new JsonObject { ["currency"] = "USD", ["amount"] = Cents(cents), ["list_amount"] = Cents(cents), ["requests"] = g.Count() };
                else
                    row["usage"] = new JsonObject
                    {
                        ["uncached_input_tokens"] = uncached,
                        ["cache_creation"] = new JsonObject { ["ephemeral_1h_input_tokens"] = 0, ["ephemeral_5m_input_tokens"] = write },
                        ["cache_read_input_tokens"] = read,
                        ["output_tokens"] = output,
                        ["total_tokens"] = uncached + read + write + output,
                        ["server_tool_use"] = new JsonObject { ["web_search_requests"] = 0 },
                        ["requests"] = g.Count(),
                    };
                return (Row: row, Bucket: bucketStart, Metric: cost ? cents : uncached + read + write + output);
            });

        var ascending = q["order"].ToString() == "asc";
        var ordered = q["order_by"].ToString() == "time"
            ? (ascending ? rows.OrderBy(r => r.Bucket).ThenByDescending(r => r.Metric) : rows.OrderByDescending(r => r.Bucket).ThenByDescending(r => r.Metric))
            : (ascending ? rows.OrderBy(r => r.Metric) : rows.OrderByDescending(r => r.Metric));
        var all = ordered.Select(r => r.Row).ToList();
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 100;
        var offset = int.TryParse(q["page"].ToString().Replace("page_", "", StringComparison.Ordinal), out var o) ? o : 0;
        var page = all.Skip(offset).Take(limit).ToArray();
        var more = offset + limit < all.Count;
        return Results.Json(new JsonObject
        {
            ["data"] = new JsonArray(page),
            ["has_more"] = more,
            ["next_page"] = more ? "page_" + (offset + limit).ToString(CultureInfo.InvariantCulture) : null,
            ["data_refreshed_at"] = AnthropicState.Iso(Floor(state.RefreshedAt, TimeSpan.FromMinutes(1))),
        }, Web);
    }

    // ------------------------------------------------------------------ the legacy reports (docs shape; not measured with data)

    private static IResult Legacy(HttpContext http, AnthropicState state, bool cost)
    {
        var q = http.Request.Query;
        if (!TryTime(q["starting_at"], out var start)) return Error(http, 400, "invalid_request_error", "starting_at: Field required");
        var widthName = q["bucket_width"].ToString() is { Length: > 0 } bwn ? bwn : "1d";
        if (cost && widthName != "1d") return Error(http, 400, "invalid_request_error", "bucket_width: Input should be '1d'");
        if (Width(widthName) is not { } width) return Error(http, 400, "invalid_request_error", "bucket_width: Input should be '1m', '1h' or '1d'");
        var (defaultLimit, maxLimit) = widthName switch { "1m" => (60, 1440), "1h" => (24, 168), _ => (7, 31) };
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, maxLimit) : defaultLimit;
        if (q["page"].ToString() is { Length: > 0 } page && TryTime(page, out var resume)) start = resume;
        start = Floor(start, width);
        var end = q["ending_at"].ToString() is { Length: > 0 } e && TryTime(e, out var given) ? given : start + width * limit;
        var last = Floor(end, width) == end ? end : Floor(end, width) + width;

        var allowed = cost ? new HashSet<string> { "workspace_id", "description" }
            : ["api_key_id", "workspace_id", "model", "service_tier", "context_window", "inference_geo"];
        var grouped = q["group_by[]"].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal).ToList();
        if (grouped.FirstOrDefault(g => !allowed.Contains(g)) is { } bad)
            return Error(http, 400, "invalid_request_error", $"group_by: '{bad}' is not allowed");

        var buckets = new JsonArray();
        var at = start;
        var count = 0;
        for (; at < last && count < limit; at += width, count++)
        {
            var records = Visible(state, q, at, at + width).ToList();
            var results = new JsonArray();
            if (cost)
            {
                // With description, each model's tokens are separate lines (input, output), as the Console's invoice.
                var lines = grouped.Contains("description")
                    ? records.SelectMany(r =>
                    {
                        var m = state.Model(r.Model)!;
                        return new[]
                        {
                            (Record: r, Line: $"{m.DisplayName} Usage - Input Tokens", Token: "uncached_input_tokens", Cents: r.UncachedInputTokens * m.InputUsdPerMTok / 10_000m),
                            (Record: r, Line: $"{m.DisplayName} Usage - Output Tokens", Token: "output_tokens", Cents: r.OutputTokens * m.OutputUsdPerMTok / 10_000m),
                        };
                    })
                    : records.Select(r => (Record: r, Line: (string)null!, Token: (string)null!, Cents: r.CostCents));
                foreach (var g in lines.GroupBy(x => (Ws: grouped.Contains("workspace_id") ? x.Record.WorkspaceId : null, x.Line)))
                    results.Add(new JsonObject
                    {
                        ["currency"] = "USD",
                        ["amount"] = Cents(g.Sum(x => x.Cents)),
                        ["workspace_id"] = g.Key.Ws,
                        ["description"] = g.Key.Line,
                        ["cost_type"] = g.Key.Line is null ? null : "tokens",
                        ["context_window"] = g.Key.Line is null ? null : "0-200k",
                        ["model"] = g.Key.Line is null ? null : g.First().Record.Model,
                        ["service_tier"] = g.Key.Line is null ? null : "standard",
                        ["token_type"] = g.Key.Line is null ? null : g.First().Token,
                    });
            }
            else
            {
                foreach (var g in records.GroupBy(r => string.Join("\u001f", grouped.Select(d => DimensionOf(r, d) ?? ""))))
                {
                    var first = g.First();
                    string? Dim(string d) => grouped.Contains(d) ? DimensionOf(first, d) : null;
                    results.Add(new JsonObject
                    {
                        ["uncached_input_tokens"] = g.Sum(r => r.UncachedInputTokens),
                        ["cache_creation"] = new JsonObject { ["ephemeral_1h_input_tokens"] = 0, ["ephemeral_5m_input_tokens"] = g.Sum(r => r.CacheCreation5mInputTokens) },
                        ["cache_read_input_tokens"] = g.Sum(r => r.CacheReadInputTokens),
                        ["output_tokens"] = g.Sum(r => r.OutputTokens),
                        ["server_tool_use"] = new JsonObject { ["web_search_requests"] = 0 },
                        ["api_key_id"] = Dim("api_key_id"),
                        ["workspace_id"] = Dim("workspace_id"),
                        ["model"] = Dim("model"),
                        ["service_tier"] = Dim("service_tier"),
                        ["context_window"] = grouped.Contains("context_window") ? "0-200k" : null,
                        ["inference_geo"] = Dim("inference_geo"),
                    });
                }
            }
            buckets.Add(new JsonObject { ["starting_at"] = AnthropicState.Iso(at), ["ending_at"] = AnthropicState.Iso(at + width), ["results"] = results });
        }
        var hasMore = at < last;
        return Results.Json(new JsonObject
        {
            ["data"] = buckets,
            ["has_more"] = hasMore,
            ["next_page"] = hasMore ? AnthropicState.Iso(at) : null,
        }, Web);
    }
}
