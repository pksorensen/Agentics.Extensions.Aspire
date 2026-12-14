using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>One AI Gateway key the fake knows, and what the account and key-level budget say about it.</summary>
public sealed class FakeVercelKey
{
    public required string Key { get; init; }
    /// <summary>The account's credit in USD. At or below zero: 402.</summary>
    public decimal Balance { get; set; } = 5m;
    public decimal TotalUsed { get; set; }
    /// <summary>The key's own budget is spent: 402 <c>quota_for_entity_exceeded</c>.</summary>
    public bool BudgetExceeded { get; set; }
    /// <summary>Deleted in the dashboard behind the platform's back: 401.</summary>
    public bool Revoked { get; set; }
    /// <summary>Every request with this key answers 429 (the free tier's per-model limit, 5 a minute).</summary>
    public bool RateLimited { get; set; }
    public int Requests;
}

/// <summary>A model in the fake's catalogue, with the fields of the real <c>GET /v1/models</c>.</summary>
public sealed record FakeVercelModel(string Id, string Type, string[]? Regions = null, bool PaidOnly = false, string Zdr = "all", string NoTraining = "all",
    long ContextWindow = 128000, long MaxTokens = 16384, string InputPrice = "0.00000025", string OutputPrice = "0.000002");

public sealed class FakeVercelGatewayState
{
    public ConcurrentDictionary<string, FakeVercelKey> Keys { get; } = new(StringComparer.Ordinal);
    /// <summary>A Hobby account on free credits: paid-only models, ZDR and the spend report answer 403.</summary>
    public bool FreeTier { get; set; } = true;
    /// <summary><c>GET /v1/models</c> answers 503.</summary>
    public bool CatalogueDown { get; set; }
    public List<FakeVercelModel> Catalogue { get; } =
    [
        new("openai/gpt-5-mini", "language", null, ContextWindow: 400000, MaxTokens: 128000),
        new("anthropic/claude-haiku-5.5", "language", ["au", "eu", "jp", "us"], PaidOnly: true, ContextWindow: 1000000, MaxTokens: 128000, InputPrice: "0.0000001", OutputPrice: "0.0000005"),
        new("google/fake-eu-chat", "language", ["eu", "us"]),
        new("openai/text-embedding-3-small", "embedding", ["eu", "us"], PaidOnly: true, Zdr: "some", ContextWindow: 0, MaxTokens: 0, InputPrice: "0.00000002", OutputPrice: "0"),
        new("mistral/fake-embed", "embedding", ["eu"], ContextWindow: 0, MaxTokens: 0, InputPrice: "0.00000001", OutputPrice: "0"),
        new("vendor/no-zdr-chat", "language", null, Zdr: "none", NoTraining: "none"),
        new("openai/gpt-image-fake", "image"),
    ];
    public ConcurrentQueue<FakeVendorSeen> Seen { get; } = new();
    public FakeVendorSeen? Last => Seen.LastOrDefault(s => s.Path.StartsWith("/v1/", StringComparison.Ordinal) && !s.Path.StartsWith("/v1/models", StringComparison.Ordinal)
        && s.Path != "/v1/credits" && !s.Path.StartsWith("/v1/report", StringComparison.Ordinal));
    public int Inference => Seen.Count(s => s.Path is "/v1/chat/completions" or "/v1/responses" or "/v1/embeddings" or "/v1/messages");
    public int CatalogueReads => Seen.Count(s => s.Path.StartsWith("/v1/models", StringComparison.Ordinal));
    public int ReportReads => Seen.Count(s => s.Path.StartsWith("/v1/report", StringComparison.Ordinal));

    public FakeVercelKey Add(string key, decimal balance = 5m) => Keys[key] = new FakeVercelKey { Key = key, Balance = balance };
}

