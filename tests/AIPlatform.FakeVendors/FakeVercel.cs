using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>
/// A hosted multi-provider gateway as an upstream, in the shape of Vercel AI Gateway: <c>GET /v1/models</c>
/// (public, the whole catalogue, whoever asks), <c>POST /v1/chat/completions</c>, <c>POST /v1/messages</c> and
/// <c>POST /v1/messages/count_tokens</c>. Model ids are <c>provider/model</c>.
/// <para>Shapes, from the public documentation: the key as <c>Authorization: Bearer</c> everywhere and also
/// <c>x-api-key</c> on the Messages paths; errors on the OpenAI paths are <c>{"error":{"message","type","param",
/// "code"}}</c> and on the Messages paths the Messages error shape; a successful chat answer names the provider
/// that served it and the region INSIDE THE BODY (<c>provider_metadata.gateway.routing</c>); every answer
/// carries <c>x-vercel-id</c>, whose prefix names the receiving data centre.</para>
/// <para>Triggers (<c>[[fake:NAME]]</c> in the body): <c>402</c> the account is out of credit or a budget is
/// spent; <c>403</c>; <c>429</c> with <c>retry-after</c>; <c>500</c>.</para>
/// </summary>
public static class FakeVercelApp
{
    private static readonly string[] Catalogue = ["anthropic/claude-fake-large", "openai/gpt-fake", "mistral/fake-small"];

