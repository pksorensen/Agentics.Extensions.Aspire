using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>Sliding 60 s token windows per registration, plus month totals rebuilt from the ledger.</summary>
public sealed class LimitWindows(PlatformStore store)
{
    private readonly ConcurrentDictionary<string, List<(DateTimeOffset At, long Tokens)>> _minute = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset Month, long Tokens)> _month = new();

    public void Add(string registration, long tokens, DateTimeOffset now)
    {
        var list = _minute.GetOrAdd(registration, _ => []);
        lock (list) list.Add((now, tokens));
        var month = Time.MonthStart(now);
        _month.AddOrUpdate(registration, _ => (month, store.MonthTokens(registration, now) + tokens),
            (_, old) => old.Month == month ? (month, old.Tokens + tokens) : (month, tokens));
    }

    /// <summary>Tokens and requests in the registration's current 60 s window (P§4.9 <c>limits</c>).</summary>
    public (long Tokens, long Requests) Window(string registration, DateTimeOffset now)
    {
        if (!_minute.TryGetValue(registration, out var list)) return (0, 0);
        lock (list)
        {
            var live = list.Where(e => e.At > now.AddSeconds(-60)).ToList();
            return (live.Sum(e => e.Tokens), live.Count);
        }
    }

    /// <summary>The limit that is already reached, with seconds until it clears, or null.</summary>
    public (string Limit, int RetryAfter)? Exceeded(string registration, Limits limits, DateTimeOffset now)
    {
        if (limits.TokensPerMinute > 0 && _minute.TryGetValue(registration, out var list))
        {
            lock (list)
            {
                list.RemoveAll(e => e.At <= now.AddSeconds(-60));
                var total = list.Sum(e => e.Tokens);
                if (total >= limits.TokensPerMinute)
                {
                    // Seconds until enough of the oldest entries leave the window to drop below the cap.
                    var retry = 1;
                    foreach (var e in list)
                    {
                        total -= e.Tokens;
                        if (total < limits.TokensPerMinute)
                        {
                            retry = Math.Max(1, (int)Math.Ceiling((e.At.AddSeconds(60) - now).TotalSeconds));
                            break;
                        }
                    }
                    return ("tokensPerMinute", retry);
                }
            }
        }
        if (limits.TokensPerMonth > 0)
        {
            var month = Time.MonthStart(now);
            var used = _month.TryGetValue(registration, out var m) && m.Month == month ? m.Tokens : store.MonthTokens(registration, now);
            _month[registration] = (month, used);
            if (used >= limits.TokensPerMonth)
                return ("tokensPerMonth", Math.Max(1, (int)Math.Ceiling((month.AddMonths(1) - now).TotalSeconds)));
        }
        return null;
    }
}

/// <summary><c>GET /api/v1/usage</c> (spec §14.2) from the platform's own ledger (contracts C§3.8).</summary>
internal static partial class Usage
{
    private static readonly string[] Dimensions = ["project", "app", "stage", "developer", "platformModel", "day"];

    public static IResult Query(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var q = context.Request.Query;
        var now = DateTimeOffset.UtcNow;

        string? project = q["project"];
        if (string.IsNullOrEmpty(project)) project = null;
        if (project is null && !caller.IsAdmin) return Problem.Invalid(context, "'project' is required unless you are a platform admin.");
        if (project is not null)
        {
            lock (store.Gate)
            {
                var p = store.Project(project);
                if (p is null) return Problem.NotFound(context, $"No project '{project}'.");
                if (ControlPlane.Membership(p, caller) is null) return Problem.NotFound(context, $"No project '{project}'.");
            }
        }

        var from = Time.MonthStart(now);
        if (q["from"].ToString() is { Length: > 0 } f && !Time.TryParse(f, out from)) return Problem.Invalid(context, $"'from' is not a date or timestamp: {f}");
        var to = now;
        if (q["to"].ToString() is { Length: > 0 } t && !Time.TryParse(t, out to)) return Problem.Invalid(context, $"'to' is not a date or timestamp: {t}");

        var groupBy = (q["groupBy"].ToString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var unknown = groupBy.FirstOrDefault(g => !Dimensions.Contains(g));
        if (unknown is not null) return Problem.Invalid(context, $"Unknown groupBy '{unknown}'. Allowed: {string.Join(", ", Dimensions)}.");
        string? app = q["app"], stage = q["stage"], developer = q["developer"];

        // Others' per-person rows are folded into developer: null for non-admins (spec §14.2, §18).
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var rows = Records(config, store, from, to, now)
            .Where(u => project is null || u.Project == project)
            .Select(u => caller.IsAdmin || string.Equals(u.Developer, caller.Username, StringComparison.OrdinalIgnoreCase)
                ? u : new UsageRecord
                {
                    Ts = u.Ts, Project = u.Project, App = u.App, Stage = u.Stage, Developer = null, CredentialId = u.CredentialId,
                    PlatformModel = u.PlatformModel, Geography = Geo.Served(u.Geography), Requests = u.Requests,
                    InputTokens = u.InputTokens, OutputTokens = u.OutputTokens, CachedInputTokens = u.CachedInputTokens,
                })
            .Where(u => string.IsNullOrEmpty(app) || u.App == app)
            .Where(u => string.IsNullOrEmpty(stage) || u.Stage == stage)
            .Where(u => string.IsNullOrEmpty(developer) || string.Equals(u.Developer, developer, StringComparison.OrdinalIgnoreCase))
            .GroupBy(u => string.Join("\u0001", groupBy.Select(g => Dim(u, g) ?? "\u0000")))
            .Select(g =>
            {
                var first = g.First();
                var row = new JsonObject();
                foreach (var dim in groupBy) row[dim] = Dim(first, dim);
                row["requests"] = g.Sum(u => u.Requests);
                row["inputTokens"] = g.Sum(u => u.InputTokens);
                row["outputTokens"] = g.Sum(u => u.OutputTokens);
                row["cachedInputTokens"] = g.Sum(u => u.CachedInputTokens);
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
        };
        return Results.Content(body.ToJsonString(Wire.Options), "application/json");
    }

    /// <summary>The ledger plus <c>seedUsage</c> generated for the window. Seeded rows exist only here:
    /// never in <c>usage.jsonl</c>, the store's snapshot, or <see cref="LimitWindows"/> (P§4.9).</summary>
    internal static IEnumerable<UsageRecord> Records(EmulatorConfig config, PlatformStore store, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now) =>
        store.UsageSnapshot().Concat(SeededUsage.Generate(config, now)).Where(u => u.Ts >= from && u.Ts < to);

    private static string? Dim(UsageRecord u, string dim) => dim switch
    {
        "project" => u.Project,
        "app" => u.App,
        "stage" => u.Stage,
        "developer" => u.Developer,
        "platformModel" => u.PlatformModel,
        "day" => u.Ts.UtcDateTime.ToString("yyyy-MM-dd"),
        _ => null,
    };
}
