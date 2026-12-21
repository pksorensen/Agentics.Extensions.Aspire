using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AIPlatform.Emulator;

// Append observations and mapping decisions in order. Replaying reconstructs both the seat directory
// and the first attribution of each call, even if a session is mapped to a different project later.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PlanCall), "call")]
[JsonDerivedType(typeof(PlanSession), "session")]
[JsonDerivedType(typeof(PlanTelemetry), "telemetry")]
internal abstract record PlanEntry;
internal sealed record PlanSession(string SessionId, string Project) : PlanEntry;

internal sealed record PlanCall(DateTimeOffset At, string Plan, string? PrincipalId, string? Email, string Confidence,
    string? Workspace, string? PlanType, string? SessionId, string? CorrelationId, string Project, string AttributionSource,
    string? Model, PlanTokens? Tokens, decimal WeightedTokens, PlanQuota[] Quota, int Status, long LatencyMs,
    string Source = "lane", string? Repository = null, int ToolCalls = 0, bool Joined = false, string? Tier = null, bool UnlistedOrganization = false) : PlanEntry;

internal interface IPlanStore
{
    IEnumerable<PlanEntry> Read();
    void Append(PlanEntry entry);
}

internal sealed class FilePlanStore(string directory) : IPlanStore
{
    private readonly string _path = Path.Combine(directory, "plans.jsonl");

    public IEnumerable<PlanEntry> Read()
    {
        if (!File.Exists(_path)) yield break;
        foreach (var line in File.ReadLines(_path))
            if (!string.IsNullOrWhiteSpace(line)) yield return JsonSerializer.Deserialize<PlanEntry>(line, Wire.Options)!;
    }

    public void Append(PlanEntry entry) =>
        File.AppendAllText(_path, JsonSerializer.Serialize(entry, Wire.Options) + "\n");
}

internal sealed class SqlitePlanStore : IPlanStore, IDisposable
{
    private readonly SqliteConnection _db;

    public SqlitePlanStore(string directory)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "plans.db"), Pooling = false,
        }.ToString());
        _db.Open();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS entries (id INTEGER PRIMARY KEY, entry TEXT NOT NULL)";
        cmd.ExecuteNonQuery();
    }

    public IEnumerable<PlanEntry> Read()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT entry FROM entries ORDER BY id";
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) yield return JsonSerializer.Deserialize<PlanEntry>(rows.GetString(0), Wire.Options)!;
    }

    public void Append(PlanEntry entry)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO entries (entry) VALUES ($entry)";
        cmd.Parameters.AddWithValue("$entry", JsonSerializer.Serialize(entry, Wire.Options));
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _db.Dispose();
}

internal sealed record PlanSnapshot(PlanSeat[] Seats, PlanCall[] Calls, PlanTelemetry[] Telemetry);

internal sealed class PlanLedger
{
    private readonly IPlanStore _store;
    private readonly object _gate = new();
    private readonly EmulatorConfig _config;
    private readonly Dictionary<(string Plan, string Principal), PlanSeat> _seats = [];
    private readonly List<PlanCall> _calls = [];
    private readonly List<PlanTelemetry> _telemetry = [];
    private readonly Dictionary<string, string> _sessions = [];
    private readonly Dictionary<(string Plan, string Session), string> _repositoryProjects = [];
    private readonly Dictionary<MatchKey, List<int>> _laneIds = [];
    private readonly Dictionary<MatchKey, List<int>> _usageIds = [];

    // A session alone is never a call id. Some exporters omit request ids on completion events.
    private readonly record struct MatchKey(string Plan, string? Correlation, string? Session = null,
        string? Model = null, PlanTokens? Tokens = null)
    {
        public static MatchKey? For(PlanTelemetry t) =>
            t.Tokens is null ? null : t.CorrelationId is not null ? new(t.Plan, t.CorrelationId) :
            t.SessionId is not null && t.Model is not null ? new(t.Plan, null, t.SessionId, t.Model, t.Tokens) : null;
    }

