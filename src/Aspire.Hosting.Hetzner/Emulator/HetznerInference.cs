using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Foundry.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Hetzner.Emulator;

/// <summary>A response written byte for byte: Hetzner's inference errors are not all JSON, and its 401 for
/// an unknown key has no content type at all.</summary>
internal sealed class RawResult(int status, string body, string? contentType, int? retryAfter = null) : IResult
{
    public int Status => status;
    public string Body => body;

    public async Task ExecuteAsync(HttpContext context)
    {
        context.Response.StatusCode = status;
        if (contentType is not null) context.Response.ContentType = contentType;
        if (retryAfter is { } seconds) context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }
}

/// <summary>
/// The inference surface, <c>https://inference.hetzner.com/v1</c>: OpenAI Chat Completions, Responses and
/// Embeddings, and the Anthropic Messages API. Keys go in <c>Authorization: Bearer</c> only, on every route
/// including <c>/v1/messages</c>. Error bodies are the ones measured against the real service on 2026-12-13;
/// where one was not measured the shape follows the measured ones and is marked so.
/// </summary>
internal static class HetznerInference
{
    private enum Api { Chat, Responses, Messages, CountTokens, Embeddings }

    // ------------------------------------------------------------------ errors, as measured

    /// <summary>Unknown, missing, deleted or not-yet-propagated key, and a key sent as <c>x-api-key</c>:
    /// <c>401</c>, body <c>unauthorized</c>, no content type. Measured.</summary>
    internal static RawResult Unauthorized() => new(401, "unauthorized", null);

    /// <summary>A model the key may not call, which includes one that does not exist. Measured.</summary>
    internal static RawResult UnknownModel() => new(401, "inference error: Unauthorized - unauthorized", "text/plain");

    /// <summary>A body that is not JSON. Measured (the message is Go's JSON error).</summary>
    internal static RawResult BadJson(string detail) => new(400, $"inference error: BadRequest - failed to parse request body: {detail}", "text/plain");

    /// <summary>100 requests per minute per model per key. Shape inferred from the measured plain-text errors.</summary>
    internal static RawResult RateLimited(int retryAfter) => new(429, "inference error: ResourceExhausted - rate limit exceeded", "text/plain", retryAfter);

    /// <summary>The key's cost this month reached its <c>cost_cap</c>. Shape inferred.</summary>
    internal static RawResult CostCapReached() => new(429, "inference error: ResourceExhausted - token limit exceeded", "text/plain");

    /// <summary>Body over 32 MiB. Shape inferred.</summary>
    internal static RawResult TooLarge() => new(413, "inference error: RequestEntityTooLarge - request body too large", "text/plain");

    /// <summary>A path the router has no route for. Measured (also what <c>GET /v1/responses/{id}</c> answers).</summary>
    internal static RawResult RouteNotFound() => new(404, "route not found", "text/plain");

    /// <summary>vLLM's JSON error, which is what a well-formed but invalid request gets. Measured.</summary>
    internal static RawResult Invalid(int status, string message, string? param = null)
    {
        var error = new JsonObject { ["message"] = message, ["type"] = "invalid_request_error" };
        if (param is not null) error["param"] = param;
        error["code"] = status;
        return new RawResult(status, new JsonObject { ["error"] = error }.ToJsonString(HetznerJson.Wire), "application/json");
    }

    private static readonly Dictionary<int, string> Codes = new()
    {
        [400] = "BadRequest", [401] = "Unauthorized", [403] = "PermissionDenied", [404] = "NotFound", [408] = "DeadlineExceeded",
        [429] = "ResourceExhausted", [500] = "Internal", [502] = "Unavailable", [503] = "Unavailable", [504] = "DeadlineExceeded",
    };

    /// <summary>A scenario's or an injected fault's error, in Hetzner's plain-text form.</summary>
    internal static RawResult Failure(int status, string message, int? retryAfter = null) =>
        status is 400 or 404
            ? Invalid(status, message)
            : new RawResult(status, $"inference error: {Codes.GetValueOrDefault(status, "Unknown")} - {message}", "text/plain", retryAfter);