    public static void Map(WebApplication app, FakeVendorState state)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok", vendor = "vercel" }));
        FakeVendor.MapInspect(app, state);
        // No key is asked for, and no key would change the answer.
        app.MapGet("/v1/models", (HttpContext http) =>
        {
            Stamp(http);
            http.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Json(new { @object = "list", data = Catalogue.Select(id => new { id, @object = "model", created = 1677610602, owned_by = id.Split('/')[0] }) }, FakeVendor.Web);
        });
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext http) => Inference(http, state, "chat")));
        app.MapPost("/v1/messages", (Delegate)((HttpContext http) => Inference(http, state, "messages")));
        app.MapPost("/v1/messages/count_tokens", (Delegate)((HttpContext http) => Inference(http, state, "count")));
    }

    private static void Stamp(HttpContext http)
    {
        http.Response.Headers["x-vercel-id"] = $"fra1::{Guid.NewGuid().ToString("n")[..5]}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("n")[..12]}";
        http.Response.Headers.Server = "Vercel";
    }

    private static IResult Error(HttpContext http, bool messages, int status, string type, string message, string? param = null, int? retryAfter = null)
    {
        if (retryAfter is not null) http.Response.Headers.RetryAfter = retryAfter.Value.ToString();
        return messages
            ? Results.Json(new JsonObject { ["type"] = "error", ["error"] = new JsonObject { ["type"] = type, ["message"] = message } }, FakeVendor.Web, statusCode: status)
            : Results.Json(new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = param, ["code"] = type } }, FakeVendor.Web, statusCode: status);
    }

    private static async Task<IResult> Inference(HttpContext http, FakeVendorState state, string api)
    {
        var (raw, body) = await FakeVendor.ReadAsync(http, state);
        Stamp(http);
        var messages = api != "chat";
        var headers = http.Request.Headers;
        var auth = headers.Authorization.ToString();
        // Authorization wins when both are present; x-api-key is read on the Messages paths only.
        var presented = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : messages ? headers["x-api-key"].ToString() : "";
        if (presented != state.ApiKey)
            return Error(http, messages, 401, "authentication_error", presented.Length == 0 ? "Authentication required. Provide an API key." : "Invalid API key.");
        if (body is null) return Error(http, messages, 400, "invalid_request_error", "Invalid request: the body is not valid JSON");
        var model = (string?)body["model"];
        if (string.IsNullOrEmpty(model)) return Error(http, messages, 400, "invalid_request_error", "Invalid request: missing required parameter 'model'", "model");
        if (body["messages"] is not JsonArray) return Error(http, messages, 400, "invalid_request_error", "Invalid request: missing required parameter 'messages'", "messages");
        if (!Catalogue.Contains(model)) return Error(http, messages, 404, "model_not_found", $"Model '{model}' not found");

        switch (FakeVendor.Trigger(raw))
        {
            case "402": return Error(http, messages, 402, "quota_for_entity_exceeded", "The budget for this team has been exceeded. Top up or raise the budget to continue.");
            case "403": return Error(http, messages, 403, "permission_denied", "This team is not permitted to use the requested model.");
            case "429": return Error(http, messages, 429, "rate_limit_exceeded", "Rate limit exceeded. Please try again later.", retryAfter: 9);
            case "500": return Error(http, messages, 500, "internal_server_error", "An internal error occurred.");
        }

        var input = FakeVendor.Words(Encoding.UTF8.GetString(raw));
        if (api == "count") return Results.Json(new { input_tokens = input }, FakeVendor.Web);
        var provider = model.Split('/')[0];
        var text = $"Hello from the fake hosted gateway ({model}).";
        var output = FakeVendor.Words(text);
        var stream = FakeVendor.Streams(body);
        var id = FakeVendor.Id("gen_01");
        // Which provider served the call and where: the gateway says so in the body, not in a header.
        var routing = new JsonObject
        {
            ["gateway"] = new JsonObject
            {
                ["routing"] = new JsonObject
                {
                    ["originalModelId"] = model, ["resolvedProvider"] = provider, ["finalProvider"] = provider,
                    ["inferenceEndpoint"] = new JsonObject { ["geoRegion"] = "eu" },
                },
                ["generationId"] = id,
            },
        };
        if (api == "messages")
        {
            if (!stream)
                return Results.Json(new
                {
                    id = FakeVendor.Id("msg_01"), type = "message", role = "assistant", model, content = new[] { new { type = "text", text } },
                    stop_reason = "end_turn", stop_sequence = (string?)null, usage = new { input_tokens = input, output_tokens = output },
                }, FakeVendor.Web);
            var mm = JsonSerializer.Serialize(model);
            var e = new StringBuilder();
            e.Append($"event: message_start\ndata: {{\"type\":\"message_start\",  \"message\":{{\"id\":\"msg_01fake\",\"type\":\"message\",\"role\":\"assistant\",\"model\":{mm},\"content\":[],\"usage\":{{\"input_tokens\":{input},\"output_tokens\":1}}}}}}\n\n");
            e.Append($"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(text)}}}}}\n\n");
            e.Append($"event: message_delta\ndata: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"end_turn\"}},\"usage\":{{\"output_tokens\":{output}}}}}\n\n");
            e.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            return Results.Text(e.ToString(), "text/event-stream", Encoding.UTF8);
        }
        if (!stream)
            return Results.Json(new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion", ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["model"] = model,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text, ["provider_metadata"] = routing },
                    ["finish_reason"] = "stop",
                }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
            }, FakeVendor.Web);

        var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
        var m = JsonSerializer.Serialize(model);
        var events = new StringBuilder();
        events.Append($"data: {{\"id\":\"{id}\",  \"object\":\"chat.completion.chunk\",\"model\":{m},\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{JsonSerializer.Serialize(text)}}}}}]}}\n\n");
        events.Append($"data: {{\"id\":\"{id}\",\"object\":\"chat.completion.chunk\",\"model\":{m},\"choices\":[{{\"index\":0,\"delta\":{{\"provider_metadata\":{routing.ToJsonString()}}},\"finish_reason\":\"stop\"}}]}}\n\n");
        if (includeUsage)
            events.Append($"data: {{\"id\":\"{id}\",\"object\":\"chat.completion.chunk\",\"model\":{m},\"choices\":[],\"usage\":{{\"prompt_tokens\":{input},\"completion_tokens\":{output},\"total_tokens\":{input + output}}}}}\n\n");
        events.Append("data: [DONE]\n\n");
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }
}