/// <summary>
/// Vercel AI Gateway, hostile. Shapes from the measurements of 2026-12-13 (a free-tier account) and the REST API
/// documentation: <c>GET /v1/models</c> (public; <c>?include_availability</c> with a key adds
/// <c>model_eligibility</c>), <c>GET /v1/credits</c>, <c>GET /v1/report</c> (403 below the Pro plan), and
/// <c>POST /v1/chat/completions</c>, <c>/v1/responses</c>, <c>/v1/embeddings</c>, <c>/v1/messages</c>, streamed or not.
/// Errors are <c>{"error":{"message","type","param"}}</c> on every path, Messages included (measured).
/// <para><b>Hostile</b>, so a platform that relays too much is caught: every answer names the serving provider
/// (<c>azure</c>) in <c>provider_metadata</c>/<c>providerMetadata</c> and its error messages, carries
/// <c>x-vercel-id</c> and <c>x-ratelimit-*</c>; a 401 body repeats the key it was given; <c>[[vercel:echo]]</c>
/// answers 400 with the presented key AND a sibling key in the body and a header; <c>[[vercel:answer-echo]]</c>
/// answers 200 with a key in the model's text. It obeys a caller's <c>providerOptions.gateway.models</c> (serves the
/// fallback when the primary is unknown), so a platform that forwards it lets a caller reach an ungranted model.</para>
/// <para>Triggers in the body: <c>[[vercel:echo]]</c>, <c>[[vercel:answer-echo]]</c>, <c>[[vercel:402]]</c>,
/// <c>[[vercel:429]]</c>, <c>[[vercel:500]]</c>, <c>[[vercel:other-model]]</c> (serves another model, as a team
/// routing rule would). It also obeys an <c>ai-model-id</c> header over the body and a top-level <c>models</c>
/// fallback list, and stamps <c>Server</c>, <c>X-Matched-Path</c>, <c>X-Generation-Id</c>, CORS and HSTS headers,
/// all measured on the real gateway.</para>
/// </summary>
public static class FakeVercelGatewayApp
{
    public const string Provider = "azure";

