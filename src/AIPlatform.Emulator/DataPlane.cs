using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace AIPlatform.Emulator;

/// <summary>
/// L3 at the origin root (spec §9): <c>/openai/v1</c> and <c>/anthropic</c>, each request routed to the
/// upstream of the platform model it resolves to (role → platform model → upstream + upstream model), with
/// the kill switch, limits, caller context and the usage tee (contracts C§3.7). An upstream is a Foundry
/// emulator (mirrored key), an OpenAI-compatible service (the platform's own key for it, never the
/// caller's), or the in-process fake. <c>/anthropic</c> is served when some model lists
/// <c>anthropic.messages</c>; the platform never translates between protocols (spec §10.3).
/// </summary>
internal static class DataPlane
{
    public const string ContextPrefix = "ai-platform-";
    public const string GeographyHeader = "ai-platform-geography";
    // Spec Draft 3 §9.5: user and connector are reserved on every surface (set only by /mcp), so a caller's value is
    // removed here, never relayed to an upstream that may trust them.
    private static readonly string[] Reserved = ["project", "app", "stage", "developer", "user", "connector"];
    private static readonly string[] KeyHeaders = ["authorization", "x-api-key", "api-key"];

    internal static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer",
        "Proxy-Authenticate", "Proxy-Authorization", "Host", "Content-Length", "Accept-Encoding",
    };

    /// <summary>Credential headers of every convention, so none reaches the upstream.</summary>
    internal static readonly HashSet<string> CredentialHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        // Every header of the §9.2 table, accepted or not (gap G-21): an APIM-configured SDK may
        // still send its real key in Ocp-Apim-Subscription-Key, and that must never reach the upstream.
        "Authorization", "x-api-key", "api-key", "Ocp-Apim-Subscription-Key", "anthropic-api-key", "Cookie",
    };

    /// <summary>A caller's account and attribution headers (spec §19.17): never relayed to any upstream, not only to
    /// those whose provider knows them. A provider that attributes sets its own after this filter.</summary>
    internal static readonly HashSet<string> CallerAccountHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "anthropic-workspace-id", "anthropic-user-profile-id",
    };

    internal static bool UpstreamOnly(string name) =>
        name.StartsWith("x-foundry-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("x-gateway-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("x-envoy-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("azureml-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("apim-", StringComparison.OrdinalIgnoreCase) // §9.8: upstream identifiers stay upstream
        || name.StartsWith("openai-", StringComparison.OrdinalIgnoreCase)      // openai-organization, openai-project, …
        || name.StartsWith("x-vercel-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("anthropic-organization", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("cf-", StringComparison.OrdinalIgnoreCase)
        // A routing gateway takes the model from this header over the body's (measured at one 2026-12-13): the model is
        // the platform's to set from the grant, for every upstream, not only those known to read it.
        || name.Equals("ai-model-id", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
        || name.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase);

    public static void Map(WebApplication app)
    {
        app.MapPost("/openai/v1/chat/completions", (HttpContext c) => Inference(c, "chat/completions", "openai.chat"));
        app.MapPost("/openai/v1/responses", (HttpContext c) => Inference(c, "responses", "openai.responses"));
        // Served only when some model lists openai.embeddings (spec §9.1: one path per protocol the catalogue offers).
        app.MapPost("/openai/v1/embeddings", (HttpContext c) =>
            c.RequestServices.GetRequiredService<EmulatorConfig>().Models.Any(m => m.Protocols.Contains(Embeddings))
                ? Inference(c, "embeddings", Embeddings)
                : OpenAIError(c, 404, null, $"Unknown path {c.Request.Path}. This platform serves {string.Join(", ", ServedOpenAI.Where(p => p != "POST /embeddings"))}.", "invalid_request_error", null).ExecuteAsync(c));
        app.MapGet("/openai/v1/models", Models);
        app.Map("/openai/{**rest}", (HttpContext c) =>
            OpenAIError(c, 404, null, $"Unknown path {c.Request.Path}. This platform serves {string.Join(", ", ServedOpenAI)}.", "invalid_request_error", null));
        app.MapPost("/anthropic/v1/messages", (HttpContext c) =>
            AnthropicOffered(c) ? Inference(c, "v1/messages", Anthropic) : NotOffered(c).ExecuteAsync(c));
        app.MapPost("/anthropic/v1/messages/count_tokens", (HttpContext c) =>
            AnthropicOffered(c) ? Inference(c, "v1/messages/count_tokens", Anthropic, countOnly: true) : NotOffered(c).ExecuteAsync(c));
        app.MapGet("/anthropic/v1/models", (HttpContext c) => AnthropicOffered(c) ? AnthropicModels(c) : NotOffered(c));
        app.Map("/anthropic/{**rest}", (HttpContext c) => AnthropicOffered(c)
            ? AnthropicError(c, 404, null, $"not_found: Unknown path {c.Request.Path}. This platform serves POST /v1/messages, POST /v1/messages/count_tokens and GET /v1/models.")
            : NotOffered(c));
        app.Map("/mcp/{**rest}", (HttpContext c) => Results.NotFound());
    }

    public const string Anthropic = "anthropic.messages";
    public const string Embeddings = "openai.embeddings";

    private static bool AnthropicOffered(HttpContext c) =>
        c.RequestServices.GetRequiredService<EmulatorConfig>().Models.Any(m => m.Protocols.Contains(Anthropic));

    private static IResult NotOffered(HttpContext c) =>
        AnthropicError(c, 404, null, "not_found: anthropic.messages is not offered by this platform.");

    private static readonly string[] ServedOpenAI = ["GET /models", "POST /chat/completions", "POST /responses", "POST /embeddings"];

    // ---- errors (spec §9.8) ----

    // `code` is a §19.3 protocol code, or null for native OpenAI errors the registry does not cover (an unknown
    // path), as the OpenAI API itself answers them. Every case of the §9.8 table carries its code: null is not one.
    private static IResult OpenAIError(HttpContext context, int status, string? code, string message, string type, string? param, int? retryAfter = null, string? limit = null)
    {
        if (retryAfter is not null) context.Response.Headers.RetryAfter = retryAfter.Value.ToString();
        if (limit is not null) context.Response.Headers[ContextPrefix + "limit"] = limit;
        return Results.Json(new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = param, ["code"] = code },
        }, Wire.Options, statusCode: status);
    }

    // On /anthropic: the Messages error shape, the protocol code first in the message (spec §9.8).
    private static IResult AnthropicError(HttpContext context, int status, string? code, string message, int? retryAfter = null, string? limit = null)
    {
        if (retryAfter is not null) context.Response.Headers.RetryAfter = retryAfter.Value.ToString();
        if (limit is not null) context.Response.Headers[ContextPrefix + "limit"] = limit;
        var type = code is "upstream_budget_exhausted" or "credential_not_ready" ? "overloaded_error" : status switch
        {
            400 or 413 or 422 => "invalid_request_error",
            401 => "authentication_error",
            403 => "permission_error",
            404 => "not_found_error",
            429 => "rate_limit_error",
            529 => "overloaded_error",
            _ => "api_error",
        };
        return Results.Json(new JsonObject
        {
            ["type"] = "error",
            ["error"] = new JsonObject { ["type"] = type, ["message"] = code is null ? message : $"{code}: {message}" },
        }, Wire.Options, statusCode: status);
    }

    /// <summary>One refusal in the surface's own shape: OpenAI on <c>/openai</c>, Messages on <c>/anthropic</c>.</summary>
    internal static IResult Refuse(HttpContext c, string protocol, int status, string? code, string message, string openAIType, string? param = null,
        int? retryAfter = null, string? limit = null) =>
        protocol == Anthropic
            ? AnthropicError(c, status, code, message, retryAfter, limit)
            : OpenAIError(c, status, code, message, openAIType, param, retryAfter, limit);

    /// <summary>The status of each upstream-side code of the §9.8 table.</summary>
    internal static int StatusOf(string code) => code switch
    {
        "upstream_rate_limited" => 429,
        "upstream_unavailable" or "model_unavailable" => 502,
        "upstream_budget_exhausted" or "credential_not_ready" => 503,
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Not an upstream-side code of spec §9.8."),
    };

    /// <summary>A refusal that is about the upstream or the platform, not the caller (spec §9.7, §9.8, §9.11): the
    /// code's status, OpenAI <c>type</c> and Anthropic <c>error.type</c> from the §9.8 table. A <c>503</c> always
    /// carries <c>Retry-After</c> [D9.7-6, D9.8-14].</summary>
    internal static IResult Upstream(HttpContext c, string protocol, string code, string message, int? retryAfter = null)
    {
        var status = StatusOf(code);
        if (status == 503) retryAfter ??= 30;
        return Refuse(c, protocol, status, code, message, status == 429 ? "rate_limit_error" : "server_error", null, retryAfter);
    }

    internal static IResult Invalid(HttpContext c, string protocol = "openai.chat") =>
        Refuse(c, protocol, 401, "invalid_credential", "Missing, unknown, expired or revoked key.", "invalid_request_error");

    private static IResult Forbidden(HttpContext c, string code, string message, string? param = null, string protocol = "openai.chat") =>
        Refuse(c, protocol, 403, code, message, "invalid_request_error", param);

    // ---- credential (spec §9.2) ----

    internal sealed record Holder(CredentialRecord Credential, RegistrationRecord Registration, ProjectRecord Project);

    /// <summary>The one credential a request presents, and the header it came in (spec §9.2).</summary>
    internal static (string Header, string Value)? Presented(HttpContext context)
    {
        var auth = context.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth[7..].Trim() is { Length: > 0 } bearer) return ("authorization", bearer);
        // Authorization wins when headers disagree; otherwise the first non-empty of the others.
        foreach (var header in KeyHeaders.Skip(1))
            if (context.Request.Headers[header].ToString() is { Length: > 0 } value) return (header, value);
        return null;
    }

    internal static Holder? Authenticate(HttpContext context)
    {
        var presented = Presented(context)?.Value;
        if (presented is null || !presented.StartsWith(context.RequestServices.GetRequiredService<EmulatorConfig>().KeyPrefix, StringComparison.Ordinal)) return null;

        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var now = DateTimeOffset.UtcNow;
        var hash = Ids.Sha256Hex(presented);
        lock (store.Gate)
        {
            var credential = store.CredentialByHash(hash);
            if (credential is null || !credential.IsLive(now)) return null;
            var registration = store.Registration(credential.RegistrationKey);
            var project = store.Project(credential.Project);
            if (registration is null || project is null) return null;
            credential.LastUsedAt = now;
            return new Holder(credential, registration, project);
        }
    }

    internal static string Name(Holder h) => $"{h.Credential.Project}/{h.Credential.App} ({h.Credential.Stage})";

    // ---- GET /openai/v1/models (spec §9.3) ----

    private static IResult Models(HttpContext context)
    {
        var holder = Authenticate(context);
        if (holder is null) return Invalid(context);
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        // §8.10: a suspended registration is not served, and the models list is no exception — a
        // client probing access with this "standard call" (§9.3) must see the same answer as inference.
        if (holder.Registration.Suspended) return Forbidden(context, "registration_suspended", $"The registration {Name(holder)} is suspended.");
        if (holder.Registration.Status == "pending") return Forbidden(context, "registration_pending", $"The registration {Name(holder)} is waiting for approval.");
        var reg = holder.Registration;
        // §9.6: every successful L3 response carries the caller context and the served geography;
        // for the list that is the union of the granted models' geographies.
        var geographies = reg.Status == "active"
            ? reg.Roles.Values.Select(r => config.FindModel(r.Model)).Where(m => m is not null).SelectMany(m => m!.Geography).Distinct().Order(StringComparer.Ordinal).ToArray()
            : [];
        context.Response.Headers[GeographyHeader] = string.Join(",", geographies);
        context.Response.Headers[ContextPrefix + "project"] = reg.Project;
        context.Response.Headers[ContextPrefix + "app"] = reg.App;
        context.Response.Headers[ContextPrefix + "stage"] = reg.Stage;
        var created = holder.Registration.CreatedAt.ToUnixTimeSeconds();
        var ids = holder.Registration.Status == "active"
            ? holder.Registration.Roles.Keys.Order(StringComparer.Ordinal)
                .Concat(holder.Registration.Roles.Values.Select(r => r.Model).Distinct().Order(StringComparer.Ordinal))
                .Distinct()
            : [];
        return Results.Json(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(ids.Select(id => (JsonNode)new JsonObject
            {
                ["id"] = id, ["object"] = "model", ["created"] = created, ["owned_by"] = config.PublicUrl,
            }).ToArray()),
        }, Wire.Options);
    }

    // ---- GET {anthropic}/v1/models (spec §9.3) ----

    private static IResult AnthropicModels(HttpContext context)
    {
        var holder = Authenticate(context);
        if (holder is null) return Invalid(context, Anthropic);
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var reg = holder.Registration;
        if (reg.Suspended) return Forbidden(context, "registration_suspended", $"The registration {Name(holder)} is suspended.", protocol: Anthropic);
        if (reg.Status == "pending") return Forbidden(context, "registration_pending", $"The registration {Name(holder)} is waiting for approval.", protocol: Anthropic);
        // The same set as {openai}/models, limited to what is reachable over Messages.
        var reachable = reg.Status == "active"
            ? reg.Roles.Where(r => config.FindModel(r.Value.Model)?.Protocols.Contains(Anthropic) == true)
                .SelectMany(r => new[] { r.Key, r.Value.Model }).Distinct().Order(StringComparer.Ordinal).ToList()
            : [];
        var geographies = reg.Status == "active"
            ? reg.Roles.Values.Select(r => config.FindModel(r.Model)).Where(m => m is not null && m.Protocols.Contains(Anthropic))
                .SelectMany(m => m!.Geography).Distinct().Order(StringComparer.Ordinal).ToArray()
            : [];
        var limit = int.TryParse(context.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 20;
        var afterId = context.Request.Query["after_id"].ToString();
        var page = reachable.SkipWhile(id => afterId.Length > 0 && string.CompareOrdinal(id, afterId) <= 0).Take(limit).ToList();
        context.Response.Headers[GeographyHeader] = string.Join(",", geographies);
        context.Response.Headers[ContextPrefix + "project"] = reg.Project;
        context.Response.Headers[ContextPrefix + "app"] = reg.App;
        context.Response.Headers[ContextPrefix + "stage"] = reg.Stage;
        var created = Time.Iso(reg.CreatedAt);
        return Results.Json(new JsonObject
        {
            ["data"] = new JsonArray(page.Select(id => (JsonNode)new JsonObject
            {
                ["type"] = "model", ["id"] = id, ["display_name"] = id, ["created_at"] = created,
            }).ToArray()),
            ["has_more"] = reachable.Count > 0 && page.Count > 0 && page[^1] != reachable[^1],
            ["first_id"] = page.FirstOrDefault(),
            ["last_id"] = page.LastOrDefault(),
        }, Wire.Options);
    }

    // ---- inference ----

    private static async Task Inference(HttpContext context, string path, string protocol, bool countOnly = false)
    {
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        var store = services.GetRequiredService<PlatformStore>();
        var windows = services.GetRequiredService<LimitWindows>();
        var mirror = services.GetRequiredService<UpstreamMirror>();
        var native = services.GetRequiredService<Native.NativeKeys>();
        var http = services.GetRequiredService<IHttpClientFactory>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.DataPlane");
        Task Fail(IResult result) => result.ExecuteAsync(context);

        // 1. Credential.
        var holder = Authenticate(context);
        if (holder is null) { await Fail(Invalid(context, protocol)); return; }
        var reg = holder.Registration;

        // 2. Registration state, read from memory on every request (the kill switch, spec §8.10).
        if (reg.Suspended)
        {
            await Fail(Forbidden(context, "registration_suspended", $"The registration {Name(holder)} is suspended.", protocol: protocol));
            return;
        }
        if (reg.Status == "pending")
        {
            await Fail(Forbidden(context, "registration_pending", $"The registration {Name(holder)} is waiting for approval.", protocol: protocol));
            return;
        }

        // 3. Model.
        byte[] raw;
        using (var ms = new MemoryStream())
        {
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);
            raw = ms.ToArray();
        }
        // Only `model` is read here: which upstream serves the request, and so whether the body is parsed at
        // all (full) or forwarded as it came (passthrough), is known only once the model is resolved.
        var peek = Native.ModelPeek.Read(raw);
        if (!peek.IsObject)
        {
            await Fail(Refuse(context, protocol, 400, "invalid_request", "The request body must be a JSON object.", "invalid_request_error"));
            return;
        }
        // Two `model` members: the platform would judge one and the upstream might serve the other (spec §9.4), on
        // either data plane (the full plane's parser would otherwise throw when it sets the model).
        if (peek.Count > 1)
        {
            await Fail(Refuse(context, protocol, 400, "invalid_request", "The request body names 'model' more than once.", "invalid_request_error", "model"));
            return;
        }
        var callerModel = peek.Model;
        var model = reg.Status == "active" ? Grants.ResolveForCall(config, reg, callerModel) : null;
        if (model is null)
        {
            var why = reg.Status == "denied" ? $" The registration's grant is denied." : "";
            await Fail(Forbidden(context, "model_not_allowed", $"Model '{callerModel}' is not granted to {Name(holder)}.{why}", "model", protocol));
            return;
        }
        if (!Geo.Within(model.Geography, reg.Boundary) || !Geo.Within(model.Geography, config.ProjectPolicy.DataBoundary))
        {
            await Fail(Forbidden(context, "boundary_violation", $"Model '{callerModel}' is served in {string.Join(", ", model.Geography)}, outside the boundary of {Name(holder)}.", "model", protocol));
            return;
        }
        if (!model.Protocols.Contains(protocol))
        {
            await Fail(Forbidden(context, "model_not_allowed", $"Model '{callerModel}' is not reachable over {protocol} for {Name(holder)}.", "model", protocol));
            return;
        }
        // anthropic-beta is platform-owned (spec §9.1 [D9.1-3], §9.10): every value on the allow-list, or nothing is
        // sent. On every surface, not only Messages: an upstream that reads the header on its OpenAI-compatible
        // surface too (a gateway that routes to Anthropic models) would otherwise get an unchecked value.
        if (AnthropicBetas.Refused(context.Request.Headers[AnthropicBetas.Header], AnthropicBetas.For(config, config.FindUpstream(model.Upstream))) is { } beta)
        {
            await Fail(Refuse(context, protocol, 400, "field_not_allowed",
                $"anthropic-beta: '{beta}' is not on this platform's allow-list; the request was not sent.", "invalid_request_error", AnthropicBetas.Header));
            return;
        }

        // 4. Limits: checked, counted and reserved in one step (spec §9.7 [D9.7-4, D9.7-7]). The ticket is released
        // on every way out of here; a request the platform refuses before it goes upstream is not counted.
        var now = DateTimeOffset.UtcNow;
        LimitWindows.Ticket? admitted = null;
        var reserve = Reservation.Of(raw);
        if (!countOnly)
        {
            var (ticket, hit) = windows.Admit(reg.Key, reg.Limits, reserve, now);
            if (hit is { } h)
            {
                await Fail(Refuse(context, protocol, 429, "token_limit_exceeded", $"Limit reached for {Name(holder)}: {h.Limit}.", "rate_limit_error", null,
                    h.RetryAfter, h.Limit));
                return;
            }
            admitted = ticket;
        }
        using var admission = admitted;

        // 5. The upstream of this platform model (spec §10.1: the upstream model is the platform's configuration only).
        var upstream = config.FindUpstream(model.Upstream);
        var reachable = upstream switch
        {
            null => false,
            { IsFake: true } => true,
            { IsFoundry: true } => !string.IsNullOrEmpty(upstream.BaseUrl) && protocol != Anthropic,
            _ => !string.IsNullOrEmpty(protocol == Anthropic ? upstream.AnthropicBaseUrl : upstream.BaseUrl),
        };
        if (!reachable)
        {
            await Fail(Upstream(context, protocol, "upstream_unavailable", $"No model service is configured for '{callerModel}'."));
            return;
        }
        // Members that change where the request is processed, what the service keeps, what it costs, how it is routed
        // or who it is attributed to (Native.RequestFields): judged on the raw body, so both planes enforce the same.
        // A caller asking for something the platform does not allow gets the platform's 400, never a quiet rewrite.
        var verdict = Native.RequestFields.Check(raw, native.RequestFieldsFor(upstream!, protocol, model), upstream!.IsPassthrough, countOnly);
        if (verdict.Refused)
        {
            log.LogInformation("Refused {Field} for {Registration} on {Upstream} ({Protocol})", verdict.Field, reg.Key, upstream.Id, protocol);
            await Fail(Refuse(context, protocol, 400, verdict.Code, verdict.Message!, "invalid_request_error", verdict.Field));
            return;
        }
        if (upstream.IsPassthrough)
        {
            // Tokens reach the platform late here, if at all: the reservation is released when the answer ends.
            if (admission is not null) admission.Forwarded = true;
            await Native.Passthrough.ForwardAsync(context, upstream, model, holder, raw, peek, path, protocol, countOnly, now, verdict);
            return;
        }

        // 6. Forward: upstream model id in `model`, usage requested for streamed chat (gap G-16).
        var body = (JsonObject)JsonNode.Parse(raw)!;
        body["model"] = model.Deployment;
        Native.RequestFields.Apply(body, verdict);
        if (verdict.Strip.Count > 0) log.LogInformation("Removed {Members} for {Registration} on {Upstream} ({Protocol})", string.Join(", ", verdict.Strip), reg.Key, upstream.Id, protocol);
        var stream = body["stream"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.True;
        var dropUsageChunk = false;
        if (protocol == "openai.chat" && stream)
        {
            var options = body["stream_options"] as JsonObject;
            var asked = options?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
            if (!asked)
            {
                options ??= [];
                options["include_usage"] = true;
                body["stream_options"] = options;
                dropUsageChunk = true;
            }
        }
        var provider = native.ProviderOf(upstream);
        provider.PrepareBody(upstream, protocol, reg.Key, body);
        var forwardBody = Encoding.UTF8.GetBytes(body.ToJsonString(Wire.Options));
        var target = upstream switch
        {
            { IsFake: true } => "",
            { IsFoundry: true } => $"{upstream.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(upstream.Account)}/openai/v1/{path}",
            _ when protocol == Anthropic => $"{upstream.AnthropicBaseUrl!.TrimEnd('/')}/{path}",
            _ => $"{upstream.BaseUrl.TrimEnd('/')}/{path}",
        };

        HttpRequestMessage Build(string? key)
        {
            var message = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(forwardBody) };
            message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            CopyRequestHeaders(context, message, upstream, holder);
            provider.PrepareHeaders(upstream, protocol, reg.Key, message);
            if (upstream.IsFoundry)
                message.Headers.TryAddWithoutValidation("api-key", mirror.UpstreamKey(holder.Credential.Id));
            else
            {
                // The platform's own key for this upstream, or the credential's native key there (spec §9.2: the
                // caller's credential never goes upstream). Only `native.keys: caller` sends the caller's own value.
                native.AddKey(message, upstream, key ?? Presented(context)!.Value.Value, protocol == Anthropic);
            }
            return message;
        }

        HttpResponseMessage response;
        byte[]? errorBody = null;
        string? presentedKey = null;
        if (admission is not null) admission.Forwarded = true;

        // Spec §14.2 [D14-2]: what the upstream answered may be billed, so it is counted, whether or not the caller
        // gets it. Tokens the platform did not see in full make it an unmetered request: its row reports none of
        // them (unmeteredRequests counts requests "whose tokens are not included"), and what was seen of them still
        // counts against the limits: at least the request's reservation, so that a caller who cuts every answer
        // short of its usage cannot consume beyond the limit's bound (spec §9.7 [D9.7-7]). Once per request.
        var metered = 0;
        // An answer the platform does not count (an upstream refusal, a relayed error) is settled too: a caller that
        // leaves afterwards does not turn it into a counted request.
        void NotBilled() => Interlocked.Exchange(ref metered, 1);
        void Meter(TokenCount? usage, bool partial)
        {
            if (countOnly || Interlocked.Exchange(ref metered, 1) == 1) return;
            var missing = usage is null || partial;
            var seen = (usage?.Input ?? 0) + (usage?.Output ?? 0);
            var record = new UsageRecord
            {
                Ts = now, Project = reg.Project, App = reg.App, Stage = reg.Stage, Developer = holder.Credential.Developer,
                CredentialId = holder.Credential.Id, PlatformModel = model.Id, Geography = string.Join(",", model.Geography),
                Requests = 1, UsageMissing = missing,
            };
            if (missing) record.ChargedTokens = Math.Max(seen, reserve);
            else (record.InputTokens, record.OutputTokens, record.CachedInputTokens) = (usage!.Input, usage.Output, usage.Cached);
            if (admission is not null) admission.Settle(record.LimitTokens, now);
            else windows.Add(reg.Key, record.LimitTokens, now);
            store.AppendUsage(record);
        }
        // A caller that goes away once the request has left (while the upstream answers, or mid-stream before the
        // event that carries the usage) is still counted: the upstream may bill it. Without this, aborting every
        // stream before its last event would consume tokens no limit and no ledger ever sees.
        var relayed = new StrongBox<TokenCount?>();
        // On every way out, an exception included: a registration on RequestAborted is not enough, since the abort
        // unwinds this method inside the same Cancel() and disposes the registration before its turn.
        using var abandoned = new OnExit(() =>
        {
            if (!context.RequestAborted.IsCancellationRequested) return;
            try { Meter(relayed.Value, partial: true); }
            catch (Exception e) { log.LogWarning(e, "Could not count the abandoned request of {Registration}", reg.Key); }
        });
        if (upstream.IsFake)
        {
            response = countOnly ? FakeLlm.CountTokens(body) : FakeLlm.Respond(upstream, model, protocol, body, stream);
        }
        else
        {
            var client = http.CreateClient(UpstreamMirror.ClientName);
            try
            {
                if (upstream.IsFoundry)
                {
                    using var first = Build(null);
                    response = await client.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        // The upstream forgot the key (it restarted): mirror it now and try once more.
                        response.Dispose();
                        await mirror.PushAsync(upstream, holder.Credential, context.RequestAborted);
                        using var second = Build(null);
                        response = await client.SendAsync(second, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        // Its refusals mean what any upstream's do (spec §9.11): the mirrored key holds none of the
                        // registration's limits, so a 429 is throttling and a 401/403 the platform's own key.
                        var outcome = await Native.UpstreamExchange.ErrorAsync(response, mirror.UpstreamKey(holder.Credential.Id), context.RequestAborted);
                        if (Native.UpstreamExchange.Map(context, protocol, outcome, log, upstream, reg.Key) is { } mapped)
                        {
                            NotBilled();
                            response.Dispose();
                            await Fail(mapped);
                            return;
                        }
                        errorBody = outcome.ErrorBody ?? [];
                    }
                }
                else
                {
                    var outcome = await Native.UpstreamExchange.SendAsync(context, protocol, native, upstream, holder.Credential, Build, context.RequestAborted, model.Deployment, callerModel);
                    if (outcome is null) { NotBilled(); return; }
                    if (Native.UpstreamExchange.Map(context, protocol, outcome, log, upstream, reg.Key) is { } mapped)
                    {
                        NotBilled();
                        outcome.Response.Dispose();
                        await Fail(mapped);
                        return;
                    }
                    (response, errorBody, presentedKey) = (outcome.Response, outcome.ErrorBody, outcome.Key);
                }
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or JsonException)
            {
                NotBilled();
                log.LogWarning("Upstream {Upstream} unreachable for {Registration}: {Message}", upstream.Id, reg.Key, e.Message);
                await Fail(Upstream(context, protocol, "upstream_unavailable", "The model service is not reachable."));
                return;
            }
        }

        // 7. Response.
        if (!response.IsSuccessStatusCode) NotBilled();
        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (HopByHop.Contains(name) || UpstreamOnly(name) || native.UpstreamOnly(upstream, name) || name.StartsWith(ContextPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!native.RelaysResponseHeader(upstream, name)) continue;
                if (Native.UpstreamExchange.Leaks(native.ProviderOf(upstream), upstream, values, presentedKey)) continue;
                context.Response.Headers[name] = values.ToArray();
            }
            context.Response.Headers[GeographyHeader] = string.Join(",", model.Geography);
            context.Response.Headers[ContextPrefix + "project"] = reg.Project;
            context.Response.Headers[ContextPrefix + "app"] = reg.App;
            context.Response.Headers[ContextPrefix + "stage"] = reg.Stage;

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            TokenCount? usage = null;
            if (errorBody is null && mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                await using var upstreamStream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
                // Spec §9.4 [D9.4-10]: the served model is checked on every event. Nothing is sent before the first
                // event, so a mismatch found there is still a whole 502; later, the stream ends with the surface's
                // error event carrying model_unavailable instead of completing normally.
                var relay = await RelayEvents(upstreamStream, context, protocol, callerModel!, dropUsageChunk, relayed, json => provider.SanitizeAnswer(upstream, json),
                    json =>
                    {
                        if (OtherModel(provider.ServedModels(upstream, json), model.Deployment) is not { } other) return false;
                        log.LogWarning("Upstream {Upstream} streamed an answer from model {Served} for {Registration}, which was granted {Model}; ended", upstream.Id, other, reg.Key, model.Id);
                        return true;
                    });
                if (relay.Mismatch && !context.Response.HasStarted)
                {
                    Meter(relay.Usage, partial: true);
                    context.Response.Headers.Clear();
                    await Upstream(context, protocol, "model_unavailable", "The model service answered from a model other than the one granted.").ExecuteAsync(context);
                    return;
                }
                usage = relay.Usage;
                // Ended early on another model: the upstream's final count was never read.
                if (relay.Mismatch) { Meter(usage, partial: true); return; }
            }
            else
            {
                var bytes = errorBody ?? await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
                if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) && response.IsSuccessStatusCode)
                {
                    try
                    {
                        if (JsonNode.Parse(bytes) is JsonObject json)
                        {
                            if (OtherModel(provider.ServedModels(upstream, json), model.Deployment) is { } other)
                            {
                                // A routing upstream served another model than the one granted (a steering field the
                                // provider did not know to remove): the answer is not the grant's, so it is not relayed.
                                log.LogWarning("Upstream {Upstream} answered from model {Served} for {Registration}, which was granted {Model}; refused", upstream.Id, other, reg.Key, model.Id);
                                Meter(TokenCount.From(json["usage"] as JsonObject), partial: false);
                                context.Response.Headers.Clear();
                                await Upstream(context, protocol, "model_unavailable", "The model service answered from a model other than the one granted.").ExecuteAsync(context);
                                return;
                            }
                            usage = TokenCount.From(json["usage"] as JsonObject);
                            if (json["model"] is JsonValue) json["model"] = callerModel;
                            provider.SanitizeAnswer(upstream, json);
                            bytes = Encoding.UTF8.GetBytes(json.ToJsonString(Wire.Options));
                        }
                    }
                    catch (JsonException) { /* pass through untouched */ }
                }
                else if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    // A relayed error: the provider removes what names its routing (spec §9.8).
                    try
                    {
                        if (JsonNode.Parse(bytes) is JsonObject json && provider.SanitizeAnswer(upstream, json))
                            bytes = Encoding.UTF8.GetBytes(json.ToJsonString(Wire.Options));
                    }
                    catch (JsonException) { /* pass through untouched */ }
                }
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            }

            // 8. Usage tee. Counting tokens is not inference.
            if (response.IsSuccessStatusCode) Meter(usage, partial: false);
        }
    }

    /// <summary>Everything the caller sent that may go upstream, and the caller context the platform sets itself
    /// (spec §9.5). No credential: the caller adds the one this upstream gets.</summary>
    internal static void CopyRequestHeaders(HttpContext context, HttpRequestMessage message, UpstreamConfig upstream, Holder holder)
    {
        var reg = holder.Registration;
        var native = context.RequestServices.GetRequiredService<Native.NativeKeys>();
        foreach (var (name, values) in context.Request.Headers)
        {
            if (HopByHop.Contains(name) || CredentialHeaders.Contains(name) || UpstreamOnly(name) || native.UpstreamOnly(upstream, name)) continue;
            if (CallerAccountHeaders.Contains(name)) continue;
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            if (!native.ForwardsRequestHeader(upstream, name)) continue;
            if (name.StartsWith(ContextPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (!upstream.SendsCallerContext) continue;
                var key = name[ContextPrefix.Length..];
                // Reserved keys and the registration's own keys are the platform's to set.
                if (Reserved.Contains(key, StringComparer.OrdinalIgnoreCase) || reg.Context.Keys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
            }
            message.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        if (!upstream.SendsCallerContext) return;
        foreach (var (key, value) in reg.Context) message.Headers.TryAddWithoutValidation(ContextPrefix + key, value);
        message.Headers.TryAddWithoutValidation(ContextPrefix + "project", reg.Project);
        message.Headers.TryAddWithoutValidation(ContextPrefix + "app", reg.App);
        message.Headers.TryAddWithoutValidation(ContextPrefix + "stage", reg.Stage);
        if (holder.Credential.Developer is { } dev) message.Headers.TryAddWithoutValidation(ContextPrefix + "developer", dev);
    }

    /// <summary>The first served model id that is not <paramref name="deployment"/>, or null.</summary>
    private static string? OtherModel(IReadOnlyCollection<string> served, string deployment) =>
        served.FirstOrDefault(s => !string.Equals(s, deployment, StringComparison.OrdinalIgnoreCase));

    /// <summary>Runs an action when disposed: a <c>finally</c> without re-indenting what it guards.</summary>
    internal sealed class OnExit(Action action) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) action(); }
    }

    /// <summary>What <see cref="RelayEvents"/> did: the last usage it saw, and whether it stopped on a served-model
    /// mismatch (then, if the response has started, it has written the surface's error event).</summary>
    private readonly record struct Relayed(TokenCount? Usage, bool Mismatch);

    /// <summary>Relays SSE one event at a time: rewrites <c>model</c> back to the caller's value (gap G-15), finds
    /// the last usage, and drops the usage-only chat chunk the caller did not ask for. The response is started with
    /// the first event written, so a refusal found on the first event can still be a whole answer.
    /// <paramref name="mismatch"/> sees each JSON event before it is written; when it returns true the event is not
    /// relayed and the stream stops: before anything was sent, the caller answers instead (<see cref="Relayed.Mismatch"/>);
    /// after, the stream ends here with the surface's error event carrying <c>model_unavailable</c> (spec §9.4).</summary>
    private static async Task<Relayed> RelayEvents(Stream upstream, HttpContext context, string protocol, string callerModel, bool dropUsageChunk,
        StrongBox<TokenCount?>? seen = null, Func<JsonObject, bool>? sanitize = null, Func<JsonObject, bool>? mismatch = null)
    {
        TokenCount? usage = null;
        var ct = context.RequestAborted;
        using var reader = new StreamReader(upstream, Encoding.UTF8);
        var lines = new List<string>();
        var stopped = false;
        long? sequence = null;

        async Task Write(string text)
        {
            if (!context.Response.HasStarted) await context.Response.StartAsync(ct);
            await context.Response.WriteAsync(text, ct);
            await context.Response.Body.FlushAsync(ct);
        }

        async Task Emit()
        {
            if (lines.Count == 0) return;
            var output = new StringBuilder();
            var skip = false;
            foreach (var line in lines)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) { output.Append(line).Append('\n'); continue; }
                var payload = line[5..].TrimStart();
                JsonObject? json = null;
                if (payload != "[DONE]")
                {
                    try { json = JsonNode.Parse(payload) as JsonObject; }
                    catch (JsonException) { }
                }
                if (json is null) { output.Append(line).Append('\n'); continue; }
                if (mismatch?.Invoke(json) == true) { stopped = true; break; }
                if (json["sequence_number"] is JsonValue sn && sn.TryGetValue<long>(out var n)) sequence = n;

                if (json["usage"] is JsonObject chatUsage) usage = TokenCount.Merge(usage, TokenCount.From(chatUsage));
                if (json["message"] is JsonObject m)   // Messages: message_start carries the model and the input tokens
                {
                    if (m["usage"] is JsonObject messageUsage) usage = TokenCount.Merge(usage, TokenCount.From(messageUsage));
                    if (m["model"] is JsonValue) m["model"] = callerModel;
                }
                if (json["response"] is JsonObject r)
                {
                    if (r["usage"] is JsonObject responsesUsage) usage = TokenCount.Merge(usage, TokenCount.From(responsesUsage));
                    if (r["model"] is JsonValue) r["model"] = callerModel;
                }
                if (json["model"] is JsonValue) json["model"] = callerModel;
                if (seen is not null) seen.Value = usage;   // what a caller that goes away mid-stream has consumed so far
                if (dropUsageChunk && json["choices"] is JsonArray { Count: 0 } && json["usage"] is JsonObject) { skip = true; break; }
                sanitize?.Invoke(json);
                output.Append("data: ").Append(json.ToJsonString(Wire.Options)).Append('\n');
            }
            lines.Clear();
            if (stopped)
            {
                if (context.Response.HasStarted) await Write(ErrorEvent(protocol, "model_unavailable", "The model service answered from a model other than the one granted.", sequence));
                return;
            }
            if (skip) return;
            output.Append('\n');
            await Write(output.ToString());
        }

        while (!stopped && await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) await Emit();
            else lines.Add(line);
        }
        if (!stopped) await Emit();
        if (!stopped && !context.Response.HasStarted) await context.Response.StartAsync(ct);
        return new Relayed(usage, stopped);
    }

    /// <summary>The surface's own streamed error event (spec §9.4, §9.8): Chat Completions' <c>data: {"error": …}</c>,
    /// the Responses API's <c>error</c> event, and Messages' <c>error</c> event with the code first in its message.</summary>
    internal static string ErrorEvent(string protocol, string code, string message, long? lastSequence = null)
    {
        var status = StatusOf(code);
        string Json(JsonObject o) => o.ToJsonString(Wire.Options);
        return protocol switch
        {
            Anthropic => "event: error\ndata: " + Json(new JsonObject
            {
                ["type"] = "error",
                ["error"] = new JsonObject { ["type"] = status == 503 ? "overloaded_error" : status == 429 ? "rate_limit_error" : "api_error", ["message"] = $"{code}: {message}" },
            }) + "\n\n",
            "openai.responses" => "event: error\ndata: " + Json(new JsonObject
            {
                ["type"] = "error", ["code"] = code, ["message"] = message, ["param"] = null,
                ["sequence_number"] = (lastSequence ?? -1) + 1,
            }) + "\n\n",
            _ => "data: " + Json(new JsonObject
            {
                ["error"] = new JsonObject { ["message"] = message, ["type"] = status == 429 ? "rate_limit_error" : "server_error", ["param"] = null, ["code"] = code },
            }) + "\n\n",
        };
    }
}