    // ------------------------------------------------------------------ routes

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models", (HttpContext c, HetznerState state) => ListModels(c, state));
        endpoints.MapPost("/v1/chat/completions", ((HttpContext c, HetznerState state) => Handle(c, state, Api.Chat)));
        endpoints.MapPost("/v1/responses", ((HttpContext c, HetznerState state) => Handle(c, state, Api.Responses)));
        endpoints.MapGet("/v1/responses/{id}", () => RouteNotFound());
        endpoints.MapPost("/v1/embeddings", ((HttpContext c, HetznerState state) => Handle(c, state, Api.Embeddings)));
        endpoints.MapPost("/v1/messages", ((HttpContext c, HetznerState state) => Handle(c, state, Api.Messages)));
        endpoints.MapPost("/v1/messages/count_tokens", ((HttpContext c, HetznerState state) => Handle(c, state, Api.CountTokens)));
    }

    private static string? Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
    }

    private static IResult ListModels(HttpContext context, HetznerState state)
    {
        if (state.Authenticate(Bearer(context.Request)) is null) return Unauthorized();
        // Hetzner lists every id, canonical and alias, sorted ordinally.
        var data = HetznerCatalog.Models
            .SelectMany(m => m.Ids.Select(id => (id, m)))
            .OrderBy(x => x.id, StringComparer.Ordinal)
            .Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.id, ["object"] = "model", ["created"] = x.m.Created, ["owned_by"] = "hetzner",
                ["root"] = x.m.Root, ["parent"] = null, ["max_model_len"] = x.m.ContextSize,
            });
        var body = new JsonObject { ["object"] = "list", ["data"] = new JsonArray(data.ToArray()) };
        return new RawResult(200, body.ToJsonString(HetznerJson.Wire), "application/json; charset=utf-8");
    }

    private static async Task<IResult> Handle(HttpContext context, HetznerState state, Api api)
    {
        var services = context.RequestServices;
        var request = context.Request;

        if (request.ContentLength > HetznerCatalog.MaxRequestBytes) return TooLarge();
        var bytes = await ReadBody(request, context.RequestAborted);
        if (bytes is null) return TooLarge();

        // The key comes first: an unknown key is 401 whatever else is wrong with the request.
        if (state.Authenticate(Bearer(request)) is not { } token) return Unauthorized();

        JsonObject body;
        try
        {
            body = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException("cannot unmarshal into a request object");
        }
        catch (JsonException error)
        {
            return BadJson(error.BytePositionInLine is not null && bytes.Length > 0 && error.Message.Contains("end of", StringComparison.OrdinalIgnoreCase)
                || bytes.Length == 0 ? "unexpected end of JSON input" : $"invalid character in JSON input ({error.Message.Split('.')[0]})");
        }

        var model = HetznerCatalog.Find(body["model"] is JsonValue v && v.TryGetValue<string>(out var m) ? m : null);
        if (model is null) return UnknownModel();

        if (state.TakeFault("inference", model.Name) is { } fault)
            return fault.Body is { } raw ? new RawResult(fault.Status, raw, "text/plain", fault.RetryAfterSeconds)
                : Failure(fault.Status, "injected failure", fault.RetryAfterSeconds);

        if (state.Admit(token, model) is { } retry) return RateLimited(retry);
        if (state.MonthCost(token) >= token.CostCap) return CostCapReached();

        if (Validate(api, body, model) is { } invalid) return invalid;

        if (api == Api.Embeddings) return Embed(state, token, model, body, context.Response.Headers["x-request-id"].ToString());

        var view = api switch
        {
            Api.Chat => FoundryRequestReader.ReadChat(body, model.Name, bytes.LongLength, request),
            Api.Responses => FoundryRequestReader.ReadResponses(body, model.Name, bytes.LongLength, services.GetRequiredService<FoundryResponseCache>(), request),
            _ => ReadMessages(body, model.Name, bytes.LongLength),
        };
        // Sessions (the cached-token estimate, an error step served once) are per key and model: two customers
        // who open with the same words must not share a cache or a script position.
        view = Rekey(view, request.Headers["x-hetzner-sim-session"].ToString() is { Length: > 0 } session
            ? session
            : $"{token.Id}:{model.Name}:{view.SessionKey}");

        if (api == Api.CountTokens)
        {
            var count = Math.Max(1, view.RequestBytes / 4);
            return new RawResult(200, new JsonObject
            {
                ["input_tokens"] = count, ["context_management"] = new JsonObject { ["original_input_tokens"] = count },
            }.ToJsonString(), "application/json");
        }

        var behaviour = state.Behaviour;
        var directive = Header(request, "x-hetzner-sim") ?? Header(request, "x-gateway-sim") ?? token.Scenario;
        var pinned = behaviour.ModelScenarios?.GetValueOrDefault(model.Name)
            ?? model.Aliases.Select(a => behaviour.ModelScenarios?.GetValueOrDefault(a)).FirstOrDefault(s => s is not null);
        var playback = services.GetRequiredService<FoundryPlayback>();
        var plan = playback.Plan(view, directive, pinned, Math.Max(1, behaviour.ChunkSize), Math.Max(0, behaviour.ChunkDelayMs));
        if (plan.Step < 0 && plan.Error is null) Rebrand(plan, view, model);

        if (Environment.GetEnvironmentVariable("HETZNER_REQUEST_LOG_DIR") is { Length: > 0 } logDir)
            await KeepRequest(logDir, bytes, $"{api.ToString().ToLowerInvariant()}-{plan.Scenario ?? "none"}-s{plan.Step}", context.RequestAborted);
        services.GetService<ILoggerFactory>()?.CreateLogger("Hetzner.Emulator.Playback")
            .LogInformation("Turn on {Model} ({Api}) with {Token}: {Scenario} step {Step}, history {History}",
                model.Name, api, token.Name, plan.Scenario ?? "(none)", plan.Step, FoundryPlayback.Describe(view));

        context.Response.Headers["x-hetzner-emulator-scenario"] = plan.Scenario ?? "(fallback)";
        if (plan.Error is { } simulated) return Failure(simulated.Status, simulated.Message, simulated.RetryAfterSeconds);

        var turn = Measure(plan, view, model, body, api, context, services.GetRequiredService<FoundryResponseCache>());
        state.Record(token, model, turn.Input - turn.Cached, turn.Cached, turn.Output);

        var stream = body["stream"]?.GetValueKind() == JsonValueKind.True;
        switch (api)
        {
            case Api.Chat:
                var chat = new HetznerChatWriter(turn);
                if (!stream) return Json(chat.Final());
                await chat.StreamAsync(context, body["stream_options"]?["include_usage"]?.GetValueKind() == JsonValueKind.True);
                return Results.Empty;
            case Api.Responses:
                var responses = new HetznerResponsesWriter(turn, body);
                if (!stream) return Json(responses.Final());
                await responses.StreamAsync(context);
                return Results.Empty;
            default:
                var messages = new HetznerMessagesWriter(turn);
                if (!stream) return Json(messages.Final());
                await messages.StreamAsync(context);
                return Results.Empty;
        }
    }

    private static RawResult Json(JsonObject body) => new(200, body.ToJsonString(HetznerJson.Wire), "application/json");

    /// <summary>The body, or null when it is over 32 MiB. Read whole, since a request is at most that.</summary>
    private static async Task<byte[]?> ReadBody(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > HetznerCatalog.MaxRequestBytes) return null;
        }
        return buffer.ToArray();
    }

    /// <summary>The request errors vLLM raises for a well-formed body. Measured: chat without messages,
    /// <c>background: true</c>, <c>previous_response_id</c>. The others follow them.</summary>
    private static RawResult? Validate(Api api, JsonObject body, HetznerModel model)
    {
        switch (api)
        {
            case Api.Chat:
                if (model.IsEmbedding) return Invalid(400, "The model does not support Chat Completions API");
                if (body["messages"] is not JsonArray { Count: > 0 })
                    return Invalid(400, "error extracting request body: invalid chat completions request: must have valid messages field");
                break;
            case Api.Responses:
                if (model.IsEmbedding) return Invalid(400, "The model does not support Responses API");
                if (body["background"]?.GetValueKind() == JsonValueKind.True)
                    return Invalid(400, "This vLLM engine does not support `store=True` and therefore does not support the background mode. To enable these features, set the environment variable `VLLM_ENABLE_RESPONSES_API_STORE=1` when launching the vLLM server.", "background");
                if (body["previous_response_id"] is JsonValue p && p.TryGetValue<string>(out var previous) && previous.Length > 0)
                    return Invalid(404, $"Response with id '{previous}' not found.", "response_id");
                if (body["input"]?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Array))
                    return Invalid(400, "error extracting request body: invalid responses request: must have valid input field");
                break;
            case Api.Messages or Api.CountTokens:
                if (model.IsEmbedding) return Invalid(400, "The model does not support Messages API");
                if (body["messages"] is not JsonArray { Count: > 0 })
                    return Invalid(400, "error extracting request body: invalid messages request: must have valid messages field");
                break;
            case Api.Embeddings:
                if (!model.IsEmbedding) return Invalid(400, "The model does not support Embeddings API");
                if (EmbeddingInputs(body) is not { Count: > 0 })
                    return Invalid(400, "error extracting request body: invalid embeddings request: must have valid input field");
                if (body["dimensions"] is JsonValue d && d.TryGetValue<int>(out var dims) && dims != HetznerCatalog.EmbeddingDimensions)
                    return Invalid(400, "Model \"BAAI/bge-m3\" does not support matryoshka representation, changing output dimensions will lead to poor results.");
                break;
        }
        return null;
    }

    /// <summary>Tokens for the turn, from the playback engine's meter, with <c>max_tokens</c> applied: values
    /// over 65,536 are clamped, not refused (measured), and an answer longer than the limit is cut there.</summary>
    private static HetznerTurn Measure(TurnPlan plan, ConversationView view, HetznerModel model, JsonObject body, Api api,
        HttpContext context, FoundryResponseCache cache)
    {
        var tokens = TokenMeter.Measure(plan, view, cache);
        var requested = (api == Api.Responses ? body["max_output_tokens"] : body["max_completion_tokens"] ?? body["max_tokens"]) is JsonValue mv
            && mv.TryGetValue<long>(out var max) && max > 0 ? max : HetznerCatalog.MaxOutputTokens;
        var limit = Math.Min(requested, HetznerCatalog.MaxOutputTokens);
        var truncated = tokens.Output > limit;
        if (truncated)
        {
            // Cut the text to roughly the limit (four characters a token, the meter's own ratio).
            var budget = (int)Math.Min(int.MaxValue, limit * 4);
            for (var i = 0; i < plan.Items.Count; i++)
            {
                switch (plan.Items[i])
                {
                    case PlannedReasoning r:
                        plan.Items[i] = r with { Text = r.Text[..Math.Min(r.Text.Length, budget)] };
                        budget -= ((PlannedReasoning)plan.Items[i]).Text.Length;
                        break;
                    case PlannedMessage msg:
                        plan.Items[i] = msg with { Text = msg.Text[..Math.Min(msg.Text.Length, Math.Max(0, budget))] };
                        budget -= ((PlannedMessage)plan.Items[i]).Text.Length;
                        break;
                }
            }
        }
        var requestId = context.Response.Headers["x-request-id"].ToString();
        return new HetznerTurn
        {
            Plan = plan,
            Model = model,
            RequestId = requestId,
            Input = tokens.Input,
            Cached = tokens.Cached,
            Output = truncated ? limit : tokens.Output,
            Reasoning = Math.Min(tokens.Reasoning, truncated ? limit : tokens.Output),
            Truncated = truncated,
        };
    }

    /// <summary>The engine's own fallback names the Foundry emulator; this one is Hetzner's.</summary>
    private static void Rebrand(TurnPlan plan, ConversationView view, HetznerModel model)
    {
        var last = view.UserTexts.LastOrDefault();
        var text = string.IsNullOrWhiteSpace(last)
            ? "This is the Hetzner emulator. No scenario matched, so this is a placeholder reply."
            : $"[Hetzner emulator · {model.Name}] No scenario matched. You said: {(last.Length <= 400 ? last : last[..400] + "…")}";
        for (var i = 0; i < plan.Items.Count; i++)
            if (plan.Items[i] is PlannedMessage message) plan.Items[i] = message with { Text = text };
    }

    // ------------------------------------------------------------------ embeddings

    private static List<string>? EmbeddingInputs(JsonObject body) => body["input"] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        JsonArray a when a.All(x => x is JsonValue xv && xv.TryGetValue<string>(out _)) => a.Select(x => x!.GetValue<string>()).ToList(),
        // Token ids: one input of ints, or a list of them. Embedded by their text form, deterministically all the same.
        JsonArray a when a.All(x => x is JsonValue xv && xv.TryGetValue<long>(out _)) => [a.ToJsonString()],
        JsonArray a when a.All(x => x is JsonArray) => a.Select(x => x!.ToJsonString()).ToList(),
        _ => null,
    };

    private static RawResult Embed(HetznerState state, HetznerToken token, HetznerModel model, JsonObject body, string requestId)
    {
        var inputs = EmbeddingInputs(body)!;
        var base64 = body["encoding_format"] is JsonValue f && f.TryGetValue<string>(out var format) && format == "base64";
        var data = new JsonArray();
        long tokens = 0;
        for (var i = 0; i < inputs.Count; i++)
        {
            var vector = Vector(model.Name, inputs[i]);
            tokens += Math.Max(1, Encoding.UTF8.GetByteCount(inputs[i]) / 4) + 2;
            JsonNode embedding;
            if (base64)
            {
                var raw = new byte[vector.Length * 4];
                for (var j = 0; j < vector.Length; j++) BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(j * 4), vector[j]);
                embedding = Convert.ToBase64String(raw);
            }
            else embedding = new JsonArray(vector.Select(x => (JsonNode)JsonValue.Create(x)).ToArray());
            data.Add(new JsonObject { ["index"] = i, ["object"] = "embedding", ["embedding"] = embedding });
        }
        state.Record(token, model, tokens, 0, 0);
        return new RawResult(200, new JsonObject
        {
            ["id"] = "embd-" + requestId,
            ["object"] = "list",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = model.Name,
            ["data"] = data,
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = tokens, ["total_tokens"] = tokens, ["completion_tokens"] = 0,
                ["prompt_tokens_details"] = null, ["completion_tokens_details"] = null,
            },
        }.ToJsonString(HetznerJson.Wire), "application/json");
    }

    /// <summary>A 1024-dimensional unit vector that depends only on the model and the text, so the same text
    /// embeds the same way in every run and two texts are as similar as chance makes them.</summary>
    internal static float[] Vector(string model, string text)
    {
        var vector = new float[HetznerCatalog.EmbeddingDimensions];
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(model + "\u001f" + text));
        Span<byte> block = stackalloc byte[36];
        seed.CopyTo(block);
        Span<byte> hash = stackalloc byte[32];
        for (var i = 0; i < vector.Length; i += 8)
        {
            BinaryPrimitives.WriteInt32LittleEndian(block[32..], i);
            SHA256.HashData(block, hash);
            for (var j = 0; j < 8; j++)
                vector[i + j] = BinaryPrimitives.ReadUInt32LittleEndian(hash[(j * 4)..]) / (float)uint.MaxValue * 2f - 1f;
        }
        var norm = MathF.Sqrt(vector.Sum(x => x * x));
        for (var i = 0; i < vector.Length; i++) vector[i] /= norm;
        return vector;
    }

    // ------------------------------------------------------------------ the Messages API as a conversation

    /// <summary>An Anthropic Messages request as the playback engine sees a conversation: typed user text,
    /// <c>tool_result</c> blocks as replies, and one history entry per assistant message (its first
    /// <c>tool_use</c> id when it has one, so a call the emulator made says which step made it).</summary>
    internal static ConversationView ReadMessages(JsonObject body, string model, long bytes)
    {
        var history = new List<(string Kind, string? CallId)>();
        var users = new List<string>();
        var userAt = new List<int>();
        var replies = new List<string>();
        string? trailing = null;
        foreach (var message in body["messages"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var role = message["role"]?.GetValue<string>();
            var content = message["content"];
            var blocks = content as JsonArray;
            if (role == "user")
            {
                trailing = null;
                if (content is JsonValue s && s.TryGetValue<string>(out var text)) AddUser(text);
                foreach (var block in blocks?.OfType<JsonObject>() ?? [])
                {
                    switch (block["type"]?.GetValue<string>())
                    {
                        case "text": AddUser(block["text"]?.GetValue<string>() ?? ""); break;
                        case "tool_result":
                            replies.Add(BlockText(block["content"]));
                            trailing = block["tool_use_id"]?.GetValue<string>();
                            break;
                    }
                }
            }
            else if (role == "assistant")
            {
                trailing = null;
                var call = blocks?.OfType<JsonObject>().FirstOrDefault(b => b["type"]?.GetValue<string>() == "tool_use")?["id"]?.GetValue<string>();
                history.Add(call is null ? ("assistant", null) : ("call", call));
            }
        }

        void AddUser(string text)
        {
            var t = text.TrimStart();
            if (t.Length == 0 || t.StartsWith('<')) return;
            users.Add(text);
            userAt.Add(history.Count);
            replies.Add(text);
        }

        var tools = (body["tools"]?.AsArray().OfType<JsonObject>() ?? [])
            .Select(t => t["name"]?.GetValue<string>())
            .Where(n => n is not null)
            .Select(n => new AdvertisedTool(n!, "function"))
            .ToList();

        var explicitSession = body["metadata"]?["user_id"] is JsonValue u && u.TryGetValue<string>(out var userId) && userId.Length > 0
            ? "user:" + userId + ":" + (users.FirstOrDefault() ?? "").GetHashCode()
            : null;

        return new ConversationView
        {
            Deployment = model,
            Tools = tools,
            UserTexts = users,
            History = history,
            UserAt = userAt,
            SessionKey = FoundryPlayback.SessionKeyFrom(explicitSession, users),
            RequestBytes = bytes,
            Replies = replies,
            TrailingCallId = trailing,
        };
    }

    private static string BlockText(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Select(p => p["text"]?.GetValue<string>()).Where(t => t is not null)),
        _ => "",
    };

    private static ConversationView Rekey(ConversationView view, string session) => new()
    {
        Deployment = view.Deployment,
        Tools = view.Tools,
        UserTexts = view.UserTexts,
        History = view.History,
        UserAt = view.UserAt,
        SessionKey = session,
        RequestBytes = view.RequestBytes,
        Shell = view.Shell,
        Cwd = view.Cwd,
        Replies = view.Replies,
        TrailingCallId = view.TrailingCallId,
        PickerFound = view.PickerFound,
        PlanMode = view.PlanMode,
    };

    private static string? Header(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString() : null;

    private const int KeptRequests = 2000;

    private static async Task KeepRequest(string dir, byte[] body, string name, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}-{name.Replace('/', '_')}.json"), body, ct);
        var files = Directory.GetFiles(dir, "*.json");
        if (files.Length <= KeptRequests) return;
        Array.Sort(files, StringComparer.Ordinal);
        foreach (var old in files.AsSpan(0, files.Length - KeptRequests)) File.Delete(old);
    }
}
