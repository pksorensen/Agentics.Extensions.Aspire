using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Scaleway.Emulator;

/// <summary>An IAM API key as the emulator keeps it. Kept in full: the emulator has to recognise it, and nothing it
/// guards is real.</summary>
internal sealed class ScalewayKey
{
    public string Name { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public long TokensUsed { get; set; }
    /// <summary>Tokens used per model, what a user budget counts.</summary>
    public Dictionary<string, long> UsedByModel { get; set; } = new(StringComparer.Ordinal);
    public bool Revoked { get; set; }
    public int Requests { get; set; }
}

/// <summary>A failure the next matching requests get instead of an answer (<c>POST /_emulator/faults</c>).</summary>
/// <param name="Status">The HTTP status to answer.</param>
/// <param name="Model">Only requests for this model. Null: any.</param>
/// <param name="Type">The error <c>type</c>; default from the status.</param>
/// <param name="Message">The error <c>message</c>.</param>
/// <param name="Count">How many requests get it.</param>
/// <param name="RetryAfterSeconds">A <c>Retry-After</c> header (Scaleway documents none; for tests of a client).</param>
public sealed record ScalewayFault(int Status = 503, string? Model = null, string? Type = null, string? Message = null, int Count = 1, int? RetryAfterSeconds = null);

/// <summary>One request as the service received it: what a test asks "what did the platform send?".</summary>
public sealed record ScalewayRequest(
    DateTimeOffset At,
    string Path,
    string? ProjectInPath,
    string? KeyName,
    string? Model,
    int Status,
    IReadOnlyList<string> BodyMembers,
    string? Body,
    IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// The emulator's account: one Project, its IAM API keys, its user budgets per model, the Project's rate windows, injected
/// faults and every request it received. Usage per key persists to <c>{SCALEWAY_DATA_DIR}/state.json</c> when a data
/// directory is given.
/// </summary>
internal sealed partial class ScalewayState
{
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Regex AccessKeyShape = new("^SCW[A-Z0-9]{17}$", RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly string? _file;
    private readonly TimeProvider _time;
    private readonly List<ScalewayKey> _keys = [];
    private readonly Queue<DateTimeOffset> _requestWindow = new();
    private readonly Queue<(DateTimeOffset At, long Tokens)> _tokenWindow = new();
    private readonly List<ScalewayFault> _faults = [];
    private readonly List<ScalewayRequest> _requests = [];

    public ScalewayState(ScalewaySeed seed, string? dataDir, TimeProvider time)
    {
        _time = time;
        Behaviour = seed.Behaviour ?? new ScalewayBehaviour();
        Models = ScalewayCatalog.Build(Behaviour);
        ProjectId = seed.ProjectId;
        OrganizationId = seed.OrganizationId ?? seed.ProjectId;
        foreach (var admin in seed.AdminKeys ?? [])
        {
            if (string.IsNullOrWhiteSpace(admin.SecretKey)) throw new InvalidOperationException("A seeded admin key needs a secret key.");
            _admins.Add(admin);
        }
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            Directory.CreateDirectory(dataDir);
            _file = Path.Combine(dataDir, "state.json");
            Load();
        }
        foreach (var k in seed.Keys ?? []) SeedKey(k);
        Save();
    }

    public static ScalewayState FromConfiguration(IConfiguration configuration, TimeProvider time)
    {
        var json = configuration[ScalewayEmulatorExtensions.SeedKey];
        var seed = string.IsNullOrWhiteSpace(json)
            ? new ScalewaySeed()
            : JsonSerializer.Deserialize<ScalewaySeed>(json) ?? throw new InvalidOperationException($"{ScalewayEmulatorExtensions.SeedKey} is invalid.");
        return new ScalewayState(seed, configuration[ScalewayEmulatorExtensions.DataDirKey], time);
    }

    public ScalewayBehaviour Behaviour { get; private set; }
    public List<ScalewayModelSeed> Models { get; }
    public string? ProjectId { get; }
    public DateTimeOffset Now => _time.GetUtcNow();

    public IReadOnlyList<ScalewayKey> Keys { get { lock (_gate) return [.. _keys]; } }
    public IReadOnlyList<ScalewayFault> Faults { get { lock (_gate) return [.. _faults]; } }
    public IReadOnlyList<ScalewayRequest> Requests { get { lock (_gate) return [.. _requests]; } }

    public ScalewayModelSeed? Find(string? id) => id is null ? null : Models.FirstOrDefault(m => m.Id == id);

    public ScalewayKey? Authenticate(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return null;
        lock (_gate)
        {
            var key = _keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(k.SecretKey), Encoding.UTF8.GetBytes(presented)));
            if (key is { Revoked: false }) return key;
            return key is null ? AuthenticateMinted(presented) : null;
        }
    }