    public PlanLedger(EmulatorConfig config, IPlanStore store)
    {
        _store = store;
        _config = config;
        foreach (var entry in store.Read()) Apply(entry);
    }

    internal string Derive(string vendorId, string? organization, string? type)
    {
        var profile = _config.Plans.Single(p => p.Id == vendorId).Profile;
        // Escape delimiters so different vendor identifiers cannot collide.
        return (profile == "anthropic-seat" ? "anthropic" : "chatgpt") + ":" +
            Uri.EscapeDataString(organization ?? "unknown") + ":" + Uri.EscapeDataString(type ?? "unknown");
    }

    internal PlanConfig? Settings(string id)
    {
        var prefix = id.Split(':')[0];
        var template = _config.Plans.SingleOrDefault(p => p.Id == id ||
            (prefix == "anthropic" && p.Profile == "anthropic-seat") ||
            (prefix == "chatgpt" && p.Profile == "chatgpt-seat"));
        return template is null ? null : template with { Id = id };
    }

    internal bool Unlisted(string vendorId, string? organization) =>
        Settings(vendorId)?.Organizations is { Length: > 0 } allowed && !allowed.Contains(organization);

    internal string[] ObservedPlans()
    {
        lock (_gate) return _calls.Select(c => c.Plan).Concat(_telemetry.Select(t => t.Plan)).Distinct().Order().ToArray();
    }

    internal PlanTelemetry Resolve(PlanTelemetry record)
    {
        lock (_gate)
        {
            var prefix = Derive(record.Plan, null, null).Split(':')[0] + ":";
            var known = _seats.Where(s => s.Key.Plan.StartsWith(prefix, StringComparison.Ordinal) &&
                (record.Principal.Id == s.Key.Principal || record.Principal.Email is { } email &&
                    StringComparer.OrdinalIgnoreCase.Equals(email, s.Value.Email)) &&
                (record.Workspace is null || s.Value.Workspace == record.Workspace)).ToArray();
            var plan = known.Length == 1 ? known[0].Key.Plan : Derive(record.Plan, record.Workspace, null);
            return record with { Plan = plan };
        }
    }

