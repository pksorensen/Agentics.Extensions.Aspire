using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>One API key of a fake Anthropic organisation. <see cref="Foreign"/> marks a key that belongs to
/// someone else in the organisation (another product, another team): a platform must never change it.</summary>
public sealed class FakeAnthropicKey
{
    public string Id { get; init; } = FakeVendor.Id("apikey_01");
    public string Name { get; set; } = "key";
    public string Secret { get; init; } = "sk-ant-api03-" + Guid.NewGuid().ToString("n") + Guid.NewGuid().ToString("n")[..8];
    /// <summary><c>active</c>, <c>inactive</c>, <c>archived</c> or <c>expired</c>.</summary>
    public string Status { get; set; } = "active";
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? WorkspaceId { get; set; } = FakeAnthropicApp.WorkspaceId;
    public bool Foreign { get; init; }

    /// <summary>The live API's hint: the first 14 characters, <c>...</c>, the last 4.</summary>
    public string Hint => Secret[..14] + "..." + Secret[^4..];
}

/// <summary>
/// The parts of an Anthropic organisation the platform may see or touch: its keys (the platform's and other
/// people's), the Admin API key, the user profiles, and what the platform changed. A test reads
/// <see cref="Mutations"/> to prove nothing but the platform's own keys was ever changed.
/// </summary>
public sealed class FakeAnthropicOrg
{
    public string AdminKey { get; set; } = "sk-ant-admin01-" + Guid.NewGuid().ToString("n");
    public List<FakeAnthropicKey> Keys { get; } = [];
    public ConcurrentDictionary<string, JsonObject> Profiles { get; } = new(StringComparer.Ordinal);
    /// <summary>Every profile id ever made, deleted ones included: the live API still accepts a deleted id.</summary>
    public ConcurrentDictionary<string, bool> EverMade { get; } = new(StringComparer.Ordinal);
    public int ProfileCreates => _profileCreates;
    internal int _profileCreates;
    /// <summary>When set, <c>POST /v1/user_profiles</c> answers this status (e.g. 403 for a key below the developer role, 429).</summary>
    public int? FailProfileCreate { get; set; }
    /// <summary>How long a profile create takes: a window for concurrent first requests.</summary>
    public TimeSpan ProfileCreateDelay { get; set; } = TimeSpan.Zero;
    /// <summary>Key status changes made through the Admin API: (key id, field, new value).</summary>
    public ConcurrentQueue<(string KeyId, string Field, string Value)> Mutations { get; } = new();
    /// <summary>Admin API requests, by path: to see what was read and with what filters.</summary>
    public ConcurrentQueue<string> AdminCalls { get; } = new();
    /// <summary>The model ids served (and listed by <c>GET /v1/models</c>).</summary>
    public List<string> Catalogue { get; } = ["claude-fake-large", "claude-fake-small"];
    /// <summary>When true, every user-profiles request answers 404 (an older service without the feature).</summary>
    public bool NoProfiles { get; set; }

    public FakeAnthropicKey? Find(string secret) => Keys.FirstOrDefault(k => k.Secret == secret);
}