    // ---- the emulator's control plane ----

    public void SetAccount(bool? locked, int? requestsPerMinute, int? tokensPerMinute,
        IReadOnlyDictionary<string, long?>? userBudgets = null, IReadOnlyDictionary<string, string?>? reroutes = null,
        double? propagationSeconds = null, double? revocationLagSeconds = null, int? applicationQuota = null, int? apiKeyQuota = null)
    {
        lock (_gate)
        {
            var budgets = new Dictionary<string, long>(Behaviour.UserBudgets ?? new Dictionary<string, long>(), StringComparer.Ordinal);
            foreach (var (model, tokens) in userBudgets ?? new Dictionary<string, long?>())
                if (tokens is { } t) budgets[model] = t; else budgets.Remove(model);
            var routes = new Dictionary<string, string>(Behaviour.Reroutes ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            foreach (var (model, to) in reroutes ?? new Dictionary<string, string?>())
                if (to is { Length: > 0 } t) routes[model] = t; else routes.Remove(model);
            Behaviour = Behaviour with
            {
                Locked = locked ?? Behaviour.Locked,
                RequestsPerMinute = requestsPerMinute ?? Behaviour.RequestsPerMinute,
                TokensPerMinute = tokensPerMinute ?? Behaviour.TokensPerMinute,
                UserBudgets = budgets,
                Reroutes = routes,
                PropagationSeconds = propagationSeconds ?? Behaviour.PropagationSeconds,
                RevocationLagSeconds = revocationLagSeconds ?? Behaviour.RevocationLagSeconds,
                ApplicationQuota = applicationQuota ?? Behaviour.ApplicationQuota,
                ApiKeyQuota = apiKeyQuota ?? Behaviour.ApiKeyQuota,
            };
            if (requestsPerMinute is not null) _requestWindow.Clear();
            if (tokensPerMinute is not null) _tokenWindow.Clear();
        }
    }

    public bool SetKey(string name, bool? revoked, bool resetUsage)
    {
        lock (_gate)
        {
            var key = _keys.FirstOrDefault(k => k.Name == name);
            if (key is null) return false;
            if (revoked is { } r) key.Revoked = r;
            if (resetUsage) { key.TokensUsed = 0; key.UsedByModel.Clear(); }
            Save();
            return true;
        }
    }

    public void AddFault(ScalewayFault fault) { lock (_gate) _faults.Add(fault); }
    public void ClearFaults() { lock (_gate) _faults.Clear(); }
    public void ClearRequests() { lock (_gate) _requests.Clear(); }

    /// <summary>Takes the first fault that matches the model (or any model), counting it down.</summary>
    public ScalewayFault? TakeFault(string? model)
    {
        lock (_gate)
        {
            var at = _faults.FindIndex(f => f.Model is null || f.Model == model);
            if (at < 0) return null;
            var fault = _faults[at];
            if (fault.Count <= 1) _faults.RemoveAt(at);
            else _faults[at] = fault with { Count = fault.Count - 1 };
            return fault;
        }
    }

    // ---- limits ----

    /// <summary>The Project rate limits. Null when the request may go; otherwise which limit it hit.</summary>
    public string? Admit()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            while (_requestWindow.Count > 0 && now - _requestWindow.Peek() >= TimeSpan.FromMinutes(1)) _requestWindow.Dequeue();
            while (_tokenWindow.Count > 0 && now - _tokenWindow.Peek().At >= TimeSpan.FromMinutes(1)) _tokenWindow.Dequeue();
            if (Behaviour.RequestsPerMinute > 0 && _requestWindow.Count >= Behaviour.RequestsPerMinute) return "requests";
            if (Behaviour.TokensPerMinute > 0 && _tokenWindow.Sum(t => t.Tokens) >= Behaviour.TokensPerMinute) return "tokens";
            _requestWindow.Enqueue(now);
            return null;
        }
    }

    /// <summary>What the rate-limit headers say: limit and remaining requests and tokens this minute.</summary>
    public (int RequestLimit, int RequestsLeft, long TokenLimit, long TokensLeft) Window()
    {
        lock (_gate)
        {
            var requestLimit = Behaviour.RequestsPerMinute > 0 ? Behaviour.RequestsPerMinute : 600;
            long tokenLimit = Behaviour.TokensPerMinute > 0 ? Behaviour.TokensPerMinute : 1000000;
            return (requestLimit, Math.Max(0, requestLimit - _requestWindow.Count), tokenLimit, Math.Max(0, tokenLimit - _tokenWindow.Sum(t => t.Tokens)));
        }
    }

    /// <summary>The model's user budget is 0, or this key has used it (one value for every key, each counting its own).</summary>
    public bool BudgetSpent(ScalewayKey key, string model)
    {
        lock (_gate)
            return Behaviour.UserBudgets is { } budgets && budgets.TryGetValue(model, out var b)
                && (b == 0 || key.UsedByModel.GetValueOrDefault(model) >= b);
    }

    /// <summary>The model that answers for <paramref name="model"/>: itself, or the one it is rerouted to.</summary>
    public string AnsweredBy(string model)
    {
        lock (_gate) return Behaviour.Reroutes is { } r && r.TryGetValue(model, out var to) ? to : model;
    }

    public void Use(ScalewayKey key, string model, long tokens)
    {
        lock (_gate)
        {
            key.TokensUsed += tokens;
            key.UsedByModel[model] = key.UsedByModel.GetValueOrDefault(model) + tokens;
            _tokenWindow.Enqueue((_time.GetUtcNow(), tokens));
            Save();
        }
    }

    public void Count(ScalewayKey key) { lock (_gate) key.Requests++; }

    public void Record(ScalewayRequest request)
    {
        lock (_gate)
        {
            _requests.Add(request);
            if (_requests.Count > 1000) _requests.RemoveRange(0, 200);
        }
    }

    /// <summary>An access key in the shape Scaleway issues: <c>SCW</c> + 17 upper-case letters and digits.</summary>
    public static string NewAccessKey() => "SCW" + RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", 17);

    public static bool IsAccessKey(string? value) => value is not null && AccessKeyShape.IsMatch(value);

    // ---- persistence ----

    private void SeedKey(ScalewayKeySeed seed)
    {
        if (string.IsNullOrWhiteSpace(seed.Name) || string.IsNullOrWhiteSpace(seed.SecretKey))
            throw new InvalidOperationException("A seeded key needs a name and a secret key.");
        var existing = _keys.FirstOrDefault(k => k.Name == seed.Name);
        if (existing is null) _keys.Add(existing = new ScalewayKey { Name = seed.Name });
        existing.AccessKey = seed.AccessKey;
        existing.SecretKey = seed.SecretKey;
        // A seeded key exists when the emulator starts, whatever a test did to it in an earlier run.
        existing.Revoked = false;
    }

    private sealed record Persisted(List<PersistedKey> Keys);
    private sealed record PersistedKey(string Name, long TokensUsed, int Requests, Dictionary<string, long>? UsedByModel = null);

    private void Load()
    {
        if (_file is null || !File.Exists(_file)) return;
        Persisted? stored;
        try { stored = JsonSerializer.Deserialize<Persisted>(File.ReadAllText(_file), FileJson); }
        catch (JsonException) { return; }
        foreach (var k in stored?.Keys ?? [])
            _keys.Add(new ScalewayKey { Name = k.Name, TokensUsed = k.TokensUsed, Requests = k.Requests,
                UsedByModel = new(k.UsedByModel ?? [], StringComparer.Ordinal) });
    }

    private void Save()
    {
        if (_file is null) return;
        lock (_gate)
        {
            // Keys loaded from an earlier run but no longer seeded have no secret: they are not kept.
            var persisted = new Persisted(_keys.Where(k => k.SecretKey.Length > 0).Select(k => new PersistedKey(k.Name, k.TokensUsed, k.Requests, new(k.UsedByModel))).ToList());
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(persisted, FileJson));
            File.Move(temp, _file, overwrite: true);
        }
    }
}