    public PlanSnapshot Snapshot(string plan)
    {
        lock (_gate)
        {
            var seats = _seats.Where(s => s.Key.Plan == plan).ToDictionary(s => s.Key.Principal, s => s.Value);
            var calls = _calls.Where(c => c.Plan == plan).ToList();
            var telemetry = _telemetry.Where(t => t.Plan == plan).ToArray();
            // Derive telemetry seats only for unjoined usage. A late lane observation must not leave a phantom seat.
            var emails = seats.Values.Where(s => s.Email is not null).ToLookup(s => s.Email!, StringComparer.OrdinalIgnoreCase);
            foreach (var t in telemetry.Where(t => t.Disposition == "telemetry-only"))
            {
                var id = t.Principal.Id;
                if (id is null && t.Principal.Email is { } email)
                    id = emails[email].Count() == 1 ? emails[email].First().PrincipalId : email;
                calls.Add(new(t.At, plan, id, t.Principal.Email, t.Principal.Confidence, t.Workspace, null,
                    t.SessionId, t.CorrelationId, t.Project, t.AttributionSource, t.Model, t.Tokens, t.WeightedTokens,
                    [], 0, t.DurationMs ?? 0, "telemetry", t.Repository, t.ToolCalls));
            }
            // Tools are observations, never additional usage. Only attach counts to an identifiable call.
            var tools = telemetry.Where(t => t.ToolCalls > 0 && t.CorrelationId is not null)
                .ToLookup(t => t.CorrelationId);
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                if (call.Tokens is null || call.CorrelationId is null) continue;
                var count = tools[call.CorrelationId].Count(t => Within(plan, t.At, call.At));
                if (count > 0) calls[i] = call with { ToolCalls = count };
            }
            return new(seats.Values.ToArray(), calls.ToArray(), telemetry);
        }
    }

    public void Append(PlanEntry entry)
    {
        lock (_gate)
        {
            if (entry is PlanCall call)
            {
                if (call.PrincipalId is { } id && call.Confidence != "invalid" && call.Email is null)
                    call = call with { Email = _seats.GetValueOrDefault((call.Plan, id))?.Email };
                entry = Attribute(call);
            }
            else if (entry is PlanTelemetry t && MatchKey.For(t) is { } key)
            {
                if (_usageIds.TryGetValue(key, out var seen) && seen.Any(i => key.Correlation is null
                    ? _telemetry[i].At == t.At && _telemetry[i].Principal == t.Principal
                    : Within(t.Plan, _telemetry[i].At, t.At))) return;
                if (Lane(t, key) is { } lane) entry = Joined(t, _calls[lane]);
            }
            _store.Append(entry);
            Apply(entry);
        }
    }

    private bool Within(string plan, DateTimeOffset a, DateTimeOffset b) =>
        Math.Abs((a - b).TotalSeconds) <= (Settings(plan)?.Telemetry?.JoinWindowSeconds ?? 300);

    private int? Lane(PlanTelemetry t, MatchKey key)
    {
        if (!_laneIds.TryGetValue(key, out var indices)) return null;
        int? match = null;
        foreach (var i in indices)
        {
            var call = _calls[i];
            if (call.Joined || !Within(t.Plan, call.At, t.At)) continue;
            if (key.Correlation is null)
            {
                if (t.Principal.Id is { } id && call.PrincipalId is not null && call.PrincipalId != id) continue;
                if (t.Principal.Email is { } email && call.Email is not null &&
                    !StringComparer.OrdinalIgnoreCase.Equals(email, call.Email)) continue;
                if (t.Workspace is not null && call.Workspace is not null && t.Workspace != call.Workspace) continue;
                if (match is not null) return null; // No unambiguous fallback.
            }
            if (match is null || (call.At - t.At).Duration() < (_calls[match.Value].At - t.At).Duration()) match = i;
        }
        return match;
    }

    private static PlanTelemetry Joined(PlanTelemetry t, PlanCall lane) => t with
    {
        Disposition = "joined", Project = lane.Project, AttributionSource = lane.AttributionSource,
    };

    private (string Project, string Source) Mapping(string plan, string? session, string? repositoryProject = null)
    {
        if (session is not null) repositoryProject = _repositoryProjects.GetValueOrDefault((plan, session)) ?? repositoryProject;
        if (repositoryProject is not null) return (repositoryProject, "repository");
        if (session is not null && _sessions.TryGetValue(session, out var project)) return (project, "session");
        return ("unattributed", "unattributed");
    }

    private PlanCall Attribute(PlanCall call)
    {
        if (call.AttributionSource is "header" or "repository") return call;
        var (project, source) = Mapping(call.Plan, call.SessionId);
        return call with { Project = project, AttributionSource = source };
    }

    private PlanTelemetry Attribute(PlanTelemetry t)
    {
        if (t.AttributionSource is "header" or "repository") return t;
        var (project, source) = Mapping(t.Plan, t.SessionId, t.RepositoryProject);
        return t with { Project = project, AttributionSource = source };
    }

    private void MapSession(string session, string project, string? plan = null)
    {
        if (plan is null) _sessions[session] = project;
        else if (!_repositoryProjects.TryAdd((plan, session), project)) return;
        for (var i = 0; i < _calls.Count; i++)
            if (_calls[i].SessionId == session && (plan is null || _calls[i].Plan == plan))
                _calls[i] = Attribute(_calls[i]);
        for (var i = 0; i < _telemetry.Count; i++)
            if (_telemetry[i].SessionId == session && (plan is null || _telemetry[i].Plan == plan))
                _telemetry[i] = Attribute(_telemetry[i]);
    }

    private static void Index(Dictionary<MatchKey, List<int>> index, MatchKey key, int position)
    {
        if (!index.TryGetValue(key, out var entries)) index[key] = entries = [];
        entries.Add(position);
    }

    private void Join(int lane, int observation)
    {
        var t = _telemetry[observation];
        var call = _calls[lane];
        if (call.AttributionSource != "header" && t.RepositoryProject is { } project)
            call = call with { Project = project, AttributionSource = "repository" };
        _calls[lane] = call with { Repository = t.Repository ?? call.Repository, Joined = true, ToolCalls = t.ToolCalls };
        _telemetry[observation] = Joined(t, call);
    }

    // A telemetry event can precede the first verified call, before its plan type is knowable.
    // Rebind only matching pending observations; replay performs the same reconciliation.
    private void Reconcile(PlanCall call)
    {
        if (call.Confidence != "verified" || call.PrincipalId is null) return;
        var vendor = call.Plan.Split(':')[0] + ":";
        var changed = false;
        for (var i = 0; i < _telemetry.Count; i++)
        {
            var t = _telemetry[i];
            if (t.Plan == call.Plan || !t.Plan.StartsWith(vendor, StringComparison.Ordinal) || !t.Plan.EndsWith(":unknown", StringComparison.Ordinal)
                || (t.Workspace is not null && t.Workspace != call.Workspace)
                || (t.Principal.Id != call.PrincipalId && !(t.Principal.Id is null && t.Principal.Email is { } email &&
                    StringComparer.OrdinalIgnoreCase.Equals(email, call.Email)))) continue;
            _telemetry[i] = t with { Plan = call.Plan };
            if (t.SessionId is { } session && t.RepositoryProject is { } project) MapSession(session, project, call.Plan);
            changed = true;
        }
        if (!changed) return;
        _usageIds.Clear();
        for (var i = 0; i < _telemetry.Count; i++)
            if (MatchKey.For(_telemetry[i]) is { } key) Index(_usageIds, key, i);
    }

    private void Apply(PlanEntry entry)
    {
        if (entry is PlanSession mapping)
            MapSession(mapping.SessionId, mapping.Project);
        else if (entry is PlanCall call)
        {
            if (call.PrincipalId is { } id && (call.Confidence == "verified" ||
                PlanProfile.Load(_config, _config.Plans.Single(p => p.Profile == Settings(call.Plan)!.Profile)).Identity.CreateAssertedSeats && call.Confidence == "client-asserted"))
            {
                var key = (call.Plan, id);
                var previous = _seats.GetValueOrDefault(key);
                _seats[key] = new(id, call.Email ?? previous?.Email, call.Workspace, call.PlanType,
                    call.Tier ?? previous?.Tier, FirstSeen: previous?.FirstSeen is { } first && first < call.At ? first : call.At,
                    LastSeen: previous?.LastSeen is { } last && last > call.At ? last : call.At);
            }
            Reconcile(call);
            var lane = _calls.Count;
            _calls.Add(Attribute(call));
            if (call.Tokens is null) return;
            if (call.CorrelationId is not null) RegisterLane(new(call.Plan, call.CorrelationId), lane);
            if (call.SessionId is not null && call.Model is not null)
                RegisterLane(new(call.Plan, null, call.SessionId, call.Model, call.Tokens), lane);
        }
        else if (entry is PlanTelemetry t)
        {
            if (t.SessionId is { } session && t.RepositoryProject is { } project) MapSession(session, project, t.Plan);
            var observation = _telemetry.Count;
            _telemetry.Add(Attribute(t));
            if (MatchKey.For(t) is not { } key) return;
            Index(_usageIds, key, observation);
            if (Lane(t, key) is { } lane) Join(lane, observation);
            else if (t.Disposition == "joined") // Window changed since the entry was written.
                _telemetry[observation] = Attribute(t with
                {
                    Disposition = "telemetry-only", Project = "unattributed", AttributionSource = "unattributed",
                });
        }
    }

    private void RegisterLane(MatchKey key, int lane)
    {
        Index(_laneIds, key, lane);
        if (!_usageIds.TryGetValue(key, out var seen)) return;
        foreach (var i in seen)
        {
            var t = _telemetry[i];
            if (t.Disposition == "telemetry-only" && Lane(t, key) == lane)
            {
                Join(lane, i);
                break;
            }
        }
    }
}
