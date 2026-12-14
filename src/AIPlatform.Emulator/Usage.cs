using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>
/// The counts behind a registration's limits (spec §9.7), kept per <c>(project, app, stage)</c> so every key of the
/// registration draws on one count, and a registration removed and created again in the same period continues it:
/// a sliding 60 s token window, the month's tokens (rebuilt from the ledger), a sliding 60 s request window
/// (<c>requestsPerMinute</c>, [D9.7-4]) and the token reservations of the requests in flight.
/// <para><b>Overshoot</b> [D9.7-7]: a request is admitted while what is settled plus what is reserved is below the
/// limit, and reserves the most it can consume until its answer settles it. Parallel
/// requests just under a limit therefore exceed it by at most one request's reservation, never by their number.
/// Admission is one check-and-reserve under the registration's lock.</para>
/// </summary>
public sealed class LimitWindows(PlatformStore store)
{
    internal sealed class Counter
    {
        public readonly List<(DateTimeOffset At, long Tokens)> Tokens = [];
        public readonly List<(long Id, DateTimeOffset At)> Requests = [];
        public readonly Dictionary<long, (DateTimeOffset At, long Tokens)> InFlight = [];
        public DateTimeOffset Month = DateTimeOffset.MinValue;
        public long MonthTokens;
        public long NextId;

        public long Reserved => InFlight.Values.Sum(r => r.Tokens);

        public void Prune(DateTimeOffset now)
        {
            Tokens.RemoveAll(e => e.At <= now.AddSeconds(-60));
            Requests.RemoveAll(e => e.At <= now.AddSeconds(-60));
        }
    }

    private readonly ConcurrentDictionary<string, Counter> _counters = new();

    private Counter Of(string registration) => _counters.GetOrAdd(registration, _ => new Counter());

    /// <summary>Loads the month's settled tokens from the ledger on the first look in a month. Called before the
    /// counter's lock is taken: the ledger has its own lock (<see cref="PlatformStore.Gate"/>), which callers may hold
    /// while they take a counter's, so the two are never taken the other way round.</summary>
    private Counter Ready(string registration, DateTimeOffset now)
    {
        var c = Of(registration);
        var month = Time.MonthStart(now);
        bool stale;
        lock (c) stale = c.Month != month;
        if (!stale) return c;
        var ledger = store.MonthTokens(registration, now);
        lock (c) if (c.Month != month) (c.Month, c.MonthTokens) = (month, ledger);
        return c;
    }

    /// <summary>The month's settled tokens. Call under the counter's lock, after <see cref="Ready"/>.</summary>
    private static long MonthTokens(Counter c, DateTimeOffset now)
    {
        var month = Time.MonthStart(now);
        if (c.Month != month) (c.Month, c.MonthTokens) = (month, 0);   // the month turned between Ready and here
        return c.MonthTokens;
    }

    /// <summary>Settled tokens that did not pass through an admission (the usage an upstream reported late).</summary>
    public void Add(string registration, long tokens, DateTimeOffset now)
    {
        var c = Ready(registration, now);
        lock (c) Settle(c, tokens, now);
    }

    private static void Settle(Counter c, long tokens, DateTimeOffset now)
    {
        // The ledger write follows this call, so a month read from the ledger before it does not hold these tokens.
        MonthTokens(c, now);
        c.Tokens.Add((now, tokens));
        c.MonthTokens += tokens;
    }

    /// <summary>Tokens and requests in the registration's current 60 s window (P§4.9 <c>limits</c>).</summary>
    public (long Tokens, long Requests) Window(string registration, DateTimeOffset now)
    {
        if (!_counters.TryGetValue(registration, out var c)) return (0, 0);
        lock (c)
        {
            c.Prune(now);
            return (c.Tokens.Sum(e => e.Tokens), c.Requests.Count);
        }
    }

    /// <summary>The limit that is already reached, with seconds until it clears, or null. Reads only.</summary>
    public (string Limit, int RetryAfter)? Exceeded(string registration, Limits limits, DateTimeOffset now)
    {
        var c = Ready(registration, now);
        lock (c) return Check(c, limits, now);
    }

