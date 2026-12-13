using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Hetzner.Emulator;

/// <summary>Token usage in one month on one model, in tokens. <see cref="Input"/> is the uncached part.</summary>
internal sealed class HetznerUsage
{
    public long Input { get; set; }
    public long Cached { get; set; }
    public long Output { get; set; }
}

/// <summary>An inference token, as the emulator keeps it. The key is kept in full: the emulator has to
/// recognise it, and nothing it guards is real.</summary>
internal sealed class HetznerToken
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public Dictionary<string, string> Labels { get; set; } = new(StringComparer.Ordinal);
    public string Key { get; set; } = "";
    public decimal CostCap { get; set; } = 10.00m;
    public DateTimeOffset Created { get; set; }
    public string? Scenario { get; set; }

    /// <summary>Month (<c>yyyy-MM</c>, UTC) → canonical model id → usage.</summary>
    public Dictionary<string, Dictionary<string, HetznerUsage>> Usage { get; set; } = new(StringComparer.Ordinal);

    [JsonIgnore] public string KeyPrefix => Key.Length >= 12 ? Key[..12] : Key;
}

/// <summary>A failure the next matching requests get instead of an answer (<c>POST /_emulator/faults</c>).</summary>
public sealed record HetznerFault(string Surface = "inference", int Status = 503, string? Model = null, string? Body = null,
    int Count = 1, int? RetryAfterSeconds = null);

/// <summary>
/// The emulator's account: its inference tokens and their usage, the management API tokens, the rate-limit
/// windows and injected faults. Persisted to <c>{HETZNER_DATA_DIR}/state.json</c> when a data directory is
/// given, in memory otherwise.
/// </summary>
internal sealed class HetznerState
{
    private const long FirstTokenId = 900_000_000_000_001;
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _file;
    private readonly TimeProvider _time;
    private readonly List<HetznerToken> _tokens = [];
    private readonly Dictionary<(long Token, string Model), Queue<DateTimeOffset>> _windows = [];
    private readonly List<HetznerFault> _faults = [];
    private long _nextId = FirstTokenId;

    public HetznerState(HetznerSeed seed, string? dataDir, TimeProvider time)
    {
        _time = time;
        Behaviour = seed.Behaviour ?? new HetznerBehaviour();
        ApiTokens = (seed.ApiTokens ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).ToHashSet(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            Directory.CreateDirectory(dataDir);
            _file = Path.Combine(dataDir, "state.json");
            Load();
        }
        foreach (var t in seed.Tokens ?? []) Seed(t);
        Save();
    }

    public static HetznerState FromConfiguration(IConfiguration configuration, TimeProvider time)
    {
        var json = configuration[HetznerEmulatorExtensions.SeedKey];
        var seed = string.IsNullOrWhiteSpace(json)
            ? new HetznerSeed()
            : JsonSerializer.Deserialize<HetznerSeed>(json) ?? throw new InvalidOperationException($"{HetznerEmulatorExtensions.SeedKey} is invalid.");
        var behaviour = seed.Behaviour ?? new HetznerBehaviour();
        if (configuration["HETZNER_SCENARIOS_DIR"] is { Length: > 0 } dir) behaviour = behaviour with { ScenarioDirectory = dir };
        return new HetznerState(seed with { Behaviour = behaviour }, configuration["HETZNER_DATA_DIR"], time);
    }

    public HetznerBehaviour Behaviour { get; }
    public IReadOnlySet<string> ApiTokens { get; }
    public DateTimeOffset Now => _time.GetUtcNow();
    public string Month => Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ tokens

    public IReadOnlyList<HetznerToken> Tokens { get { lock (_gate) return _tokens.ToList(); } }

    public HetznerToken? Find(long id) { lock (_gate) return _tokens.FirstOrDefault(t => t.Id == id); }

