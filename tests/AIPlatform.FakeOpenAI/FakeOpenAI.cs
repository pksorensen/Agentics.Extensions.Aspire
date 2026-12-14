using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeOpenAI;

/// <summary>A model the organisation can reach: the dated snapshot an alias answers with, and the organisation's
/// own limits, which a project limit cannot exceed.</summary>
public sealed record FakeOpenAIModel(string Snapshot, long TokensPerMinute = 2_000_000, long RequestsPerMinute = 5_000, bool Embedding = false, bool Reasoning = false);

public sealed class FakeOpenAIServiceAccount
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Role { get; set; } = "member";
    public long CreatedAt { get; set; }
}

public sealed class FakeOpenAIKey
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string ServiceAccountId { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? ExpiresAt { get; set; }
    public List<string>? Scopes { get; set; }
    /// <summary>The key's monthly hard spend limit in US cents (<c>spend_limit.threshold_amount</c>), or null.</summary>
    public long? SpendLimitCents { get; set; }
    /// <summary>What the key has cost this month, in millionths of a US dollar.</summary>
    public long SpentMicroUsd { get; set; }
    /// <summary>Deleted: kept for <c>include_disabled=true</c> lookups with status <c>inactive</c>.</summary>
    public long? DeletedAt { get; set; }
    public bool Enforcing => SpendLimitCents is { } cents && SpentMicroUsd >= cents * 10_000;
}