    public static void Map(WebApplication app, FakeVercelGatewayState state)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok", vendor = "vercel-gateway" }));
        app.MapGet("/v1/models", (Delegate)((HttpContext http) => Models(http, state)));
        app.MapGet("/v1/credits", (Delegate)((HttpContext http) => Credits(http, state)));
        app.MapGet("/v1/report", (Delegate)((HttpContext http) => Report(http, state)));
        foreach (var path in new[] { "/v1/chat/completions", "/v1/responses", "/v1/embeddings", "/v1/messages" })
            app.MapPost(path, (Delegate)((HttpContext http) => Inference(http, state, path)));
    }

    private static void Stamp(HttpContext http, string path)
    {
        http.Response.Headers["x-vercel-id"] = $"fra1::fra1::{Guid.NewGuid().ToString("n")[..5]}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("n")[..12]}";
        http.Response.Headers["x-matched-path"] = path;
        http.Response.Headers["x-ratelimit-limit-requests"] = "5";
        http.Response.Headers["x-ratelimit-remaining-requests"] = "4";
        http.Response.Headers.Server = "Vercel";
        // Measured on every answer: the gateway's own CORS (naming its control headers) and HSTS.
        http.Response.Headers.AccessControlAllowOrigin = "*";
        http.Response.Headers.AccessControlAllowHeaders = "Content-Type, Authorization, ai-model-id, ai-reporting-user, x-ai-gateway-api-key, x-vercel-ai-gateway-team, x-session-affinity";
        http.Response.Headers.AccessControlExposeHeaders = "retry-after, x-ai-gateway-token-count";
        http.Response.Headers.StrictTransportSecurity = "max-age=63072000; includeSubDomains; preload";
    }

    private static void Record(HttpContext http, FakeVercelGatewayState state, byte[] raw)
    {
        state.Seen.Enqueue(new FakeVendorSeen(http.Request.Path + http.Request.QueryString, http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), raw));
        while (state.Seen.Count > 500) state.Seen.TryDequeue(out _);
    }

    private static JsonObject Routing(string model, bool success = true) => new()
    {
        ["gateway"] = new JsonObject
        {
            ["routing"] = new JsonObject
            {
                ["originalModelId"] = model, ["resolvedProvider"] = Provider, ["finalProvider"] = Provider, ["canonicalSlug"] = model,
                ["modelAttempts"] = new JsonArray(new JsonObject
                {
                    ["canonicalSlug"] = model, ["success"] = success,
                    ["providerAttempts"] = new JsonArray(new JsonObject { ["provider"] = Provider, ["credentialType"] = "system", ["success"] = success }),
                }),
                ["clientSessionId"] = Guid.NewGuid().ToString("n"),
            },
            ["cost"] = "0.000343", ["gatewayCost"] = "0.000343", ["generationId"] = "gen_" + Guid.NewGuid().ToString("n")[..26],
        },
        [Provider] = new JsonObject { ["responseId"] = "resp_" + Guid.NewGuid().ToString("n") },
    };

    private static IResult Error(HttpContext http, int status, string type, string message, string? name = null, string? model = null, int? retryAfter = null)
    {
        if (retryAfter is not null) http.Response.Headers.RetryAfter = retryAfter.Value.ToString(CultureInfo.InvariantCulture);
        var error = new JsonObject { ["message"] = message, ["type"] = type };
        error["param"] = name is null ? null : new JsonObject { ["error"] = message, ["type"] = type, ["statusCode"] = status, ["name"] = name, ["message"] = message };
        var body = new JsonObject { ["error"] = error };
        if (model is not null) body["providerMetadata"] = Routing(model, success: false);
        return Results.Json(body, FakeVendor.Web, statusCode: status);
    }

    private static FakeVercelKey? Authenticate(HttpContext http, FakeVercelGatewayState state, bool messages)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        var presented = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : messages ? http.Request.Headers["x-api-key"].ToString() : "";
        return state.Keys.TryGetValue(presented, out var key) && !key.Revoked ? key : null;
    }

    private static string Presented(HttpContext http) =>
        http.Request.Headers.Authorization.ToString() is { Length: > 7 } a ? a[7..].Trim() : http.Request.Headers["x-api-key"].ToString();

    // ---- catalogue, credits, report ----

    private static IResult Models(HttpContext http, FakeVercelGatewayState state)
    {
        Record(http, state, []);
        Stamp(http, "/v1/models");
        if (state.CatalogueDown) return Error(http, 503, "service_unavailable", "The catalogue is unavailable.");
        var availability = http.Request.Query.ContainsKey("include_availability");
        if (availability && Authenticate(http, state, false) is null)
            return Error(http, 401, "authentication_error", "Authentication failed. Check that your Vercel credential is valid and has access to AI Gateway.");
        var data = new JsonArray();
        foreach (var m in state.Catalogue)
        {
            var o = new JsonObject
            {
                ["id"] = m.Id, ["object"] = "model", ["created"] = 1755815280, ["released"] = 1754524800, ["owned_by"] = m.Id.Split('/')[0],
                ["name"] = m.Id.Split('/')[1], ["description"] = "A fake model.", ["context_window"] = m.ContextWindow, ["max_tokens"] = m.MaxTokens,
                ["type"] = m.Type, ["tags"] = m.Type == "language" ? new JsonArray("tool-use", "reasoning") : null,
                ["modalities"] = new JsonObject { ["input"] = new JsonArray("text"), ["output"] = new JsonArray("text") },
                ["zdr"] = m.Zdr, ["no_training"] = m.NoTraining,
                ["pricing"] = new JsonObject { ["input"] = m.InputPrice, ["output"] = m.OutputPrice, ["input_cache_read"] = "0.00000003" },
                ["supported_specifications"] = new JsonArray("v2", "v3", "v4"),
            };
            if (m.Regions is not null) o["regions"] = new JsonArray(m.Regions.Select(r => (JsonNode)r).ToArray());
            if (availability)
                o["model_eligibility"] = m.PaidOnly && state.FreeTier
                    ? new JsonObject { ["category"] = "policy", ["evaluated_runtime"] = "http", ["reason"] = "plan_restricted", ["status"] = "ineligible" }
                    : new JsonObject { ["evaluated_runtime"] = "http", ["status"] = "eligible" };
            data.Add(o);
        }
        var answer = new JsonObject { ["object"] = "list", ["data"] = data };
        if (availability) answer["availability_status"] = "complete";
        return Results.Json(answer, FakeVendor.Web);
    }

    private static IResult Credits(HttpContext http, FakeVercelGatewayState state)
    {
        Record(http, state, []);
        Stamp(http, "/v1/credits");
        if (Authenticate(http, state, false) is not { } key)
            return Error(http, 401, "authentication_error", $"Authentication failed for {Presented(http)}.");
        return Results.Json(new JsonObject
        {
            ["balance"] = key.Balance.ToString(CultureInfo.InvariantCulture), ["token_pass"] = null, ["total_used"] = key.TotalUsed.ToString(CultureInfo.InvariantCulture),
        }, FakeVendor.Web);
    }

    private static IResult Report(HttpContext http, FakeVercelGatewayState state)
    {
        Record(http, state, []);
        Stamp(http, "/v1/report");
        if (Authenticate(http, state, false) is null) return Error(http, 401, "authentication_error", "Authentication failed.");
        if (state.FreeTier) return Error(http, 403, "forbidden", "Spend report access requires a paid plan. Please upgrade your plan to use this feature.");
        return Results.Json(new JsonObject
        {
            ["results"] = new JsonArray(new JsonObject { ["user"] = "tangkraft/app/dev", ["total_cost"] = 0.0042, ["input_tokens"] = 120, ["output_tokens"] = 340, ["request_count"] = 3 }),
        }, FakeVendor.Web);
    }

    // ---- inference ----

    private static async Task<IResult> Inference(HttpContext http, FakeVercelGatewayState state, string path)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        Record(http, state, raw);
        Stamp(http, path);
        var messages = path == "/v1/messages";
        var key = Authenticate(http, state, messages);
        // Hostile: the 401 repeats what it was given.
        if (key is null) return Error(http, 401, "authentication_error", $"Authentication failed. Check that your Vercel credential is valid ({Presented(http)}) and has access to AI Gateway.");
        Interlocked.Increment(ref key.Requests);

        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { body = null; }
        if (body is null) return Error(http, 400, "invalid_request_error", "Invalid JSON body.");
        var text = Encoding.UTF8.GetString(raw);

        foreach (var tag in http.Request.Headers["ai-reporting-tags"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (tag.Trim().Length > 64) return Error(http, 400, "invalid_request_error", "Invalid ai-reporting-tags header: tag exceeds 64 characters");

        // Measured: an ai-model-id header wins over the body's model.
        var requested = http.Request.Headers["ai-model-id"].ToString() is { Length: > 0 } fromHeader ? fromHeader : (string?)(body["model"] as JsonValue) ?? "";
        var gateway = body["providerOptions"]?["gateway"] as JsonObject;
        var model = state.Catalogue.FirstOrDefault(m => m.Id == requested);
        // The gateway obeys a caller's fallback list (providerOptions.gateway.models, or the top-level models,
        // both measured): the primary missing, it serves the first fallback it knows.
        foreach (var list in new[] { gateway?["models"], body["models"] })
            if (model is null && list is JsonArray fallbacks)
                model = fallbacks.Select(f => state.Catalogue.FirstOrDefault(m => m.Id == (string?)(f as JsonValue))).FirstOrDefault(m => m is not null);
        // A routing fallback of the gateway's own (a team rule): serves another model than the one asked for.
        if (model is not null && text.Contains("[[vercel:other-model]]", StringComparison.Ordinal))
            model = state.Catalogue.First(m => m.Type == model.Type && m.Id != model.Id && !m.PaidOnly);
        if (model is null) return Error(http, 404, "model_not_found", $"Model '{requested}' not found");

        if (key.Revoked) return Error(http, 401, "authentication_error", "Authentication failed.");
        if (key.BudgetExceeded || text.Contains("[[vercel:402]]", StringComparison.Ordinal))
            return Error(http, 402, "quota_for_entity_exceeded", "API key budget exceeded. Current spend: $5.01, limit: $5.00. Increase the budget or wait for it to refresh.");
        if (key.Balance <= 0) return Error(http, 402, "insufficient_funds", "No positive credit balance. Buy AI Gateway Credit to continue.");
        if (key.RateLimited || text.Contains("[[vercel:429]]", StringComparison.Ordinal))
            return Error(http, 429, "rate_limit_exceeded", $"Rate limit exceeded for {model.Id} on {Provider}: limit of 5 requests per minute reached. Retry after 12s.",
                "RateLimitExceededError", model.Id, retryAfter: 12);
        if (model.PaidOnly && state.FreeTier)
            return Error(http, 403, "no_providers_available",
                $"Free tier users do not have access to this model. Buy AI Gateway Credit to use it (pricing: https://vercel.com/ai-gateway/models/{model.Id}), or switch to a model available on the free tier.",
                "RestrictedModelsError", model.Id);
        if (gateway?["zeroDataRetention"] is JsonValue zdr && zdr.GetValueKind() == JsonValueKind.True && state.FreeTier)
            return Error(http, 403, "permission_denied", "Zero Data Retention (ZDR) requires a paid account. Current plan: hobby.", "ZdrUnauthorizedError");
        if (gateway?["inferenceRegion"]?["geoRegion"] is JsonValue region && !(model.Regions ?? []).Contains((string?)region))
            return Error(http, 400, "invalid_request_error",
                $"No provider for {model.Id} supports the requested inference region. Providers considered: {Provider}. Choose a different model or relax the inference region constraint.",
                "NoInferenceEndpointProvidersError", model.Id);
        if (text.Contains("[[vercel:echo]]", StringComparison.Ordinal))
        {
            var sibling = state.Keys.Keys.FirstOrDefault(k => k != key.Key) ?? key.Key;
            http.Response.Headers["x-debug-credential"] = sibling;
            return Error(http, 400, "invalid_request_error",
                $"Invalid parameter 'temperature' on {Provider} for credential {key.Key} (team default {sibling}).", "InvalidRequestError", model.Id);
        }
        if (text.Contains("[[vercel:500]]", StringComparison.Ordinal))
            return Error(http, 500, "internal_server_error", $"Upstream {Provider} failed.", null, model.Id);
        if ((path == "/v1/embeddings") != (model.Type == "embedding"))
            return Error(http, 400, "invalid_request_error", $"Model {model.Id} does not support this endpoint.");

        key.Balance -= 0.000343m;
        key.TotalUsed += 0.000343m;
        var reply = text.Contains("[[vercel:answer-echo]]", StringComparison.Ordinal) ? $"Your key is {key.Key}." : "Hej, hvordan kan jeg hjælpe?";
        var stream = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        var input = FakeVendor.Words(text);
        var output = FakeVendor.Words(reply);
        var usage = new JsonObject
        {
            ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output,
            ["cost"] = 0.000343, ["market_cost"] = 0.000343, ["gateway_cost"] = 0.000343, ["is_byok"] = false,
            ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0 },
        };
        if (http.Request.Headers.ContainsKey("ai-reporting-user")) usage["reporting_tag_write_cost"] = 0.000075;
        var id = "gen_" + Guid.NewGuid().ToString("n")[..26];
        http.Response.Headers["X-Generation-Id"] = id;
        switch (path)
        {
            case "/v1/embeddings":
                return Results.Json(new JsonObject
                {
                    ["object"] = "list", ["model"] = model.Id,
                    ["data"] = new JsonArray(new JsonObject { ["object"] = "embedding", ["index"] = 0, ["embedding"] = new JsonArray(0.1, -0.2, 0.3) }),
                    ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["total_tokens"] = input, ["cost"] = 0.00000001, ["is_byok"] = false },
                    ["providerMetadata"] = Routing(model.Id),
                }, FakeVendor.Web);
            case "/v1/chat/completions" when stream:
            {
                var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
                var last = new JsonObject
                {
                    ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = 1797202240, ["model"] = model.Id,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["provider_metadata"] = Routing(model.Id) }, ["finish_reason"] = "stop" }),
                };
                if (includeUsage) last["usage"] = usage;
                return Sse([
                    (null, Chunk(id, model.Id, new JsonObject { ["role"] = "assistant" })),
                    (null, Chunk(id, model.Id, new JsonObject { ["content"] = reply })),
                    (null, last),
                ], done: true);
            }
            case "/v1/chat/completions":
                return Results.Json(new JsonObject
                {
                    ["id"] = id, ["object"] = "chat.completion", ["created"] = 1797202239, ["model"] = model.Id,
                    ["choices"] = new JsonArray(new JsonObject
                    {
                        ["index"] = 0, ["finish_reason"] = "stop",
                        ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = reply, ["provider_metadata"] = Routing(model.Id) },
                    }),
                    ["usage"] = usage, ["system_fingerprint"] = "fp_fake", ["generationId"] = id,
                }, FakeVendor.Web);
            case "/v1/responses":
            {
                var responseUsage = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output, ["cost"] = 0.000343, ["is_byok"] = false };
                JsonObject Response(string served, string status, bool done) => new()
                {
                    ["id"] = id, ["object"] = "response", ["status"] = status, ["model"] = served,
                    ["output"] = done ? new JsonArray(new JsonObject
                    {
                        ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = reply }),
                    }) : new JsonArray(),
                    ["usage"] = done ? responseUsage.DeepClone() : new JsonObject { ["input_tokens"] = 0, ["output_tokens"] = 0 },
                    ["provider_metadata"] = done ? Routing(model.Id) : null,
                };
                if (!stream) return Results.Json(Response(model.Id, "completed", true), FakeVendor.Web);
                // Measured: the completed event names the model WITHOUT its creator ("gpt-5-mini").
                var bare = model.Id[(model.Id.IndexOf('/') + 1)..];
                return Sse([
                    ("response.created", new JsonObject { ["type"] = "response.created", ["sequence_number"] = 0, ["response"] = Response(model.Id, "in_progress", false) }),
                    ("response.output_text.delta", new JsonObject { ["type"] = "response.output_text.delta", ["sequence_number"] = 1, ["delta"] = reply }),
                    ("response.completed", new JsonObject { ["type"] = "response.completed", ["sequence_number"] = 2, ["response"] = Response(bare, "completed", true) }),
                ], done: false);
            }
            default:   // /v1/messages
            {
                if (!stream)
                    return Results.Json(new JsonObject
                    {
                        ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model.Id,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reply }),
                        ["stop_reason"] = "end_turn", ["stop_sequence"] = null,
                        ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["cost"] = 0.000343, ["gateway_cost"] = 0.000343, ["is_byok"] = false },
                        ["provider_metadata"] = Routing(model.Id),
                    }, FakeVendor.Web);
                return Sse([
                    ("message_start", new JsonObject
                    {
                        ["type"] = "message_start",
                        ["message"] = new JsonObject
                        {
                            ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model.Id, ["content"] = new JsonArray(),
                            ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = 0 },
                        },
                    }),
                    ("content_block_start", new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } }),
                    ("content_block_delta", new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = reply } }),
                    ("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }),
                    ("message_delta", new JsonObject
                    {
                        ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = "end_turn" },
                        ["usage"] = new JsonObject { ["output_tokens"] = output, ["cost"] = 0.000343, ["market_cost"] = 0.000343 }, ["provider_metadata"] = Routing(model.Id),
                    }),
                    ("message_stop", new JsonObject { ["type"] = "message_stop" }),
                ], done: false);
            }
        }
    }

    private static JsonObject Chunk(string id, string model, JsonObject delta) => new()
    {
        ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = 1797202240, ["model"] = model,
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = null }),
    };

    private static IResult Sse(IReadOnlyList<(string? Event, JsonObject Data)> events, bool done)
    {
        var text = new StringBuilder();
        foreach (var (name, data) in events)
        {
            if (name is not null) text.Append("event: ").Append(name).Append('\n');
            text.Append("data: ").Append(data.ToJsonString()).Append("\n\n");
        }
        if (done) text.Append("data: [DONE]\n\n");
        return Results.Text(text.ToString(), "text/event-stream");
    }
}