/// <summary>
/// The Anthropic API as an upstream: <c>POST /v1/messages</c>, <c>POST /v1/messages/count_tokens</c>,
/// <c>GET /v1/models</c>, the OpenAI SDK compatibility endpoint <c>POST /v1/chat/completions</c>, the user profiles
/// (<c>/v1/user_profiles</c>) and the Admin API (<c>/v1/organizations/…</c>: keys, rate limits, analytics).
/// <para>Shapes, as measured against the live API on 2026-12-13: the key in <c>x-api-key</c> or as a bearer; a
/// required <c>anthropic-version</c> on Messages and models (not on the compatibility endpoint); every response
/// carries <c>request-id</c>, <c>anthropic-organization-id</c>, <c>anthropic-workspace-id</c> and the
/// <c>anthropic-ratelimit-*</c> family, which describe the ORGANISATION's limits; errors are
/// <c>{"type":"error","error":{"type","message"[,"details":{"error_code"}]},"request_id"}</c>, OpenAI-shaped on the
/// compatibility endpoint. An unknown, inactive, archived or expired key is <c>401 "invalid x-api-key"</c>. A
/// malformed or foreign <c>anthropic-user-profile-id</c> is a 400 naming it; a deleted profile's id is accepted.
/// The admin key cannot create user profiles (401); an inference key cannot use the Admin API. Analytics need the
/// <c>analytics-usage-cost-2026-08-24</c> beta and report cost as a decimal string in cents.</para>
/// <para>Triggers (<c>[[fake:NAME]]</c> in the body): <c>429</c> a rate limit with <c>retry-after</c>;
/// <c>spend-cap</c> the tier's monthly cap, 429 without <c>retry-after</c>; <c>spend-limit</c> a limit the
/// organisation set itself, which is a 400; <c>402</c> billing; <c>403</c> permission; <c>500</c>; <c>529</c>
/// overloaded; <c>echo-key</c> a 400 whose message quotes the presented key and the admin key (a hostile service);
/// <c>echo-header</c> a 200 with the presented key in one response header and another key in a second; <c>thinking</c> an answer with a thinking
/// block and its signature; <c>refusal</c> a 200 with <c>stop_reason: refusal</c>; <c>cache</c> usage with
/// prompt-cache reads and writes.</para>
/// </summary>
public static class FakeAnthropicApp
{
    public const string OrganizationId = "0b1f6c3e-5a7d-4c1e-9f2a-7e2d4b8a9c10";
    public const string WorkspaceId = "wrkspc_01FakeTangkraftShared";
    public const string AnalyticsBeta = "analytics-usage-cost-2026-08-24";
    /// <summary>A thinking block's signature, as a client must send it back byte for byte.</summary>
    public const string Signature = "EqQBCkYIBRgCKkB+fake/signature+with==padding//and/slashes";

    /// <summary>The single-key service (<see cref="FakeVendorState.ApiKey"/>), as before.</summary>
    public static void Map(WebApplication app, FakeVendorState state) => Map(app, state, new FakeAnthropicOrg());

    public static void Map(WebApplication app, FakeVendorState state, FakeAnthropicOrg org)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok", vendor = "anthropic" }));
        FakeVendor.MapInspect(app, state);
        app.MapGet("/v1/models", (HttpContext http) =>
        {
            var request = Stamp(http);
            if (Refuse(http, state, org, request, version: true) is { } refused) return refused;
            return Results.Json(new
            {
                data = org.Catalogue.Select(id => new
                {
                    type = "model", id, display_name = id, created_at = "2026-01-01T00:00:00Z", max_input_tokens = 1000000, max_tokens = 128000,
                    capabilities = new { thinking = new { supported = true }, image_input = new { supported = true }, batch = new { supported = false } },
                    retires_at = (string?)null,
                }),
                has_more = false, first_id = org.Catalogue[0], last_id = org.Catalogue[^1],
            }, FakeVendor.Web);
        });
        app.MapPost("/v1/messages", (Delegate)((HttpContext http) => Messages(http, state, org, count: false)));
        app.MapPost("/v1/messages/count_tokens", (Delegate)((HttpContext http) => Messages(http, state, org, count: true)));
        app.MapPost("/v1/chat/completions", (Delegate)((HttpContext http) => Chat(http, state, org)));
        app.MapPost("/v1/responses", (HttpContext http) => { Stamp(http); return Results.Json(new { type = "error", error = new { type = "not_found_error", message = "Not Found" } }, statusCode: 404); });
        MapProfiles(app, state, org);
        MapAdmin(app, org);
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
        var reset = DateTimeOffset.UtcNow.AddSeconds(17).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        foreach (var (name, limit, remaining) in new[]
                 {
                     ("requests", 4000L, tokensRemaining == 0 ? 3999L : 3998L), ("tokens", 600000L, tokensRemaining),
                     ("input-tokens", 500000L, tokensRemaining), ("output-tokens", 100000L, 100000L),
                 })
        {
            h[$"anthropic-ratelimit-{name}-limit"] = limit.ToString(CultureInfo.InvariantCulture);
            h[$"anthropic-ratelimit-{name}-remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
            h[$"anthropic-ratelimit-{name}-reset"] = reset;
        }
    }

