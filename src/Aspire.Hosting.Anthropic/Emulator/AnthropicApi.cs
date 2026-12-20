using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static Aspire.Hosting.AnthropicOrganization.Emulator.AnthropicEmulatorExtensions;

namespace Aspire.Hosting.AnthropicOrganization.Emulator;

/// <summary>
/// The Anthropic API an inference key reaches: Messages (with SSE), count_tokens, models, the OpenAI SDK
/// compatibility endpoint and user profiles. Answers are deterministic: the reply echoes the last user message, and
/// usage is counted from the text (about four characters a token).
/// </summary>
internal static class AnthropicApi
{
    public const string Version = "anthropic-version";
    public const string ProfileHeader = "anthropic-user-profile-id";

    private static readonly HashSet<string> CountFields = new(StringComparer.Ordinal)
    {
        "model", "messages", "system", "tools", "tool_choice", "thinking", "mcp_servers", "context_management", "output_config", "output_format", "cache_control",
    };

    private static readonly HashSet<string> MessageFields = new(CountFields, StringComparer.Ordinal)
    {
        "max_tokens", "stream", "metadata", "stop_sequences", "temperature", "top_p", "top_k", "service_tier", "container", "inference_geo", "speed",
        "user_profile_id",
    };

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/models", (HttpContext http, AnthropicState state) => ListModels(http, state));
        app.MapGet("/v1/models/{id}", (HttpContext http, AnthropicState state, string id) =>
        {
            if (Inference(http, state, version: true) is { Refusal: { } refused }) return refused;
            return state.Model(id) is { } m ? Results.Json(ModelJson(m), Web) : Error(http, 404, "not_found_error", $"model: {id}");
        });
        app.MapPost("/v1/messages", (Delegate)((HttpContext http, AnthropicState state) => Messages(http, state, count: false)));
        app.MapPost("/v1/messages/count_tokens", (Delegate)((HttpContext http, AnthropicState state) => Messages(http, state, count: true)));
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext http, AnthropicState state) => Chat(http, state)));
        // Measured: GET on the compatibility endpoint is a 405, and there is no Responses API (404).
        app.MapGet("/v1/chat/completions", (HttpContext http) => Error(http, 405, "invalid_request_error", "Method Not Allowed"));
        app.Map("/v1/responses", (HttpContext http) => Error(http, 404, "not_found_error", "Not Found"));
        app.Map("/v1/responses/{**rest}", (HttpContext http) => Error(http, 404, "not_found_error", "Not Found"));
        MapProfiles(app);
    }

    // =============================================================================================
    // authentication
    // =============================================================================================

    /// <summary>An inference key that may serve, or the refusal. The admin key is not an inference key (measured 401).</summary>
    internal static (AnthropicKey? Key, IResult? Refusal) Inference(HttpContext http, AnthropicState state, bool version)
    {
        var (secret, conflict) = Presented(http);
        if (conflict) return (null, Error(http, 401, "authentication_error", TwoCredentials));
        if (secret is null) return (null, Error(http, 401, "authentication_error", "x-api-key header is required"));
        var key = state.FindKeyBySecret(secret);
        if (key is null || !state.Serves(key)) return (null, Error(http, 401, "authentication_error", "invalid x-api-key"));
        if (version && http.Request.Headers[Version].ToString().Length == 0)
            return (null, Error(http, 400, "invalid_request_error", "anthropic-version: header is required"));
        return (key, null);
    }

    /// <summary>The live API's checks of an attribution id: null when it is absent or acceptable. A deleted profile's id
    /// is accepted (measured).</summary>
    private static string? ProfileProblem(AnthropicState state, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!id.StartsWith("uprof_", StringComparison.Ordinal) || id.Length < 10) return "anthropic-user-profile-id: must be a well-formed `uprof_...` tagged ID";
        return state.FindProfile(id, includeDeleted: true) is null ? $"The `user_profile_id` '{id}' does not belong to this organization." : null;
    }

    // =============================================================================================
    // models
    // =============================================================================================

    private static JsonObject ModelJson(AnthropicModelSeed m) => new()
    {
        ["type"] = "model",
        ["id"] = m.Id,
        ["display_name"] = m.DisplayName,
        ["created_at"] = "2026-01-01T00:00:00Z",
        ["max_input_tokens"] = m.MaxInputTokens,
        ["max_tokens"] = m.MaxTokens,
        ["capabilities"] = new JsonObject
        {
            ["thinking"] = new JsonObject { ["supported"] = true },
            ["image_input"] = new JsonObject { ["supported"] = true },
            ["batch"] = new JsonObject { ["supported"] = false },
        },
        ["lifecycle"] = "active",
        ["deprecated_at"] = null,
        ["retires_at"] = null,
    };

    private static IResult ListModels(HttpContext http, AnthropicState state)
    {
        if (Inference(http, state, version: true) is { Refusal: { } refused }) return refused;
        var q = http.Request.Query;
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 20;
        var all = state.Models.ToList();
        var start = 0;
        if (q["after_id"].ToString() is { Length: > 0 } after) start = all.FindIndex(m => m.Id == after) + 1;
        else if (q["before_id"].ToString() is { Length: > 0 } before) start = Math.Max(0, all.FindIndex(m => m.Id == before) - limit);
        var page = all.Skip(start).Take(limit).ToList();
        return Results.Json(new JsonObject
        {
            ["data"] = new JsonArray(page.Select(m => (JsonNode)ModelJson(m)).ToArray()),
            ["has_more"] = start + page.Count < all.Count,
            ["first_id"] = page.FirstOrDefault()?.Id,
            ["last_id"] = page.LastOrDefault()?.Id,
        }, Web);
    }

    // =============================================================================================
    // messages
    // =============================================================================================

    internal static int Tokens(string text) => Math.Max(1, (text.Length + 3) / 4);

    private static string Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray blocks => string.Join("\n", blocks.Select(b => b?["type"]?.GetValue<string>() == "text" ? (string?)b["text"] ?? "" : "")),
        _ => "",
    };

    /// <summary>Input tokens: the text of the system prompt and every message, plus a little per message.</summary>
    private static long InputTokens(JsonObject body)
    {
        var text = new StringBuilder(Text(body["system"]));
        var messages = body["messages"] as JsonArray ?? [];
        foreach (var m in messages) text.Append(Text(m?["content"]));
        return Tokens(text.ToString()) + 3L * messages.Count;
    }

    private static string LastUserText(JsonObject body) =>
        (body["messages"] as JsonArray ?? []).LastOrDefault(m => (string?)m?["role"] == "user") is { } last ? Text(last["content"]).Trim() : "";

    /// <summary>The emulator's reply, cut at <paramref name="maxTokens"/> as a real answer is.</summary>
    private static (string Text, long Tokens, bool Cut) Reply(string model, string prompt, long maxTokens)
    {
        var text = prompt.Length == 0 ? $"Hello from the Anthropic emulator ({model})." : $"You said: {prompt}";
        var tokens = Tokens(text);
        if (tokens <= maxTokens) return (text, tokens, false);
        var cut = (int)Math.Min(text.Length, Math.Max(1, maxTokens) * 4);
        return (text[..cut], maxTokens, true);
    }

    private static void RateLimitHeaders(HttpContext http, AnthropicState state)
    {
        var h = http.Response.Headers;
        var reset = AnthropicState.Iso(state.Now.AddSeconds(60 - state.Now.Second));
        foreach (var (name, limit) in new[] { ("requests", 45_000L), ("tokens", 12_000_000L), ("input-tokens", 10_000_000L), ("output-tokens", 2_000_000L) })
        {
            h[$"anthropic-ratelimit-{name}-limit"] = limit.ToString(CultureInfo.InvariantCulture);
            h[$"anthropic-ratelimit-{name}-remaining"] = (limit - 1).ToString(CultureInfo.InvariantCulture);
            h[$"anthropic-ratelimit-{name}-reset"] = reset;
        }
    }

    /// <summary>The compatibility endpoint's rate limits, named the OpenAI way: six <c>x-ratelimit-*</c> headers
    /// (measured 2026-12-13: present on a 200; their values were not recorded, so these are fixed and plausible).</summary>
    private static void OpenAIRateLimitHeaders(HttpContext http, AnthropicState state)
    {
        var h = http.Response.Headers;
        var reset = AnthropicState.Iso(state.Now.AddSeconds(60 - state.Now.Second));
        foreach (var (name, limit) in new[] { ("requests", 45_000L), ("tokens", 12_000_000L) })
        {
            h[$"x-ratelimit-limit-{name}"] = limit.ToString(CultureInfo.InvariantCulture);
            h[$"x-ratelimit-remaining-{name}"] = (limit - 1).ToString(CultureInfo.InvariantCulture);
            h[$"x-ratelimit-reset-{name}"] = reset;
        }
    }

    private static async Task<(byte[] Raw, JsonObject? Body)> ReadAsync(HttpContext http)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        var raw = buffer.ToArray();
        try { return (raw, JsonNode.Parse(raw) as JsonObject); }
        catch (JsonException) { return (raw, null); }
    }

    private static IResult? Faulted(HttpContext http, AnthropicState state, string? model, bool openAI)
    {
        if (state.TakeFault(http.Request.Path.Value ?? "", model) is not { } fault) return null;
        if (fault.RetryAfterSeconds is { } retry) http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        var type = fault.Type ?? TypeFor(fault.Status);
        var message = fault.Message ?? (fault.Status == 529 ? "Overloaded" : fault.Status == 429 ? "This request would exceed your organization's rate limit." : "Internal server error");
        return openAI ? OpenAIError(fault.Status, type, type, message) : Error(http, fault.Status, type, message);
    }

    private const string NoCredit = "Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits.";

    private static async Task<IResult> Messages(HttpContext http, AnthropicState state, bool count)
    {
        var (_, body) = await ReadAsync(http);
        if (http.Request.Headers["x-api-key"].ToString().Length == 0 && Presented(http).Key is { } token &&
            token.StartsWith("sk-ant-oat", StringComparison.Ordinal))
        {
            if (!http.Request.Headers.GetCommaSeparatedValues("anthropic-beta").Contains("oauth-2025-04-20") ||
                state.FindSeat(token) is not { } seat)
                return Error(http, 401, "authentication_error", "invalid OAuth bearer token or missing OAuth beta");

            var result = MessageResult(http, state, body, count, key: null, out var usage);
            var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
            var (five, seven, limited) = state.RecordSeat(seat, new SeatCall(state.Now, seat.AccountUuid, (string?)body?["model"],
                (string)http.Items[RequestIdItem]!, http.Request.Headers["x-claude-code-session-id"].FirstOrDefault(),
                SeatMetadata.Parse(body), count, status, usage.Input, usage.Output));
            SeatHeaders(http, five, seven, status);
            if (limited)
                return Error(http, 429, "rate_limit_error", "This request would exceed your seat's rate limit.");
            return result;
        }

        var (key, refused) = Inference(http, state, version: false);
        return refused ?? MessageResult(http, state, body, count, key, out _);
    }

    private static void SeatHeaders(HttpContext http, SeatWindow five, SeatWindow seven, int status)
    {
        const string prefix = "anthropic-ratelimit-unified-";
        var headers = http.Response.Headers;
        foreach (var (name, window) in new[] { ("5h", five), ("7d", seven) })
        {
            headers[prefix + name + "-utilization"] = window.Utilization.ToString("F2", CultureInfo.InvariantCulture);
            headers[prefix + name + "-reset"] = window.Reset.ToString(CultureInfo.InvariantCulture);
            headers[prefix + name + "-status"] = window.Status;
        }
        var weekly = seven.Utilization > five.Utilization;
        headers[prefix + "status"] = status == 429 ? "rejected" : (weekly ? seven : five).Status;
        headers[prefix + "representative-claim"] = weekly ? "seven_day" : "five_hour";
        headers[prefix + "fallback-percentage"] = "0.00";
        headers[prefix + "overage-status"] = "rejected";
        headers[prefix + "overage-disabled-reason"] = "org_level_disabled";
    }

    private static IResult MessageResult(HttpContext http, AnthropicState state, JsonObject? body, bool count,
        AnthropicKey? key, out (long Input, long Output) usage)
    {
        usage = default;
        if (http.Request.Headers[Version].ToString().Length == 0)
            return Error(http, 400, "invalid_request_error", "anthropic-version: header is required");
        var profile = http.Request.Headers[ProfileHeader].ToString();
        if (ProfileProblem(state, profile) is { } problem) return Error(http, 400, "invalid_request_error", problem);
        if (body is null) return Error(http, 400, "invalid_request_error", "The request body is not valid JSON.");
        var modelId = (string?)body["model"];
        if (string.IsNullOrEmpty(modelId)) return Error(http, 400, "invalid_request_error", "model: Field required");
        if (body["messages"] is not JsonArray) return Error(http, 400, "invalid_request_error", "messages: Field required");
        // Measured: a top-level field the endpoint does not know is refused, named (count_tokens refuses `stream`).
        if (body.Select(p => p.Key).FirstOrDefault(k => !(count ? CountFields : MessageFields).Contains(k)
            && !(key is null && k == "metadata")) is { } extra)
            return Error(http, 400, "invalid_request_error", $"{extra}: Extra inputs are not permitted");
        if (body["user_profile_id"] is { } field && field.GetValueKind() != JsonValueKind.String)
            return Error(http, 400, "invalid_request_error", "user_profile_id: Input should be a valid string");
        if (!count && body["max_tokens"] is not JsonValue) return Error(http, 400, "invalid_request_error", "max_tokens: Field required");
        if (state.Model(modelId) is not { } model) return Error(http, 404, "not_found_error", $"model: {modelId}");
        if (profile.Length == 0 && (string?)body["user_profile_id"] is { Length: > 0 } inBody)
        {
            if (ProfileProblem(state, inBody) is { } bodyProblem) return Error(http, 400, "invalid_request_error", bodyProblem);
            profile = inBody;
        }

        var input = InputTokens(body);
        if (count)
        {
            usage = (input, 0);
            return Results.Json(new JsonObject { ["input_tokens"] = input }, Web);
        }
        if (Faulted(http, state, model.Id, openAI: false) is { } fault) return fault;
        if (key is not null && state.OutOfCredit) return Error(http, 402, "billing_error", NoCredit);

        if (!((JsonValue)body["max_tokens"]!).TryGetValue<long>(out var maxTokens))
            return Error(http, 400, "invalid_request_error", "max_tokens: Input should be a valid integer");
        if (maxTokens < 1) return Error(http, 400, "invalid_request_error", "max_tokens: Input should be greater than or equal to 1");
        var (text, output, cut) = Reply(model.Id, LastUserText(body), maxTokens);
        var stop = cut ? "max_tokens" : "end_turn";
        usage = (input, output);
        if (key is not null)
        {
            state.Record(key, model, profile.Length == 0 ? null : profile, input, output);
            RateLimitHeaders(http, state);
        }
        var id = AnthropicState.NewId("msg_01");
        var streams = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        if (!streams)
            return Results.Json(new JsonObject
            {
                ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model.Id,
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                ["stop_reason"] = stop, ["stop_sequence"] = null,
                ["usage"] = Usage(input, output),
            }, Web);

        return new SseResult(async (response, ct) =>
        {
            async Task Event(string name, JsonObject data)
            {
                await response.WriteAsync($"event: {name}\ndata: {data.ToJsonString()}\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
            var start = Usage(input, 1);
            await Event("message_start", new JsonObject
            {
                ["type"] = "message_start",
                ["message"] = new JsonObject
                {
                    ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model.Id, ["content"] = new JsonArray(),
                    ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = start,
                },
            });
            await Event("content_block_start", new JsonObject
            {
                ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" },
            });
            await Event("ping", new JsonObject { ["type"] = "ping" });
            foreach (var chunk in Chunks(text, state.Behaviour.ChunkSize))
            {
                if (state.Behaviour.ChunkDelayMs > 0) await Task.Delay(state.Behaviour.ChunkDelayMs, ct);
                await Event("content_block_delta", new JsonObject
                {
                    ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = chunk },
                });
            }
            await Event("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 });
            await Event("message_delta", new JsonObject
            {
                ["type"] = "message_delta",
                ["delta"] = new JsonObject { ["stop_reason"] = stop, ["stop_sequence"] = null },
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = input, ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = 0, ["output_tokens"] = output,
                },
            });
            await Event("message_stop", new JsonObject { ["type"] = "message_stop" });
        });
    }

    private static JsonObject Usage(long input, long output) => new()
    {
        ["input_tokens"] = input,
        ["cache_creation_input_tokens"] = 0,
        ["cache_read_input_tokens"] = 0,
        ["cache_creation"] = new JsonObject { ["ephemeral_5m_input_tokens"] = 0, ["ephemeral_1h_input_tokens"] = 0 },
        ["output_tokens"] = output,
        ["service_tier"] = "standard",
        ["inference_geo"] = "global",
    };

    private static IEnumerable<string> Chunks(string text, int size)
    {
        size = Math.Max(1, size);
        for (var i = 0; i < text.Length; i += size) yield return text.Substring(i, Math.Min(size, text.Length - i));
    }

    /// <summary>A <c>text/event-stream</c> answer written as it goes.</summary>
    private sealed class SseResult(Func<HttpResponse, CancellationToken, Task> write) : IResult
    {
        public async Task ExecuteAsync(HttpContext http)
        {
            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";
            await write(http.Response, http.RequestAborted);
        }
    }

    // =============================================================================================
    // the OpenAI SDK compatibility endpoint
    // =============================================================================================

    internal static IResult OpenAIError(int status, string code, string type, string message) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["type"] = type, ["param"] = null } }, Web, statusCode: status);

    private static async Task<IResult> Chat(HttpContext http, AnthropicState state)
    {
        var (_, body) = await ReadAsync(http);
        // Measured: the compatibility endpoint names the request id the OpenAI way too.
        http.Response.Headers["x-request-id"] = http.Items[RequestIdItem] as string;
        var (secret, conflict) = Presented(http);
        if (conflict) return OpenAIError(401, "authentication_error", "authentication_error", TwoCredentials);
        var key = secret is null ? null : state.FindKeyBySecret(secret);
        if (key is null || !state.Serves(key)) return OpenAIError(401, "authentication_error", "authentication_error", "Invalid Anthropic API Key");
        var profile = http.Request.Headers[ProfileHeader].ToString();
        if (ProfileProblem(state, profile) is { } problem) return OpenAIError(400, "invalid_request_error", "invalid_request_error", problem);
        if (body is null) return OpenAIError(400, "invalid_request_error", "invalid_request_error", "The request body is not valid JSON.");
        var modelId = (string?)body["model"] ?? "";
        if (body["messages"] is not JsonArray messages) return OpenAIError(400, "invalid_request_error", "invalid_request_error", "messages: Field required");
        if (body["n"] is JsonValue n && n.TryGetValue<int>(out var count) && count != 1)
            return OpenAIError(400, "invalid_request_error", "invalid_request_error", "n: only 1 is supported");
        if (state.Model(modelId) is not { } model) return OpenAIError(404, "not_found_error", "invalid_request_error", $"model: {modelId}");
        if (Faulted(http, state, model.Id, openAI: true) is { } fault) return fault;
        if (state.OutOfCredit) return OpenAIError(402, "billing_error", "billing_error", NoCredit);
        OpenAIRateLimitHeaders(http, state);

        // System messages are the system prompt; the rest are messages, as Anthropic's translation does.
        var anthropic = new JsonObject
        {
            ["system"] = string.Join("\n", messages.Where(m => (string?)m?["role"] is "system" or "developer").Select(m => Text(m?["content"]))),
            ["messages"] = new JsonArray(messages.Where(m => (string?)m?["role"] is not ("system" or "developer")).Select(m => m!.DeepClone()).ToArray()),
        };
        var input = InputTokens(anthropic);
        var maxTokens = (body["max_completion_tokens"] ?? body["max_tokens"]) is JsonValue mv && mv.TryGetValue<long>(out var mt) ? mt : 4096;
        var (text, output, cut) = Reply(model.Id, LastUserText(anthropic), maxTokens);
        var finish = cut ? "length" : "stop";
        state.Record(key, model, profile.Length == 0 ? null : profile, input, output);
        var id = "chatcmpl-" + AnthropicState.NewId("")[..22];
        var created = state.Now.ToUnixTimeSeconds();
        var usage = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output };
        var streams = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
        if (!streams)
            return Results.Json(new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion", ["created"] = created, ["model"] = model.Id,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }, ["finish_reason"] = finish,
                }),
                ["usage"] = usage,
            }, Web);

        var includeUsage = body["stream_options"]?["include_usage"] is JsonValue u && u.GetValueKind() == JsonValueKind.True;
        return new SseResult(async (response, ct) =>
        {
            async Task Chunk(JsonObject delta, string? finishReason, JsonObject? withUsage = null, bool noChoices = false)
            {
                var chunk = new JsonObject
                {
                    ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model.Id,
                    ["choices"] = noChoices ? new JsonArray() : new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason }),
                };
                if (withUsage is not null) chunk["usage"] = withUsage;
                await response.WriteAsync($"data: {chunk.ToJsonString()}\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
            await Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null);
            foreach (var part in Chunks(text, state.Behaviour.ChunkSize))
            {
                if (state.Behaviour.ChunkDelayMs > 0) await Task.Delay(state.Behaviour.ChunkDelayMs, ct);
                await Chunk(new JsonObject { ["content"] = part }, null);
            }
            await Chunk(new JsonObject(), finish);
            if (includeUsage) await Chunk(new JsonObject(), null, usage.DeepClone().AsObject(), noChoices: true);
            await response.WriteAsync("data: [DONE]\n\n", ct);
        });
    }

    // =============================================================================================
    // user profiles (an inference key of the developer role or higher; never the admin key)
    // =============================================================================================

    internal static JsonObject ProfileJson(AnthropicProfile p) => new()
    {
        ["id"] = p.Id,
        ["type"] = "user_profile",
        ["access_type"] = p.AccessType,
        ["name"] = p.Name,
        ["external_user_details"] = p.ExternalUserDetails.DeepClone(),
        ["metadata"] = p.Metadata.DeepClone(),
        ["enforcement_status"] = p.EnforcementStatus,
        ["enforcement_actions"] = new JsonArray(),
        ["programs"] = new JsonArray(),
        ["policy_attestations"] = new JsonArray(),
        ["created_at"] = p.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
        ["updated_at"] = p.UpdatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture),
    };

    private static void MapProfiles(IEndpointRouteBuilder app)
    {
        static (AnthropicKey? Key, IResult? Refusal) Gate(HttpContext http, AnthropicState state)
        {
            // Measured: the admin key cannot make or read user profiles — 401 "Authentication failed".
            if (Presented(http) is { Key: { } secret, Conflict: false } && state.IsAdminKey(secret))
                return (null, Error(http, 401, "authentication_error", "Authentication failed"));
            return Inference(http, state, version: true);
        }

        app.MapPost("/v1/user_profiles", async (HttpContext http, AnthropicState state) =>
        {
            var (_, body) = await ReadAsync(http);
            var (key, refused) = Gate(http, state);
            if (refused is not null) return refused;
            if (key!.Role == "user") return Error(http, 403, "permission_error", "This API key's role cannot create user profiles.");
            var access = (string?)body?["access_type"] ?? "application";
            if (access is not ("application" or "passthrough"))
                return Error(http, 400, "invalid_request_error", "access_type: Input should be 'application' or 'passthrough'");
            var profile = state.CreateProfile(access, (string?)body?["name"],
                body?["external_user_details"]?.DeepClone() as JsonObject, body?["metadata"]?.DeepClone() as JsonObject);
            return Results.Json(ProfileJson(profile), Web);
        });
        app.MapGet("/v1/user_profiles", (HttpContext http, AnthropicState state) =>
        {
            if (Gate(http, state) is { Refusal: { } refused }) return refused;
            var limit = int.TryParse(http.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 100) : 20;
            var all = state.Profiles.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
            var start = int.TryParse(http.Request.Query["page"].ToString().Replace("page_", "", StringComparison.Ordinal), out var s) ? s : 0;
            var page = all.Skip(start).Take(limit).Select(p => (JsonNode)ProfileJson(p)).ToArray();
            return Results.Json(new JsonObject
            {
                ["data"] = new JsonArray(page),
                ["next_page"] = start + limit < all.Count ? "page_" + (start + limit).ToString(CultureInfo.InvariantCulture) : null,
            }, Web);
        });
        app.MapGet("/v1/user_profiles/{id}", (HttpContext http, AnthropicState state, string id) =>
        {
            if (Gate(http, state) is { Refusal: { } refused }) return refused;
            return state.FindProfile(id) is { } p ? Results.Json(ProfileJson(p), Web) : Error(http, 404, "not_found_error", "user profile not found");
        });
        app.MapDelete("/v1/user_profiles/{id}", (HttpContext http, AnthropicState state, string id) =>
        {
            if (Gate(http, state) is { Refusal: { } refused }) return refused;
            return state.DeleteProfile(id)
                ? Results.Json(new JsonObject { ["id"] = id, ["type"] = "user_profile_deleted" }, Web)
                : Error(http, 404, "not_found_error", "user profile not found");
        });
    }
}
