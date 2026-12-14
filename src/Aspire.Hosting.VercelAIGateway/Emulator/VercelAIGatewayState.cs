using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.VercelAIGateway.Emulator;

/// <summary>An AI Gateway key as the emulator keeps it. The key is kept in full: the emulator has to recognise it,
/// and nothing it guards is real.</summary>
internal sealed class VercelAIGatewayKey
{
    /// <summary>The account API's id (<c>GET /v1/api-keys</c>).</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
    public decimal? BudgetUsd { get; set; }
    public decimal SpentUsd { get; set; }
    public bool Revoked { get; set; }
    public int Requests { get; set; }
    /// <summary>Minted through the account API (not seeded).</summary>
    public bool Minted { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>When a minted key starts to work (<see cref="VercelAIGatewayBehaviour.KeyActivationDelayMs"/>).</summary>
    public DateTimeOffset ActiveAt { get; set; }
    /// <summary>Deleted through the account API: gone from the list at once, refused from this moment on
    /// (<see cref="VercelAIGatewayBehaviour.KeyRevocationDelayMs"/> after the delete).</summary>
    public DateTimeOffset? RefusedFrom { get; set; }
    public string RefreshPeriod { get; set; } = "none";
    /// <summary><c>quota.active</c>: false switches off the budget, not the key (measured).</summary>
    public bool QuotaActive { get; set; } = true;

    public string Prefix => Key.Length >= 12 ? Key[..12] : Key;
    public bool Deleted => RefusedFrom is not null;
}

/// <summary>A failure the next matching requests get instead of an answer (<c>POST /_emulator/faults</c>).</summary>
/// <param name="Status">The HTTP status to answer.</param>
/// <param name="Model">Only requests for this model id (the requested or steered one). Null: any.</param>
/// <param name="Type">The error <c>type</c>; default from the status.</param>
/// <param name="Message">The error <c>message</c>.</param>
/// <param name="Count">How many requests get it.</param>
/// <param name="RetryAfterSeconds">A <c>Retry-After</c> header.</param>
public sealed record VercelAIGatewayFault(int Status = 503, string? Model = null, string? Type = null, string? Message = null, int Count = 1, int? RetryAfterSeconds = null);

/// <summary>One inference request as the gateway received it: what a test asks "did the caller's steering or
/// attribution reach the gateway?".</summary>
public sealed record VercelAIGatewayRequest(
    DateTimeOffset At,
    string Path,
    string? KeyName,
    string? BodyModel,
    string? ModelHeader,
    IReadOnlyList<string> FallbackModels,
    string? ServedModel,
    int Status,
    string? ReportingUser,
    string? ReportingTags,
    string? BodyUser,
    IReadOnlyDictionary<string, string> Headers,
    string? GatewayOptions);

/// <summary>A generation the gateway billed: what <c>GET /v1/generation?id=</c> reads back.</summary>
internal sealed record VercelAIGatewayGeneration(
    string Id, DateTimeOffset At, string Model, string Provider, string KeyName, bool Streamed,
    long Input, long Output, decimal MarketCost, decimal Surcharge, string? ReportingUser, string? ReportingTags);

/// <summary>Spend per <c>ai-reporting-user</c>, for the spend report.</summary>
internal sealed class VercelAIGatewaySpend
{
    public decimal CostUsd { get; set; }
    public long Input { get; set; }
    public long Output { get; set; }
    public int Requests { get; set; }
}

/// <summary>
/// The emulator's account: one team's credit, its keys and their budgets, the per-model rate windows, injected faults,
/// the generations it billed and every inference request it received. Spend persists to
/// <c>{VERCEL_AI_GATEWAY_DATA_DIR}/state.json</c> when a data directory is given.
/// </summary>
internal sealed class VercelAIGatewayState
{
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private readonly object _gate = new();
    private readonly string? _file;
    private readonly TimeProvider _time;
    private readonly List<VercelAIGatewayKey> _keys = [];
    private readonly Dictionary<string, Queue<DateTimeOffset>> _windows = new(StringComparer.Ordinal);
    private readonly List<VercelAIGatewayFault> _faults = [];
    private readonly Dictionary<string, VercelAIGatewayGeneration> _generations = new(StringComparer.Ordinal);
    private readonly List<VercelAIGatewayRequest> _requests = [];
    private readonly Dictionary<string, VercelAIGatewaySpend> _spendByUser = new(StringComparer.Ordinal);
    private decimal _granted;
    private decimal _totalUsed;

