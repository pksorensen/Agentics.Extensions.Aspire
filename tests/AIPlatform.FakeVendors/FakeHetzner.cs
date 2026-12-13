using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>One inference token at the fake Hetzner.</summary>
public sealed class FakeHetznerToken
{
    public long Id { get; init; }
    public string Name { get; set; } = "";
    public Dictionary<string, string> Labels { get; set; } = new(StringComparer.Ordinal);
    public string Key { get; init; } = "";
    public string CostCap { get; set; } = "10.00";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>model → input, cached, output tokens this month.</summary>
    public ConcurrentDictionary<string, long[]> Usage { get; } = new(StringComparer.Ordinal);
    /// <summary>The cap is used up: inference answers 429 "token limit exceeded".</summary>
    public bool Capped { get; set; }
    /// <summary>The month's cost as the token API reports it; default: the cap when <see cref="Capped"/>, else 0.</summary>
    public string? UsageNet { get; set; }
    /// <summary>Inference refuses this (existing) token with a plain 401, as if it were unknown.</summary>
    public bool RefuseKey { get; set; }
    public string Prefix => Key[..12];
}

/// <summary>The fake Hetzner's state: the account's tokens and what reached it.</summary>
public sealed class FakeHetznerState
{
    public const string AdminToken = "hetzner-api-token-test-not-real";
    public string ApiToken { get; set; } = AdminToken;
    /// <summary>The account limit (20 by default at Hetzner, raisable by a support request).</summary>
    public int MaxTokens { get; set; } = 20;
    public ConcurrentDictionary<long, FakeHetznerToken> Tokens { get; } = new();
    public ConcurrentQueue<FakeVendorSeen> Seen { get; } = new();
    public FakeVendorSeen? Last => Seen.LastOrDefault();
    /// <summary>Every request to the management API: method and path.</summary>
    public ConcurrentQueue<string> AdminCalls { get; } = new();
    /// <summary>The label selector of each list call, as received.</summary>
    public ConcurrentQueue<string> Selectors { get; } = new();
    /// <summary>The cost caps as sent, verbatim (format checks).</summary>
    public ConcurrentQueue<string> CapsSent { get; } = new();
    private long _nextId = 673_000_000_000_000;

    public FakeHetznerToken Add(string name, Dictionary<string, string>? labels = null, string cap = "10.00")
    {
        var token = new FakeHetznerToken
        {
            Id = Interlocked.Increment(ref _nextId), Name = name, Labels = labels ?? new(StringComparer.Ordinal), CostCap = cap,
            Key = "hit_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)),
        };
        Tokens[token.Id] = token;
        return token;
    }
}

/// <summary>
/// Hetzner's Inference API and the inference-token part of the Hetzner API, in one fake, shaped by what was measured
/// on 2026-12-13 and by the public OpenAPI document (<c>docs.hetzner.cloud/hetzner.spec.json</c>):
/// <list type="bullet">
/// <item><c>/v1/inference_tokens</c> (list with <c>label_selector</c> and pages, create, get, put, delete),
/// <c>/v1/inference_tokens/{id}/models</c>, <c>/v1/inference_models</c>; errors <c>{"error":{"code","message"}}</c>;
/// <c>403 resource_limit_exceeded</c> past <see cref="FakeHetznerState.MaxTokens"/>; cost caps 1.00–20000.00 in the
/// invariant <c>0.00</c> form; the key shown once.</item>
/// <item><c>/v1/models</c>, <c>/v1/chat/completions</c> (also streamed), <c>/v1/responses</c>, <c>/v1/embeddings</c>,
/// <c>/v1/messages</c>, <c>/v1/messages/count_tokens</c>; <c>Authorization: Bearer</c> only — a request that
/// carries <c>x-api-key</c> is refused; an unknown model answers 401; the answer names the full model id.</item>
/// </list>
/// <para><b>Hostile on purpose</b>, so a leak test means something: every inference answer carries a header with the
/// key's prefix, and every inference error body repeats the key and its prefix.</para>
/// <para>Triggers in the body: <c>[[fake:429]]</c> a rate limit; <c>[[fake:cap]]</c> the cost cap; <c>[[fake:limit]]</c> a 429
/// that reads like the cap but is not; <c>[[fake:400]]</c> an error naming the model; <c>[[fake:500]]</c>.</para>
/// </summary>
public static class FakeHetznerApp
{
    public static readonly string[] Catalogue = ["zai-org/GLM-5.3-Flash", "zai-org/GLM-5.3", "Aleph-Alpha/Kolibri-1", "BAAI/bge-m3"];

