using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AIPlatform.Emulator;

// Append observations and mapping decisions in order. Replaying reconstructs both the seat directory
// and the first attribution of each call, even if a session is mapped to a different project later.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PlanCall), "call")]
[JsonDerivedType(typeof(PlanSession), "session")]
internal abstract record PlanEntry;
internal sealed record PlanSession(string SessionId, string Project) : PlanEntry;

internal sealed record PlanCall(DateTimeOffset At, string Plan, string? PrincipalId, string? Email, string Confidence,
    string? Workspace, string? PlanType, string? SessionId, string? CorrelationId, string Project, string AttributionSource,
    string? Model, PlanTokens? Tokens, decimal WeightedTokens, PlanQuota[] Quota, int Status, long LatencyMs) : PlanEntry;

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

internal sealed record PlanSnapshot(PlanSeat[] Seats, PlanCall[] Calls);

internal sealed class PlanLedger
{
    private readonly IPlanStore _store;
    private readonly object _gate = new();
    private readonly Dictionary<(string Plan, string Principal), PlanSeat> _seats = [];
    private readonly List<PlanCall> _calls = [];
    private readonly Dictionary<string, string> _sessions = [];

    public PlanLedger(EmulatorConfig config, IPlanStore store)
    {
        _store = store;
        foreach (var plan in config.Plans)
            foreach (var seat in plan.Seats ?? []) _seats.Add((plan.Id, seat.PrincipalId), seat);
        foreach (var entry in store.Read()) Apply(entry);
    }

    public PlanSnapshot Snapshot(string plan)
    {
        lock (_gate) return new(_seats.Where(s => s.Key.Plan == plan).Select(s => s.Value).ToArray(),
            _calls.Where(c => c.Plan == plan).ToArray());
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
            _store.Append(entry);
            Apply(entry);
        }
    }

    // Telemetry can supply the repository match between the explicit header and session fallback.
    private PlanCall Attribute(PlanCall call, string? repositoryProject = null)
    {
        if (call.AttributionSource == "header") return call;
        if (repositoryProject is not null) return call with { Project = repositoryProject, AttributionSource = "repository" };
        if (call.SessionId is { } id && _sessions.TryGetValue(id, out var project))
            return call with { Project = project, AttributionSource = "session" };
        return call;
    }

    private void Apply(PlanEntry entry)
    {
        if (entry is PlanSession mapping)
        {
            _sessions[mapping.SessionId] = mapping.Project;
            for (var i = 0; i < _calls.Count; i++)
                if (_calls[i].SessionId == mapping.SessionId && _calls[i].AttributionSource == "unattributed")
                    _calls[i] = Attribute(_calls[i]);
        }
        else if (entry is PlanCall call)
        {
            if (call.PrincipalId is { } id && call.Confidence != "invalid")
            {
                var key = (call.Plan, id);
                _seats[key] = new(id, _seats.GetValueOrDefault(key)?.Email ?? call.Email);
            }
            _calls.Add(call);
        }
    }
}