/// <summary>Tokens from either API's usage object.</summary>
internal sealed record TokenCount(long Input, long Output, long Cached)
{
    /// <summary>A stream may report usage in parts (Messages: input at the start, output at the end).</summary>
    public static TokenCount? Merge(TokenCount? a, TokenCount? b) =>
        a is null ? b : b is null ? a : new(Math.Max(a.Input, b.Input), Math.Max(a.Output, b.Output), Math.Max(a.Cached, b.Cached));

    public static TokenCount? From(JsonObject? usage)
    {
        if (usage is null) return null;
        static long N(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
        if (usage.ContainsKey("prompt_tokens") || usage.ContainsKey("completion_tokens"))
            return new(N(usage["prompt_tokens"]), N(usage["completion_tokens"]), N(usage["prompt_tokens_details"]?["cached_tokens"]));
        // Messages: input_tokens leaves out the tokens read from and written to the prompt cache, which are billed
        // input all the same; they are counted in, as prompt_tokens counts its cached ones (spec §14.1).
        if (usage.ContainsKey("cache_read_input_tokens") || usage.ContainsKey("cache_creation_input_tokens"))
            return new(N(usage["input_tokens"]) + N(usage["cache_read_input_tokens"]) + N(usage["cache_creation_input_tokens"]),
                N(usage["output_tokens"]), N(usage["cache_read_input_tokens"]));
        if (usage.ContainsKey("input_tokens") || usage.ContainsKey("output_tokens"))
            return new(N(usage["input_tokens"]), N(usage["output_tokens"]), N(usage["input_tokens_details"]?["cached_tokens"]));
        return null;
    }
}
