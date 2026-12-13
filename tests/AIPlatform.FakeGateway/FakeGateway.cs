using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeGateway;

/// <summary>One native key.</summary>
public sealed class FakeGatewayKey
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Models the key may call. Empty: none.</summary>
    public List<string> Models { get; set; } = [];
    public long TokensPerMinute { get; set; }
    public bool Blocked { get; set; }
    public JsonObject? Metadata { get; set; }
    /// <summary>model → requests, input tokens, output tokens.</summary>
    public ConcurrentDictionary<string, long[]> Usage { get; } = new(StringComparer.Ordinal);
    internal List<(DateTimeOffset At, long Tokens)> Window { get; } = [];
}

/// <summary>What a data-plane request looked like when it arrived, for tests and the probe.</summary>
public sealed record FakeGatewaySeen(string Path, Dictionary<string, string> Headers, byte[] Body);

public sealed class FakeGatewayState
{
    public string AdminKey { get; set; } = "fake-gateway-admin";
    public string? SharedKey { get; set; }
    public ConcurrentDictionary<string, FakeGatewayKey> Keys { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<FakeGatewaySeen> Seen { get; } = new();
    public ConcurrentQueue<string> AdminCalls { get; } = new();
    public FakeGatewaySeen? Last => Seen.LastOrDefault();
    /// <summary>Forget every key, as a gateway without a database does when it restarts.</summary>
    public void Restart() => Keys.Clear();
}

/// <summary>
/// The gateway's HTTP surface. Data plane: <c>POST /v1/chat/completions</c>, <c>/v1/responses</c>,
/// <c>/v1/messages</c>, <c>/v1/messages/count_tokens</c>, <c>GET /v1/models</c>, authenticated by a native key in
/// <c>Authorization</c>, <c>x-api-key</c> or <c>api-key</c>. Admin (<c>x-admin-key</c>): <c>POST /admin/keys</c>
/// (create, or update when <c>id</c> exists; <c>key</c> may be chosen by the caller), <c>POST
/// /admin/keys/{id}/block|unblock</c>, <c>DELETE /admin/keys/{id}</c>, <c>GET /admin/keys/{id}/usage</c>,
/// <c>GET /admin/requests/last</c>. Errors are the gateway's own: <c>{"error":{"message","type","code":"401"}}</c>.
/// </summary>
public static class FakeGatewayApp
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, FakeGatewayState state)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok", keys = state.Keys.Count }));

        // ---- admin ----
        var admin = app.MapGroup("/admin").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.Request.Headers["x-admin-key"].ToString() != state.AdminKey) return Error(http, 401, "auth_error", "Admin key required.");
            state.AdminCalls.Enqueue($"{http.Request.Method} {http.Request.Path}");
            return await next(context);
        });
        // (Delegate): a lambda of HttpContext alone that returns Task<IResult> would bind as a RequestDelegate and drop the result.
        admin.MapPost("/keys", (Delegate)(async (HttpContext http) =>
        {
            var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? [];
            var id = (string?)body["id"];
            var existing = id is not null && state.Keys.TryGetValue(id, out var found) ? found : null;
            FakeGatewayKey key = existing ?? new FakeGatewayKey { Id = id ?? "key_" + Guid.NewGuid().ToString("n")[..12] };
            if (existing is null) key.Key = (string?)body["key"] is { Length: > 0 } chosen ? chosen : "fgw_" + Guid.NewGuid().ToString("n");
            if (state.Keys.Values.Any(k => k != key && k.Key == key.Key)) return Error(http, 409, "conflict", "That key value is taken.");
            key.Name = (string?)body["name"] ?? key.Name;
            if (body["models"] is JsonArray models) key.Models = models.Select(m => (string)m!).ToList();
            if (body["tokensPerMinute"] is JsonValue tpm) key.TokensPerMinute = (long)tpm;
            if (body["blocked"] is JsonValue blocked) key.Blocked = (bool)blocked;
            if (body["metadata"] is JsonObject metadata) key.Metadata = (JsonObject)metadata.DeepClone();
            state.Keys[key.Id] = key;
            // The value is shown when the key is made, never again.
            return Results.Json(new { id = key.Id, key = existing is null ? key.Key : null }, Web, statusCode: existing is null ? 201 : 200);
        }));
        admin.MapPost("/keys/{id}/block", (HttpContext http, string id) => Flag(http, id, true));
        admin.MapPost("/keys/{id}/unblock", (HttpContext http, string id) => Flag(http, id, false));
        admin.MapDelete("/keys/{id}", (HttpContext http, string id) => state.Keys.TryRemove(id, out _) ? Results.NoContent() : Error(http, 404, "not_found", "No such key."));
        admin.MapGet("/keys/{id}", (HttpContext http, string id) => state.Keys.TryGetValue(id, out var key)
            ? Results.Json(new { id = key.Id, name = key.Name, models = key.Models, tokensPerMinute = key.TokensPerMinute, blocked = key.Blocked, metadata = key.Metadata }, Web)
            : Error(http, 404, "not_found", "No such key."));
        admin.MapGet("/keys/{id}/usage", (HttpContext http, string id) => state.Keys.TryGetValue(id, out var key)
            ? Results.Json(new { rows = key.Usage.Select(u => new { model = u.Key, requests = u.Value[0], inputTokens = u.Value[1], outputTokens = u.Value[2] }) }, Web)
            : Error(http, 404, "not_found", "No such key."));
        admin.MapGet("/requests/last", (HttpContext http) => state.Last is { } last
            ? Results.Json(new { path = last.Path, headers = last.Headers, body = Encoding.UTF8.GetString(last.Body) }, Web)
            : Error(http, 404, "not_found", "Nothing was received yet."));

        IResult Flag(HttpContext http, string id, bool blocked)
        {
            if (!state.Keys.TryGetValue(id, out var key)) return Error(http, 404, "not_found", "No such key.");
            key.Blocked = blocked;
            return Results.Json(new { id, blocked }, Web);
        }

        // ---- data plane ----
        app.MapGet("/v1/models", (HttpContext http) =>
        {
            if (Authenticate(http, state, out var key) is { } refused) return refused;
            return Results.Json(new { @object = "list", data = (key?.Models ?? []).Select(m => new { id = m, @object = "model", owned_by = "fake-gateway" }) }, Web);
        });
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext http) => Inference(http, state, "chat")));
        app.MapPost("/v1/responses", (Delegate)((HttpContext http) => Inference(http, state, "responses")));
        app.MapPost("/v1/messages", (Delegate)((HttpContext http) => Inference(http, state, "messages")));
        app.MapPost("/v1/messages/count_tokens", (Delegate)((HttpContext http) => Inference(http, state, "count")));
    }

    private static IResult Error(HttpContext http, int status, string type, string message)
    {
        http.Response.Headers["x-fakegw-request-id"] = Guid.NewGuid().ToString("n");
        return Results.Json(new { error = new { message, type, code = status.ToString() } }, Web, statusCode: status);
    }

    private static IResult? Authenticate(HttpContext http, FakeGatewayState state, out FakeGatewayKey? key)
    {
        key = null;
        var headers = http.Request.Headers;
        var auth = headers.Authorization.ToString();
        var presented = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim()
            : headers["x-api-key"].ToString() is { Length: > 0 } x ? x : headers["api-key"].ToString();
        if (presented.Length == 0) return Error(http, 401, "auth_error", "No api key passed in.");
        if (state.SharedKey is { Length: > 0 } shared && presented == shared) return null;
        key = state.Keys.Values.FirstOrDefault(k => k.Key == presented);
        if (key is null) return Error(http, 401, "auth_error", $"Invalid key: {presented[..Math.Min(8, presented.Length)]}…");
        if (key.Blocked) return Error(http, 401, "auth_error", $"Key {key.Id} is blocked.");
        return null;
    }

    private static async Task<IResult> Inference(HttpContext http, FakeGatewayState state, string api)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        state.Seen.Enqueue(new FakeGatewaySeen(http.Request.Path, http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), raw));

        if (Authenticate(http, state, out var key) is { } refused) return refused;
        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; } catch (JsonException) { body = null; }
        if (body is null) return Error(http, 400, "invalid_request_error", "Body is not a JSON object.");
        var model = (string?)body["model"];
        if (string.IsNullOrEmpty(model)) return Error(http, 400, "invalid_request_error", "model is required.");
        if (api != "count" && api != "responses" && body["messages"] is not JsonArray) return Error(http, 400, "invalid_request_error", "messages is required.");
        if (key is not null && !key.Models.Contains(model)) return Error(http, 403, "key_model_access_denied", $"Key {key.Id} may not call model {model}.");

        var now = DateTimeOffset.UtcNow;
        if (key is { TokensPerMinute: > 0 } && api != "count")
        {
            lock (key.Window)
            {
                key.Window.RemoveAll(e => e.At <= now.AddSeconds(-60));
                if (key.Window.Sum(e => e.Tokens) >= key.TokensPerMinute)
                {
                    http.Response.Headers.RetryAfter = "60";
                    return Error(http, 429, "rate_limit_error", $"Key {key.Id} is over its tokens per minute.");
                }
            }
        }

        var prompt = body.ToJsonString();
        long input = Math.Max(1, prompt.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        if (api == "count") return Results.Json(new { input_tokens = input }, Web);
        var text = $"Hello from fake-gateway ({model}).";
        long output = text.Split(' ').Length;
        if (key is not null)
        {
            key.Usage.AddOrUpdate(model, _ => [1, input, output], (_, u) => [u[0] + 1, u[1] + input, u[2] + output]);
            lock (key.Window) key.Window.Add((now, input + output));
        }
        // Headers a gateway adds about itself; none of them is the caller's business.
        http.Response.Headers["x-fakegw-request-id"] = Guid.NewGuid().ToString("n");
        http.Response.Headers["x-fakegw-key-id"] = key?.Id ?? "shared";
        http.Response.Headers["x-fakegw-model-api-base"] = "http://provider.internal.test/v1";

        var stream = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        if (!stream)
            return api switch
            {
                "messages" => Results.Json(new { id = "msg_fgw", type = "message", role = "assistant", model, content = new[] { new { type = "text", text } },
                    stop_reason = "end_turn", usage = new { input_tokens = input, output_tokens = output } }, Web),
                "responses" => Results.Json(new { id = "resp_fgw", @object = "response", status = "completed", model,
                    output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text } } } },
                    usage = new { input_tokens = input, output_tokens = output, total_tokens = input + output } }, Web),
                _ => Results.Json(new { id = "chatcmpl-fgw", @object = "chat.completion", model,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = input, completion_tokens = output, total_tokens = input + output } }, Web),
            };

        // Streams are written by hand, with spacing a JSON writer would not produce, so a byte-for-byte relay shows.
        var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
        var events = new StringBuilder();
        if (api == "messages")
        {
            events.Append($"event: message_start\ndata: {{\"type\":\"message_start\",  \"message\":{{\"id\":\"msg_fgw\",\"type\":\"message\",\"role\":\"assistant\",\"model\":{JsonSerializer.Serialize(model)},\"content\":[],\"usage\":{{\"input_tokens\":{input},\"output_tokens\":0}}}}}}\n\n");
            events.Append($"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(text)}}}}}\n\n");
            events.Append($"event: message_delta\ndata: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"end_turn\"}},\"usage\":{{\"output_tokens\":{output}}}}}\n\n");
            events.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
        }
        else
        {
            events.Append($"data: {{\"id\":\"chatcmpl-fgw\",  \"object\":\"chat.completion.chunk\",\"model\":{JsonSerializer.Serialize(model)},\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{JsonSerializer.Serialize(text)}}},\"finish_reason\":null}}]}}\n\n");
            events.Append($"data: {{\"id\":\"chatcmpl-fgw\",\"object\":\"chat.completion.chunk\",\"model\":{JsonSerializer.Serialize(model)},\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\n");
            if (includeUsage)
                events.Append($"data: {{\"id\":\"chatcmpl-fgw\",\"object\":\"chat.completion.chunk\",\"model\":{JsonSerializer.Serialize(model)},\"choices\":[],\"usage\":{{\"prompt_tokens\":{input},\"completion_tokens\":{output},\"total_tokens\":{input + output}}}}}\n\n");
            events.Append("data: [DONE]\n\n");
        }
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }
}