    public static void Map(WebApplication app, FakeHetznerState state)
    {
        // ---- management API ----
        app.MapGet("/v1/inference_tokens", (HttpContext http) => Admin(http, state, () =>
        {
            var selector = http.Request.Query["label_selector"].ToString();
            state.Selectors.Enqueue(selector);
            var wanted = selector.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToList();
            var matching = state.Tokens.Values.Where(t => wanted.All(w => t.Labels.GetValueOrDefault(w[0]) == w[1])).OrderBy(t => t.Id).ToList();
            var perPage = int.TryParse(http.Request.Query["per_page"], out var pp) ? Math.Clamp(pp, 1, 50) : 25;
            var page = int.TryParse(http.Request.Query["page"], out var pg) ? Math.Max(1, pg) : 1;
            var last = Math.Max(1, (matching.Count + perPage - 1) / perPage);
            return Results.Json(new JsonObject
            {
                ["inference_tokens"] = new JsonArray(matching.Skip((page - 1) * perPage).Take(perPage).Select(t => (JsonNode)Render(t)).ToArray()),
                ["meta"] = new JsonObject { ["pagination"] = new JsonObject { ["page"] = page, ["per_page"] = perPage, ["next_page"] = page < last ? page + 1 : null, ["last_page"] = last, ["total_entries"] = matching.Count } },
            });
        }));
        app.MapPost("/v1/inference_tokens", async (HttpContext http) =>
        {
            if (Unauthorized(http, state) is { } no) return no;
            var body = (await http.Request.ReadFromJsonAsync<JsonObject>())!;
            var name = (string?)body["name"] ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9._-]{1,192}$") || name.All(char.IsDigit))
                return Error(422, "invalid_input", "invalid name");
            if (state.Tokens.Values.Any(t => t.Name == name)) return Error(409, "uniqueness_error", "name is already used");
            if ((string?)body["inference_token_type"] != "usgb") return Error(412, "resource_unavailable", "unknown token type");
            var cap = (string?)body["cost_cap"]?["net"] ?? "10.00";
            state.CapsSent.Enqueue(cap);
            if (!ValidCap(cap)) return Error(422, "invalid_input", "cost_cap invalid");
            if (state.Tokens.Count >= state.MaxTokens) return Error(403, "resource_limit_exceeded", "maximum number of inference tokens reached");
            var labels = (body["labels"] as JsonObject)?.ToDictionary(l => l.Key, l => (string?)l.Value ?? "", StringComparer.Ordinal);
            var token = state.Add(name, labels, cap);
            return Results.Json(new JsonObject { ["inference_token"] = Render(token), ["key"] = token.Key }, statusCode: 201);
        });
        app.MapGet("/v1/inference_tokens/{id:long}", (HttpContext http, long id) => Admin(http, state, () =>
            state.Tokens.TryGetValue(id, out var t) ? Results.Json(new JsonObject { ["inference_token"] = Render(t) }) : Error(404, "not_found", "inference token not found")));
        app.MapPut("/v1/inference_tokens/{id:long}", async (HttpContext http, long id) =>
        {
            if (Unauthorized(http, state) is { } no) return no;
            if (!state.Tokens.TryGetValue(id, out var t)) return Error(404, "not_found", "inference token not found");
            var body = (await http.Request.ReadFromJsonAsync<JsonObject>())!;
            if ((string?)body["cost_cap"]?["net"] is { } cap)
            {
                state.CapsSent.Enqueue(cap);
                if (!ValidCap(cap)) return Error(422, "invalid_input", "cost_cap invalid");
                t.CostCap = cap;
            }
            if ((string?)body["name"] is { } name) t.Name = name;
            if (body["labels"] is JsonObject labels) t.Labels = labels.ToDictionary(l => l.Key, l => (string?)l.Value ?? "", StringComparer.Ordinal);
            return Results.Json(new JsonObject { ["inference_token"] = Render(t) });
        });
        app.MapDelete("/v1/inference_tokens/{id:long}", (HttpContext http, long id) => Admin(http, state, () =>
            state.Tokens.TryRemove(id, out _) ? Results.StatusCode(204) : Error(404, "not_found", "inference token not found")));
        app.MapGet("/v1/inference_tokens/{id:long}/models", (HttpContext http, long id) => Admin(http, state, () =>
        {
            if (!state.Tokens.TryGetValue(id, out var t)) return Error(404, "not_found", "inference token not found");
            return Results.Json(new JsonObject
            {
                ["models"] = new JsonArray(t.Usage.Select(u => (JsonNode)new JsonObject
                {
                    ["name"] = u.Key, ["inference_token"] = t.Id, ["request_limit"] = 100,
                    ["usages"] = new JsonObject
                    {
                        ["unbatched"] = new JsonObject
                        {
                            ["input"] = Usage(u.Value[0], 0.10m), ["cached"] = Usage(u.Value[1], 0.025m), ["output"] = Usage(u.Value[2], 0.40m), ["hours"] = null,
                        },
                    },
                }).ToArray()),
                ["meta"] = new JsonObject { ["pagination"] = new JsonObject { ["page"] = 1, ["next_page"] = null } },
            });
        }));
        app.MapGet("/v1/inference_models", (HttpContext http) => Admin(http, state, () => Results.Json(new JsonObject
        {
            ["inference_models"] = new JsonArray(Catalogue.Select((m, i) => (JsonNode)new JsonObject
            {
                ["id"] = i + 1, ["name"] = m, ["tasks"] = m.Contains("bge") ? new JsonArray("embedding") : new JsonArray("chat", "code"),
            }).ToArray()),
            ["meta"] = new JsonObject { ["pagination"] = new JsonObject { ["page"] = 1, ["next_page"] = null } },
        })));

