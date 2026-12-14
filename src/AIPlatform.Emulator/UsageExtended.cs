using System.Globalization;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>
/// <c>seedUsage</c> (P§8.2): history generated deterministically at read time from (randomSeed, date).
/// The same window reads the same numbers every time; only live calls make usage grow. Days end yesterday.
/// </summary>
internal static class SeededUsage
{
    public static IEnumerable<UsageRecord> Generate(EmulatorConfig config, DateTimeOffset now)
    {
        var today = now.UtcDateTime.Date;
        foreach (var seed in config.SeedProjects)
        {
            if (seed.SeedUsage is not { Count: > 0 } series || !Ids.IsId(seed.Id)) continue;
            foreach (var s in series)
            {
                for (var day = Math.Clamp(s.Days, 0, 400); day >= 1; day--)
                {
                    var date = today.AddDays(-day);
                    var random = new Random(HashCode.Combine(s.RandomSeed, date.Year, date.DayOfYear));
                    // Quieter weekends, like real engineering traffic (as the Foundry emulator's seeded usage).
                    var weekday = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 0.25 : 1.0;
                    var factor = weekday * (0.6 + random.NextDouble() * 0.8);
                    var input = (long)Math.Round(s.DailyInputTokens * factor);
                    var output = (long)Math.Round(s.DailyOutputTokens * factor);
                    if (input == 0 && output == 0) continue;
                    yield return new UsageRecord
                    {
                        Ts = new DateTimeOffset(date, TimeSpan.Zero).AddHours(9 + random.Next(0, 8)).AddMinutes(random.Next(0, 60)),
                        Project = seed.Id,
                        App = s.App,
                        Stage = string.IsNullOrWhiteSpace(s.Stage) ? "dev" : s.Stage,
                        Developer = string.IsNullOrWhiteSpace(s.Developer) ? null : s.Developer,
                        CredentialId = "seed",
                        PlatformModel = s.PlatformModel,
                        Geography = config.FindModel(s.PlatformModel)?.Geography.FirstOrDefault() ?? "",
                        Requests = Math.Max(1, (long)Math.Round(s.DailyRequests * factor)),
                        InputTokens = input,
                        OutputTokens = output,
                        CachedInputTokens = (long)Math.Round(input * Math.Clamp(s.CachedRatio, 0, 1)),
                    };
                }
            }
        }
    }
}

internal static partial class Usage
{
    private static readonly string[] ExtendedDimensions = ["project", "app", "stage", "developer", "platformModel", "day", "department"];

    private static string Canonical(string dim) => dim switch { "person" => "developer", "model" => "platformModel", _ => dim };

    /// <summary>
    /// <c>GET /x/agentics/usage</c> (P§4.9): §14.2 rows plus <c>department</c>, a 30-day default window,
    /// totals, <c>notAttributed</c> and <c>fictional</c>. Without <c>project</c>: every project for an admin,
    /// the caller's own otherwise.
    /// </summary>
    public static async Task<IResult> Extended(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var q = context.Request.Query;
        var now = DateTimeOffset.UtcNow;

        string? project = q["project"];
        if (string.IsNullOrEmpty(project)) project = null;
        HashSet<string> visible;
        Dictionary<string, string?> departments;
        lock (store.Gate)
        {
            if (project is not null && (store.Project(project) is not { } p || ControlPlane.Membership(p, caller) is null))
                return Problem.NotFound(context, $"No project '{project}'.");
            visible = store.Doc.Projects.Where(p => ControlPlane.Membership(p, caller) is not null).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            departments = store.Doc.Projects.ToDictionary(p => p.Id, p => Domain.Attr(p, "department"), StringComparer.Ordinal);
        }

        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var days = 30;
        if (q["days"].ToString() is { Length: > 0 } d && (!int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out days) || days is < 1 or > 400))
            return Problem.Invalid(context, $"'days' must be a whole number from 1 to 400: {d}");
        var from = today.AddDays(-(days - 1));
        var to = today.AddDays(1);
        if (q["from"].ToString() is { Length: > 0 } f && !Time.TryParse(f, out from)) return Problem.Invalid(context, $"'from' is not a date or timestamp: {f}");
        if (q["to"].ToString() is { Length: > 0 } t && !Time.TryParse(t, out to)) return Problem.Invalid(context, $"'to' is not a date or timestamp: {t}");

