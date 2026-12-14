using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

/// <summary>
/// The organisation Admin API under <c>/v1/organization</c>, <c>Authorization: Bearer {admin key}</c>. Shapes from
/// developers.openai.com's Admin API reference and, where marked, measured against the real API on 2026-12-13
/// (<c>data/tmp/aipp-thin/openai-live-measurements.md</c>). What neither states is the emulator's own choice and is
/// marked "not measured".
/// </summary>
internal static class OpenAIAdminApi
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var org = endpoints.MapGroup("/v1/organization").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var state = http.RequestServices.GetState();
            var presented = OpenAIDataPlane.Bearer(http);
            lock (state.Gate)
            {
                if (!state.AdminKeys.Contains(presented))
                    // Not measured: the real wording for a non-admin key on the Admin API.
                    return OpenAIErrors.Error(http, 401, "invalid_api_key",
                        $"Incorrect API key provided: {OpenAIEmulatorState.Mask(presented)}. An admin key is required for this endpoint.");
                state.AdminCalls.Add($"{http.Request.Method} {http.Request.Path}{http.Request.QueryString}");
                // A write to a protected project is flagged, whatever it is.
                if (http.Request.Method != HttpMethods.Get && http.Request.RouteValues["p"] is string p && state.ProtectedIds.Contains(p))
                {
                    var refuse = state.Behaviour.RefuseProtectedWrites;
                    state.LogProtectedWrite(http.Request.Method, http.Request.Path, p, refuse);
                    if (refuse) return OpenAIErrors.Error(http, 403, "protected_project", $"Project '{p}' is protected in this emulator and was not changed.");
                }
            }
            OpenAIErrors.Stamp(http);
            return await next(context);
        });

        // ---- projects ----
        org.MapPost("/projects", (Delegate)(async (HttpContext http) =>
        {
            var body = await Body(http);
            var state = http.RequestServices.GetState();
            if ((string?)body["name"] is not { Length: > 0 } name) return Missing(http, "name");
            lock (state.Gate)
            {
                var project = new OpenAIProject
                {
                    Id = OpenAIEmulatorState.NewId("proj_", 24), Name = name, CreatedAt = state.Now,
                    ListedFromMs = state.NowMs + state.Behaviour.ProjectListLagMs,
                    Residency = (string?)body["geography"] ?? (string?)body["residency"] ?? "GLOBAL",
                };
                state.ResetRateLimits(project);
                state.Projects[project.Id] = project;
                state.Save();
                return Results.Json(ProjectJson(project));
            }
        }));
        org.MapGet("/projects", (HttpContext http) =>
        {
            var state = http.RequestServices.GetState();
            var archived = http.Request.Query["include_archived"] == "true";
            lock (state.Gate)
            {
                var nowMs = state.NowMs;
                // Measured: a new project is readable by id at once but shows in the list only ~5.7 s later.
                var list = state.Projects.Values.Where(p => (archived || p.ArchivedAt is null) && p.ListedFromMs <= nowMs)
                    .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
                return Page(http, list, p => p.Id, ProjectJson, 20);
            }
        });
        org.MapGet("/projects/{p}", (HttpContext http, string p) => WithProject(http, p, false, project => Results.Json(ProjectJson(project))));
        org.MapPost("/projects/{p}", async (HttpContext http, string p) =>
        {
            var body = await Body(http);
            return WithProject(http, p, true, project =>
            {
                if ((string?)body["name"] is { Length: > 0 } name) project.Name = name;
                return Saved(http, ProjectJson(project));
            });
        });
        // There is no DELETE and no unarchive: the fallback answers those as unknown routes.
        org.MapPost("/projects/{p}/archive", (HttpContext http, string p) => WithProject(http, p, false, project =>
        {
            var state = http.RequestServices.GetState();
            if (project.ArchivedAt is null)
            {
                project.ArchivedAt = state.Now;
                // "Archived projects have no service accounts": their keys stop working.
                foreach (var key in project.Keys.Values) key.DeletedAt ??= state.Now;
                project.ServiceAccounts.Clear();
            }
            return Saved(http, ProjectJson(project));
        }));

        // ---- model permissions ----
        org.MapGet("/projects/{p}/model_permissions", (HttpContext http, string p) => WithProject(http, p, false, project =>
            project.Policy.Mode is null
                // Measured: 404 object_not_found until a policy is set, not an empty list.
                ? OpenAIErrors.Error(http, 404, "object_not_found", $"No model permissions found for project '{p}'.")
                : Results.Json(Permissions(project))));
        org.MapPost("/projects/{p}/model_permissions", async (HttpContext http, string p) =>
        {
            var body = await Body(http);
            return WithProject(http, p, true, project =>
            {
                if ((string?)body["mode"] is not ("allow_list" or "deny_list") || body["model_ids"] is not JsonArray ids)
                    return OpenAIErrors.Error(http, 400, "invalid_value", "mode must be 'allow_list' or 'deny_list', and model_ids an array.", "mode");
                project.Policy = new OpenAIModelPolicy((string)body["mode"]!, ids.Select(i => (string)i!).ToList());
                return Saved(http, Permissions(project));
            });
        });
        org.MapDelete("/projects/{p}/model_permissions", (HttpContext http, string p) => WithProject(http, p, true, project =>
        {
            project.Policy = OpenAIModelPolicy.None;
            return Saved(http, new JsonObject { ["object"] = "project.model_permissions.deleted", ["deleted"] = true });
        }));

        // ---- rate limits ----
        org.MapGet("/projects/{p}/rate_limits", (HttpContext http, string p) => WithProject(http, p, false, project =>
            // Measured: under an allow-list only the allowed models are listed.
            Page(http, project.RateLimits.Where(r => project.Policy.Allows(r.Key)).OrderBy(r => r.Key, StringComparer.Ordinal).ToList(),
                r => "rl-" + r.Key, r => RateLimit(r.Key, r.Value), 100)));
        org.MapPost("/projects/{p}/rate_limits/{id}", async (HttpContext http, string p, string id) =>
        {
            var body = await Body(http);
            return WithProject(http, p, true, project =>
            {
                var state = http.RequestServices.GetState();
                var model = id.StartsWith("rl-", StringComparison.Ordinal) ? id[3..] : id;
                if (!project.RateLimits.TryGetValue(model, out var limit) || !state.Models.TryGetValue(model, out var known))
                    return OpenAIErrors.Error(http, 404, "object_not_found", $"No rate limit found with ID '{id}'.");
                var tpm = body["max_tokens_per_1_minute"] is JsonValue t ? (long)t : limit[0];
                var rpm = body["max_requests_per_1_minute"] is JsonValue r ? (long)r : limit[1];
                // Measured: above the organisation's limit is 400 organization_rate_limit_exceeded, param null.
                if (rpm > known.RequestsPerMinute)
                    return OpenAIErrors.Error(http, 400, "organization_rate_limit_exceeded",
                        $"The max_requests_per_1_minute for {id} cannot exceed the organization rate limit of {known.RequestsPerMinute.ToString("0.0", CultureInfo.InvariantCulture)}");
                if (tpm > known.TokensPerMinute)
                    return OpenAIErrors.Error(http, 400, "organization_rate_limit_exceeded",
                        $"The max_tokens_per_1_minute for {id} cannot exceed the organization rate limit of {known.TokensPerMinute.ToString("0.0", CultureInfo.InvariantCulture)}");
                project.RateLimits[model] = [tpm, rpm];
                return Saved(http, RateLimit(model, project.RateLimits[model]));
            });
        });

        // ---- service accounts ----
        org.MapPost("/projects/{p}/service_accounts", async (HttpContext http, string p) =>
        {
            var body = await Body(http);
            return WithProject(http, p, true, project =>
            {
                var state = http.RequestServices.GetState();
                if ((string?)body["name"] is not { Length: > 0 } name) return Missing(http, "name");
                var only = body["create_service_account_only"] is JsonValue o && o.GetValueKind() == JsonValueKind.True;
                if (only && body["expires_in_seconds"] is JsonValue)
                    return OpenAIErrors.Error(http, 400, "invalid_value", "expires_in_seconds cannot be used with create_service_account_only.", "expires_in_seconds");
                if (Expiry(http, state, body, out var expires) is { } bad) return bad;
                if (Spend(http, body, out var spend) is { } badSpend) return badSpend;
                // Measured: service-account ids are user-… ; the account and its first key come in one answer.
                var account = new OpenAIServiceAccount { Id = OpenAIEmulatorState.NewId("user-", 24), Name = name, Role = only ? "none" : "member", CreatedAt = state.Now };
                project.ServiceAccounts[account.Id] = account;
                var json = AccountJson(account);
                if (!only)
                {
                    var key = NewKey(state, project, account, name, expires);
                    key.SpendLimitCents = spend;
                    json["api_key"] = KeyCreated(key);
                }
                return Saved(http, json);
            });
        });
        // Measured: listing the service accounts of an archived project is 400 project_archived; a read is taken to be the same.
        org.MapGet("/projects/{p}/service_accounts", (HttpContext http, string p) => WithProject(http, p, true, project =>
            Page(http, project.ServiceAccounts.Values.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).ToList(), a => a.Id, AccountJson, 20)));
        org.MapGet("/projects/{p}/service_accounts/{sa}", (HttpContext http, string p, string sa) => WithProject(http, p, true, project =>
            project.ServiceAccounts.TryGetValue(sa, out var account) ? Results.Json(AccountJson(account))
            : OpenAIErrors.Error(http, 404, "object_not_found", $"No service account found with ID '{sa}'.")));
        org.MapDelete("/projects/{p}/service_accounts/{sa}", (HttpContext http, string p, string sa) => WithProject(http, p, true, project =>
        {
            var state = http.RequestServices.GetState();
            if (!project.ServiceAccounts.Remove(sa)) return OpenAIErrors.Error(http, 404, "object_not_found", $"No service account found with ID '{sa}'.");
            // Not measured: its keys go with it.
            foreach (var key in project.Keys.Values.Where(k => k.ServiceAccountId == sa)) key.DeletedAt ??= state.Now;
            return Saved(http, new JsonObject { ["id"] = sa, ["object"] = "organization.project.service_account.deleted", ["deleted"] = true });
        }));
        org.MapPost("/projects/{p}/service_accounts/{sa}/api_keys", async (HttpContext http, string p, string sa) =>
        {
            var body = await Body(http);
            return WithProject(http, p, true, project =>
            {
                var state = http.RequestServices.GetState();
                if (!project.ServiceAccounts.TryGetValue(sa, out var account)) return OpenAIErrors.Error(http, 404, "object_not_found", $"No service account found with ID '{sa}'.");
                if (Expiry(http, state, body, out var expires) is { } bad) return bad;
                if (Spend(http, body, out var spend) is { } badSpend) return badSpend;
                var key = NewKey(state, project, account, (string?)body["name"] ?? account.Name, expires);
                key.SpendLimitCents = spend;
                if (body["scopes"] is JsonArray scopes) key.Scopes = scopes.Select(s => (string)s!).ToList();
                return Saved(http, KeyCreated(key));
            });
        });

        // ---- project API keys ----
        org.MapGet("/projects/{p}/api_keys", (HttpContext http, string p) => WithProject(http, p, false, project =>
        {
            var status = http.Request.Query["status"].ToString();
            var keys = project.Keys.Values.Where(k => status switch { "inactive" => k.DeletedAt is not null, "all" => true, _ => k.DeletedAt is null });
            return Page(http, keys.OrderBy(k => k.CreatedAt).ThenBy(k => k.Id, StringComparer.Ordinal).ToList(), k => k.Id, k => KeyJson(project, k), 20);
        }));
        org.MapGet("/projects/{p}/api_keys/{k}", (HttpContext http, string p, string k) => WithProject(http, p, false, project =>
            project.Keys.TryGetValue(k, out var key) && (key.DeletedAt is null || http.Request.Query["include_disabled"] == "true")
                ? Results.Json(KeyJson(project, key))
                // Measured: 404 object_not_found after a delete.
                : OpenAIErrors.Error(http, 404, "object_not_found", $"No API Key found with ID '{k}'.")));
        // The key update takes scopes, expires_in_seconds and spend_limit, and nothing else: there is no status.
        org.MapPost("/projects/{p}/api_keys/{k}", async (HttpContext http, string p, string k) =>
        {
            var body = await Body(http);
            return WithProject(http, p, true, project =>
            {
                var state = http.RequestServices.GetState();
                if (!project.Keys.TryGetValue(k, out var key) || key.DeletedAt is not null)
                    return OpenAIErrors.Error(http, 404, "object_not_found", $"No API Key found with ID '{k}'.");
                if (body.Select(x => x.Key).FirstOrDefault(n => n is not ("scopes" or "expires_in_seconds" or "spend_limit")) is { } unknown)
                    return OpenAIErrors.Error(http, 400, "unknown_parameter", $"Unrecognized request argument supplied: {unknown}", unknown);
                if (body.ContainsKey("spend_limit"))
                {
                    if (body["spend_limit"] is null) key.SpendLimitCents = null;
                    else if (Spend(http, body, out var cents) is { } badSpend) return badSpend;
                    else key.SpendLimitCents = cents;
                }
                if (body["scopes"] is JsonArray scopes) key.Scopes = scopes.Select(x => (string)x!).ToList();
                if (body.ContainsKey("expires_in_seconds"))
                {
                    if (Expiry(http, state, body, out var expires) is { } bad) return bad;
                    key.ExpiresAt = expires;
                }
                return Saved(http, KeyJson(project, key));
            });
        });
        org.MapDelete("/projects/{p}/api_keys/{k}", (HttpContext http, string p, string k) => WithProject(http, p, false, project =>
        {
            var state = http.RequestServices.GetState();
            // Measured: 200 deleted:true; the key is refused on the next request; the service account stays.
            if (!project.Keys.TryGetValue(k, out var key) || key.DeletedAt is not null)
                return OpenAIErrors.Error(http, 404, "object_not_found", $"No API Key found with ID '{k}'.");
            key.DeletedAt = state.Now;
            return Saved(http, new JsonObject { ["id"] = k, ["object"] = "organization.project.api_key.deleted", ["deleted"] = true });
        }));

        // ---- usage and costs ----
        org.MapGet("/usage/completions", (HttpContext http) => OpenAIUsageApi.Usage(http, "completions"));
        org.MapGet("/usage/embeddings", (HttpContext http) => OpenAIUsageApi.Usage(http, "embeddings"));
        org.MapGet("/costs", (HttpContext http) => OpenAIUsageApi.Costs(http));
    }

    internal static OpenAIEmulatorState GetState(this IServiceProvider services) =>
        (OpenAIEmulatorState)services.GetService(typeof(OpenAIEmulatorState))!;

    /// <summary>Runs <paramref name="action"/> on the project under the lock. Not measured: a write to an archived
    /// project is 400 <c>project_archived</c> (measured for listing its service accounts).</summary>
    private static IResult WithProject(HttpContext http, string id, bool write, Func<OpenAIProject, IResult> action)
    {
        var state = http.RequestServices.GetState();
        lock (state.Gate)
        {
            if (!state.Projects.TryGetValue(id, out var project))
                return OpenAIErrors.Error(http, 404, "object_not_found", $"No project found with ID '{id}'.");
            if (write && project.ArchivedAt is not null)
                return OpenAIErrors.Error(http, 400, "project_archived", $"Project '{id}' is archived.");
            return action(project);
        }
    }

    private static IResult Saved(HttpContext http, JsonObject json)
    {
        http.RequestServices.GetState().Save();
        return Results.Json(json);
    }

    private static IResult Missing(HttpContext http, string name) =>
        OpenAIErrors.Error(http, 400, "missing_required_parameter", $"Missing required parameter: '{name}'.", name);

    private static IResult? Expiry(HttpContext http, OpenAIEmulatorState state, JsonObject body, out long? expiresAt)
    {
        expiresAt = null;
        if (body["expires_in_seconds"] is not JsonValue value) return null;
        if (!value.TryGetValue<long>(out var seconds) || seconds is < 1 or > 31_536_000)
            return OpenAIErrors.Error(http, 400, "invalid_value", "expires_in_seconds must be between 1 and 31536000.", "expires_in_seconds");
        expiresAt = state.Now + seconds;
        return null;
    }

    /// <summary>Measured: <c>currency</c> must be the string <c>"USD"</c> — <c>"usd"</c> is 400 <c>invalid_value</c>
    /// "Invalid value: 'usd'. Value must be 'USD'." with param <c>spend_limit.currency</c>. <c>threshold_amount</c> is
    /// whole US cents, at least 1 (1 was accepted). <c>interval</c>: <c>month</c>.</summary>
    private static IResult? Spend(HttpContext http, JsonObject body, out long? cents)
    {
        cents = null;
        if (body["spend_limit"] is not JsonObject limit) return null;
        var currency = limit["currency"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null;
        if (currency != "USD")
            return OpenAIErrors.Error(http, 400, "invalid_value", $"Invalid value: '{currency}'. Value must be 'USD'.", "spend_limit.currency");
        if (limit["interval"] is JsonValue i && (!i.TryGetValue<string>(out var interval) || interval != "month"))
            return OpenAIErrors.Error(http, 400, "invalid_value", $"Invalid value: '{limit["interval"]}'. Value must be 'month'.", "spend_limit.interval");
        if (limit["threshold_amount"] is not JsonValue amount || amount.GetValueKind() != JsonValueKind.Number
            || !amount.TryGetValue<long>(out var value) || value < 1)
            return OpenAIErrors.Error(http, 400, "invalid_value", "threshold_amount must be an integer number of US cents, at least 1.", "spend_limit.threshold_amount");
        cents = value;
        return null;
    }

    private static OpenAIKey NewKey(OpenAIEmulatorState state, OpenAIProject project, OpenAIServiceAccount account, string name, long? expiresAt)
    {
        var key = new OpenAIKey
        {
            Id = OpenAIEmulatorState.NewId("key_", 16), Name = name, ServiceAccountId = account.Id, CreatedAt = state.Now, ExpiresAt = expiresAt,
            Value = OpenAIEmulatorState.NewServiceAccountKey(),
            PolicyAtMint = project.Policy,
        };
        project.Keys[key.Id] = key;
        return key;
    }

    // ---- shapes ----

    internal static JsonObject ProjectJson(OpenAIProject p) => new()
    {
        ["id"] = p.Id, ["object"] = "organization.project", ["name"] = p.Name, ["created_at"] = p.CreatedAt,
        ["archived_at"] = p.ArchivedAt, ["status"] = p.ArchivedAt is null ? "active" : "archived", ["residency"] = p.Residency,
    };

    private static JsonObject Permissions(OpenAIProject p) => new()
    {
        ["object"] = "project.model_permissions", ["mode"] = p.Policy.Mode,
        ["model_ids"] = new JsonArray(p.Policy.Models.Select(m => (JsonNode)m).ToArray()),
    };

    /// <summary>Measured shape, with the image and batch limits the real one carries.</summary>
    private static JsonObject RateLimit(string model, long[] limit) => new()
    {
        ["id"] = "rl-" + model, ["object"] = "project.rate_limit",
        ["batch_1_day_max_input_tokens"] = 1_350_000, ["max_images_per_1_minute"] = 50_000,
        ["max_requests_per_1_minute"] = limit[1], ["max_tokens_per_1_minute"] = limit[0], ["model"] = model,
    };

    private static JsonObject AccountJson(OpenAIServiceAccount a) => new()
    {
        ["id"] = a.Id, ["object"] = "organization.project.service_account", ["created_at"] = a.CreatedAt, ["name"] = a.Name, ["role"] = a.Role,
    };

    private static JsonObject? SpendLimitJson(OpenAIKey k) => k.SpendLimitCents is { } cents ? new JsonObject
    {
        // Measured echo: {"currency":"USD","enforcement":{"status":"inactive"},"interval":"month","threshold_amount":1}
        ["currency"] = "USD", ["enforcement"] = new JsonObject { ["status"] = k.Enforcing ? "enforcing" : "inactive" },
        ["interval"] = "month", ["threshold_amount"] = cents,
    } : null;

    /// <summary>The one answer that carries the key value.</summary>
    private static JsonObject KeyCreated(OpenAIKey k)
    {
        var json = new JsonObject
        {
            ["id"] = k.Id, ["object"] = "organization.project.service_account.api_key", ["created_at"] = k.CreatedAt,
            ["expires_at"] = k.ExpiresAt, ["name"] = k.Name,
        };
        if (SpendLimitJson(k) is { } limit) json["spend_limit"] = limit;
        json["value"] = k.Value;
        return json;
    }

    private static JsonObject KeyJson(OpenAIProject p, OpenAIKey k)
    {
        JsonObject owner = k.ServiceAccountId is { } sa
            ? new JsonObject
            {
                ["type"] = "service_account",
                ["service_account"] = p.ServiceAccounts.TryGetValue(sa, out var a) ? AccountJson(a) : new JsonObject { ["id"] = sa },
            }
            : new JsonObject { ["type"] = "user", ["user"] = new JsonObject { ["id"] = "user-emulatoroperator000000", ["name"] = "Anders Berg", ["email"] = "anders.berg@tangkraft.test", ["role"] = "owner" } };
        var json = new JsonObject
        {
            ["id"] = k.Id, ["object"] = "organization.project.api_key", ["created_at"] = k.CreatedAt,
            ["status"] = k.DeletedAt is null ? "active" : "inactive", ["deleted_at"] = k.DeletedAt, ["expires_at"] = k.ExpiresAt,
            ["last_used_at"] = k.LastUsedAt, ["name"] = k.Name, ["owner"] = owner, ["owner_project_access"] = "active",
            ["redacted_value"] = OpenAIEmulatorState.Mask(k.Value),
            ["spend_limit"] = SpendLimitJson(k),
        };
        return json;
    }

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
        });
    }

    internal static async Task<JsonObject> Body(HttpContext http)
    {
        try { return await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }
}