    public VercelAIGatewayState(VercelAIGatewaySeed seed, string? dataDir, TimeProvider time)
    {
        _time = time;
        AccountToken = string.IsNullOrEmpty(seed.AccountToken) ? null : seed.AccountToken;
        TeamId = seed.TeamId;
        Behaviour = seed.Behaviour ?? new VercelAIGatewayBehaviour();
        Catalogue = VercelAIGatewayCatalog.Build(Behaviour);
        _granted = Behaviour.BalanceUsd;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            Directory.CreateDirectory(dataDir);
            _file = Path.Combine(dataDir, "state.json");
            Load();
        }
        foreach (var k in seed.Keys ?? []) SeedKey(k);
        Save();
    }

    public static VercelAIGatewayState FromConfiguration(IConfiguration configuration, TimeProvider time)
    {
        var json = configuration[VercelAIGatewayEmulatorExtensions.SeedKey];
        var seed = string.IsNullOrWhiteSpace(json)
            ? new VercelAIGatewaySeed()
            : JsonSerializer.Deserialize<VercelAIGatewaySeed>(json) ?? throw new InvalidOperationException($"{VercelAIGatewayEmulatorExtensions.SeedKey} is invalid.");
        return new VercelAIGatewayState(seed, configuration[VercelAIGatewayEmulatorExtensions.DataDirKey], time);
    }

    public VercelAIGatewayBehaviour Behaviour { get; private set; }
    public string? AccountToken { get; }
    public string TeamId { get; }
    public List<VercelAIGatewayModelSeed> Catalogue { get; private set; }
    public DateTimeOffset Now => _time.GetUtcNow();

    public decimal Balance { get { lock (_gate) return _granted - _totalUsed; } }
    public decimal TotalUsed { get { lock (_gate) return _totalUsed; } }
    public IReadOnlyList<VercelAIGatewayKey> Keys { get { lock (_gate) return [.. _keys]; } }
    public IReadOnlyList<VercelAIGatewayFault> Faults { get { lock (_gate) return [.. _faults]; } }
    public IReadOnlyList<VercelAIGatewayRequest> Requests { get { lock (_gate) return [.. _requests]; } }

    public VercelAIGatewayModelSeed? Find(string? id) => id is null ? null : Catalogue.FirstOrDefault(m => m.Id == id);

    /// <summary>The model is restricted to paid plans and the account is on the free tier.</summary>
    public bool Restricted(VercelAIGatewayModelSeed model) => model.PaidOnly && Behaviour.FreeTier;