    private static IResult Error(HttpContext http, string request, int status, string type, string message, string? errorCode = null)
    {
        var error = new JsonObject { ["type"] = type, ["message"] = message };
        if (errorCode is not null) error["details"] = new JsonObject { ["error_code"] = errorCode };
        return Results.Json(new JsonObject { ["type"] = "error", ["error"] = error, ["request_id"] = request }, FakeVendor.Web, statusCode: status);
    }

    private static IResult OpenAIError(int status, string code, string type, string message) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["type"] = type, ["param"] = null } }, FakeVendor.Web, statusCode: status);

    /// <summary>The key the request presented, from <c>x-api-key</c> or a bearer.</summary>
    private static string? Presented(HttpContext http)
    {
        if (http.Request.Headers["x-api-key"].ToString() is { Length: > 0 } key) return key;
        var auth = http.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : null;
    }

    /// <summary>An inference key the organisation serves: the single <see cref="FakeVendorState.ApiKey"/>, or an
    /// active, unexpired key of <see cref="FakeAnthropicOrg.Keys"/>.</summary>
    private static bool Serves(FakeVendorState state, FakeAnthropicOrg org, string key)
    {
        if (key == state.ApiKey) return true;
        var k = org.Find(key);
        return k is { Status: "active" } && (k.ExpiresAt is null || k.ExpiresAt > DateTimeOffset.UtcNow);
    }

    private static IResult? Refuse(HttpContext http, FakeVendorState state, FakeAnthropicOrg org, string request, bool version)
    {
        if (Presented(http) is not { } key) return Error(http, request, 401, "authentication_error", "x-api-key header is required");
        if (!Serves(state, org, key)) return Error(http, request, 401, "authentication_error", "invalid x-api-key");
        if (version && http.Request.Headers["anthropic-version"].ToString().Length == 0)
            return Error(http, request, 400, "invalid_request_error", "anthropic-version: header is required");
        return null;
    }

    /// <summary>The live API's checks of <c>anthropic-user-profile-id</c>: null when absent or acceptable.</summary>
    private static string? ProfileProblem(HttpContext http, FakeAnthropicOrg org)
    {
        var id = http.Request.Headers["anthropic-user-profile-id"].ToString();
        if (id.Length == 0) return null;
        if (!id.StartsWith("uprof_", StringComparison.Ordinal) || id.Length < 10) return "anthropic-user-profile-id: must be a well-formed `uprof_...` tagged ID";
        return org.EverMade.ContainsKey(id) ? null : $"The `user_profile_id` '{id}' does not belong to this organization.";
    }

    private static readonly HashSet<string> CountFields = new(StringComparer.Ordinal)
    {
        "model", "messages", "system", "tools", "tool_choice", "thinking", "mcp_servers", "context_management", "output_config", "output_format", "cache_control",
    };

    private static readonly HashSet<string> MessageFields = new(CountFields, StringComparer.Ordinal)
    {
        "max_tokens", "stream", "metadata", "stop_sequences", "temperature", "top_p", "top_k", "service_tier", "container", "inference_geo", "speed",
        // Measured: the body form of the attribution header; a non-string is refused, a valid id is used when no
        // header is present.
        "user_profile_id",
    };

    private static async Task<IResult> Messages(HttpContext http, FakeVendorState state, FakeAnthropicOrg org, bool count)
    {
        var (raw, body) = await FakeVendor.ReadAsync(http, state);
        var request = Stamp(http);
        if (Refuse(http, state, org, request, version: true) is { } refused) return refused;
        if (ProfileProblem(http, org) is { } problem) return Error(http, request, 400, "invalid_request_error", problem);
        if (body is null) return Error(http, request, 400, "invalid_request_error", "The request body is not valid JSON.");
        var model = (string?)body["model"];
        if (string.IsNullOrEmpty(model)) return Error(http, request, 400, "invalid_request_error", "model: Field required");
        if (body["messages"] is not JsonArray) return Error(http, request, 400, "invalid_request_error", "messages: Field required");
        // Measured: a top-level field the endpoint does not know is refused, named (count_tokens refuses `stream`).
        if (body.Select(p => p.Key).FirstOrDefault(k => !(count ? CountFields : MessageFields).Contains(k)) is { } extra)
            return Error(http, request, 400, "invalid_request_error", $"{extra}: Extra inputs are not permitted");
        if (body["user_profile_id"] is { } field && field.GetValueKind() != JsonValueKind.String)
            return Error(http, request, 400, "invalid_request_error", "user_profile_id: Input should be a valid string");
        if (http.Request.Headers["anthropic-user-profile-id"].Count == 0 && (string?)body["user_profile_id"] is { Length: > 0 } inBody
            && !org.EverMade.ContainsKey(inBody))
            return Error(http, request, 400, "invalid_request_error", $"The `user_profile_id` '{inBody}' does not belong to this organization.");
        if (!count && body["max_tokens"] is null) return Error(http, request, 400, "invalid_request_error", "max_tokens: Field required");
        if (!org.Catalogue.Contains(model)) return Error(http, request, 404, "not_found_error", $"model: {model}");

        var trigger = FakeVendor.Trigger(raw);
        switch (trigger)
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
            case "echo-key":
                return Error(http, request, 400, "invalid_request_error",
                    $"messages.0: the key {Presented(http)} may not send this; ask the owner of {org.AdminKey} (sk-ant-api03-SOMEONE-ELSES-KEY-0000).");
        }
        if (trigger == "echo-header")
        {
            http.Response.Headers["x-debug-credential"] = "key=" + Presented(http);
            http.Response.Headers["x-debug-owner"] = "owner=" + org.AdminKey;   // not the presented key, nor its prefix
        }

        var input = FakeVendor.Words(Encoding.UTF8.GetString(raw));
        if (count) return Results.Json(new { input_tokens = input }, FakeVendor.Web);
        var refusal = trigger == "refusal";
        var thinking = trigger == "thinking";
        var text = refusal ? "" : $"Hello from the fake Messages API ({model}).";
        var output = FakeVendor.Words(text) + (thinking ? 7 : 0);
        var (cacheRead, cacheWrite) = trigger == "cache" ? (1000L, 200L) : (0L, 0L);
        RateLimitHeaders(http, 499000);
        var id = FakeVendor.Id("msg_01");
        var stop = refusal ? "refusal" : "end_turn";
        if (!FakeVendor.Streams(body))
        {
            var content = new JsonArray();
            if (thinking) content.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = "The user wants a greeting.", ["signature"] = Signature });
            if (!refusal) content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            return Results.Json(new JsonObject
            {
                ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model, ["content"] = content,
                ["stop_reason"] = stop, ["stop_sequence"] = null,
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = input, ["cache_creation_input_tokens"] = cacheWrite, ["cache_read_input_tokens"] = cacheRead,
                    ["output_tokens"] = output, ["service_tier"] = "standard", ["inference_geo"] = "global",
                },
            }, FakeVendor.Web);
        }

        // Written by hand, with spacing a JSON writer would not produce, so a byte-for-byte relay shows.
        var m = JsonSerializer.Serialize(model);
        var events = new StringBuilder();
        events.Append($"event: message_start\ndata: {{\"type\":\"message_start\",  \"message\":{{\"id\":\"{id}\",\"type\":\"message\",\"role\":\"assistant\",\"model\":{m},\"content\":[],\"stop_reason\":null,\"usage\":{{\"input_tokens\":{input},\"cache_creation_input_tokens\":{cacheWrite},\"cache_read_input_tokens\":{cacheRead},\"output_tokens\":1}}}}}}\n\n");
        var index = 0;
        if (thinking)
        {
            events.Append("event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}\n\n");
            events.Append("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"The user wants a greeting.\"}}\n\n");
            events.Append($"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"signature_delta\",\"signature\":{JsonSerializer.Serialize(Signature)}}}}}\n\n");
            events.Append("event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n");
            index = 1;
        }
        if (!refusal)
        {
            events.Append($"event: content_block_start\ndata: {{\"type\":\"content_block_start\",\"index\":{index},\"content_block\":{{\"type\":\"text\",\"text\":\"\"}}}}\n\n");
            events.Append("event: ping\ndata: {\"type\": \"ping\"}\n\n");
            events.Append($"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{{\"type\":\"text_delta\",\"text\":{JsonSerializer.Serialize(text)}}}}}\n\n");
            events.Append($"event: content_block_stop\ndata: {{\"type\":\"content_block_stop\",\"index\":{index}}}\n\n");
        }
        else events.Append("event: ping\ndata: {\"type\": \"ping\"}\n\n");
        events.Append($"event: message_delta\ndata: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{stop}\",\"stop_sequence\":null}},\"usage\":{{\"output_tokens\":{output}}}}}\n\n");
        events.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }

    /// <summary>The OpenAI SDK compatibility endpoint: OpenAI-shaped answers and errors, no version header needed.</summary>
    private static async Task<IResult> Chat(HttpContext http, FakeVendorState state, FakeAnthropicOrg org)
    {
        var (raw, body) = await FakeVendor.ReadAsync(http, state);
        Stamp(http);
        // Measured 2026-12-13: the compatibility endpoint answers with OpenAI-style names for the organisation's
        // request id and rate limits, besides Cloudflare's.
        var h = http.Response.Headers;
        h["x-request-id"] = FakeVendor.Id("req_01");
        h["x-ratelimit-remaining-tokens"] = "599000";
        h["x-ratelimit-reset-requests"] = "2026-12-13T22:40:17Z";
        h["cf-ray"] = "8f00fake0000-CPH";
        if (Presented(http) is not { } key || !Serves(state, org, key)) return OpenAIError(401, "authentication_error", "authentication_error", "Invalid Anthropic API Key");
        if (ProfileProblem(http, org) is { } problem) return OpenAIError(400, "invalid_request_error", "invalid_request_error", problem);
        if (body is null) return OpenAIError(400, "invalid_request_error", "invalid_request_error", "The request body is not valid JSON.");
        var model = (string?)body["model"] ?? "";
        if (!org.Catalogue.Contains(model)) return OpenAIError(404, "not_found_error", "invalid_request_error", $"model: {model}");
        if (FakeVendor.Trigger(raw) == "429")
        {
            http.Response.Headers.RetryAfter = "17";
            return OpenAIError(429, "rate_limit_error", "rate_limit_error", "This request would exceed your organization's rate limit.");
        }
        var input = FakeVendor.Words(Encoding.UTF8.GetString(raw));
        var text = $"Hello from the fake compatibility endpoint ({model}).";
        var output = FakeVendor.Words(text);
        var id = FakeVendor.Id("chatcmpl-");
        if (!FakeVendor.Streams(body))
            return Results.Json(new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion", ["created"] = 1765584000, ["model"] = model,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }, ["finish_reason"] = "stop",
                }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
            }, FakeVendor.Web);
        var events = new StringBuilder();
        events.Append($"data: {{\"id\":\"{id}\",\"object\":\"chat.completion.chunk\",\"created\":1765584000,\"model\":{JsonSerializer.Serialize(model)},\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":{JsonSerializer.Serialize(text)}}},\"finish_reason\":null}}]}}\n\n");
        events.Append($"data: {{\"id\":\"{id}\",\"object\":\"chat.completion.chunk\",\"created\":1765584000,\"model\":{JsonSerializer.Serialize(model)},\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\n");
        if (body["stream_options"]?["include_usage"] is JsonValue u && u.GetValueKind() == JsonValueKind.True)
            events.Append($"data: {{\"id\":\"{id}\",\"object\":\"chat.completion.chunk\",\"created\":1765584000,\"model\":{JsonSerializer.Serialize(model)},\"choices\":[],\"usage\":{{\"prompt_tokens\":{input},\"completion_tokens\":{output},\"total_tokens\":{input + output}}}}}\n\n");
        events.Append("data: [DONE]\n\n");
        return Results.Text(events.ToString(), "text/event-stream", Encoding.UTF8);
    }

    // ---- user profiles (an inference key of the developer role or higher; never the admin key) ----

    private static void MapProfiles(WebApplication app, FakeVendorState state, FakeAnthropicOrg org)
    {
        IResult? Gate(HttpContext http, string request)
        {
            if (org.NoProfiles) return Error(http, request, 404, "not_found_error", "Not Found");
            if (Presented(http) == org.AdminKey) return Error(http, request, 401, "authentication_error", "Authentication failed");
            return Refuse(http, state, org, request, version: true);
        }

        app.MapPost("/v1/user_profiles", async (HttpContext http) =>
        {
            var (_, body) = await FakeVendor.ReadAsync(http, state);
            var request = Stamp(http);
            if (Gate(http, request) is { } refused) return refused;
            if (org.ProfileCreateDelay > TimeSpan.Zero) await Task.Delay(org.ProfileCreateDelay);
            if (org.FailProfileCreate is { } fail)
            {
                if (fail == 429) http.Response.Headers.RetryAfter = "3";
                return Error(http, request, fail, fail == 429 ? "rate_limit_error" : "permission_error",
                    fail == 429 ? "Too many user profiles created." : "This API key's role cannot create user profiles.");
            }
            var access = (string?)body?["access_type"] ?? "application";
            if (access is not ("application" or "passthrough")) return Error(http, request, 400, "invalid_request_error", "access_type: Input should be 'application' or 'passthrough'");
            Interlocked.Increment(ref org._profileCreates);
            var id = "uprof_01" + Guid.NewGuid().ToString("n")[..22];
            var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
            var profile = new JsonObject
            {
                ["id"] = id, ["type"] = "user_profile", ["access_type"] = access, ["name"] = body?["name"]?.DeepClone(),
                ["external_user_details"] = body?["external_user_details"]?.DeepClone() ?? new JsonObject(),
                ["metadata"] = body?["metadata"]?.DeepClone() ?? new JsonObject(),
                ["enforcement_status"] = "unrestricted", ["enforcement_actions"] = new JsonArray(), ["programs"] = new JsonArray(),
                ["policy_attestations"] = new JsonArray(), ["created_at"] = now, ["updated_at"] = now,
            };
            org.Profiles[id] = profile;
            org.EverMade[id] = true;
            return Results.Json(profile, FakeVendor.Web);
        });
        app.MapGet("/v1/user_profiles", (HttpContext http) =>
        {
            var request = Stamp(http);
            if (Gate(http, request) is { } refused) return refused;
            var limit = int.TryParse(http.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 100) : 20;
            var all = org.Profiles.Values.OrderBy(p => (string?)p["created_at"], StringComparer.Ordinal).ThenBy(p => (string?)p["id"], StringComparer.Ordinal).ToList();
            var start = int.TryParse(http.Request.Query["page"].ToString().Replace("page_", ""), out var s) ? s : 0;
            var page = all.Skip(start).Take(limit).Select(p => p.DeepClone()).ToArray();
            return Results.Json(new JsonObject
            {
                ["data"] = new JsonArray(page), ["next_page"] = start + limit < all.Count ? "page_" + (start + limit).ToString(CultureInfo.InvariantCulture) : null,
            }, FakeVendor.Web);
        });
        app.MapGet("/v1/user_profiles/{id}", (HttpContext http, string id) =>
        {
            var request = Stamp(http);
            if (Gate(http, request) is { } refused) return refused;
            return org.Profiles.TryGetValue(id, out var p) ? Results.Json(p, FakeVendor.Web) : Error(http, request, 404, "not_found_error", "user profile not found");
        });
        app.MapDelete("/v1/user_profiles/{id}", (HttpContext http, string id) =>
        {
            var request = Stamp(http);
            if (Gate(http, request) is { } refused) return refused;
            return org.Profiles.TryRemove(id, out _) ? Results.Json(new { id, type = "user_profile_deleted" }, FakeVendor.Web)
                : Error(http, request, 404, "not_found_error", "user profile not found");
        });
    }

    // ---- the Admin API (the admin key only) ----

    private static JsonObject KeyJson(FakeAnthropicKey k) => new()
    {
        ["id"] = k.Id, ["type"] = "api_key", ["name"] = k.Name, ["status"] = k.Status, ["partial_key_hint"] = k.Hint,
        ["workspace_id"] = k.WorkspaceId, ["created_at"] = "2026-11-01T09:00:00Z",
        ["expires_at"] = k.ExpiresAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["created_by"] = new JsonObject { ["id"] = "user_01FakeOperator", ["type"] = "user" },
    };

    private static void MapAdmin(WebApplication app, FakeAnthropicOrg org)
    {
        var admin = app.MapGroup("/v1/organizations");
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var request = Stamp(http);
            org.AdminCalls.Enqueue(http.Request.Path + http.Request.QueryString);
            if (Presented(http) != org.AdminKey) return Error(http, request, 401, "authentication_error", "invalid x-api-key");
            if (http.Request.Headers["anthropic-version"].ToString().Length == 0)
                return Error(http, request, 400, "invalid_request_error", "anthropic-version: header is required");
            return await next(context);
        });

        admin.MapGet("/api_keys", (HttpContext http) =>
        {
            var limit = int.TryParse(http.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 20;
            var after = http.Request.Query["after_id"].ToString();
            var keys = org.Keys.ToList();
            var start = after.Length == 0 ? 0 : keys.FindIndex(k => k.Id == after) + 1;
            var page = keys.Skip(start).Take(limit).ToList();
            return Results.Json(new JsonObject
            {
                ["data"] = new JsonArray(page.Select(k => (JsonNode)KeyJson(k)).ToArray()),
                ["has_more"] = start + limit < keys.Count, ["first_id"] = page.FirstOrDefault()?.Id, ["last_id"] = page.LastOrDefault()?.Id,
            }, FakeVendor.Web);
        });
        admin.MapGet("/api_keys/{id}", (HttpContext http, string id) =>
            org.Keys.FirstOrDefault(k => k.Id == id) is { } k ? Results.Json(KeyJson(k), FakeVendor.Web)
                : Error(http, FakeVendor.Id("req_01"), 404, "not_found_error", "api key not found"));
        admin.MapPost("/api_keys/{id}", async (HttpContext http, string id) =>
        {
            var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject;
            if (org.Keys.FirstOrDefault(k => k.Id == id) is not { } k) return Error(http, FakeVendor.Id("req_01"), 404, "not_found_error", "api key not found");
            if ((string?)body?["status"] is { } status)
            {
                if (status is not ("active" or "inactive" or "archived")) return Error(http, FakeVendor.Id("req_01"), 400, "invalid_request_error", "status: invalid");
                if (k.Status == "archived") return Error(http, FakeVendor.Id("req_01"), 400, "invalid_request_error", "An archived key cannot be changed.");
                k.Status = status;
                org.Mutations.Enqueue((k.Id, "status", status));
            }
            if ((string?)body?["name"] is { } name) { k.Name = name; org.Mutations.Enqueue((k.Id, "name", name)); }
            return Results.Json(KeyJson(k), FakeVendor.Web);
        });
        admin.MapGet("/rate_limits", () => Results.Json(new JsonObject
        {
            ["data"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "rate_limit", ["group_type"] = "model_group", ["group"] = new JsonObject { ["display_name"] = "Claude Fake" },
                    ["models"] = new JsonArray(org.Catalogue.Select(m => (JsonNode)m).ToArray()),
                    ["limits"] = new JsonArray(
                        new JsonObject { ["type"] = "requests_per_minute", ["value"] = 4000 },
                        new JsonObject { ["type"] = "input_tokens_per_minute_cache_aware", ["value"] = 2000000 },
                        new JsonObject { ["type"] = "output_tokens_per_minute", ["value"] = 400000 }),
                },
                new JsonObject
                {
                    ["type"] = "rate_limit", ["group_type"] = "batch", ["group"] = new JsonObject { ["display_name"] = "Batch" },
                    ["models"] = new JsonArray(), ["limits"] = new JsonArray(new JsonObject { ["type"] = "enqueued_batch_requests", ["value"] = 500000 }),
                }),
            ["next_page"] = null,
        }, FakeVendor.Web));
        admin.MapGet("/workspaces/{id}/rate_limits", () => Results.Json(new { data = Array.Empty<object>(), next_page = (string?)null }, FakeVendor.Web));
        admin.MapGet("/analytics/usage", (HttpContext http) => Analytics(http, org, cost: false));
        admin.MapGet("/analytics/cost", (HttpContext http) => Analytics(http, org, cost: true));
    }

    /// <summary>One row per (key, model, profile) of the whole organisation, other people's keys included: a
    /// platform that reports these numbers unfiltered reports someone else's spend.</summary>
    private static IResult Analytics(HttpContext http, FakeAnthropicOrg org, bool cost)
    {
        if (!http.Request.Headers["anthropic-beta"].ToString().Split(',').Select(b => b.Trim()).Contains(AnalyticsBeta))
            return Error(http, FakeVendor.Id("req_01"), 400, "invalid_request_error", "This endpoint requires the anthropic-beta header " + AnalyticsBeta + ".");
        var q = http.Request.Query;
        if (q["starting_at"].ToString().Length == 0) return Error(http, FakeVendor.Id("req_01"), 400, "invalid_request_error", "starting_at: Field required");
        var keyIds = q["api_key_ids[]"].Select(v => v!).ToHashSet(StringComparer.Ordinal);
        var profileIds = q["user_profile_ids[]"].Select(v => v!).ToHashSet(StringComparer.Ordinal);
        var groupBy = q["group_by[]"].Select(v => v!).ToHashSet(StringComparer.Ordinal);
        var profiles = org.Profiles.Keys.Append("").ToList();
        var rows = new JsonArray();
        var n = 0;
        foreach (var key in org.Keys)
            foreach (var model in org.Catalogue)
                foreach (var profile in profiles)
                {
                    n++;
                    if (keyIds.Count > 0 && !keyIds.Contains(key.Id)) continue;
                    if (profileIds.Count > 0 && !profileIds.Contains(profile)) continue;
                    if (profile.Length > 0 && key.Foreign) continue;   // other products have no profiles of ours
                    var group = new JsonObject();
                    if (groupBy.Contains("api_key_id")) group["api_key_id"] = key.Id;
                    if (groupBy.Contains("model")) group["model"] = model;
                    if (groupBy.Contains("user_profile_id")) group["user_profile_id"] = profile.Length == 0 ? null : profile;
                    var row = new JsonObject { ["starting_at"] = q["starting_at"].ToString(), ["ending_at"] = q["ending_at"].ToString(), ["group"] = group };
                    if (cost)
                        row["cost"] = new JsonObject
                        {
                            ["currency"] = "USD",
                            ["amount"] = (n * 1000L + 280).ToString(CultureInfo.InvariantCulture) + ".000000",
                            ["list_amount"] = (n * 1000L + 300).ToString(CultureInfo.InvariantCulture) + ".500000",
                            ["requests"] = n * 10,
                        };
                    else
                        row["usage"] = new JsonObject
                        {
                            ["uncached_input_tokens"] = n * 100, ["cache_read_input_tokens"] = n * 10,
                            ["cache_creation"] = new JsonObject { ["ephemeral_5m_input_tokens"] = n, ["ephemeral_1h_input_tokens"] = 0 },
                            ["output_tokens"] = n * 20, ["total_tokens"] = n * 131, ["requests"] = n * 10,
                        };
                    rows.Add(row);
                }
        return Results.Json(new JsonObject { ["data"] = rows, ["has_more"] = false, ["next_page"] = null, ["data_refreshed_at"] = "2026-12-13T08:00:00Z" }, FakeVendor.Web);
    }
}