        var groupBy = (q["groupBy"].ToString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Canonical).Distinct().ToList();
        var unknown = groupBy.FirstOrDefault(g => !ExtendedDimensions.Contains(g));
        if (unknown is not null) return Problem.Invalid(context, $"Unknown groupBy '{unknown}'. Allowed: {string.Join(", ", ExtendedDimensions)}, person, model.");
        string? app = q["app"], stage = q["stage"], developer = q["developer"];

        var records = Records(config, store, from, to, now)
            .Where(u => project is null ? caller.IsAdmin || visible.Contains(u.Project) : u.Project == project)
            .Select(u => caller.IsAdmin || string.Equals(u.Developer, caller.Username, StringComparison.OrdinalIgnoreCase)
                ? u : new UsageRecord
                {
                    Ts = u.Ts, Project = u.Project, App = u.App, Stage = u.Stage, Developer = null, CredentialId = u.CredentialId,
                    PlatformModel = u.PlatformModel, Geography = Geo.Served(u.Geography), Requests = u.Requests,
                    InputTokens = u.InputTokens, OutputTokens = u.OutputTokens, CachedInputTokens = u.CachedInputTokens,
                    UsageMissing = u.UsageMissing,
                })
            .Where(u => string.IsNullOrEmpty(app) || u.App == app)
            .Where(u => string.IsNullOrEmpty(stage) || u.Stage == stage)
            .Where(u => string.IsNullOrEmpty(developer) || string.Equals(u.Developer, developer, StringComparison.OrdinalIgnoreCase))
            .ToList();