    /// <summary>The token a key belongs to, if it exists and has propagated.</summary>
    public HetznerToken? Authenticate(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        lock (_gate)
        {
            var token = _tokens.FirstOrDefault(t => CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(t.Key), System.Text.Encoding.UTF8.GetBytes(key)));
            if (token is null) return null;
            return Now - token.Created < TimeSpan.FromMilliseconds(Behaviour.PropagationDelayMs) ? null : token;
        }
    }

    public bool NameTaken(string name, long? except = null)
    {
        lock (_gate) return _tokens.Any(t => t.Name == name && t.Id != except);
    }

    public int Count { get { lock (_gate) return _tokens.Count; } }

    /// <summary>Creates a token. The caller has validated the input and checked the limit.</summary>
    public HetznerToken Create(string name, IDictionary<string, string>? labels, decimal costCap, string? key = null, string? scenario = null)
    {
        lock (_gate)
        {
            var token = new HetznerToken
            {
                Id = _nextId++,
                Name = name,
                Labels = new Dictionary<string, string>(labels ?? new Dictionary<string, string>(), StringComparer.Ordinal),
                Key = key ?? NewKey(),
                CostCap = costCap,
                Created = TruncateToSecond(Now),
                Scenario = scenario,
            };
            _tokens.Add(token);
            Save();
            return token;
        }
    }

    public void Update(HetznerToken token, string? name, IDictionary<string, string>? labels, decimal? costCap)
    {
        lock (_gate)
        {
            if (name is not null) token.Name = name;
            if (labels is not null) token.Labels = new Dictionary<string, string>(labels, StringComparer.Ordinal);
            if (costCap is { } cap) token.CostCap = cap;
            Save();
        }
    }

    public bool Delete(long id)
    {
        lock (_gate)
        {
            var removed = _tokens.RemoveAll(t => t.Id == id) > 0;
            if (removed) Save();
            return removed;
        }
    }

    /// <summary>A key in Hetzner's format: <c>hit_</c> and 48 letters and digits, 52 characters.</summary>
    public static string NewKey() => "hit_" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 48);

    private void Seed(HetznerTokenSeed seed)
    {
        lock (_gate)
        {
            if (_tokens.FirstOrDefault(t => t.Name == seed.Name) is { } existing)
            {
                existing.Key = seed.Key;
                existing.CostCap = seed.CostCap;
                existing.Scenario = seed.Scenario;
                if (seed.Labels is not null) existing.Labels = new Dictionary<string, string>(seed.Labels, StringComparer.Ordinal);
                return;
            }
            var token = Create(seed.Name, seed.Labels?.ToDictionary(), seed.CostCap, seed.Key, seed.Scenario);
            // A seeded token exists from before the run: it never waits for propagation.
            token.Created = DateTimeOffset.UnixEpoch.AddSeconds(Math.Max(0, Now.ToUnixTimeSeconds() - 86_400));
        }
    }

    // ------------------------------------------------------------------ usage

    /// <summary>The token's cost in the current UTC month, net, unrounded.</summary>
    public decimal MonthCost(HetznerToken token)
    {
        lock (_gate)
        {
            if (!token.Usage.TryGetValue(Month, out var models)) return 0m;
            return models.Sum(m => HetznerCatalog.Find(m.Key) is { } model ? LineCosts(model, m.Value).Sum() : 0m);
        }
    }

    /// <summary>The token's usage of one model this month, or zeros.</summary>
    public HetznerUsage MonthUsage(HetznerToken token, HetznerModel model)
    {
        lock (_gate)
        {
            var u = token.Usage.TryGetValue(Month, out var models) && models.TryGetValue(model.Name, out var usage) ? usage : new HetznerUsage();
            return new HetznerUsage { Input = u.Input, Cached = u.Cached, Output = u.Output };
        }
    }

    /// <summary>Input, cached and output cost of a usage row, unrounded.</summary>
    public static decimal[] LineCosts(HetznerModel model, HetznerUsage usage) =>
    [
        HetznerCatalog.Cost(usage.Input, model.InputPrice),
        HetznerCatalog.Cost(usage.Cached, model.CachedPrice ?? 0m),
        HetznerCatalog.Cost(usage.Output, model.OutputPrice ?? 0m),
    ];

    public void Record(HetznerToken token, HetznerModel model, long input, long cached, long output)
    {
        lock (_gate)
        {
            if (!token.Usage.TryGetValue(Month, out var models))
                token.Usage[Month] = models = new Dictionary<string, HetznerUsage>(StringComparer.Ordinal);
            if (!models.TryGetValue(model.Name, out var usage)) models[model.Name] = usage = new HetznerUsage();
            usage.Input += input;
            usage.Cached += cached;
            usage.Output += output;
            Save();
        }
    }

    // ------------------------------------------------------------------ rate limit

    /// <summary>Counts a request against the token's per-model minute. Null when it may proceed, otherwise
    /// the seconds until the oldest request in the window leaves it.</summary>
    public int? Admit(HetznerToken token, HetznerModel model)
    {
        lock (_gate)
        {
            var now = Now;
            var key = (token.Id, model.Name);
            if (!_windows.TryGetValue(key, out var window)) _windows[key] = window = new Queue<DateTimeOffset>();
            while (window.Count > 0 && now - window.Peek() >= TimeSpan.FromMinutes(1)) window.Dequeue();
            if (window.Count >= Behaviour.RequestsPerMinute)
                return Math.Max(1, (int)Math.Ceiling((window.Peek().AddMinutes(1) - now).TotalSeconds));
            window.Enqueue(now);
            return null;
        }
    }

    // ------------------------------------------------------------------ faults

    public void AddFault(HetznerFault fault) { lock (_gate) _faults.Add(fault); }

    public void ClearFaults() { lock (_gate) _faults.Clear(); }

    public IReadOnlyList<HetznerFault> Faults { get { lock (_gate) return _faults.ToList(); } }

    /// <summary>Takes the first fault that matches, counting it down.</summary>
    public HetznerFault? TakeFault(string surface, string? model)
    {
        lock (_gate)
        {
            var index = _faults.FindIndex(f => f.Surface == surface && (f.Model is null || f.Model == model));
            if (index < 0) return null;
            var fault = _faults[index];
            if (fault.Count <= 1) _faults.RemoveAt(index);
            else _faults[index] = fault with { Count = fault.Count - 1 };
            return fault;
        }
    }

    // ------------------------------------------------------------------ persistence

    private sealed record StateFile(long NextId, List<HetznerToken> Tokens);

    private void Load()
    {
        if (_file is null || !File.Exists(_file)) return;
        var state = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(_file), FileJson);
        if (state is null) return;
        _tokens.AddRange(state.Tokens);
        _nextId = Math.Max(state.NextId, _tokens.Count == 0 ? FirstTokenId : _tokens.Max(t => t.Id) + 1);
    }

    private void Save()
    {
        if (_file is null) return;
        lock (_gate)
        {
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new StateFile(_nextId, _tokens), FileJson));
            File.Move(temp, _file, overwrite: true);
        }
    }

    private static DateTimeOffset TruncateToSecond(DateTimeOffset t) => DateTimeOffset.FromUnixTimeSeconds(t.ToUnixTimeSeconds());
}
