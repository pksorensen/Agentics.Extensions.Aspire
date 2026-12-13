using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>
/// The Anthropic API as an upstream: <c>POST /v1/messages</c>, <c>POST /v1/messages/count_tokens</c>,
/// <c>GET /v1/models</c>. No OpenAI surface is offered here (the service's compatibility endpoint is not for
/// production, so a platform must not list <c>openai.*</c> for it).
/// <para>Shapes, from the public documentation: the key in <c>x-api-key</c> and a required
/// <c>anthropic-version</c>; every response carries <c>request-id</c>, <c>anthropic-organization-id</c>,
/// <c>anthropic-workspace-id</c> and the <c>anthropic-ratelimit-*</c> family, which describe the ORGANISATION's
/// limits (there is one key, the platform's); errors are <c>{"type":"error","error":{"type","message"[,
/// "details":{"error_code"}]},"request_id"}</c>.</para>
/// <para>Triggers (<c>[[fake:NAME]]</c> in the body): <c>429</c> a rate limit with <c>retry-after</c>;
/// <c>spend-cap</c> the tier's monthly cap, 429 without <c>retry-after</c>; <c>spend-limit</c> a limit the
/// organisation set itself, which is a 400; <c>402</c> billing; <c>403</c> permission; <c>500</c>; <c>529</c>
/// overloaded.</para>
/// </summary>
public static class FakeAnthropicApp
{
    public const string OrganizationId = "0b1f6c3e-5a7d-4c1e-9f2a-7e2d4b8a9c10";
    public const string WorkspaceId = "wrkspc_01FakeTangkraftShared";
    private static readonly string[] Catalogue = ["claude-fake-large", "claude-fake-small"];