    public VercelAIGatewayKey? Authenticate(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return null;
        lock (_gate)
        {
            var key = _keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(k.Key), System.Text.Encoding.UTF8.GetBytes(presented)));
            var now = _time.GetUtcNow();
            if (key is null || key.Revoked || now < key.ActiveAt || key.RefusedFrom is { } from && now >= from) return null;
            return key;
        }
    }

    // ---- account and keys (the emulator's control plane) ----

    public void SetAccount(decimal? balance, bool? freeTier, bool? spendReport, int? requestsPerMinute)
    {
        lock (_gate)
        {
            if (balance is { } b) _granted = b + _totalUsed;
            Behaviour = Behaviour with
            {
                FreeTier = freeTier ?? Behaviour.FreeTier,
                SpendReport = spendReport ?? Behaviour.SpendReport,
                RequestsPerMinutePerModel = requestsPerMinute ?? Behaviour.RequestsPerMinutePerModel,
            };
            if (requestsPerMinute is not null) _windows.Clear();
            Save();
        }
    }

    public bool SetKey(string name, decimal? budget, bool clearBudget, bool? revoked, bool resetSpend)
    {
        lock (_gate)
        {
            var key = _keys.FirstOrDefault(k => k.Name == name);
            if (key is null) return false;
            if (clearBudget) key.BudgetUsd = null;
            else if (budget is not null) key.BudgetUsd = budget;
            if (revoked is { } r) key.Revoked = r;
            if (resetSpend) key.SpentUsd = 0;
            Save();
            return true;
        }
    }

    // ---- the account API (/v1/api-keys): keys the platform mints ----

    /// <summary>The account token, compared in fixed time.</summary>
    public bool AccountTokenMatches(string? presented) =>
        AccountToken is not null && presented is not null
        && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(AccountToken), System.Text.Encoding.UTF8.GetBytes(presented));

    /// <summary>The keys the account API lists: every key not deleted, seeded ones included.</summary>
    public IReadOnlyList<VercelAIGatewayKey> ListedKeys { get { lock (_gate) return _keys.Where(k => !k.Deleted).ToList(); } }

    public VercelAIGatewayKey Mint(string name, decimal? limit, string refreshPeriod)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var key = new VercelAIGatewayKey
            {
                Id = NewKeyId(), Name = name, Key = NewKey(), BudgetUsd = limit, RefreshPeriod = refreshPeriod, Minted = true,
                CreatedAt = now, ActiveAt = now.AddMilliseconds(Behaviour.KeyActivationDelayMs),
            };
            _keys.Add(key);
            Save();
            return key;
        }
    }

    public VercelAIGatewayKey? FindListed(string id) { lock (_gate) return _keys.FirstOrDefault(k => k.Id == id && !k.Deleted); }

    /// <summary>Gone from the list at once; refused after <see cref="VercelAIGatewayBehaviour.KeyRevocationDelayMs"/>.</summary>
    public bool Delete(string id)
    {
        lock (_gate)
        {
            var key = _keys.FirstOrDefault(k => k.Id == id && !k.Deleted);
            if (key is null) return false;
            key.RefusedFrom = _time.GetUtcNow().AddMilliseconds(Behaviour.KeyRevocationDelayMs);
            Save();
            return true;
        }
    }

    public void SetQuota(VercelAIGatewayKey key, decimal? limit, string? refreshPeriod, bool? active)
    {
        lock (_gate)
        {
            if (limit is not null) key.BudgetUsd = limit;
            if (refreshPeriod is not null) key.RefreshPeriod = refreshPeriod;
            if (active is not null) key.QuotaActive = active.Value;
            Save();
        }
    }

    public void Rename(VercelAIGatewayKey key, string name) { lock (_gate) { key.Name = name; Save(); } }

    /// <summary>An id in the account API's shape (opaque, 24 characters).</summary>
    private static string NewKeyId() => RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 24);

    public void AddFault(VercelAIGatewayFault fault) { lock (_gate) _faults.Add(fault); }
    public void ClearFaults() { lock (_gate) _faults.Clear(); }
    public void ClearRequests() { lock (_gate) _requests.Clear(); }

    /// <summary>Takes the first fault that matches one of these models (or any model), counting it down.</summary>
    public VercelAIGatewayFault? TakeFault(IEnumerable<string?> models)
    {
        lock (_gate)
        {
            var names = models.Where(m => m is not null).ToHashSet(StringComparer.Ordinal);
            var at = _faults.FindIndex(f => f.Model is null || names.Contains(f.Model));
            if (at < 0) return null;
            var fault = _faults[at];
            if (fault.Count <= 1) _faults.RemoveAt(at);
            else _faults[at] = fault with { Count = fault.Count - 1 };
            return fault;
        }
    }

    // ---- limits ----

    /// <summary>The free tier's rate limit: requests per model per minute, account-wide. Null when the request may go;
    /// otherwise the seconds until the oldest request in the window leaves it (the <c>Retry-After</c>).</summary>
    public int? Admit(string model)
    {
        var limit = Behaviour.RequestsPerMinutePerModel;
        if (limit <= 0) return null;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!_windows.TryGetValue(model, out var window)) _windows[model] = window = new Queue<DateTimeOffset>();
            while (window.Count > 0 && now - window.Peek() >= TimeSpan.FromMinutes(1)) window.Dequeue();
            if (window.Count >= limit)
                return Math.Max(1, (int)Math.Ceiling((window.Peek() + TimeSpan.FromMinutes(1) - now).TotalSeconds));
            window.Enqueue(now);
            return null;
        }
    }

    // ---- billing ----

    public void Bill(VercelAIGatewayKey key, VercelAIGatewayGeneration generation)
    {
        lock (_gate)
        {
            var cost = generation.MarketCost + generation.Surcharge;
            _totalUsed += cost;
            key.SpentUsd += cost;
            _generations[generation.Id] = generation;
            if (_generations.Count > 2000)
                foreach (var old in _generations.Values.OrderBy(g => g.At).Take(500).ToList()) _generations.Remove(old.Id);
            if (generation.ReportingUser is { } user)
            {
                if (!_spendByUser.TryGetValue(user, out var spend)) _spendByUser[user] = spend = new VercelAIGatewaySpend();
                spend.CostUsd += cost;
                spend.Input += generation.Input;
                spend.Output += generation.Output;
                spend.Requests++;
            }
            Save();
        }
    }

    public void Count(VercelAIGatewayKey key) { lock (_gate) key.Requests++; }

    public VercelAIGatewayGeneration? Generation(string id) { lock (_gate) return _generations.GetValueOrDefault(id); }

    public IReadOnlyList<VercelAIGatewayGeneration> Generations { get { lock (_gate) return [.. _generations.Values.OrderBy(g => g.At)]; } }

    public IReadOnlyDictionary<string, VercelAIGatewaySpend> SpendByUser
    {
        get { lock (_gate) return _spendByUser.ToDictionary(kv => kv.Key, kv => new VercelAIGatewaySpend { CostUsd = kv.Value.CostUsd, Input = kv.Value.Input, Output = kv.Value.Output, Requests = kv.Value.Requests }); }
    }

    public void Record(VercelAIGatewayRequest request)
    {
        lock (_gate)
        {
            _requests.Add(request);
            if (_requests.Count > 1000) _requests.RemoveRange(0, 200);
        }
    }

    /// <summary>A generation id: <c>gen_</c> + a 26-character ULID-like value, as measured (<c>gen_01…</c>).</summary>
    public static string NewGenerationId() => "gen_01" + RandomNumberGenerator.GetString(Crockford, 24);

    /// <summary>A key in the shape the platform scrubs: <c>vck_</c> + 48 characters.</summary>
    public static string NewKey() => "vck_" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 48);

    // ---- persistence ----

    private void SeedKey(VercelAIGatewayKeySeed seed)
    {
        if (string.IsNullOrWhiteSpace(seed.Name) || string.IsNullOrWhiteSpace(seed.Key))
            throw new InvalidOperationException("A seeded key needs a name and a key.");
        var existing = _keys.FirstOrDefault(k => k.Name == seed.Name && !k.Minted);
        if (existing is null) _keys.Add(existing = new VercelAIGatewayKey { Name = seed.Name, CreatedAt = _time.GetUtcNow() });
        // A stable id per seeded name, so the account API lists the same key across runs.
        existing.Id = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("seeded\n" + seed.Name)))[..24];
        existing.RefusedFrom = null;
        existing.Key = seed.Key;
        existing.BudgetUsd = seed.BudgetUsd;
        // A seeded key exists when the emulator starts, whatever a test did to it in an earlier run.
        existing.Revoked = false;
    }

    private sealed record Persisted(decimal TotalUsedUsd, decimal GrantedUsd, decimal SeededBalanceUsd, List<PersistedKey> Keys, Dictionary<string, VercelAIGatewaySpend> SpendByUser);
    /// <summary>A seeded key is kept without its value (the seed brings it); a minted one with its value, its id and its
    /// budget, so the platform's keys outlive an emulator restart as they would at Vercel. Deleted keys are not kept.</summary>
    private sealed record PersistedKey(string Name, decimal SpentUsd, bool Revoked, int Requests,
        string? Id = null, string? Key = null, decimal? BudgetUsd = null, DateTimeOffset? CreatedAt = null, string? RefreshPeriod = null, bool QuotaActive = true);

    private void Load()
    {
        if (_file is null || !File.Exists(_file)) return;
        Persisted? stored;
        try { stored = JsonSerializer.Deserialize<Persisted>(File.ReadAllText(_file), FileJson); }
        catch (JsonException) { return; }
        if (stored is null) return;
        _totalUsed = stored.TotalUsedUsd;
        // A changed seed balance starts over from the new one; the same seed keeps any top-up made since.
        _granted = stored.SeededBalanceUsd == Behaviour.BalanceUsd ? stored.GrantedUsd : Behaviour.BalanceUsd + stored.TotalUsedUsd;
        foreach (var k in stored.Keys ?? [])
            _keys.Add(new VercelAIGatewayKey
            {
                Name = k.Name, SpentUsd = k.SpentUsd, Revoked = k.Revoked, Requests = k.Requests,
                Minted = k.Key is not null, Id = k.Id ?? "", Key = k.Key ?? "", BudgetUsd = k.BudgetUsd,
                CreatedAt = k.CreatedAt ?? _time.GetUtcNow(), ActiveAt = k.CreatedAt ?? _time.GetUtcNow(),
                RefreshPeriod = k.RefreshPeriod ?? "none", QuotaActive = k.QuotaActive,
            });
        foreach (var (user, spend) in stored.SpendByUser ?? []) _spendByUser[user] = spend;
    }

    private void Save()
    {
        if (_file is null) return;
        lock (_gate)
        {
            // Keys loaded from an earlier run but no longer seeded have no key value: they are not kept.
            var persisted = new Persisted(_totalUsed, _granted, Behaviour.BalanceUsd,
                _keys.Where(k => k.Key.Length > 0 && !k.Deleted).Select(k => k.Minted
                    ? new PersistedKey(k.Name, k.SpentUsd, k.Revoked, k.Requests, k.Id, k.Key, k.BudgetUsd, k.CreatedAt, k.RefreshPeriod, k.QuotaActive)
                    : new PersistedKey(k.Name, k.SpentUsd, k.Revoked, k.Requests)).ToList(),
                new Dictionary<string, VercelAIGatewaySpend>(_spendByUser, StringComparer.Ordinal));
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(persisted, FileJson));
            File.Move(temp, _file, overwrite: true);
        }
    }
}
