using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>
/// The fixture upstream of spec Draft 3 §16.4 and Appendix A issue 42: a model service a platform is configured with
/// for a conformance run, which records what reaches it (<c>GET /_fake/requests/last</c>, the probe's <c>--inspect</c>
/// shape) and answers on demand what a real upstream answers only by accident. It speaks the OpenAI API
/// (<c>/v1/models</c>, <c>/v1/chat/completions</c>, <c>/v1/responses</c>, streamed and not) and the Anthropic Messages
/// API (<c>/v1/messages</c>, <c>/v1/messages/count_tokens</c>) with one bearer or <c>x-api-key</c> key, and serves only
/// the models it was given. Any other path is recorded and answered <c>404</c>, so a platform that relays an unlisted
/// path is seen doing it.
/// <para>A request asks for an answer by carrying <c>[[fake:NAME]]</c> anywhere in its body, because a platform relays
/// the body (also when it translates the protocol, the prompt survives):</para>
/// <list type="bullet">
/// <item><c>401</c>, <c>403</c>: the platform's own key refused.</item>
/// <item><c>402</c>: the operator's credit is spent; <c>429-quota</c>: a 429 naming the quota (<c>insufficient_quota</c>).</item>
/// <item><c>429</c>: throttling, with <c>Retry-After: 7</c>.</item>
/// <item><c>unserved</c>: a model the service does not serve (<c>404 model_not_found</c>, as an unknown model id).</item>
/// <item><c>mismatch</c>: a <c>200</c> from another model (<see cref="OtherModel"/>), streamed or not.</item>
/// <item><c>400</c>: a refusal of the body, relayable.</item>
/// <item><c>not-ready</c>: the key exists but is not active yet (<c>401</c> saying so).</item>
/// </list>
/// <para><b>Planted upstream identifiers</b> (spec §9.11): every answer carries <see cref="Planted"/> in its request id,
/// organisation and fingerprint, in its body and in its headers, and an account-wide rate-limit header with the value
/// <see cref="AccountRateLimit"/>, so a platform that relays them is seen doing it.</para>
/// </summary>
public static class FakeFixtureApp
{
    /// <summary>The substring every planted upstream identifier contains.</summary>
    public const string Planted = "fixtureplanted0001";
    /// <summary>The value of the account-wide <c>x-ratelimit-remaining-requests</c> header (a scope wider than any registration).</summary>
    public const string AccountRateLimit = "9917";
    /// <summary>The model a <c>[[fake:mismatch]]</c> answer comes from.</summary>
    public const string OtherModel = "fixture-other-model";

    public static void Map(WebApplication app, FakeVendorState state, IReadOnlyCollection<string> served)
    {
        FakeVendor.MapInspect(app, state);
        app.MapGet("/v1/models", (Func<HttpContext, Task<IResult>>)(async http =>
        {
            await FakeVendor.ReadAsync(http, state);
            Plant(http);
            if (!Authorized(http, state)) return OpenAIError(401, "invalid_request_error", "invalid_api_key", $"Incorrect API key provided (organization org-{Planted}).");
            return Results.Json(new JsonObject
            {
                ["object"] = "list",
                ["data"] = new JsonArray(served.Select(m => (JsonNode)new JsonObject { ["id"] = m, ["object"] = "model", ["created"] = 1765065600, ["owned_by"] = $"org-{Planted}" }).ToArray()),
            });
        }));
        app.MapPost("/v1/chat/completions", (Func<HttpContext, Task<IResult>>)(http => Answer(http, state, served, "chat")));
        app.MapPost("/v1/responses", (Func<HttpContext, Task<IResult>>)(http => Answer(http, state, served, "responses")));
        app.MapPost("/v1/messages", (Func<HttpContext, Task<IResult>>)(http => Answer(http, state, served, "messages")));
        app.MapPost("/v1/messages/count_tokens", (Func<HttpContext, Task<IResult>>)(http => Answer(http, state, served, "count")));
        app.MapFallback((Func<HttpContext, Task<IResult>>)(async http =>
        {
            await FakeVendor.ReadAsync(http, state);
            Plant(http);
            return OpenAIError(404, "invalid_request_error", "unknown_url", $"Unknown request URL: {http.Request.Method} {http.Request.Path} (request req_{Planted}).");
        }));
    }