    public static void Map(WebApplication app, FakeVendorState state)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok", vendor = "anthropic" }));
        FakeVendor.MapInspect(app, state);
        app.MapGet("/v1/models", (HttpContext http) =>
        {
            var request = Stamp(http);
            if (Refuse(http, state, request) is { } refused) return refused;
            return Results.Json(new
            {
                data = Catalogue.Select(id => new { type = "model", id, display_name = id, created_at = "2026-01-01T00:00:00Z" }),
                has_more = false, first_id = Catalogue[0], last_id = Catalogue[^1],
            }, FakeVendor.Web);
        });
        app.MapPost("/v1/messages", (Delegate)((HttpContext http) => Messages(http, state, count: false)));
        app.MapPost("/v1/messages/count_tokens", (Delegate)((HttpContext http) => Messages(http, state, count: true)));
    }

    /// <summary>The headers every answer has, error or not. Returns the request id.</summary>
    private static string Stamp(HttpContext http)
    {
        var id = FakeVendor.Id("req_01");
        var h = http.Response.Headers;
        h["request-id"] = id;
        h["anthropic-organization-id"] = OrganizationId;
        h["anthropic-workspace-id"] = WorkspaceId;
        return id;
    }

    private static void RateLimitHeaders(HttpContext http, long tokensRemaining)
    {
        var h = http.Response.Headers;
        var reset = DateTimeOffset.UtcNow.AddSeconds(17).ToString("yyyy-MM-ddTHH:mm:ssZ");
        foreach (var (name, limit, remaining) in new[]
                 {
                     ("requests", 4000L, tokensRemaining == 0 ? 3999L : 3998L), ("tokens", 600000L, tokensRemaining),
                     ("input-tokens", 500000L, tokensRemaining), ("output-tokens", 100000L, 100000L),
                 })
        {
            h[$"anthropic-ratelimit-{name}-limit"] = limit.ToString();
            h[$"anthropic-ratelimit-{name}-remaining"] = remaining.ToString();
            h[$"anthropic-ratelimit-{name}-reset"] = reset;
        }
    }

    private static IResult Error(HttpContext http, string request, int status, string type, string message, string? errorCode = null)
    {
        var error = new JsonObject { ["type"] = type, ["message"] = message };
        if (errorCode is not null) error["details"] = new JsonObject { ["error_code"] = errorCode };
        return Results.Json(new JsonObject { ["type"] = "error", ["error"] = error, ["request_id"] = request }, FakeVendor.Web, statusCode: status);
    }

    private static IResult? Refuse(HttpContext http, FakeVendorState state, string request)
    {
        var headers = http.Request.Headers;
        if (headers["x-api-key"].ToString() is not { Length: > 0 } key)
            return Error(http, request, 401, "authentication_error", "x-api-key header is required");
        if (key != state.ApiKey) return Error(http, request, 401, "authentication_error", "invalid x-api-key");
        if (headers["anthropic-version"].ToString().Length == 0)
            return Error(http, request, 400, "invalid_request_error", "anthropic-version: header is required");
        return null;
    }

    private static async Task<IResult> Messages(HttpContext http, FakeVendorState state, bool count)
    {
        var (raw, body) = await FakeVendor.ReadAsync(http, state);
        var request = Stamp(http);
        if (Refuse(http, state, request) is { } refused) return refused;
        if (body is null) return Error(http, request, 400, "invalid_request_error", "The request body is not valid JSON.");
        var model = (string?)body["model"];
        if (string.IsNullOrEmpty(model)) return Error(http, request, 400, "invalid_request_error", "model: Field required");
        if (body["messages"] is not JsonArray) return Error(http, request, 400, "invalid_request_error", "messages: Field required");
        if (!count && body["max_tokens"] is null) return Error(http, request, 400, "invalid_request_error", "max_tokens: Field required");
        if (!Catalogue.Contains(model)) return Error(http, request, 404, "not_found_error", $"model: {model}");

        switch (FakeVendor.Trigger(raw))
        {
            case "429":
                http.Response.Headers.RetryAfter = "17";
                RateLimitHeaders(http, 0);
                return Error(http, request, 429, "rate_limit_error",
                    "This request would exceed your organization's rate limit of 500,000 input tokens per minute. Reduce the prompt length or the maximum tokens requested, or try again later.");
            case "spend-cap":
                return Error(http, request, 429, "rate_limit_error",
                    "You have reached your API usage limits: your organization has crossed its monthly API usage threshold, set based on your organization's API tier. You will regain access on 2027-01-01 at 00:00 UTC.",
                    "enforced_spend_limit_reached");
            case "spend-limit":
                return Error(http, request, 400, "invalid_request_error", "You have reached your specified API usage limits. You will regain access on 2027-01-01 at 00:00 UTC.");
            case "402":
                return Error(http, request, 402, "billing_error", "Your credit balance is too low to access the API. Please go to Plans & Billing to upgrade or purchase credits.");
            case "403":
                return Error(http, request, 403, "permission_error", "Your API key does not have permission to use the specified resource.");
            case "500":
                http.Response.Headers["x-should-retry"] = "true";
                return Error(http, request, 500, "api_error", "Internal server error");
            case "529":
                return Error(http, request, 529, "overloaded_error", "Overloaded");
        }

        var input = FakeVendor.Words(Encoding.UTF8.GetString(raw));
        if (count) return Results.Json(new { input_tokens = input }, FakeVendor.Web);
        var text = $"Hello from the fake Messages API ({model}).";
        var output = FakeVendor.Words(text);
        RateLimitHeaders(http, 499000);
        var id = FakeVendor.Id("msg_01");
        if (!FakeVendor.Streams(body))
            return Results.Json(new
            {
                id, type = "message", role = "assistant", model, content = new[] { new { type = "text", text } },
                stop_reason = "end_turn", stop_sequence = (string?)null,
                usage = new { input_tokens = input, output_tokens = output, cache_creation_input_tokens = 0, cache_read_input_tokens = 0, inference_geo = "global" },
            }, FakeVendor.Web);

        // Written by hand, with spacing a JSON writer would not produce, so a byte-for-byte relay shows.
        var m = JsonSerializer.Serialize(model);
        var events = new StringBuilder();
        events.Append($"event: message_start\ndata: {{\"type\":\"message_start\",  \"message\":{{\"id\":\"{id}\",\"type\":\"message\",\"role\":\"assistant\",\"model\":{m},\"content\":[],\"stop_reason\":null,\"usage\":{{\"input_tokens\":{input},\"output_tokens\":1}}}}}}\n\n");
        events.Append("event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n");
        events.Append("event: ping\ndata: {\"type\": \"ping\"}\n\n");
        events.Append($"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(text)}}}}}\n\n");
        events.Append("event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n");
        events.Append($"event: message_delta\ndata: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}},\"usage\":{{\"output_tokens\":{output}}}}}\n\n");
        events.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }
}