        string? Value(UsageRecord u, string dim) => dim == "department" ? departments.GetValueOrDefault(u.Project) : Dim(u, dim);
        var rows = records
            .GroupBy(u => string.Join("\u0001", groupBy.Select(g => Value(u, g) ?? "\u0000")))
            .Select(g =>
            {
                var first = g.First();
                var row = new JsonObject();
                foreach (var dim in groupBy) row[dim] = Value(first, dim);
                row["requests"] = g.Sum(u => u.Requests);
                row["inputTokens"] = g.Sum(u => u.InputTokens);
                row["outputTokens"] = g.Sum(u => u.OutputTokens);
                row["cachedInputTokens"] = g.Sum(u => u.CachedInputTokens);
                // Spec §14.2 [D14-1]: requests counted without their tokens, on every row where there are any.
                if (g.Where(u => u.UsageMissing).Sum(u => u.Requests) is var unmetered and > 0) row["unmeteredRequests"] = unmetered;
                return (Key: g.Key, Row: row);
            })
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => (JsonNode)x.Row)
            .ToArray();

        var body = new JsonObject
        {
            ["from"] = Time.Iso(from),
            ["to"] = Time.Iso(to),
            ["groupBy"] = new JsonArray(groupBy.Select(g => (JsonNode)g).ToArray()),
            ["rows"] = new JsonArray(rows),
            ["next"] = null,
            ["totals"] = new JsonObject
            {
                ["requests"] = records.Sum(u => u.Requests),
                ["inputTokens"] = records.Sum(u => u.InputTokens),
                ["outputTokens"] = records.Sum(u => u.OutputTokens),
                ["cachedInputTokens"] = records.Sum(u => u.CachedInputTokens),
                ["totalTokens"] = records.Sum(u => u.InputTokens + u.OutputTokens),
            },
            ["notAttributed"] = caller.IsAdmin && project is null ? await NotAttributedAsync(context, config, store, from, to) : null,
            ["fictional"] = true,
        };
        return Results.Content(body.ToJsonString(Wire.Options), "application/json");
    }

    /// <summary>
    /// Tokens spent straight on the Foundry emulator, past the platform (P§4.9): its usage rows whose
    /// subscription is not a platform credential. Grouped by deployment, not model, because two platform
    /// models may share one model name; each deployment maps back to its platform model id. Null when
    /// no upstream is a Foundry emulator, or it does not answer.
    /// </summary>
    private static async Task<JsonObject?> NotAttributedAsync(HttpContext context, EmulatorConfig config, PlatformStore store,
        DateTimeOffset from, DateTimeOffset to)
    {
        if (config.FoundryUpstreams.FirstOrDefault() is not { } upstream) return null;
        JsonArray? rows;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var url = $"{upstream.BaseUrl.TrimEnd('/')}/_emulator/usage?groupBy=subscription,deployment,day&from={Uri.EscapeDataString(Time.Iso(from))}&to={Uri.EscapeDataString(Time.Iso(to))}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("api-key", upstream.AccountKey);
            var http = context.RequestServices.GetRequiredService<IHttpClientFactory>();
            using var response = await http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return null;
            rows = JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token))?["rows"] as JsonArray;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            if (context.RequestAborted.IsCancellationRequested) throw;
            return null;
        }
        HashSet<string> credentials;
        lock (store.Gate) credentials = store.Doc.Credentials.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        long requests = 0, total = 0;
        var byModel = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows ?? [])
        {
            if (row is not JsonObject r) continue;
            if (Grants.Str(r["subscriptionId"]) is { Length: > 0 } sub && credentials.Contains(sub)) continue;
            var deployment = Grants.Str(r["deployment"]) ?? "";
            var model = config.Models.FirstOrDefault(m => m.Deployment == deployment && (m.Upstream is null || m.Upstream == upstream.Id))?.Id ?? deployment;
            var tokens = r["totalTokens"]?.GetValue<long>() ?? 0;
            requests += r["requests"]?.GetValue<long>() ?? 0;
            total += tokens;
            byModel[model] = byModel.GetValueOrDefault(model) + tokens;
        }
        var models = new JsonObject();
        foreach (var (k, v) in byModel) models[k] = v;
        return new JsonObject { ["requests"] = requests, ["totalTokens"] = total, ["byModel"] = models };
    }

    /// <summary>
    /// <c>GET /x/agentics/limits</c> (P§4.9): every visible registration's 60 s window from
    /// <see cref="LimitWindows"/>; <c>near</c> at 80 %. <c>displayLiveTokensPerMinute</c> is seed display only.
    /// </summary>
    public static IResult LimitsView(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var windows = context.RequestServices.GetRequiredService<LimitWindows>();
        var now = DateTimeOffset.UtcNow;
        var list = new JsonArray();
        lock (store.Gate)
        {
            foreach (var reg in store.Doc.Registrations.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                if (store.Project(reg.Project) is not { } p || ControlPlane.Membership(p, caller) is null) continue;
                var (tokens, requests) = windows.Window(reg.Key, now);
                var tpm = reg.Limits.TokensPerMinute;
                var limited = windows.Exceeded(reg.Key, reg.Limits, now) is not null;
                var status = limited ? "limited" : tpm > 0 && tokens >= tpm * 0.8 ? "near" : "ok";
                var row = new JsonObject
                {
                    ["project"] = reg.Project, ["app"] = reg.App, ["stage"] = reg.Stage,
                    ["tokensPerMinute"] = tpm, ["tokensPerMonth"] = reg.Limits.TokensPerMonth,
                    ["windowTokens"] = tokens, ["windowRequests"] = requests, ["status"] = status,
                };
                if (reg.Limits.RequestsPerMinute > 0) row["requestsPerMinute"] = reg.Limits.RequestsPerMinute;
                if (config.SeedProjects.FirstOrDefault(s => s.Id == reg.Project)?.Display?.LiveTokensPerMinute is { } live)
                    row["displayLiveTokensPerMinute"] = live;
                list.Add(row);
            }
        }
        return Results.Content(new JsonObject { ["limits"] = list }.ToJsonString(Wire.Options), "application/json");
    }
}