    private static (string Limit, int RetryAfter)? Check(Counter c, Limits limits, DateTimeOffset now)
    {
        c.Prune(now);
        var reserved = c.Reserved;
        if (limits.TokensPerMinute > 0)
        {
            var total = c.Tokens.Sum(e => e.Tokens);
            if (total + reserved >= limits.TokensPerMinute)
            {
                // Settled tokens alone over the cap: seconds until enough of the oldest leave the window. Under it,
                // the requests in flight hold the rest, and they settle within their answer.
                var retry = 1;
                if (total >= limits.TokensPerMinute)
                    foreach (var e in c.Tokens)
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
        if (limits.TokensPerMonth > 0)
        {
            var used = MonthTokens(c, now);
            if (used + reserved >= limits.TokensPerMonth)
            {
                var month = Time.MonthStart(now);
                return ("tokensPerMonth", used >= limits.TokensPerMonth ? Math.Max(1, (int)Math.Ceiling((month.AddMonths(1) - now).TotalSeconds)) : 1);
            }
        }
        if (limits.RequestsPerMinute > 0 && c.Requests.Count >= limits.RequestsPerMinute)
        {
            var nth = c.Requests[c.Requests.Count - (int)Math.Min(limits.RequestsPerMinute, c.Requests.Count)];
            return ("requestsPerMinute", Math.Max(1, (int)Math.Ceiling((nth.At.AddSeconds(60) - now).TotalSeconds)));
        }
        return null;
    }

    /// <summary>Checks every limit and, when none is reached, counts the request and reserves <paramref name="reserve"/>
    /// tokens, in one step. Either a ticket or the limit that was hit.</summary>
    public (Ticket? Ticket, (string Limit, int RetryAfter)? Hit) Admit(string registration, Limits limits, long reserve, DateTimeOffset now)
    {
        var c = Ready(registration, now);
        lock (c)
        {
            if (Check(c, limits, now) is { } hit) return (null, hit);
            var id = ++c.NextId;
            c.Requests.Add((id, now));
            c.InFlight[id] = (now, Math.Max(0, reserve));
            return (new Ticket(this, c, registration, id), null);
        }
    }

    /// <summary>When the oldest request still in flight started, or null: its tokens are not in the ledger yet.</summary>
    public DateTimeOffset? OldestInFlight()
    {
        DateTimeOffset? oldest = null;
        foreach (var c in _counters.Values)
            lock (c)
                foreach (var r in c.InFlight.Values)
                    if (oldest is null || r.At < oldest) oldest = r.At;
        return oldest;
    }

    /// <summary>An admitted request. <see cref="Settle"/> replaces its reservation with what it consumed; disposed
    /// unsettled, the reservation is released, and a request never sent upstream (<see cref="Forwarded"/> false)
    /// is taken out of the request window again: a refusal by the platform is not a request served.</summary>
    public sealed class Ticket : IDisposable
    {
        private readonly LimitWindows _owner;
        private readonly Counter _counter;
        private readonly string _registration;
        private readonly long _id;
        private bool _done;

        internal Ticket(LimitWindows owner, Counter counter, string registration, long id) =>
            (_owner, _counter, _registration, _id) = (owner, counter, registration, id);

        /// <summary>Set once the request goes upstream: from then on it counts as a request, whatever the answer.</summary>
        public bool Forwarded { get; set; }

        public void Settle(long tokens, DateTimeOffset now)
        {
            _owner.Ready(_registration, now);
            lock (_counter)
            {
                if (_done) return;
                _done = true;
                _counter.InFlight.Remove(_id);
                LimitWindows.Settle(_counter, tokens, now);
            }
        }

        public void Dispose()
        {
            lock (_counter)
            {
                if (_done) return;
                _done = true;
                _counter.InFlight.Remove(_id);
                if (!Forwarded) _counter.Requests.RemoveAll(r => r.Id == _id);
            }
        }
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
                    UsageMissing = u.UsageMissing,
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
        };
        if (CompleteThrough(context.RequestServices, now) is { } complete) body["completeThrough"] = Time.Iso(complete);
        return Results.Content(body.ToJsonString(Wire.Options), "application/json");
    }

    /// <summary>Spec §14.2 [D14-1]: the instant before which the ledger holds every token count it will get. A request
    /// is written to the ledger when its answer ends, dated when it started, so the oldest request still in flight
    /// bounds it; so does the last complete pass that copied usage from upstreams that report it late (passthrough).
    /// Null, and the member left out, while such an upstream has not been read completely once.</summary>
    internal static DateTimeOffset? CompleteThrough(IServiceProvider services, DateTimeOffset now)
    {
        var complete = now;
        if (services.GetRequiredService<LimitWindows>().OldestInFlight() is { } inFlight && inFlight < complete) complete = inFlight;
        var native = services.GetRequiredService<Native.NativeKeys>();
        if (native.ReportsUsageLate)
        {
            if (native.UsageCompleteThrough is not { } copied) return null;
            if (copied < complete) complete = copied;
        }
        return complete;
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