    private static void Plant(HttpContext http)
    {
        http.Response.Headers["x-request-id"] = $"req_{Planted}";
        http.Response.Headers["openai-organization"] = $"org-{Planted}";
        http.Response.Headers["x-ratelimit-remaining-requests"] = AccountRateLimit;
    }

    private static bool Authorized(HttpContext http, FakeVendorState state) =>
        http.Request.Headers.Authorization.ToString() == "Bearer " + state.ApiKey || http.Request.Headers["x-api-key"].ToString() == state.ApiKey;

    private static IResult OpenAIError(int status, string type, string? code, string message, string? param = null) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = param, ["code"] = code } }, statusCode: status);

    private static IResult AnthropicError(int status, string type, string message) =>
        Results.Json(new JsonObject { ["type"] = "error", ["error"] = new JsonObject { ["type"] = type, ["message"] = message }, ["request_id"] = $"req_{Planted}" }, statusCode: status);

    private static IResult Error(bool anthropic, int status, string type, string code, string message) =>
        anthropic ? AnthropicError(status, type, message) : OpenAIError(status, type, code, message);

    private static async Task<IResult> Answer(HttpContext http, FakeVendorState state, IReadOnlyCollection<string> served, string api)
    {
        var (raw, body) = await FakeVendor.ReadAsync(http, state);
        Plant(http);
        var anthropic = api is "messages" or "count";
        var trigger = FakeVendor.Trigger(raw);
        if (trigger == "not-ready")
            return Error(anthropic, 401, anthropic ? "authentication_error" : "invalid_request_error", "key_not_active", "This API key is not active yet; try again in a few seconds.");
        if (!Authorized(http, state) || trigger == "401")
            return Error(anthropic, 401, anthropic ? "authentication_error" : "invalid_request_error", "invalid_api_key", $"Incorrect API key provided: fixt****0001 (organization org-{Planted}).");
        if (trigger == "403")
            return Error(anthropic, 403, anthropic ? "permission_error" : "invalid_request_error", "project_forbidden", $"Project proj_{Planted} does not have access to this API.");
        if (body is null) return Error(anthropic, 400, "invalid_request_error", "invalid_json", "We could not parse the JSON body of your request.");
        var model = (string?)body["model"] ?? "";
        if (trigger == "unserved" || !served.Contains(model))
            return anthropic ? AnthropicError(404, "not_found_error", $"model: {model}")
                : OpenAIError(404, "invalid_request_error", "model_not_found", $"The model `{model}` does not exist or you do not have access to it.");
        switch (trigger)
        {
            case "402":
                return Error(anthropic, 402, anthropic ? "billing_error" : "insufficient_credit", "insufficient_credit", $"Your credit balance is too low (organization org-{Planted}).");
            case "429-quota":
                return Error(anthropic, 429, anthropic ? "rate_limit_error" : "insufficient_quota", "insufficient_quota", "You exceeded your current quota, please check your plan and billing details.");
            case "429":
                http.Response.Headers.RetryAfter = "7";
                return Error(anthropic, 429, anthropic ? "rate_limit_error" : "requests", "rate_limit_exceeded", $"Rate limit reached for requests in organization org-{Planted}.");
            case "400":
                return Error(anthropic, 400, "invalid_request_error", "invalid_value", $"Invalid 'messages[0].content' (request req_{Planted}, organization org-{Planted}).");
        }
        var input = FakeVendor.Words(Encoding.UTF8.GetString(raw));
        if (api == "count") return Results.Json(new JsonObject { ["input_tokens"] = input });
        if (api is "chat" or "messages" && body["messages"] is not JsonArray)
            return Error(anthropic, 400, "invalid_request_error", "missing_required_parameter", "Missing required parameter: 'messages'.");
        var answered = trigger == "mismatch" ? OtherModel : model;
        const string text = "Hello from the fixture.";
        const long output = 4;
        if (FakeVendor.Streams(body)) return Stream(api, answered, input, output, text);
        return Results.Json(api switch
        {
            "chat" => new JsonObject
            {
                ["id"] = $"chatcmpl-{Planted}", ["object"] = "chat.completion", ["created"] = 1765065600, ["model"] = answered,
                ["system_fingerprint"] = $"fp_{Planted}",
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }, ["finish_reason"] = "stop" }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
            },
            "responses" => new JsonObject
            {
                ["id"] = $"resp_{Planted}", ["object"] = "response", ["created_at"] = 1765065600, ["status"] = "completed", ["model"] = answered,
                ["output"] = new JsonArray(new JsonObject
                {
                    ["type"] = "message", ["id"] = $"msg_{Planted}", ["status"] = "completed", ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray() }),
                }),
                ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output },
            },
            _ => new JsonObject
            {
                ["id"] = $"msg_{Planted}", ["type"] = "message", ["role"] = "assistant", ["model"] = answered,
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                ["stop_reason"] = "end_turn", ["stop_sequence"] = null,
                ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output },
            },
        });
    }

    private static IResult Stream(string api, string model, long input, long output, string text)
    {
        var events = new StringBuilder();
        void Data(JsonObject json) => events.Append("data: ").Append(json.ToJsonString()).Append("\n\n");
        void Event(string name, JsonObject json) => events.Append("event: ").Append(name).Append('\n').Append("data: ").Append(json.ToJsonString()).Append("\n\n");
        switch (api)
        {
            case "chat":
                JsonObject Chunk(JsonObject delta, string? finish) => new()
                {
                    ["id"] = $"chatcmpl-{Planted}", ["object"] = "chat.completion.chunk", ["created"] = 1765065600, ["model"] = model, ["system_fingerprint"] = $"fp_{Planted}",
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
                };
                Data(Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null));
                Data(Chunk(new JsonObject { ["content"] = text }, null));
                var last = Chunk(new JsonObject(), "stop");
                last["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output };
                Data(last);
                events.Append("data: [DONE]\n\n");
                break;
            case "responses":
                var response = new JsonObject { ["id"] = $"resp_{Planted}", ["object"] = "response", ["created_at"] = 1765065600, ["status"] = "in_progress", ["model"] = model };
                Event("response.created", new JsonObject { ["type"] = "response.created", ["sequence_number"] = 0, ["response"] = response.DeepClone() });
                Event("response.output_text.delta", new JsonObject { ["type"] = "response.output_text.delta", ["sequence_number"] = 1, ["output_index"] = 0, ["content_index"] = 0, ["delta"] = text });
                response["status"] = "completed";
                response["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output };
                Event("response.completed", new JsonObject { ["type"] = "response.completed", ["sequence_number"] = 2, ["response"] = response });
                break;
            default:
                Event("message_start", new JsonObject
                {
                    ["type"] = "message_start",
                    ["message"] = new JsonObject
                    {
                        ["id"] = $"msg_{Planted}", ["type"] = "message", ["role"] = "assistant", ["model"] = model, ["content"] = new JsonArray(),
                        ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = 1 },
                    },
                });
                Event("content_block_start", new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
                Event("content_block_delta", new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text } });
                Event("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 });
                Event("message_delta", new JsonObject { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = "end_turn", ["stop_sequence"] = null }, ["usage"] = new JsonObject { ["output_tokens"] = output } });
                Event("message_stop", new JsonObject { ["type"] = "message_stop" });
                break;
        }
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }
}