public sealed class FakeOpenAIProject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? ArchivedAt { get; set; }
    /// <summary>Fixed when the project is created.</summary>
    public string? Residency { get; set; }
    /// <summary><c>allow_list</c>, <c>deny_list</c> or null (no policy: every model of the organisation).</summary>
    public string? PermissionsMode { get; set; }
    public List<string> PermissionModels { get; set; } = [];
    /// <summary>model → tokens per minute, requests per minute.</summary>
    public ConcurrentDictionary<string, long[]> RateLimits { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, FakeOpenAIServiceAccount> ServiceAccounts { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, FakeOpenAIKey> Keys { get; } = new(StringComparer.Ordinal);
    /// <summary>Deleted keys, as <c>include_disabled=true</c> still shows them.</summary>
    public ConcurrentDictionary<string, FakeOpenAIKey> DeletedKeys { get; } = new(StringComparer.Ordinal);
    internal List<(DateTimeOffset At, string Model, long Tokens)> Window { get; } = [];

    public bool Allows(string model) => PermissionsMode switch
    {
        "allow_list" => PermissionModels.Contains(model),
        "deny_list" => !PermissionModels.Contains(model),
        _ => true,
    };
}

/// <summary>One metered request, as the usage API later reports it.</summary>
public sealed record FakeOpenAIUsage(DateTimeOffset At, string Api, string ProjectId, string KeyId, string Model, long Input, long Cached, long Output);

/// <summary>What a data-plane request looked like when it arrived, for tests and the probe.</summary>
public sealed record FakeOpenAISeen(string Path, Dictionary<string, string> Headers, byte[] Body);

public sealed class FakeOpenAIState
{
    public string AdminKey { get; set; } = "sk-admin-fake";
    /// <summary>A project key outside any service account (mode A). Null: only service-account keys work.</summary>
    public string? SharedKey { get; set; }
    public string Organization { get; set; } = "org-fake0tangkraft";
    /// <summary>How long <c>POST /organization/projects</c> takes: a window for concurrent creators.</summary>
    public TimeSpan ProjectCreateDelay { get; set; } = TimeSpan.Zero;
    /// <summary>How long a request takes to show in the usage API. The real figure is not published.</summary>
    public TimeSpan UsageLag { get; set; } = TimeSpan.Zero;
    /// <summary>Cached input tokens reported per request (at most the request's input).</summary>
    public long CachedTokens { get; set; }
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>What every token costs, for spend limits and <c>/organization/costs</c>. Not a real price.</summary>
    public decimal UsdPerMillionTokens { get; set; } = 2.00m;
    /// <summary>The organisation is out of prepaid credit: every request is a 429 <c>insufficient_quota</c>.</summary>
    public bool OrganizationOutOfCredit { get; set; }
    /// <summary>Hostile: error bodies echo the presented key in full, and a response header carries a masked copy.
    /// The real provider masks (first 8, asterisks, last 4); this checks the platform never relies on that.</summary>
    public bool EchoKeys { get; set; }
    /// <summary>Requests per key that must fail with 401 before a minted key works (propagation delay). 0 = at once.</summary>
    public int PropagationFailures { get; set; }
    internal ConcurrentDictionary<string, int> Propagation { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, FakeOpenAIModel> Models { get; } = new(StringComparer.Ordinal)
    {
        ["gpt-5-mini"] = new("gpt-5-mini-2025-08-07", Reasoning: true),
        ["gpt-5.1"] = new("gpt-5.1-2025-11-13", Reasoning: true),
        ["text-embedding-3-small"] = new("text-embedding-3-small", Embedding: true),
    };

    public ConcurrentDictionary<string, FakeOpenAIProject> Projects { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<FakeOpenAIUsage> Usage { get; } = new();
    public ConcurrentQueue<FakeOpenAISeen> Seen { get; } = new();
    public ConcurrentQueue<string> AdminCalls { get; } = new();
    /// <summary>Service accounts the list does not show yet (measured: OpenAI's lists lag a create by seconds).</summary>
    public ConcurrentDictionary<string, bool> ListLag { get; } = new(StringComparer.Ordinal);
    public FakeOpenAISeen? Last => Seen.LastOrDefault();

    public IEnumerable<FakeOpenAIProject> Active => Projects.Values.Where(p => p.ArchivedAt is null);
    public IEnumerable<(FakeOpenAIProject Project, FakeOpenAIKey Key)> AllKeys => Projects.Values.SelectMany(p => p.Keys.Values.Select(k => (p, k)));
}

/// <summary>
/// The provider's HTTP surface, in one app, as the real one sits under one <c>/v1</c> base.
/// <para>
/// <b>Admin API</b> (<c>Authorization: Bearer {admin key}</c>), shapes taken on 2026-12-13 from
/// https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/projects.md
/// and https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/usage.md :
/// <c>POST|GET /v1/organization/projects</c>, <c>GET|POST /projects/{p}</c>, <c>POST /projects/{p}/archive</c>
/// (there is no delete and no unarchive), <c>GET|POST|DELETE /projects/{p}/model_permissions</c>,
/// <c>GET /projects/{p}/rate_limits</c>, <c>POST /projects/{p}/rate_limits/{id}</c>,
/// <c>POST|GET /projects/{p}/service_accounts</c>, <c>GET|DELETE /projects/{p}/service_accounts/{sa}</c>,
/// <c>POST /projects/{p}/service_accounts/{sa}/api_keys</c>, <c>GET /projects/{p}/api_keys</c>,
/// <c>GET|DELETE /projects/{p}/api_keys/{k}</c>, <c>GET /v1/organization/usage/completions|embeddings</c>.
/// </para>
/// <para>
/// What the reference does not state is this fake's own choice and is marked "not from the reference" below:
/// the body of an admin 4xx, that a project limit above the organisation's is refused, that an empty allowlist
/// allows nothing, that deleting a service account deletes its keys, and how soon usage shows.
/// </para>
/// <para>
/// <b>Data plane</b>: <c>POST /v1/chat/completions</c>, <c>/v1/responses</c>, <c>/v1/embeddings</c>,
/// <c>GET /v1/models</c>, by a live service-account key in <c>Authorization: Bearer</c> only. There is no
/// <c>/v1/messages</c>. <c>GET /fake/requests/last</c> (admin key) shows the last data-plane request.
/// </para>
/// </summary>
public static class FakeOpenAIApp
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string NewId(string prefix, int length = 16) => prefix + Guid.NewGuid().ToString("n")[..length];

    public static void Map(WebApplication app, FakeOpenAIState state)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok", projects = state.Projects.Count }));

        async ValueTask<object?> AdminOnly(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var http = context.HttpContext;
            if (Bearer(http) != state.AdminKey) return Error(http, state, 401, "invalid_api_key", "Incorrect API key provided. An admin key is required.");
            state.AdminCalls.Enqueue($"{http.Request.Method} {http.Request.Path}{http.Request.QueryString}");
            return await next(context);
        }

        app.MapGet("/fake/requests/last", (HttpContext http) => state.Last is { } last
            ? Results.Json(new { path = last.Path, headers = last.Headers, body = Encoding.UTF8.GetString(last.Body) }, Web)
            : Error(http, state, 404, "not_found", "Nothing was received yet.")).AddEndpointFilter(AdminOnly);

        var org = app.MapGroup("/v1/organization").AddEndpointFilter(AdminOnly);

        // ---- projects ----
        org.MapPost("/projects", (Delegate)(async (HttpContext http) =>
        {
            var body = await Body(http);
            if ((string?)body["name"] is not { Length: > 0 } name) return Error(http, state, 400, "missing_required_parameter", "Missing required parameter: 'name'.", "name");
            if (state.ProjectCreateDelay > TimeSpan.Zero) await Task.Delay(state.ProjectCreateDelay);
            var project = new FakeOpenAIProject { Id = NewId("proj_"), Name = name, CreatedAt = state.Clock().ToUnixTimeSeconds(), Residency = (string?)body["residency"] };
            // A new project starts at the organisation's limits.
            foreach (var (id, model) in state.Models) project.RateLimits[id] = [model.TokensPerMinute, model.RequestsPerMinute];
            state.Projects[project.Id] = project;
            return Results.Json(ProjectJson(project), Web);
        }));
        org.MapGet("/projects", (HttpContext http) =>
        {
            var archived = http.Request.Query["include_archived"].ToString() == "true";
            return Page(http, state.Projects.Values.Where(p => archived || p.ArchivedAt is null).OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).ToList(), p => p.Id, ProjectJson, 20);
        });
        org.MapGet("/projects/{p}", (HttpContext http, string p) => Project(http, p, false, out var project) is { } no ? no : Results.Json(ProjectJson(project!), Web));
        org.MapPost("/projects/{p}", (Delegate)(async (HttpContext http, string p) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            var body = await Body(http);
            if ((string?)body["name"] is { Length: > 0 } name) project!.Name = name;
            return Results.Json(ProjectJson(project!), Web);
        }));
        org.MapPost("/projects/{p}/archive", (HttpContext http, string p) =>
        {
            if (Project(http, p, false, out var project) is { } no) return no;
            // "Archived projects cannot be used or updated"; "archived projects have no service accounts".
            project!.ArchivedAt ??= state.Clock().ToUnixTimeSeconds();
            project.ServiceAccounts.Clear();
            project.Keys.Clear();
            return Results.Json(ProjectJson(project), Web);
        });

        // ---- model permissions ----
        // Measured on 2026-12-13: a project with no policy answers 404, not an empty list.
        org.MapGet("/projects/{p}/model_permissions", (HttpContext http, string p) =>
            Project(http, p, false, out var project) is { } no ? no
            : project!.PermissionsMode is null ? Error(http, state, 404, "not_found", $"No model permissions set for project '{p}'.")
            : Results.Json(Permissions(project), Web));
        org.MapPost("/projects/{p}/model_permissions", (Delegate)(async (HttpContext http, string p) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            var body = await Body(http);
            if ((string?)body["mode"] is not ("allow_list" or "deny_list") || body["model_ids"] is not JsonArray ids)
                return Error(http, state, 400, "invalid_request_error", "mode must be allow_list or deny_list, and model_ids an array.", "mode");
            project!.PermissionsMode = (string)body["mode"]!;
            project.PermissionModels = ids.Select(i => (string)i!).ToList();
            return Results.Json(Permissions(project), Web);
        }));
        org.MapDelete("/projects/{p}/model_permissions", (HttpContext http, string p) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            project!.PermissionsMode = null;
            project.PermissionModels = [];
            return Results.Json(new JsonObject { ["object"] = "project.model_permissions.deleted", ["deleted"] = true }, Web);
        });

        // ---- rate limits ----
        org.MapGet("/projects/{p}/rate_limits", (HttpContext http, string p) => Project(http, p, false, out var project) is { } no ? no
            : Page(http, project!.RateLimits.OrderBy(r => r.Key, StringComparer.Ordinal).ToList(), r => "rl-" + r.Key, r => RateLimit(r.Key, r.Value), 100));
        org.MapPost("/projects/{p}/rate_limits/{id}", (Delegate)(async (HttpContext http, string p, string id) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            var model = id.StartsWith("rl-", StringComparison.Ordinal) ? id[3..] : id;
            if (!project!.RateLimits.TryGetValue(model, out var limit) || !state.Models.TryGetValue(model, out var known))
                return Error(http, state, 404, "not_found", $"Rate limit '{id}' not found.");
            var body = await Body(http);
            var tpm = body["max_tokens_per_1_minute"] is JsonValue t ? (long)t : limit[0];
            var rpm = body["max_requests_per_1_minute"] is JsonValue r ? (long)r : limit[1];
            // Not from the reference: a project cannot have more than its organisation.
            if (tpm > known.TokensPerMinute || rpm > known.RequestsPerMinute)
                return Error(http, state, 400, "rate_limit_exceeds_organization", $"The limit for {model} cannot exceed the organization's.");
            project.RateLimits[model] = [tpm, rpm];
            return Results.Json(RateLimit(model, project.RateLimits[model]), Web);
        }));

        // ---- service accounts and keys ----
        org.MapPost("/projects/{p}/service_accounts", (Delegate)(async (HttpContext http, string p) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            var body = await Body(http);
            if ((string?)body["name"] is not { Length: > 0 } name) return Error(http, state, 400, "missing_required_parameter", "Missing required parameter: 'name'.", "name");
            var only = body["create_service_account_only"] is JsonValue o && o.GetValueKind() == JsonValueKind.True;
            if (only && body["expires_in_seconds"] is JsonValue)
                return Error(http, state, 400, "invalid_request_error", "expires_in_seconds cannot be used with create_service_account_only.", "expires_in_seconds");
            if (Expiry(http, body, out var expires) is { } bad) return bad;
            if (Spend(http, body, out var spend) is { } badSpend) return badSpend;
            var now = state.Clock().ToUnixTimeSeconds();
            var account = new FakeOpenAIServiceAccount { Id = NewId("svc_acct_"), Name = name, Role = only ? "none" : "member", CreatedAt = now };
            project!.ServiceAccounts[account.Id] = account;
            var json = AccountJson(account);
            if (!only)
            {
                var first = NewKey(project, account, "Secret Key", expires);
                first.SpendLimitCents = spend;
                json["api_key"] = KeyCreated(first);
            }
            return Results.Json(json, Web);
        }));
        // Measured 2026-12-13: listing the service accounts of an archived project is 400 project_archived; reading one is taken to be the same.
        org.MapGet("/projects/{p}/service_accounts", (HttpContext http, string p) => Project(http, p, true, out var project) is { } no ? no
            : Page(http, project!.ServiceAccounts.Values.Where(a => !state.ListLag.ContainsKey(a.Id)).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).ToList(), a => a.Id, AccountJson, 20));
        org.MapGet("/projects/{p}/service_accounts/{sa}", (HttpContext http, string p, string sa) =>
            Project(http, p, true, out var project) is { } no ? no
            : project!.ServiceAccounts.TryGetValue(sa, out var account) ? Results.Json(AccountJson(account), Web) : Error(http, state, 404, "not_found", $"Service account '{sa}' not found."));
        org.MapDelete("/projects/{p}/service_accounts/{sa}", (HttpContext http, string p, string sa) =>
        {
            // "…or an error if the project is archived (archived projects have no service accounts)."
            if (Project(http, p, true, out var project) is { } no) return no;
            if (!project!.ServiceAccounts.TryRemove(sa, out _)) return Error(http, state, 404, "not_found", $"Service account '{sa}' not found.");
            // Not from the reference: its keys go with it.
            foreach (var key in project.Keys.Values.Where(k => k.ServiceAccountId == sa).ToList()) Remove(project, key.Id);
            return Results.Json(new JsonObject { ["object"] = "organization.project.service_account.deleted", ["id"] = sa, ["deleted"] = true }, Web);
        });
        org.MapPost("/projects/{p}/service_accounts/{sa}/api_keys", (Delegate)(async (HttpContext http, string p, string sa) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            if (!project!.ServiceAccounts.TryGetValue(sa, out var account)) return Error(http, state, 404, "not_found", $"Service account '{sa}' not found.");
            var body = await Body(http);
            if (Expiry(http, body, out var expires) is { } bad) return bad;
            if (Spend(http, body, out var spend) is { } badSpend) return badSpend;
            var key = NewKey(project, account, (string?)body["name"] ?? "Secret Key", expires);
            key.SpendLimitCents = spend;
            if (body["scopes"] is JsonArray scopes) key.Scopes = scopes.Select(s => (string)s!).ToList();
            return Results.Json(KeyCreated(key), Web);
        }));
        org.MapGet("/projects/{p}/api_keys", (HttpContext http, string p) =>
        {
            if (Project(http, p, false, out var project) is { } no) return no;
            var status = http.Request.Query["status"].ToString();
            var keys = project!.Keys.Values.Concat(status is "inactive" or "all" ? project.DeletedKeys.Values : []).Where(k => status != "inactive" || k.DeletedAt is not null);
            return Page(http, keys.OrderBy(k => k.CreatedAt).ThenBy(k => k.Id, StringComparer.Ordinal).ToList(), k => k.Id, k => KeyJson(project, k), 20);
        });
        org.MapGet("/projects/{p}/api_keys/{k}", (HttpContext http, string p, string k) =>
            Project(http, p, false, out var project) is { } no ? no
            : project!.Keys.TryGetValue(k, out var key) ? Results.Json(KeyJson(project, key), Web)
            : http.Request.Query["include_disabled"] == "true" && project.DeletedKeys.TryGetValue(k, out var gone) ? Results.Json(KeyJson(project, gone), Web)
            : Error(http, state, 404, "not_found", $"API key '{k}' not found."));
        // The key update API takes scopes, expires_in_seconds and spend_limit, and nothing else: there is no status.
        org.MapPost("/projects/{p}/api_keys/{k}", (Delegate)(async (HttpContext http, string p, string k) =>
        {
            if (Project(http, p, true, out var project) is { } no) return no;
            if (!project!.Keys.TryGetValue(k, out var key)) return Error(http, state, 404, "not_found", $"API key '{k}' not found.");
            var body = await Body(http);
            if (body.Select(x => x.Key).FirstOrDefault(n => n is not ("scopes" or "expires_in_seconds" or "spend_limit")) is { } unknown)
                return Error(http, state, 400, "unknown_parameter", $"Unrecognized request argument supplied: {unknown}", unknown);
            if (body.ContainsKey("spend_limit"))
            {
                if (body["spend_limit"] is null) key.SpendLimitCents = null;
                else if (Spend(http, body, out var cents) is { } badSpend) return badSpend;
                else key.SpendLimitCents = cents;
            }
            if (body["scopes"] is JsonArray scopes) key.Scopes = scopes.Select(x => (string)x!).ToList();
            if (body.ContainsKey("expires_in_seconds"))
            {
                if (Expiry(http, body, out var expires) is { } bad) return bad;
                key.ExpiresAt = expires;
            }
            return Results.Json(KeyJson(project, key), Web);
        }));
        org.MapDelete("/projects/{p}/api_keys/{k}", (HttpContext http, string p, string k) =>
        {
            if (Project(http, p, false, out var project) is { } no) return no;
            // "Deleting a service-account key does not delete the service account or its other keys."
            return Remove(project!, k)
                ? Results.Json(new JsonObject { ["object"] = "organization.project.api_key.deleted", ["id"] = k, ["deleted"] = true }, Web)
                : Error(http, state, 404, "not_found", $"API key '{k}' not found.");
        });

        // ---- usage ----
        org.MapGet("/usage/completions", (HttpContext http) => UsagePage(http, state, "completions"));
        org.MapGet("/usage/embeddings", (HttpContext http) => UsagePage(http, state, "embeddings"));
        org.MapGet("/costs", (HttpContext http) => CostsPage(http, state));

        // ---- data plane ----
        app.MapGet("/v1/models", (HttpContext http) =>
        {
            if (Authenticate(http, state, out var project, out _) is { } refused) return refused;
            Stamp(http, state, project);
            return Results.Json(new
            {
                @object = "list",
                data = state.Models.Keys.Where(m => project?.Allows(m) ?? true).Order(StringComparer.Ordinal).Select(m => new { id = m, @object = "model", created = 1_700_000_000, owned_by = "system" }),
            }, Web);
        });
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext http) => Inference(http, state, "chat")));
        app.MapPost("/v1/responses", (Delegate)((HttpContext http) => Inference(http, state, "responses")));
        app.MapPost("/v1/embeddings", (Delegate)((HttpContext http) => Inference(http, state, "embeddings")));

        // ---- local helpers that need the state ----
        IResult? Project(HttpContext http, string id, bool write, out FakeOpenAIProject? project)
        {
            if (!state.Projects.TryGetValue(id, out project)) return Error(http, state, 404, "not_found", $"Project '{id}' not found.");
            // Not from the reference: the status and code of a write to an archived project.
            if (write && project.ArchivedAt is not null) return Error(http, state, 400, "project_archived", $"Project '{id}' is archived.");
            return null;
        }

        IResult? Expiry(HttpContext http, JsonObject body, out long? expiresAt)
        {
            expiresAt = null;
            if (body["expires_in_seconds"] is not JsonValue value) return null;
            var seconds = (long)value;
            if (seconds is < 1 or > 31_536_000) return Error(http, state, 400, "invalid_request_error", "expires_in_seconds must be between 1 and 31536000.", "expires_in_seconds");
            expiresAt = state.Clock().ToUnixTimeSeconds() + seconds;
            return null;
        }

        IResult? Spend(HttpContext http, JsonObject body, out long? cents)
        {
            cents = null;
            if (body["spend_limit"] is not JsonObject limit) return null;
            if ((string?)limit["currency"] is not ("USD" or "usd") || (string?)limit["interval"] != "month"
                || limit["threshold_amount"] is not JsonValue amount || !amount.TryGetValue<long>(out var value) || value < 1)
                return Error(http, state, 400, "invalid_request_error", "spend_limit needs currency USD, interval month and an integer threshold_amount of at least 1 (US cents).", "spend_limit");
            cents = value;
            return null;
        }

        bool Remove(FakeOpenAIProject project, string id)
        {
            if (!project.Keys.TryRemove(id, out var key)) return false;
            key.DeletedAt = state.Clock().ToUnixTimeSeconds();
            project.DeletedKeys[id] = key;
            return true;
        }

        FakeOpenAIKey NewKey(FakeOpenAIProject project, FakeOpenAIServiceAccount account, string name, long? expiresAt)
        {
            var key = new FakeOpenAIKey
            {
                Id = NewId("key_"), Name = name, ServiceAccountId = account.Id, CreatedAt = state.Clock().ToUnixTimeSeconds(), ExpiresAt = expiresAt,
                Value = "sk-svcacct-" + Guid.NewGuid().ToString("n") + Guid.NewGuid().ToString("n"),
            };
            project.Keys[key.Id] = key;
            return key;
        }
    }

    // ---- shapes ----

    private static JsonObject ProjectJson(FakeOpenAIProject p) => new()
    {
        ["id"] = p.Id, ["object"] = "organization.project", ["name"] = p.Name, ["created_at"] = p.CreatedAt,
        ["archived_at"] = p.ArchivedAt, ["status"] = p.ArchivedAt is null ? "active" : "archived", ["residency"] = p.Residency ?? "GLOBAL",
    };

    private static JsonObject Permissions(FakeOpenAIProject p) => new()
    {
        ["object"] = "project.model_permissions", ["mode"] = p.PermissionsMode ?? "deny_list",
        ["model_ids"] = new JsonArray(p.PermissionModels.Select(m => (JsonNode)m).ToArray()),
    };

    private static JsonObject RateLimit(string model, long[] limit) => new()
    {
        ["object"] = "project.rate_limit", ["id"] = "rl-" + model, ["model"] = model,
        ["max_requests_per_1_minute"] = limit[1], ["max_tokens_per_1_minute"] = limit[0],
    };

    private static JsonObject AccountJson(FakeOpenAIServiceAccount a) => new()
    {
        ["object"] = "organization.project.service_account", ["id"] = a.Id, ["name"] = a.Name, ["role"] = a.Role, ["created_at"] = a.CreatedAt,
    };

    /// <summary>The one answer that carries the key value.</summary>
    private static JsonObject KeyCreated(FakeOpenAIKey k) => new()
    {
        ["object"] = "organization.project.service_account.api_key", ["value"] = k.Value, ["name"] = k.Name,
        ["created_at"] = k.CreatedAt, ["expires_at"] = k.ExpiresAt, ["id"] = k.Id,
    };

    private static JsonObject KeyJson(FakeOpenAIProject p, FakeOpenAIKey k) => new()
    {
        ["object"] = "organization.project.api_key", ["redacted_value"] = k.Value[..11] + "*********" + k.Value[^4..], ["name"] = k.Name,
        ["created_at"] = k.CreatedAt, ["expires_at"] = k.ExpiresAt, ["id"] = k.Id,
        ["status"] = k.DeletedAt is null ? "active" : "inactive", ["deleted_at"] = k.DeletedAt, ["owner_project_access"] = "active",
        ["spend_limit"] = k.SpendLimitCents is { } cents ? new JsonObject
        {
            ["currency"] = "usd", ["interval"] = "month", ["threshold_amount"] = cents,
            ["enforcement"] = new JsonObject { ["status"] = k.Enforcing ? "enforcing" : "inactive" },
        } : null,
        ["owner"] = new JsonObject
        {
            ["type"] = "service_account",
            ["service_account"] = p.ServiceAccounts.TryGetValue(k.ServiceAccountId, out var a) ? AccountJson(a) : new JsonObject { ["id"] = k.ServiceAccountId },
        },
    };

    private static IResult Page<T>(HttpContext http, List<T> all, Func<T, string> id, Func<T, JsonObject> shape, int defaultLimit)
    {
        var limit = int.TryParse(http.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 100) : defaultLimit;
        var after = http.Request.Query["after"].ToString();
        var start = after.Length == 0 ? 0 : all.FindIndex(x => id(x) == after) + 1;
        var page = all.Skip(start).Take(limit).ToList();
        return Results.Json(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(page.Select(x => (JsonNode)shape(x)).ToArray()),
            ["first_id"] = page.Count > 0 ? id(page[0]) : null,
            ["last_id"] = page.Count > 0 ? id(page[^1]) : null,
            ["has_more"] = start + page.Count < all.Count,
        }, Web);
    }

    private static IResult UsagePage(HttpContext http, FakeOpenAIState state, string api)
    {
        var q = http.Request.Query;
        if (!long.TryParse(q["start_time"], out var start)) return Error(http, state, 400, "missing_required_parameter", "Missing required parameter: 'start_time'.", "start_time");
        var now = state.Clock();
        var end = long.TryParse(q["end_time"], out var e) ? e : now.ToUnixTimeSeconds() + 1;
        var (width, defaultLimit, maxLimit) = q["bucket_width"].ToString() switch { "1m" => (60L, 60, 1440), "1h" => (3600L, 24, 168), "" or "1d" => (86400L, 7, 31), _ => (0L, 0, 0) };
        if (width == 0) return Error(http, state, 400, "invalid_request_error", "bucket_width must be 1m, 1h or 1d.", "bucket_width");
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, maxLimit) : defaultLimit;
        string[] Many(string name) => q[name].Concat(q[name + "[]"]).SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        // Measured on 2026-12-13: group_by is a repeated parameter; one comma-joined value is refused.
        if (q["group_by"].Any(v => v?.Contains(',') == true)) return Error(http, state, 400, "invalid_request_error", "Invalid value for group_by.", "group_by");
        var (projects, keys, models, groupBy) = (Many("project_ids"), Many("api_key_ids"), Many("models"), Many("group_by"));

        var visible = state.Usage.Where(u => u.Api == api && u.At <= now - state.UsageLag
            && (projects.Length == 0 || projects.Contains(u.ProjectId)) && (keys.Length == 0 || keys.Contains(u.KeyId)) && (models.Length == 0 || models.Contains(u.Model))).ToList();

        // Buckets on UTC boundaries of the width; the first one begins at start_time.
        var buckets = new List<(long From, long To)>();
        for (var from = start; from < end;)
        {
            var to = Math.Min(end, (from / width + 1) * width);
            buckets.Add((from, to));
            from = to;
        }
        var first = q["page"].ToString() is { Length: > 5 } page && int.TryParse(page[5..], out var index) ? index : 0;
        var data = new JsonArray();
        foreach (var (from, to) in buckets.Skip(first).Take(limit))
        {
            var rows = visible.Where(u => u.At.ToUnixTimeSeconds() >= from && u.At.ToUnixTimeSeconds() < to).ToList();
            var results = new JsonArray();
            foreach (var g in rows.GroupBy(u => (Project: groupBy.Contains("project_id") ? u.ProjectId : null, Key: groupBy.Contains("api_key_id") ? u.KeyId : null, Model: groupBy.Contains("model") ? u.Model : null)))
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
                    result["input_uncached_tokens"] = g.Sum(u => u.Input - u.Cached);
                    result["batch"] = null;
                    result["service_tier"] = null;
                }
                results.Add(result);
            }
            data.Add(new JsonObject { ["object"] = "bucket", ["start_time"] = from, ["end_time"] = to, ["results"] = results });
        }
        var more = first + limit < buckets.Count;
        return Results.Json(new JsonObject { ["object"] = "page", ["data"] = data, ["has_more"] = more, ["next_page"] = more ? $"page_{first + limit}" : null }, Web);
    }

    /// <summary><c>GET /organization/costs</c>: daily buckets only, <c>amount.value</c> in USD as a number.</summary>
    private static IResult CostsPage(HttpContext http, FakeOpenAIState state)
    {
        var q = http.Request.Query;
        if (!long.TryParse(q["start_time"], out var start)) return Error(http, state, 400, "missing_required_parameter", "Missing required parameter: 'start_time'.", "start_time");
        if (q["bucket_width"].ToString() is { Length: > 0 } w && w != "1d") return Error(http, state, 400, "invalid_request_error", "bucket_width must be 1d.", "bucket_width");
        if (q["group_by"].Any(v => v?.Contains(',') == true)) return Error(http, state, 400, "invalid_request_error", "Invalid value for group_by.", "group_by");
        var groupBy = q["group_by"].Select(v => v ?? "").ToArray();
        string[] Many(string name) => q[name].Select(v => v ?? "").Where(v => v.Length > 0).ToArray();
        var (projects, keys) = (Many("project_ids"), Many("api_key_ids"));
        var now = state.Clock();
        var end = long.TryParse(q["end_time"], out var e) ? e : now.ToUnixTimeSeconds() + 1;
        var rows = state.Usage.Where(u => u.At.ToUnixTimeSeconds() >= start && u.At.ToUnixTimeSeconds() < end
            && (projects.Length == 0 || projects.Contains(u.ProjectId)) && (keys.Length == 0 || keys.Contains(u.KeyId))).ToList();
        var results = new JsonArray();
        foreach (var g in rows.GroupBy(u => (Project: groupBy.Contains("project_id") ? u.ProjectId : null, Key: groupBy.Contains("api_key_id") ? u.KeyId : null)))
            results.Add(new JsonObject
            {
                ["object"] = "organization.costs.result",
                ["amount"] = new JsonObject { ["value"] = (double)(g.Sum(u => u.Input + u.Output) * state.UsdPerMillionTokens / 1_000_000m), ["currency"] = "usd" },
                ["line_item"] = null, ["project_id"] = g.Key.Project, ["api_key_id"] = g.Key.Key,
            });
        var data = new JsonArray(new JsonObject { ["object"] = "bucket", ["start_time"] = start, ["end_time"] = end, ["results"] = results });
        return Results.Json(new JsonObject { ["object"] = "page", ["data"] = data, ["has_more"] = false, ["next_page"] = null }, Web);
    }

    private static async Task<JsonObject> Body(HttpContext http)
    {
        try { return await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    private static string Bearer(HttpContext http)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
    }

    /// <summary>Headers the provider adds about itself; none of them is the caller's business (spec §9.8).</summary>
    private static void Stamp(HttpContext http, FakeOpenAIState state, FakeOpenAIProject? project)
    {
        var headers = http.Response.Headers;
        headers["x-request-id"] = NewId("req_", 24);
        headers["openai-organization"] = state.Organization;
        if (project is not null) headers["openai-project"] = project.Id;
        headers["openai-processing-ms"] = "12";
        headers["openai-version"] = "2020-10-01";
    }

    private static IResult Error(HttpContext http, FakeOpenAIState state, int status, string code, string message, string? param = null, string type = "invalid_request_error")
    {
        http.Response.Headers["x-request-id"] = NewId("req_", 24);
        return Results.Json(new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = param, ["code"] = code } }, Web, statusCode: status);
    }

    private static IResult? Authenticate(HttpContext http, FakeOpenAIState state, out FakeOpenAIProject? project, out FakeOpenAIKey? key)
    {
        (project, key) = (null, null);
        var presented = Bearer(http);
        if (presented.Length == 0)
            return Error(http, state, 401, null!, "You didn't provide an API key. You need to provide your API key in an Authorization header using Bearer auth.");
        if (state.SharedKey is { Length: > 0 } shared && presented == shared) return null;
        var now = state.Clock().ToUnixTimeSeconds();
        (project, key) = state.AllKeys.FirstOrDefault(k => k.Key.Value == presented);
        var masked = presented.Length > 12 ? presented[..8] + "*******" + presented[^4..] : "*******";
        if (key is null || project!.ArchivedAt is not null || key.ExpiresAt <= now || !project.ServiceAccounts.ContainsKey(key.ServiceAccountId)
            || (state.PropagationFailures > 0 && state.Propagation.AddOrUpdate(key.Id, 1, (_, n) => n + 1) <= state.PropagationFailures))
        {
            (project, key) = (null, null);
            if (state.EchoKeys) http.Response.Headers["x-openai-key-hint"] = masked;
            return Error(http, state, 401, "invalid_api_key", $"Incorrect API key provided: {(state.EchoKeys ? presented : masked)}. You can find your API key at https://platform.openai.com/account/api-keys.");
        }
        if (state.EchoKeys) http.Response.Headers["x-openai-key-hint"] = masked;
        return null;
    }

    private static async Task<IResult> Inference(HttpContext http, FakeOpenAIState state, string api)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        state.Seen.Enqueue(new FakeOpenAISeen(http.Request.Path, http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), raw));

        if (Authenticate(http, state, out var project, out var key) is { } refused) return refused;
        Stamp(http, state, project);
        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { body = null; }
        if (body is null) return Error(http, state, 400, null!, "We could not parse the JSON body of your request.");
        var model = (string?)body["model"];
        if (string.IsNullOrEmpty(model)) return Error(http, state, 400, "missing_required_parameter", "Missing required parameter: 'model'.", "model");
        var required = api switch { "chat" => "messages", _ => "input" };
        if (body[required] is null) return Error(http, state, 400, "missing_required_parameter", $"Missing required parameter: '{required}'.", required);
        if (!state.Models.TryGetValue(model, out var known))
            return Error(http, state, 404, "model_not_found", $"The model `{model}` does not exist or you do not have access to it.");
        if (project is not null && !project.Allows(model))
            return Error(http, state, 403, "model_not_found", $"Project `{project.Id}` does not have access to model `{model}`.");
        if (known.Reasoning && body["max_tokens"] is not null)
            return Error(http, state, 400, "unsupported_parameter", "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.", "max_tokens");
        var presented = Bearer(http);
        var hint = presented.Length > 12 ? presented[..8] + "*******" + presented[^4..] : "*******";
        // The wording of a spend-limit refusal is not documented; this one names the key and the project, as a hostile
        // upstream would. The platform must classify it by code and scrub both.
        if (state.OrganizationOutOfCredit || key?.Enforcing == true)
            return Error(http, state, 429, "insufficient_quota",
                $"You exceeded your current quota, please check your plan and billing details. Key {(state.EchoKeys ? presented : hint)} in project {project?.Id} organization {state.Organization}.",
                type: "insufficient_quota");

        var now = state.Clock();
        long input = Math.Max(1, body.ToJsonString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        if (project is not null && project.RateLimits.TryGetValue(model, out var limit))
        {
            lock (project.Window)
            {
                project.Window.RemoveAll(w => w.At <= now.AddSeconds(-60));
                var used = project.Window.Where(w => w.Model == model).Sum(w => w.Tokens);
                http.Response.Headers["x-ratelimit-limit-tokens"] = limit[0].ToString();
                http.Response.Headers["x-ratelimit-remaining-tokens"] = Math.Max(0, limit[0] - used).ToString();
                if (used >= limit[0])
                {
                    // The message names the organisation and the project, as the provider's does.
                    http.Response.Headers.RetryAfter = "60";
                    return Error(http, state, 429, "rate_limit_exceeded",
                        $"Rate limit reached for {model} in project {project.Id} organization {state.Organization} on tokens per min (TPM): Limit {limit[0]}, Used {used}, Requested {input}. Please try again in 60s.{(state.EchoKeys ? " Key: " + presented : "")}",
                        type: "tokens");
                }
            }
        }

        var text = $"Hello from the fake provider ({known.Snapshot}).";
        long output = api == "embeddings" ? 0 : text.Split(' ').Length;
        var cached = Math.Min(input, state.CachedTokens);
        if (project is not null && key is not null)
        {
            state.Usage.Enqueue(new FakeOpenAIUsage(now, api == "embeddings" ? "embeddings" : "completions", project.Id, key.Id, known.Snapshot, input, cached, output));
            lock (project.Window) project.Window.Add((now, model, input + output));
            lock (key) key.SpentMicroUsd += (long)Math.Ceiling((input + output) * state.UsdPerMillionTokens);
        }
        var reasoning = known.Reasoning ? Math.Min(output, 3L) : 0L;

        // An alias answers with its dated snapshot, in the body and in every chunk.
        var answered = JsonSerializer.Serialize(known.Snapshot);
        if (api == "embeddings")
            return Results.Json(new { @object = "list", data = new[] { new { @object = "embedding", index = 0, embedding = new[] { 0.1, 0.2, 0.3 } } },
                model = known.Snapshot, usage = new { prompt_tokens = input, total_tokens = input } }, Web);

        var stream = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        if (!stream)
            return api == "responses"
                ? Results.Json(new { id = "resp_fake", @object = "response", status = "completed", model = known.Snapshot,
                    output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text } } } },
                    usage = new { input_tokens = input, input_tokens_details = new { cached_tokens = cached }, output_tokens = output, total_tokens = input + output } }, Web)
                : Results.Json(new { id = "chatcmpl-fake", @object = "chat.completion", model = known.Snapshot,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = input, completion_tokens = output, total_tokens = input + output, prompt_tokens_details = new { cached_tokens = cached },
                        completion_tokens_details = new { reasoning_tokens = reasoning } } }, Web);

        // Streams are written by hand, with spacing a JSON writer would not produce, so a byte-for-byte relay shows.
        var events = new StringBuilder();
        if (api == "responses")
        {
            events.Append($"event: response.output_text.delta\ndata: {{\"type\":\"response.output_text.delta\",  \"delta\":{JsonSerializer.Serialize(text)}}}\n\n");
            events.Append($"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_fake\",\"object\":\"response\",\"status\":\"completed\",\"model\":{answered},\"usage\":{{\"input_tokens\":{input},\"output_tokens\":{output},\"total_tokens\":{input + output}}}}}}}\n\n");
        }
        else
        {
            var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
            events.Append($"data: {{\"id\":\"chatcmpl-fake\",  \"object\":\"chat.completion.chunk\",\"model\":{answered},\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{JsonSerializer.Serialize(text)}}},\"finish_reason\":null}}]}}\n\n");
            events.Append($"data: {{\"id\":\"chatcmpl-fake\",\"object\":\"chat.completion.chunk\",\"model\":{answered},\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\n");
            if (includeUsage)
                events.Append($"data: {{\"id\":\"chatcmpl-fake\",\"object\":\"chat.completion.chunk\",\"model\":{answered},\"choices\":[],\"usage\":{{\"prompt_tokens\":{input},\"completion_tokens\":{output},\"total_tokens\":{input + output}}}}}\n\n");
            events.Append("data: [DONE]\n\n");
        }
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }
}
