using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Scaleway.Emulator;

/// <summary>
/// The Generative APIs surface at <c>/v1</c> and <c>/{project_id}/v1</c>: the model list and the three inference
/// routes. Measured 2026-12-14 (with a key that authenticates but holds no Generative APIs permission): the 401 for a
/// request without <c>Authorization</c>, the 403 for a key that does not exist and a key without permission (one body
/// for both; a Project the key cannot use is documented to answer the same, which the live run could not tell apart
/// because its key had no permission at all), and the response headers
/// <c>server: envoy</c> and <c>x-request-id</c>. Everything past authentication (answer shapes, 400/422/423/429,
/// rate-limit headers) follows Scaleway's documentation and is marked "documented" below. Scaleway documents only one
/// error body past authentication, 422 <c>route_not_supported</c>; the <c>type</c> strings and messages of the other
/// 422s, of 423 and of 429 are the emulator's own, marked "assumed".
/// </summary>
internal static class ScalewayInference
{
    // Relaxed escaping: the service writes quotes as they are ("missing 'Authorization' header"), not \u0027.
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly string[] Routes = ["chat/completions", "responses", "embeddings"];

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models", (HttpContext http) => Models(http, null));
        endpoints.MapGet("/{project}/v1/models", (HttpContext http, string project) => Models(http, project));
        foreach (var route in Routes)
        {
            var path = "/v1/" + route;
            endpoints.MapPost(path, (HttpContext http) => Inference(http, path, null));
            endpoints.MapPost("/{project}" + path, (HttpContext http, string project) => Inference(http, path, project));
        }
        // Documented: the legacy completions route is 422 route_not_supported (the example names the model).
        endpoints.MapPost("/v1/completions", (HttpContext http) => Inference(http, "/v1/completions", null));
        endpoints.MapPost("/{project}/v1/completions", (HttpContext http, string project) => Inference(http, "/v1/completions", project));
    }

    // =========================================================================================
    // the service's own headers and errors
    // =========================================================================================

    /// <summary>Measured on every answer, 401 and 403 alike: <c>server: envoy</c> and a UUID <c>x-request-id</c>.</summary>
    internal static void Stamp(HttpContext http)
    {
        var h = http.Response.Headers;
        h.Server = "envoy";
        h["x-request-id"] = Guid.NewGuid().ToString();
    }

    /// <summary><c>{"error":{"code","message","type","param":""}}</c>: measured on 401 and 403 (<c>param</c> is an
    /// empty string there, not the documented null). Legacy models (documented): <c>{"object":"error",…}</c>.</summary>
    internal static IResult Error(int status, string type, string message, bool legacy = false)
    {
        JsonObject body = legacy
            ? new JsonObject { ["object"] = "error", ["message"] = message, ["type"] = type, ["param"] = null, ["code"] = status }
            : new JsonObject { ["error"] = new JsonObject { ["code"] = status, ["message"] = message, ["type"] = type, ["param"] = "" } };
        return Results.Json(body, Web, statusCode: status);
    }

    /// <summary>Measured, byte for byte: no <c>Authorization</c> header.</summary>
    internal static IResult MissingAuthorization() => Error(401, "unauthorized", "missing 'Authorization' header");

    /// <summary>Measured, byte for byte: a key that does not exist, a key without the permission, and a Project the key
    /// cannot use all get this. A client cannot tell them apart.</summary>
    internal static IResult Forbidden() => Error(403, "forbidden", "insufficient permissions to access the resource");

    /// <summary>The bearer value, or null when there is no <c>Authorization: Bearer</c> header at all.</summary>
    private static string? Presented(HttpContext http)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        if (auth.Length == 0) return null;
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
    }

    /// <summary>Authentication as measured: 401 without a header; 403 for an unknown key, and for a Project path that
    /// is not the seeded Project (measured with a made-up Project id).</summary>
    private static (ScalewayKey? Key, IResult? Refusal) Authenticate(HttpContext http, ScalewayState state, string? project)
    {
        var presented = Presented(http);
        if (presented is null) return (null, MissingAuthorization());
        var key = state.Authenticate(presented);
        if (key is null) return (null, Forbidden());
        if (project is not null && !string.Equals(project, state.ProjectId, StringComparison.OrdinalIgnoreCase)) return (null, Forbidden());
        return (key, null);
    }

    // =========================================================================================
    // models
    // =========================================================================================

    private static IResult Models(HttpContext http, string? project)
    {
        var state = http.RequestServices.GetRequiredService<ScalewayState>();
        Stamp(http);
        var (_, refusal) = Authenticate(http, state, project);
        if (refusal is not null) return refusal;
        // Documented as OpenAI-compatible; the shape was not seen live (403 on the live key).
        var created = state.Now.ToUnixTimeSeconds();
        return Results.Json(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(state.Models.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id, ["object"] = "model", ["created"] = created, ["owned_by"] = "scaleway",
            }).ToArray()),
        }, Web);
    }

    // =========================================================================================
    // inference
    // =========================================================================================

    private static async Task Inference(HttpContext http, string path, string? project)
    {
        var state = http.RequestServices.GetRequiredService<ScalewayState>();
        Stamp(http);
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        var raw = buffer.ToArray();
        JsonObject? body = null;
        try { body = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { }
        var modelId = body?["model"] is JsonValue mv && mv.GetValueKind() == JsonValueKind.String ? mv.GetValue<string>() : null;
        var (key, refusal) = Authenticate(http, state, project);

        await (refusal ?? await Serve()).ExecuteAsync(http);
        var text = raw.Length == 0 ? null : Encoding.UTF8.GetString(raw);
        state.Record(new ScalewayRequest(
            state.Now, path, project, key?.Name, modelId, http.Response.StatusCode is 0 ? 200 : http.Response.StatusCode,
            body?.Select(p => p.Key).ToList() ?? [],
            text is { Length: > 4096 } ? text[..4096] : text,
            http.Request.Headers.Where(x => !x.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(x => x.Key.ToLowerInvariant(), x => x.Value.ToString())));

        async Task<IResult> Serve()
        {
            state.Count(key!);
            // Documented: 400 for a payload that does not parse.
            if (body is null) return Error(400, "bad_request", "invalid JSON body");
            // Documented: 422 "Missing Model" and "Model Not Found". Their type and message are assumed (not documented).
            if (modelId is null) return Error(422, "missing_model", "the 'model' key is missing from the request payload");
            var model = state.Find(modelId);
            if (model is null) return Error(422, "model_not_found", $"model '{modelId}' not found");
            var legacy = model.LegacyErrors;
            // Documented with this exact example body: an endpoint the model is not served on.
            var served = path switch
            {
                "/v1/embeddings" => model.Type == "embedding",
                "/v1/chat/completions" => model.Type == "chat",
                "/v1/responses" => model.Type == "chat" && model.Responses,
                _ => false,
            };
            if (!served) return Error(422, "route_not_supported", $"endpoint '{path}' is not supported for model '{model.Id}'", legacy);

            if (state.TakeFault(model.Id) is { } fault)
            {
                if (fault.RetryAfterSeconds is { } retry) http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
                return Error(fault.Status, fault.Type ?? DefaultType(fault.Status), fault.Message ?? $"Injected failure ({fault.Status}).", legacy);
            }

            // OpenAI-compatible input validation (documented as 400 for a payload whose content is incorrect).
            if (path == "/v1/chat/completions" && body["messages"] is not JsonArray { Count: > 0 })
                return Error(400, "bad_request", "messages: field required and must be a non-empty array", legacy);
            if (path == "/v1/responses" && body["input"] is null)
                return Error(400, "bad_request", "input: field required", legacy);
            if (path == "/v1/embeddings" && body["input"] is null)
                return Error(400, "bad_request", "input: field required", legacy);
            // Documented: Responses supports function tools only.
            if (path == "/v1/responses" && body["tools"] is JsonArray tools
                && tools.Any(t => (string?)(t?["type"] as JsonValue) is { } type && type != "function"))
                return Error(400, "bad_request", "only tools of type 'function' are supported", legacy);

            // Documented: 423 "Model Locked" for an account that is blocked or has no valid payment method, a Project
            // rate limit of 0, or a user budget of 0. Assumed: a used-up budget answers the same (not documented), and
            // the type and message (the docs show no 423 body).
            if (state.Behaviour.Locked || state.BudgetSpent(key!, model.Id))
                return Error(423, "model_locked", $"model '{model.Id}' is locked: quota or consumption limit reached", legacy);
            // Documented: 429 for requests or tokens per minute. Assumed: the type and message (no body documented).
            if (state.Admit() is { } limit)
                return Error(429, "rate_limit_exceeded", $"You exceeded your current quota of {limit} per minute", legacy);

            await Answer(http, state, key!, model, path, body);
            return Results.Empty;
        }
    }

    private static string DefaultType(int status) => status switch
    {
        400 => "bad_request", 401 => "unauthorized", 403 => "forbidden", 404 => "not_found", 422 => "unprocessable_entity",
        423 => "model_locked", 429 => "rate_limit_exceeded", _ => "internal_server_error",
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
                    foreach (var (k, x) in o) if (k is "content" or "text" or "input" or "messages" or "instructions") Walk(x);
                    break;
            }
        }
        foreach (var member in new[] { "messages", "input", "instructions" }) Walk(body[member]);
        return text.ToString();
    }

    internal static long Tokens(string text) => Math.Max(1, (text.Trim().Length + 3) / 4);

    // =========================================================================================
    // answers (documented as OpenAI-compatible; not seen live)
    // =========================================================================================

    private static async Task Answer(HttpContext http, ScalewayState state, ScalewayKey key, ScalewayModelSeed model, string path, JsonObject body)
    {
        var stream = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        var reply = $"Emulated reply from {model.Id}.";
        var input = Tokens(InputText(body));
        var output = path == "/v1/embeddings" ? 0 : Tokens(reply);
        state.Use(key, model.Id, input + output);
        // Documented: a retired id may be answered by an alternative model. Assumed: the answer names that model.
        var answeredBy = state.AnsweredBy(model.Id);
        // Documented on answers: the Project's rate-limit headers.
        var (requestLimit, requestsLeft, tokenLimit, tokensLeft) = state.Window();
        var h = http.Response.Headers;
        h["x-ratelimit-limit-requests"] = requestLimit.ToString(CultureInfo.InvariantCulture);
        h["x-ratelimit-remaining-requests"] = requestsLeft.ToString(CultureInfo.InvariantCulture);
        h["x-ratelimit-reset-requests"] = "250ms";
        h["x-ratelimit-limit-tokens"] = tokenLimit.ToString(CultureInfo.InvariantCulture);
        h["x-ratelimit-remaining-tokens"] = tokensLeft.ToString(CultureInfo.InvariantCulture);
        h["x-ratelimit-reset-tokens"] = "35ms";

        var created = state.Now.ToUnixTimeSeconds();
        var chunks = Chunks(reply, state.Behaviour.ChunkSize);
        switch (path)
        {
            case "/v1/embeddings":
            {
                var inputs = body["input"] is JsonArray many ? many.Select(x => x?.ToString() ?? "").ToList() : [body["input"]?.ToString() ?? ""];
                var data = new JsonArray();
                for (var i = 0; i < inputs.Count; i++)
                    data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = Vector(inputs[i], Math.Max(1, model.Dimensions)) });
                await Results.Json(new JsonObject
                {
                    ["object"] = "list", ["model"] = answeredBy, ["data"] = data,
                    ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["total_tokens"] = input },
                }, Web).ExecuteAsync(http);
                return;
            }
            case "/v1/chat/completions":
            {
                var id = "chatcmpl-" + RandomNumberGenerator.GetHexString(32, lowercase: true);
                JsonObject Usage() => new() { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output };
                if (!stream)
                {
                    await Results.Json(new JsonObject
                    {
                        ["id"] = id, ["object"] = "chat.completion", ["created"] = created, ["model"] = answeredBy,
                        ["choices"] = new JsonArray(new JsonObject
                        {
                            ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = reply },
                            ["logprobs"] = null, ["finish_reason"] = "stop",
                        }),
                        ["usage"] = Usage(),
                    }, Web).ExecuteAsync(http);
                    return;
                }
                var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
                JsonObject Chunk(JsonObject delta, string? finish) => new()
                {
                    ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = answeredBy,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["logprobs"] = null, ["finish_reason"] = finish }),
                };
                var events = new List<(string?, JsonObject)> { (null, Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null)) };
                events.AddRange(chunks.Select(c => ((string?)null, Chunk(new JsonObject { ["content"] = c }, null))));
                events.Add((null, Chunk(new JsonObject(), "stop")));
                if (includeUsage)
                {
                    var last = Chunk(new JsonObject(), null);
                    last["choices"] = new JsonArray();
                    last["usage"] = Usage();
                    events.Add((null, last));
                }
                await Sse(http, state, events, done: true);
                return;
            }
            default:   // /v1/responses: stateless (documented); store is not kept
            {
                var id = "resp_" + RandomNumberGenerator.GetHexString(32, lowercase: true);
                var messageId = "msg_" + RandomNumberGenerator.GetHexString(32, lowercase: true);
                JsonObject Usage() => new()
                {
                    ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output,
                    ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 0 }, ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0 },
                };
                JsonObject Item(bool done) => new()
                {
                    ["type"] = "message", ["id"] = messageId, ["status"] = done ? "completed" : "in_progress", ["role"] = "assistant",
                    ["content"] = done ? new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = reply, ["annotations"] = new JsonArray() }) : new JsonArray(),
                };
                JsonObject Response(bool done) => new()
                {
                    ["id"] = id, ["object"] = "response", ["created_at"] = created, ["status"] = done ? "completed" : "in_progress",
                    ["model"] = answeredBy, ["output"] = done ? new JsonArray(Item(true)) : new JsonArray(),
                    ["usage"] = done ? Usage() : null, ["error"] = null, ["incomplete_details"] = null, ["store"] = false,
                };
                if (!stream)
                {
                    await Results.Json(Response(true), Web).ExecuteAsync(http);
                    return;
                }
                var seq = 0;
                JsonObject Event(string type, JsonObject rest) { rest["type"] = type; rest["sequence_number"] = seq++; return rest; }
                var events = new List<(string?, JsonObject)>
                {
                    ("response.created", Event("response.created", new JsonObject { ["response"] = Response(false) })),
                    ("response.in_progress", Event("response.in_progress", new JsonObject { ["response"] = Response(false) })),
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
                events.Add(("response.completed", Event("response.completed", new JsonObject { ["response"] = Response(true) })));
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

    private static async Task Sse(HttpContext http, ScalewayState state, IReadOnlyList<(string? Event, JsonObject Data)> events, bool done)
    {
        http.Response.StatusCode = 200;
        http.Response.ContentType = "text/event-stream";
        var delay = state.Behaviour.ChunkDelayMs;
        foreach (var (name, data) in events)
        {
            var text = (name is null ? "" : $"event: {name}\n") + $"data: {data.ToJsonString(Web)}\n\n";
            await http.Response.WriteAsync(text, http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            if (delay > 0) await Task.Delay(delay, http.RequestAborted);
        }
        if (done) await http.Response.WriteAsync("data: [DONE]\n\n", http.RequestAborted);
    }
}