        // ---- inference ----
        app.MapGet("/v1/models", (HttpContext http) => Inference(http, state, null, (_, _) => Results.Json(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(Catalogue.Concat(["z-ai/glm-5.3", "z-ai/glm-5.3-flash", "baai/bge-m3"]).Select(m => (JsonNode)new JsonObject { ["id"] = m, ["object"] = "model" }).ToArray()),
        })));
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext http) => Infer(http, state, "chat")));
        app.MapPost("/v1/responses", (Delegate)((HttpContext http) => Infer(http, state, "responses")));
        app.MapPost("/v1/embeddings", (Delegate)((HttpContext http) => Infer(http, state, "embeddings")));
        app.MapPost("/v1/messages", (Delegate)((HttpContext http) => Infer(http, state, "messages")));
        app.MapPost("/v1/messages/count_tokens", (Delegate)((HttpContext http) => Infer(http, state, "count")));
    }

    private static bool ValidCap(string cap) =>
        System.Text.RegularExpressions.Regex.IsMatch(cap, @"^(0|[1-9][0-9]*)\.[0-9]{2}$")
        && decimal.Parse(cap, CultureInfo.InvariantCulture) is >= 1.00m and <= 20000.00m;

    private static JsonObject Usage(long amount, decimal pricePerMillion) => new()
    {
        ["amount"] = amount.ToString(CultureInfo.InvariantCulture),
        ["usage"] = new JsonObject { ["net"] = (amount / 1_000_000m * pricePerMillion).ToString("0.0000", CultureInfo.InvariantCulture), ["gross"] = "0.0000" },
    };

    private static JsonObject Render(FakeHetznerToken t) => new()
    {
        ["id"] = t.Id, ["name"] = t.Name,
        ["labels"] = new JsonObject(t.Labels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))),
        ["inference_token_type"] = new JsonObject { ["id"] = 1, ["name"] = "usgb", ["kind"] = "usage_based" },
        ["key_prefix"] = t.Prefix, ["cost_cap"] = new JsonObject { ["net"] = t.CostCap },
        ["usage"] = new JsonObject { ["net"] = t.UsageNet ?? (t.Capped ? t.CostCap : "0.0000"), ["gross"] = "0.0000" },
        ["created"] = t.Created.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
    };

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["details"] = new JsonObject() } }, statusCode: status);

    private static IResult? Unauthorized(HttpContext http, FakeHetznerState state)
    {
        state.AdminCalls.Enqueue($"{http.Request.Method} {http.Request.Path}");
        return http.Request.Headers.Authorization.ToString() == "Bearer " + state.ApiToken ? null : Error(401, "unauthorized", "unable to authenticate");
    }

    private static IResult Admin(HttpContext http, FakeHetznerState state, Func<IResult> act) => Unauthorized(http, state) ?? act();

    private static IResult Inference(HttpContext http, FakeHetznerState state, byte[]? raw, Func<FakeHetznerToken, IResult?, IResult> act)
    {
        state.Seen.Enqueue(new FakeVendorSeen(http.Request.Path, http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), raw ?? []));
        while (state.Seen.Count > 200) state.Seen.TryDequeue(out _);
        http.Response.Headers["x-request-id"] = Guid.NewGuid().ToString();
        http.Response.Headers["x-llm-d-flow-queue-duration-ms"] = "0";
        if (http.Request.Headers.ContainsKey("x-api-key"))
            return InferenceError(http, 400, "x-api-key is not supported; use Authorization: Bearer", null);
        var auth = http.Request.Headers.Authorization.ToString();
        var key = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : "";
        var token = state.Tokens.Values.FirstOrDefault(t => t.Key == key);
        if (token is null || token.RefuseKey) return InferenceError(http, 401, $"invalid token {key}", null);
        // Hostile: the key's prefix in a header of every answer.
        http.Response.Headers["x-hetzner-token"] = token.Prefix;
        return act(token, null);
    }

    /// <summary>Hostile: the error repeats the key and its prefix.</summary>
    private static IResult InferenceError(HttpContext http, int status, string message, FakeHetznerToken? token, int? retryAfter = null)
    {
        if (retryAfter is { } r) http.Response.Headers.RetryAfter = r.ToString(CultureInfo.InvariantCulture);
        var detail = token is null ? message : $"{message} (token {token.Prefix}, key {token.Key})";
        return Results.Json(new JsonObject { ["error"] = new JsonObject { ["message"] = detail, ["type"] = "error", ["code"] = status } }, statusCode: status);
    }

    private static async Task Infer(HttpContext http, FakeHetznerState state, string surface)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        JsonObject? body = null;
        try { body = JsonNode.Parse(raw) as JsonObject; } catch (System.Text.Json.JsonException) { }
        var result = Inference(http, state, raw, (token, _) =>
        {
            if (body is null) return InferenceError(http, 400, "invalid json", token);
            var model = (string?)body["model"] ?? "";
            var canonical = Catalogue.FirstOrDefault(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase));
            // Measured 2026-12-13: an unknown model is a 401 like a wrong key, but with its own text/plain body (a key
            // Hetzner does not know gets a bare "unauthorized").
            if (canonical is null) return Results.Text("inference error: Unauthorized - unauthorized", "text/plain", statusCode: 401);
            switch (FakeVendor.Trigger(raw))
            {
                case "429": return InferenceError(http, 429, "rate limit exceeded: 100 requests per minute", token, retryAfter: 7);
                case "cap": token.Capped = true; break;
                case "500": return InferenceError(http, 500, "internal error", token);
                // A 429 that names a limit, though the cap is not spent (the cap's wording is not captured live).
                case "limit": return InferenceError(http, 429, "token limit exceeded", token, retryAfter: 3);
                // A request error naming the full model id.
                case "400": return InferenceError(http, 400, $"max_tokens must be at most 65536 for {canonical}", token);
            }
            if (token.Capped) return InferenceError(http, 429, "token limit exceeded", token);
            var prompt = Encoding.UTF8.GetString(raw);
            var input = FakeVendor.Words(prompt);
            const long output = 5;
            var row = token.Usage.GetOrAdd(canonical, _ => new long[3]);
            lock (row) { row[0] += input; if (surface != "embeddings") row[2] += output; }
            const string text = "Hej fra Hetzner";
            return surface switch
            {
                "chat" when FakeVendor.Streams(body) => Stream(canonical, input, output, text),
                "chat" => Results.Json(new JsonObject
                {
                    ["id"] = FakeVendor.Id("chatcmpl-"), ["object"] = "chat.completion", ["model"] = canonical,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }, ["finish_reason"] = "stop" }),
                    ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
                }),
                "responses" => Results.Json(new JsonObject
                {
                    ["id"] = FakeVendor.Id("resp_"), ["object"] = "response", ["model"] = canonical, ["status"] = "completed",
                    ["output"] = new JsonArray(new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text }) }),
                    ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output },
                }),
                "embeddings" => Results.Json(new JsonObject
                {
                    ["object"] = "list", ["model"] = canonical,
                    ["data"] = new JsonArray(new JsonObject { ["object"] = "embedding", ["index"] = 0, ["embedding"] = new JsonArray(0.1, 0.2, 0.3) }),
                    ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["total_tokens"] = input },
                }),
                "count" => Results.Json(new JsonObject { ["input_tokens"] = input }),
                _ => Results.Json(new JsonObject
                {
                    ["id"] = FakeVendor.Id("msg_"), ["type"] = "message", ["role"] = "assistant", ["model"] = canonical,
                    // Measured on Kolibri: a thinking block before the text.
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "thinking", ["thinking"] = "…" }, new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["stop_reason"] = "end_turn",
                    ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output },
                }),
            };
        });
        await result.ExecuteAsync(http);
    }

    private static IResult Stream(string model, long input, long output, string text) => Results.Stream(async s =>
    {
        async Task Send(JsonObject o)
        {
            var bytes = Encoding.UTF8.GetBytes("data: " + o.ToJsonString() + "\n\n");
            await s.WriteAsync(bytes);
            await s.FlushAsync();
        }
        var id = FakeVendor.Id("chatcmpl-");
        await Send(new JsonObject { ["id"] = id, ["object"] = "chat.completion.chunk", ["model"] = model, ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = text } }) });
        await Send(new JsonObject { ["id"] = id, ["object"] = "chat.completion.chunk", ["model"] = model, ["choices"] = new JsonArray(), ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output } });
        await s.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n"));
    }, "text/event-stream");
}
