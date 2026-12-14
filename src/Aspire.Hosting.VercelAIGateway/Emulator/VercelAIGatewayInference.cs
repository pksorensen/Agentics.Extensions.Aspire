using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.VercelAIGateway.Emulator;

/// <summary>
/// The gateway's public surface at <c>/v1</c>: the catalogue, credits, the spend report, the generation lookup and the
/// four inference routes. Shapes and the awkward parts are from the measurements of 2026-12-13/14 on a free-tier
/// account (the Vercel findings and live-measurement notes the README cites); where a shape was not seen live it is
/// the documented one, and the README says which.
/// </summary>
internal static class VercelAIGatewayInference
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // Measured on every answer of the real gateway (CORS lists its own control headers).
    private const string AllowHeaders = "Content-Type, Content-Encoding, Authorization, DPoP, ai-gateway-auth-method, ai-gateway-protocol-version, ai-model-id, " +
        "ai-language-model-id, ai-language-model-specification-version, ai-embedding-model-specification-version, ai-language-model-streaming, ai-reporting-tags, " +
        "ai-reporting-user, http-referer, x-title, x-ai-gateway-api-key, x-api-key, anthropic-beta, anthropic-version, idempotency-key, x-vercel-ai-gateway-team, " +
        "x-session-id, x-session-affinity";
    private const string ExposeHeaders = "retry-after, x-ai-gateway-token-count, x-should-retry, www-authenticate, dpop-nonce";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models", (Delegate)((HttpContext http, VercelAIGatewayState state) => Models(http, state)));
        endpoints.MapGet("/v1/credits", (Delegate)((HttpContext http, VercelAIGatewayState state) => Credits(http, state)));
        endpoints.MapGet("/v1/report", (Delegate)((HttpContext http, VercelAIGatewayState state) => Report(http, state)));
        endpoints.MapGet("/v1/generation", (Delegate)((HttpContext http, VercelAIGatewayState state) => Generation(http, state)));
        foreach (var path in new[] { "/v1/chat/completions", "/v1/responses", "/v1/embeddings", "/v1/messages", "/v1/messages/count_tokens" })
            endpoints.MapPost(path, (Delegate)((HttpContext http) => Inference(http, path)));
    }

    // =========================================================================================
    // the gateway's own headers and errors
    // =========================================================================================

    internal static void Stamp(HttpContext http)
    {
        var h = http.Response.Headers;
        h.Server = "Vercel";
        h["x-vercel-id"] = $"fra1::fra1::{RandomNumberGenerator.GetHexString(5, lowercase: true)}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{RandomNumberGenerator.GetHexString(12, lowercase: true)}";
        h["x-vercel-cache"] = "MISS";
        h["x-matched-path"] = http.Request.Path.Value ?? "/";
        h.CacheControl = "public, max-age=0, must-revalidate";
        h.AccessControlAllowOrigin = "*";
        h.AccessControlAllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
        h.AccessControlAllowHeaders = AllowHeaders;
        h.AccessControlExposeHeaders = ExposeHeaders;
        h.StrictTransportSecurity = "max-age=63072000; includeSubDomains; preload";
    }

    /// <summary><c>{"error":{"message","type","param"}}</c> on every path, Messages included (measured). A gated model's
    /// <c>param</c> repeats the error as an object (measured); others carry null.</summary>
    internal static IResult Error(int status, string type, string message, string? name = null, int? retryAfter = null, HttpContext? http = null,
        VercelAIGatewayModelSeed? routedTo = null, bool withParam = true)
    {
        if (retryAfter is not null && http is not null) http.Response.Headers.RetryAfter = retryAfter.Value.ToString(CultureInfo.InvariantCulture);
        var error = new JsonObject { ["message"] = message, ["type"] = type };
        if (withParam) error["param"] = name is null ? null : new JsonObject { ["error"] = message, ["type"] = type, ["statusCode"] = status, ["name"] = name, ["message"] = message };
        var answer = new JsonObject { ["error"] = error };
        // Measured on 403 (gated model), 429, ZDR and region refusals: the failed routing attempt rides along, top level.
        if (routedTo is not null) answer["providerMetadata"] = FailedRouting(routedTo);
        return Results.Json(answer, Web, statusCode: status);
    }

    /// <summary>The measured wording of a key's spent budget.</summary>
    internal static string BudgetExceeded(decimal spent, decimal limit) =>
        $"API key budget exceeded. Current spend: ${spent.ToString("0.00", CultureInfo.InvariantCulture)}, limit: ${limit.ToString("0.00", CultureInfo.InvariantCulture)}. " +
        "To keep sending requests, a team owner, member, or AI Gateway Budget Manager (or the key's creator, for a user-attributed key) needs to raise this key's budget " +
        "in AI Gateway Budgets & Spend (https://vercel.com/d?to=%2F%5Bteam%5D%2F%7E%2Fai-gateway%2Fbudgets%3Fdimension%3Dapi-key&title=AI+Gateway+Budgets+%26+Spend).";

    private static JsonObject FailedRouting(VercelAIGatewayModelSeed model) => new()
    {
        ["gateway"] = new JsonObject
        {
            ["routing"] = new JsonObject
            {
                ["originalModelId"] = model.Id, ["resolvedProvider"] = VercelAIGatewayCatalog.ProviderOf(model), ["fallbacksAvailable"] = new JsonArray(),
                ["canonicalSlug"] = model.Id, ["modelAttemptCount"] = 1,
                ["modelAttempts"] = new JsonArray(new JsonObject
                {
                    ["canonicalSlug"] = model.Id, ["success"] = false, ["providerAttemptCount"] = 0, ["providerAttempts"] = new JsonArray(),
                }),
                ["totalProviderAttemptCount"] = 0,
            },
            ["generationId"] = VercelAIGatewayState.NewGenerationId(),
        },
    };

    private static string Presented(HttpContext http, bool messages)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth[7..].Trim();
        // x-api-key is read on the Messages routes (measured there, as an Anthropic client sends it).
        return messages ? http.Request.Headers["x-api-key"].ToString() : "";
    }

    private static IResult Unauthenticated() =>
        Error(401, "authentication_error", "Authentication failed. Check that your Vercel credential is valid and has access to AI Gateway.");

    // =========================================================================================
    // catalogue, credits, report, generation
    // =========================================================================================

    private static IResult Models(HttpContext http, VercelAIGatewayState state)
    {
        Stamp(http);
        // Public: no key needed, and a key changes nothing, unless availability is asked for.
        var availability = http.Request.Query.ContainsKey("include_availability");
        if (availability && state.Authenticate(Presented(http, false)) is null) return Unauthenticated();
        var data = new JsonArray();
        foreach (var model in state.Catalogue)
        {
            var entry = VercelAIGatewayCatalog.Entry(model);
            if (availability)
                entry["model_eligibility"] = state.Restricted(model)
                    ? new JsonObject { ["category"] = "policy", ["evaluated_runtime"] = "http", ["reason"] = "plan_restricted", ["status"] = "ineligible" }
                    : new JsonObject { ["evaluated_runtime"] = "http", ["status"] = "eligible" };
            data.Add(entry);
        }
        var answer = new JsonObject { ["object"] = "list", ["data"] = data };
        if (availability) answer["availability_status"] = "complete";
        return Results.Json(answer, Web);
    }

    private static IResult Credits(HttpContext http, VercelAIGatewayState state)
    {
        Stamp(http);
        if (state.Authenticate(Presented(http, false)) is null) return Unauthenticated();
        // Measured: both amounts are strings; token_pass null.
        return Results.Json(new JsonObject
        {
            ["balance"] = Money(state.Balance), ["token_pass"] = null, ["total_used"] = Money(state.TotalUsed),
        }, Web);
    }

    private static IResult Report(HttpContext http, VercelAIGatewayState state)
    {
        Stamp(http);
        if (state.Authenticate(Presented(http, false)) is null) return Unauthenticated();
        if (!state.Behaviour.SpendReport)
            return Results.Json(new JsonObject
            {
                ["error"] = new JsonObject { ["message"] = "Spend report access requires a paid plan. Please upgrade your plan to use this feature.", ["type"] = "forbidden" },
            }, Web, statusCode: 403);
        // Not measured (it takes a paid plan): grouped by user, the documented default grouping.
        var rows = new JsonArray();
        foreach (var (user, spend) in state.SpendByUser.OrderBy(s => s.Key, StringComparer.Ordinal))
            rows.Add(new JsonObject
            {
                ["user"] = user, ["total_cost"] = (double)spend.CostUsd, ["input_tokens"] = spend.Input, ["output_tokens"] = spend.Output, ["request_count"] = spend.Requests,
            });
        return Results.Json(new JsonObject { ["results"] = rows }, Web);
    }

    private static IResult Generation(HttpContext http, VercelAIGatewayState state)
    {
        Stamp(http);
        if (state.Authenticate(Presented(http, false)) is null) return Unauthenticated();
        var id = http.Request.Query["id"].ToString();
        var g = state.Generation(id);
        // Measured: 404 "Usage event not found" right after the call, the record a few seconds later.
        if (g is null || state.Now - g.At < TimeSpan.FromMilliseconds(state.Behaviour.GenerationLookupDelayMs))
            return Error(404, "not_found_error", "Usage event not found");
        var total = g.MarketCost + g.Surcharge;
        return Results.Json(new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["id"] = g.Id, ["total_cost"] = (double)total, ["market_cost"] = (double)g.MarketCost, ["surcharge_cost"] = (double)g.Surcharge,
                ["gateway_cost"] = (double)total, ["upstream_inference_cost"] = 0, ["usage"] = (double)total,
                ["created_at"] = g.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["model"] = g.Model, ["is_byok"] = false, ["provider_name"] = g.Provider, ["streamed"] = g.Streamed, ["finish_reason"] = "stop",
                ["latency"] = 120, ["generation_time"] = 120, ["tokens_prompt"] = g.Input, ["tokens_completion"] = g.Output,
                ["native_tokens_prompt"] = g.Input, ["native_tokens_completion"] = g.Output, ["native_tokens_reasoning"] = 0,
                ["native_tokens_cached"] = 0, ["native_tokens_cache_creation"] = 0, ["billable_web_search_calls"] = 0,
            },
        }, Web);
    }

    // =========================================================================================
    // inference
    // =========================================================================================

    private static async Task Inference(HttpContext http, string path)
    {
        var state = http.RequestServices.GetRequiredService<VercelAIGatewayState>();
        Stamp(http);
        var messages = path.StartsWith("/v1/messages", StringComparison.Ordinal);
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        var raw = buffer.ToArray();
        var key = state.Authenticate(Presented(http, messages));

        JsonObject? body = null;
        try { body = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { }

        var header = http.Request.Headers["ai-model-id"].ToString() is { Length: > 0 } h ? h : null;
        var bodyModel = body?["model"] is JsonValue bm && bm.GetValueKind() == JsonValueKind.String ? bm.GetValue<string>() : null;
        var gateway = body?["providerOptions"]?["gateway"] as JsonObject;
        var fallbacks = new List<string>();
        foreach (var list in new[] { gateway?["models"], body?["models"] })
            if (list is JsonArray a)
                fallbacks.AddRange(a.Select(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null).Where(x => x is not null)!);

        string? served = null;
        await Serve();
        state.Record(new VercelAIGatewayRequest(
            state.Now, path, key?.Name, bodyModel, header, fallbacks, served, http.Response.StatusCode is 0 ? 200 : http.Response.StatusCode,
            http.Request.Headers["ai-reporting-user"].ToString() is { Length: > 0 } ru ? ru : null,
            http.Request.Headers["ai-reporting-tags"].ToString() is { Length: > 0 } rt ? rt : null,
            body?["user"] is JsonValue u && u.GetValueKind() == JsonValueKind.String ? u.GetValue<string>() : null,
            http.Request.Headers.Where(x => !x.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase) && !x.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key.ToLowerInvariant(), x => x.Value.ToString()),
            gateway?.ToJsonString()));

        async Task<bool> Serve()
        {
            if (key is null) { await Unauthenticated().ExecuteAsync(http); return false; }
            state.Count(key);
            if (body is null) { await Error(400, "invalid_request_error", "Invalid JSON body.").ExecuteAsync(http); return false; }

            foreach (var tag in http.Request.Headers["ai-reporting-tags"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (tag.Trim().Length > 64) { await Error(400, "invalid_request_error", "Invalid ai-reporting-tags header: tag exceeds 64 characters").ExecuteAsync(http); return false; }

            // Measured: an ai-model-id header wins over the body's model.
            var requested = header ?? bodyModel ?? "";
            if (state.TakeFault([requested, .. fallbacks]) is { } fault)
            {
                await Error(fault.Status, fault.Type ?? DefaultType(fault.Status), fault.Message ?? $"Injected failure ({fault.Status}).",
                    retryAfter: fault.RetryAfterSeconds, http: http).ExecuteAsync(http);
                return false;
            }

            // The primary, then the caller's fallback list (providerOptions.gateway.models, or the top-level models;
            // the latter measured): the first the account may use answers.
            var primary = state.Find(requested);
            var model = primary is not null && !state.Restricted(primary) ? primary : null;
            foreach (var id in fallbacks)
            {
                if (model is not null) break;
                if (state.Find(id) is { } candidate && !state.Restricted(candidate)) model = candidate;
            }
            if (model is null)
            {
                if (primary is not null)
                {
                    // Measured on chat and Messages.
                    await Error(403, "no_providers_available",
                        $"Free tier users do not have access to this model. Buy AI Gateway Credit at https://vercel.com/d?to=%2F%5Bteam%5D%2F%7E%2Fai-gateway%3Fmodal%3Dtop-up to use it (pricing: https://vercel.com/ai-gateway/models/{primary.Id}), or switch to a model available on the free tier: https://vercel.com/ai-gateway/models?freeTier=true.",
                        "RestrictedModelsError", routedTo: primary).ExecuteAsync(http);
                    return false;
                }
                await Error(404, "model_not_found", $"Model '{requested}' not found").ExecuteAsync(http);
                return false;
            }
            var text = Encoding.UTF8.GetString(raw);
            // A routing rule of the gateway's own (a team's model fallback): another model than the one asked for answers.
            if (text.Contains("[[vercel:other-model]]", StringComparison.Ordinal)
                && state.Catalogue.FirstOrDefault(m => m.Type == model.Type && m.Id != model.Id && !state.Restricted(m)) is { } other)
                model = other;
            served = model.Id;

            var embeddings = path == "/v1/embeddings";
            if (embeddings != (model.Type == "embedding"))
            {
                await Error(400, "invalid_request_error", $"Model {model.Id} does not support this endpoint.").ExecuteAsync(http);
                return false;
            }

            // Measured on chat (probe D9.8-7, free tier and all): a request without messages is refused by input
            // validation, ahead of the rate limit, as 400 with param "messages". The code was only seen truncated
            // ("invalid_re…"); invalid_request_error is inferred.
            if (path == "/v1/chat/completions" && body["messages"] is not JsonArray)
            {
                var received = body["messages"] is null ? "undefined" : body["messages"]!.GetValueKind().ToString().ToLowerInvariant();
                await Results.Json(new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["message"] = $"Invalid input: expected array, received {received}",
                        ["type"] = "invalid_request_error", ["param"] = "messages", ["code"] = "invalid_request_error",
                    },
                }, Web, statusCode: 400).ExecuteAsync(http);
                return false;
            }

            if (path == "/v1/messages/count_tokens")
            {
                await Results.Json(new JsonObject { ["input_tokens"] = Tokens(InputText(body)) }, Web).ExecuteAsync(http);
                return true;
            }

            // Credit before limits. A key's budget spent (measured 2026-12-14): 402 quota_for_entity_exceeded, OpenAI shape on
            // every path (Messages included), no code, no param, no Retry-After, checked at admission only (a request
            // admitted under the budget runs to the end, streamed or not). A budget with quota.active=false is not enforced.
            if (key.BudgetUsd is { } budget && key.QuotaActive && key.SpentUsd >= budget || text.Contains("[[vercel:402-budget]]", StringComparison.Ordinal))
            {
                await Error(402, "quota_for_entity_exceeded", BudgetExceeded(key.SpentUsd, key.BudgetUsd ?? 0), withParam: false).ExecuteAsync(http);
                return false;
            }
            if (state.Balance <= 0 || text.Contains("[[vercel:402]]", StringComparison.Ordinal))
            {
                await Error(402, "insufficient_funds", "No positive credit balance. Buy AI Gateway Credit to continue.").ExecuteAsync(http);
                return false;
            }

            // Measured on the free tier: 5 requests a minute per model, then 429 with Retry-After from the window.
            var wait = text.Contains("[[vercel:429]]", StringComparison.Ordinal) ? 12 : state.Admit(model.Id);
            if (wait is not null)
            {
                await Error(429, "rate_limit_exceeded",
                    $"Rate limit exceeded for {model.Id} on {VercelAIGatewayCatalog.ProviderOf(model)}: limit of {(state.Behaviour.RequestsPerMinutePerModel is > 0 and var rpm ? rpm : 5)} requests per minute reached. Retry after {wait}s. To request a higher limit, contact your Vercel account team or https://vercel.com/contact/sales.",
                    "RateLimitExceededError", retryAfter: wait, http: http, routedTo: model).ExecuteAsync(http);
                return false;
            }

            if (gateway?["zeroDataRetention"] is JsonValue zdr && zdr.GetValueKind() == JsonValueKind.True)
            {
                if (state.Behaviour.FreeTier)
                {
                    await Error(403, "permission_denied", "Zero Data Retention (ZDR) requires a paid account. Current plan: hobby.", "ZdrUnauthorizedError", routedTo: model).ExecuteAsync(http);
                    return false;
                }
                if (model.Zdr == "none")
                {
                    await Error(400, "no_zdr_providers_available", $"No provider for {model.Id} offers zero data retention.").ExecuteAsync(http);
                    return false;
                }
            }
            if (gateway?["inferenceRegion"]?["geoRegion"] is JsonValue region && region.GetValueKind() == JsonValueKind.String
                && !(model.Regions ?? []).Contains(region.GetValue<string>()))
            {
                await Error(400, "invalid_request_error",
                    $"No provider for {model.Id} supports the requested inference region. Providers considered: {VercelAIGatewayCatalog.ProviderOf(model)}. Choose a different model or relax the inference region constraint.",
                    "NoInferenceEndpointProvidersError", routedTo: model).ExecuteAsync(http);
                return false;
            }
            if (text.Contains("[[vercel:500]]", StringComparison.Ordinal))
            {
                await Error(500, "internal_server_error", $"Upstream {VercelAIGatewayCatalog.ProviderOf(model)} failed.").ExecuteAsync(http);
                return false;
            }

            await Answer(http, state, key, model, path, body);
            return true;
        }
    }

    private static string DefaultType(int status) => status switch
    {
        400 => "invalid_request_error", 401 => "authentication_error", 402 => "insufficient_funds", 403 => "forbidden", 404 => "model_not_found",
        429 => "rate_limit_exceeded", _ => "internal_server_error",
    };

    private static string InputText(JsonObject body)
    {
        var text = new StringBuilder();
        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonValue v when v.GetValueKind() == JsonValueKind.String: text.Append(v.GetValue<string>()).Append(' '); break;
                case JsonArray a: foreach (var x in a) Walk(x); break;
                case JsonObject o:
                    foreach (var (k, x) in o) if (k is "content" or "text" or "input" or "messages" or "system" or "instructions") Walk(x);
                    break;
            }
        }
        foreach (var member in new[] { "messages", "input", "system", "instructions" }) Walk(body[member]);
        return text.ToString();
    }

    internal static long Tokens(string text) => Math.Max(1, (text.Trim().Length + 3) / 4);

    private static string Money(decimal value) => value.ToString("0.#########", CultureInfo.InvariantCulture);

    // =========================================================================================
    // answers
    // =========================================================================================

    private static async Task Answer(HttpContext http, VercelAIGatewayState state, VercelAIGatewayKey key, VercelAIGatewayModelSeed model, string path, JsonObject body)
    {
        var stream = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        var provider = VercelAIGatewayCatalog.ProviderOf(model);
        var reply = $"Emulated reply from {model.Id}.";
        var input = Tokens(InputText(body));
        var output = path == "/v1/embeddings" ? 0 : Tokens(reply);
        var attributed = http.Request.Headers.ContainsKey("ai-reporting-user") || http.Request.Headers.ContainsKey("ai-reporting-tags");
        var market = VercelAIGatewayCatalog.Cost(model, input, output);
        var surcharge = attributed ? state.Behaviour.AttributionWriteCostUsd : 0m;
        var cost = market + surcharge;
        var id = VercelAIGatewayState.NewGenerationId();
        state.Bill(key, new VercelAIGatewayGeneration(id, state.Now, model.Id, provider, key.Name, stream, input, output, market, surcharge,
            http.Request.Headers["ai-reporting-user"].ToString() is { Length: > 0 } user ? user : null,
            http.Request.Headers["ai-reporting-tags"].ToString() is { Length: > 0 } tags ? tags : null));
        // Measured on streams; the id the platform must not hand on.
        if (stream) http.Response.Headers["X-Generation-Id"] = id;

        JsonObject Routing() => new()
        {
            ["gateway"] = new JsonObject
            {
                ["routing"] = new JsonObject
                {
                    ["originalModelId"] = model.Id, ["resolvedProvider"] = provider, ["finalProvider"] = provider, ["canonicalSlug"] = model.Id,
                    ["modelAttempts"] = new JsonArray(new JsonObject
                    {
                        ["canonicalSlug"] = model.Id, ["success"] = true,
                        ["providerAttempts"] = new JsonArray(new JsonObject { ["provider"] = provider, ["credentialType"] = "system", ["success"] = true }),
                    }),
                },
                ["cost"] = Money(cost), ["generationId"] = id,
            },
        };

        // Measured: chat usage carries billing; Responses, Messages and embeddings usage do not.
        JsonObject ChatUsage()
        {
            var u = new JsonObject
            {
                ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output, ["cost"] = (double)cost, ["is_byok"] = false,
                ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 0, ["audio_tokens"] = 0, ["video_tokens"] = 0 },
                ["cost_details"] = new JsonObject { ["upstream_inference_cost"] = null, ["upstream_inference_prompt_cost"] = 0, ["upstream_inference_completions_cost"] = 0 },
                ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0, ["image_tokens"] = 0 },
                ["cache_creation_input_tokens"] = 0, ["market_cost"] = (double)market, ["gateway_cost"] = (double)cost,
            };
            if (attributed)
            {
                u["surcharge_cost"] = (double)surcharge;
                u["reporting_tag_write_cost"] = (double)surcharge;
            }
            return u;
        }

        var fingerprint = "fp_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 10);
        var created = state.Now.ToUnixTimeSeconds();
        var chunks = Chunks(reply, state.Behaviour.ChunkSize);
        switch (path)
        {
            case "/v1/embeddings":
            {
                var dims = model.Id.Contains("text-embedding-3", StringComparison.Ordinal) ? 1536 : 1024;
                var inputs = body["input"] is JsonArray many ? many.Select(x => x?.ToString() ?? "").ToList() : [body["input"]?.ToString() ?? ""];
                var data = new JsonArray();
                for (var i = 0; i < inputs.Count; i++)
                    data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = Vector(inputs[i], dims) });
                await Results.Json(new JsonObject
                {
                    ["object"] = "list", ["model"] = model.Id, ["data"] = data,
                    ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["total_tokens"] = input },
                    ["providerMetadata"] = Routing(),
                }, Web).ExecuteAsync(http);
                return;
            }
            case "/v1/chat/completions" when !stream:
                await Results.Json(new JsonObject
                {
                    ["id"] = id, ["object"] = "chat.completion", ["created"] = created, ["model"] = model.Id,
                    ["choices"] = new JsonArray(new JsonObject
                    {
                        ["index"] = 0,
                        ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = reply, ["provider_metadata"] = Routing() },
                        ["logprobs"] = null, ["finish_reason"] = "stop",
                    }),
                    ["usage"] = ChatUsage(), ["system_fingerprint"] = fingerprint,
                    ["generationId"] = id,   // measured: the id again, top level, beside the choices
                }, Web).ExecuteAsync(http);
                return;
            case "/v1/chat/completions":
            {
                var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
                JsonObject Chunk(JsonObject delta, string? finish) => new()
                {
                    ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model.Id,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["logprobs"] = null, ["finish_reason"] = finish }),
                    ["system_fingerprint"] = fingerprint,
                };
                var events = new List<(string?, JsonObject)> { (null, Chunk(new JsonObject { ["role"] = "assistant" }, null)) };
                events.AddRange(chunks.Select(c => ((string?)null, Chunk(new JsonObject { ["content"] = c }, null))));
                var last = Chunk(new JsonObject { ["provider_metadata"] = Routing() }, "stop");
                if (includeUsage) last["usage"] = ChatUsage();
                events.Add((null, last));
                await Sse(http, state, events, done: true);
                return;
            }
            case "/v1/responses":
            {
                var usage = new JsonObject
                {
                    ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output,
                    ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 0 }, ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0 },
                };
                var messageId = "msg_" + RandomNumberGenerator.GetHexString(32, lowercase: true);
                JsonObject Item(bool done) => new()
                {
                    ["type"] = "message", ["id"] = messageId, ["status"] = done ? "completed" : "in_progress", ["role"] = "assistant",
                    ["content"] = done ? new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = reply, ["annotations"] = new JsonArray() }) : new JsonArray(),
                };
                JsonObject Response(string name, bool done) => new()
                {
                    ["id"] = id, ["object"] = "response", ["created_at"] = created, ["status"] = done ? "completed" : "in_progress",
                    ["completed_at"] = done ? created : null, ["incomplete_details"] = null, ["error"] = null,
                    ["output"] = done ? new JsonArray(Item(true)) : new JsonArray(),
                    ["usage"] = done ? usage.DeepClone() : new JsonObject
                    {
                        ["input_tokens"] = 0, ["output_tokens"] = 0, ["total_tokens"] = 0,
                        ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 0 }, ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0 },
                    },
                    ["model"] = name,
                    ["provider_metadata"] = done ? Routing() : null,
                };
                // previous_response_id is accepted and ignored: measured, the gateway does not recall the earlier turn.
                if (!stream)
                {
                    await Results.Json(Response(model.Id, true), Web).ExecuteAsync(http);
                    return;
                }
                // The completed event names the model without its creator ("gpt-5-mini"), as the fake recorded it.
                var bare = model.Id[(model.Id.IndexOf('/') + 1)..];
                var seq = 0;
                JsonObject Event(string type, JsonObject rest) { rest["type"] = type; rest["sequence_number"] = seq++; return rest; }
                var events = new List<(string?, JsonObject)>
                {
                    ("response.created", Event("response.created", new JsonObject { ["response"] = Response(model.Id, false) })),
                    ("response.in_progress", Event("response.in_progress", new JsonObject { ["response"] = Response(model.Id, false) })),
                    ("response.output_item.added", Event("response.output_item.added", new JsonObject { ["output_index"] = 0, ["item"] = Item(false) })),
                    ("response.content_part.added", Event("response.content_part.added", new JsonObject
                    {
                        ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0,
                        ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = "", ["annotations"] = new JsonArray() },
                    })),
                };
                foreach (var c in chunks)
                    events.Add(("response.output_text.delta", Event("response.output_text.delta", new JsonObject { ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0, ["delta"] = c })));
                events.Add(("response.output_text.done", Event("response.output_text.done", new JsonObject { ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0, ["text"] = reply })));
                events.Add(("response.output_item.done", Event("response.output_item.done", new JsonObject { ["output_index"] = 0, ["item"] = Item(true) })));
                events.Add(("response.completed", Event("response.completed", new JsonObject { ["response"] = Response(bare, true) })));
                await Sse(http, state, events, done: false);
                return;
            }
            default:   // /v1/messages
            {
                if (!stream)
                {
                    await Results.Json(new JsonObject
                    {
                        ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model.Id,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reply }),
                        ["stop_reason"] = "end_turn", ["stop_sequence"] = null,
                        ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output },
                        ["provider_metadata"] = Routing(),
                    }, Web).ExecuteAsync(http);
                    return;
                }
                var events = new List<(string?, JsonObject)>
                {
                    ("message_start", new JsonObject
                    {
                        ["type"] = "message_start",
                        ["message"] = new JsonObject
                        {
                            ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(), ["model"] = model.Id,
                            ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = new JsonObject { ["input_tokens"] = 0, ["output_tokens"] = 0 },
                        },
                    }),
                    ("content_block_start", new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } }),
                };
                foreach (var c in chunks)
                    events.Add(("content_block_delta", new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = c } }));
                events.Add(("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }));
                events.Add(("message_delta", new JsonObject
                {
                    ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = "end_turn", ["stop_sequence"] = null },
                    ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output }, ["provider_metadata"] = Routing(),
                }));
                events.Add(("message_stop", new JsonObject { ["type"] = "message_stop" }));
                await Sse(http, state, events, done: false);
                return;
            }
        }
    }

    private static List<string> Chunks(string text, int size)
    {
        size = Math.Max(1, size);
        var list = new List<string>();
        for (var i = 0; i < text.Length; i += size) list.Add(text.Substring(i, Math.Min(size, text.Length - i)));
        return list;
    }

    /// <summary>A unit vector, the same for the same text.</summary>
    private static JsonArray Vector(string text, int dims)
    {
        var seed = BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0);
        var random = new Random(seed);
        var values = new double[dims];
        double norm = 0;
        for (var i = 0; i < dims; i++) { values[i] = random.NextDouble() * 2 - 1; norm += values[i] * values[i]; }
        norm = Math.Sqrt(norm);
        return new JsonArray(values.Select(v => (JsonNode)Math.Round(v / norm, 6)).ToArray());
    }

    private static async Task Sse(HttpContext http, VercelAIGatewayState state, IReadOnlyList<(string? Event, JsonObject Data)> events, bool done)
    {
        http.Response.StatusCode = 200;
        http.Response.ContentType = "text/event-stream";
        var delay = state.Behaviour.ChunkDelayMs;
        foreach (var (name, data) in events)
        {
            var text = (name is null ? "" : $"event: {name}\n") + $"data: {data.ToJsonString()}\n\n";
            await http.Response.WriteAsync(text, http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            if (delay > 0) await Task.Delay(delay, http.RequestAborted);
        }
        if (done) await http.Response.WriteAsync("data: [DONE]\n\n", http.RequestAborted);
    }
}
