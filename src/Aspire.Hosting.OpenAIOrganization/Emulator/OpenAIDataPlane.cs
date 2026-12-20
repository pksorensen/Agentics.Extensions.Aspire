using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

/// <summary>
/// The data plane: <c>GET /v1/models</c>, <c>POST /v1/chat/completions</c>, <c>/v1/responses</c> and
/// <c>/v1/embeddings</c>, by a live project or service-account key in <c>Authorization: Bearer</c>. There is no
/// <c>/v1/messages</c>. Answers are deterministic: a short reply that names the model and quotes the prompt.
/// </summary>
internal static class OpenAIDataPlane
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models", (HttpContext http) =>
        {
            var state = http.RequestServices.GetState();
            lock (state.Gate)
            {
                if (Authenticate(http, state, models: true, out var project, out var key) is { } refused) return refused;
                Stamp(http, state, project);
                key!.LastUsedAt = state.Now;
                // Measured: the project's allow-list filters /v1/models at once, for every key.
                var ids = state.Models.Keys.Where(m => project!.Policy.Allows(m)).Order(StringComparer.Ordinal);
                return Results.Json(new JsonObject
                {
                    ["object"] = "list",
                    ["data"] = new JsonArray(ids.Select(m => (JsonNode)new JsonObject { ["id"] = m, ["object"] = "model", ["created"] = 1_790_000_000, ["owned_by"] = "system" }).ToArray()),
                });
            }
        });
        endpoints.MapGet("/v1/models/{model}", (HttpContext http, string model) =>
        {
            var state = http.RequestServices.GetState();
            lock (state.Gate)
            {
                if (Authenticate(http, state, models: true, out var project, out _) is { } refused) return refused;
                Stamp(http, state, project);
                return state.Models.ContainsKey(model) && project!.Policy.Allows(model)
                    ? Results.Json(new JsonObject { ["id"] = model, ["object"] = "model", ["created"] = 1_790_000_000, ["owned_by"] = "system" })
                    : OpenAIErrors.Error(http, 404, "model_not_found", $"The model '{model}' does not exist", "model");
            }
        });
        endpoints.MapPost("/v1/chat/completions", (Delegate)((HttpContext http) => Inference(http, "chat")));
        endpoints.MapPost("/v1/responses", (Delegate)((HttpContext http) => Inference(http, "responses")));
        endpoints.MapPost("/v1/embeddings", (Delegate)((HttpContext http) => Inference(http, "embeddings")));
    }

    internal static string Bearer(HttpContext http)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
    }

    /// <summary>
    /// Measured on 2026-12-13: an admin key is 403 with <c>error</c> as a plain string (missing scope
    /// <c>api.model.read</c>); a deleted key is 401 <c>invalid_api_key</c> with the masked key on <c>/v1/models</c>, and
    /// 401 <c>token_invalidated</c> (type null, plus a top-level <c>status</c>) on chat. An unknown key is
    /// <c>invalid_api_key</c> everywhere (documented).
    /// </summary>
    private static IResult? Authenticate(HttpContext http, OpenAIEmulatorState state, bool models, out OpenAIProject? project, out OpenAIKey? key)
    {
        (project, key) = (null, null);
        var presented = Bearer(http);
        if (presented.Length == 0)
            return OpenAIErrors.Error(http, 401, null, "You didn't provide an API key. You need to provide your API key in an Authorization header using Bearer auth (i.e. Authorization: Bearer YOUR_KEY), or as the password field (with blank username) if you're accessing the API from your browser and are prompted for a username and password. You can obtain an API key from https://platform.openai.com/account/api-keys.");
        if (state.AdminKeys.Contains(presented))
        {
            OpenAIErrors.Stamp(http);
            return Results.Json(new JsonObject
            {
                ["error"] = "You have insufficient permissions for this operation. Missing scopes: api.model.read. Check that you have the correct role in your organization (Reader, Writer, Owner) and project (Viewer, Member, Owner), and if you're using a restricted API key, that it has the necessary scopes.",
            }, statusCode: 403);
        }
        (project, key) = state.AllKeys.FirstOrDefault(k => k.Key.Value == presented);
        var invalid = OpenAIErrors.Error(http, 401, "invalid_api_key",
            $"Incorrect API key provided: {OpenAIEmulatorState.Mask(presented)}. You can find your API key at https://platform.openai.com/account/api-keys.");
        if (key is null || (key.ExpiresAt is { } exp && exp <= state.Now)) { (project, key) = (null, null); return invalid; }
        if (key.DeletedAt is not null || project!.ArchivedAt is not null)
        {
            (project, key) = (null, null);
            if (models) return invalid;
            OpenAIErrors.Stamp(http);
            return Results.Json(new JsonObject
            {
                ["error"] = new JsonObject { ["message"] = "Your API key has been invalidated.", ["type"] = null, ["code"] = "token_invalidated", ["param"] = null },
                ["status"] = 401,
            }, statusCode: 401);
        }
        return null;
    }

    /// <summary>Headers the API adds about itself.</summary>
    private static void Stamp(HttpContext http, OpenAIEmulatorState state, OpenAIProject? project)
    {
        OpenAIErrors.Stamp(http);
        var headers = http.Response.Headers;
        headers["openai-organization"] = state.Behaviour.Organization;
        if (project is not null) headers["openai-project"] = project.Id;
        headers["openai-processing-ms"] = "12";
        headers["openai-version"] = "2020-10-01";
    }

    private static async Task<IResult> Inference(HttpContext http, string api)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        var state = http.RequestServices.GetState();
        string text;
        OpenAIModelSeed known;
        string model;
        JsonObject body;
        long input, cached;
        lock (state.Gate)
        {
            var refused = Authenticate(http, state, models: false, out var project, out var key);
            state.Remember(new OpenAISeenRequest(http.Request.Path, key?.Id, project?.Id, Encoding.UTF8.GetString(raw)));
            if (refused is not null) return refused;
            Stamp(http, state, project);
            try { body = JsonNode.Parse(raw) as JsonObject ?? throw new JsonException(); }
            catch (JsonException)
            {
                return OpenAIErrors.Error(http, 400, null, "We could not parse the JSON body of your request. (HINT: This likely means you aren't using your HTTP library correctly. The OpenAI API expects a JSON payload, but what was sent was not valid JSON. If you have trouble figuring out how to fix this, please contact us through our help center at help.openai.com.)");
            }
            model = (string?)body["model"] ?? "";
            if (model.Length == 0) return OpenAIErrors.Error(http, 400, "missing_required_parameter", "you must provide a model parameter", "model");
            var required = api == "chat" ? "messages" : "input";
            if (body[required] is null) return OpenAIErrors.Error(http, 400, "missing_required_parameter", $"Missing required parameter: '{required}'.", required);

            // Measured: a retired model is 404 model_not_found "has been deprecated".
            if (state.Retired.Contains(model))
                return OpenAIErrors.Error(http, 404, "model_not_found", $"The model `{model}` has been deprecated, learn more here: https://platform.openai.com/docs/deprecations");
            if (!state.Models.TryGetValue(model, out known!))
                return OpenAIErrors.Error(http, 404, "model_not_found", $"The model `{model}` does not exist or you do not have access to it.");
            // Measured: a key minted after an allow-list is refused 403, naming the project; one minted before was not
            // (80 s). The emulator gives each key the policy of its mint, unless told the allow-list reaches every key.
            var policy = state.Behaviour.AllowListReachesExistingKeys ? project!.Policy : key!.PolicyAtMint;
            if (!policy.Allows(model))
                return OpenAIErrors.Error(http, 403, "model_not_found", $"Project `{project!.Id}` does not have access to model `{model}`");
            // Not measured: the wording when a model is used on the wrong endpoint.
            if (known.Embedding != (api == "embeddings"))
                return known.Embedding
                    ? OpenAIErrors.Error(http, 404, "model_not_found", $"This is not a chat model and thus not supported in the v1/{(api == "chat" ? "chat/completions" : "responses")} endpoint.")
                    : OpenAIErrors.Error(http, 400, "invalid_value", $"The model `{model}` does not support embeddings.", "model");
            // Measured on gpt-6.1-terra: max_tokens is refused on a reasoning model.
            if (api == "chat" && known.Reasoning && body["max_tokens"] is not null)
                return OpenAIErrors.Error(http, 400, "unsupported_parameter", "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.", "max_tokens");

            // Not measured: how a reached spend limit or an organisation out of credit answers. The emulator uses the
            // documented quota error, deterministically, the moment the month's spend reaches the cap.
            RollMonth(state, key!);
            if (state.OutOfCredit || key!.Enforcing)
                return OpenAIErrors.Error(http, 429, "insufficient_quota",
                    "You exceeded your current quota, please check your plan and billing details. For more information on this error, read the docs: https://platform.openai.com/docs/guides/error-codes/api-errors.",
                    type: "insufficient_quota");

            input = api == "embeddings" ? Inputs(body).Sum(Tokens) : Prompt(api, body).Sum(Tokens) + 7;
            cached = 0;
            if (RateLimited(http, state, project!, model, input) is { } limited) return limited;

            text = api == "embeddings" ? "" : $"Emulated {model}: {Truncate(Prompt(api, body).LastOrDefault() ?? "", 120)}";
            key!.LastUsedAt = state.Now;
            if (api == "embeddings")
            {
                Record(state, project!, key, known, "embeddings", input, 0, 0);
                state.Save();
                return Embeddings(http, body, known, model, input);
            }

            var (outputText, output, reasoning, cut) = Output(api, body, known, text);
            Record(state, project!, key, known, "completions", input, cached, output + reasoning);
            state.Save();
            text = outputText;
            var stream = body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;
            var usage = (input, cached, output, reasoning);
            if (!stream) return api == "chat" ? ChatJson(model, text, usage, cut) : ResponseJson(model, text, usage, cut, body);
            var includeUsage = body["stream_options"]?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
            var events = api == "chat" ? ChatStream(model, text, usage, cut, includeUsage, state.Behaviour.ChunkSize) : ResponseStream(model, text, usage, cut, body, state.Behaviour.ChunkSize);
            return Results.Text(events, "text/event-stream", Encoding.UTF8);
        }
    }

    // ---- accounting ----

    /// <summary>Puts a request on the usage log and on the key's month: tokens × USD per million is micro-USD.</summary>
    internal static void Record(OpenAIEmulatorState state, OpenAIProject project, OpenAIKey key, OpenAIModelSeed model, string api, long input, long cached, long output)
    {
        RollMonth(state, key);
        var microIn = (long)Math.Ceiling((input - cached) * model.InputUsdPerMillion + cached * model.CachedInputUsdPerMillion);
        var microOut = (long)Math.Ceiling(output * model.OutputUsdPerMillion);
        state.Usage.Add(new OpenAIUsage(state.Now, api, project.Id, key.Id, model.Id, input, cached, output, microIn, microOut));
        key.SpentMicroUsd += microIn + microOut;
    }

    /// <summary>A key's spend counts this calendar month (UTC) only.</summary>
    private static void RollMonth(OpenAIEmulatorState state, OpenAIKey key)
    {
        var month = state.Time.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (state.SpendMonths.TryGetValue(key.Id, out var seen) && seen == month) return;
        if (seen is not null) key.SpentMicroUsd = 0;
        state.SpendMonths[key.Id] = month;
    }

    /// <summary>Requests and tokens per minute per project and model, from the project's rate limits. Not measured: the
    /// 429 body follows the documented shape.</summary>
    private static IResult? RateLimited(HttpContext http, OpenAIEmulatorState state, OpenAIProject project, string model, long tokens)
    {
        if (!project.RateLimits.TryGetValue(model, out var limit)) return null;
        var now = state.NowMs;
        if (!state.Windows.TryGetValue(project.Id, out var window)) state.Windows[project.Id] = window = [];
        window.RemoveAll(w => w.AtMs <= now - 60_000);
        var mine = window.Where(w => w.Model == model).ToList();
        var (requests, used) = (mine.Count, mine.Sum(w => w.Tokens));
        var headers = http.Response.Headers;
        headers["x-ratelimit-limit-requests"] = limit[1].ToString(CultureInfo.InvariantCulture);
        headers["x-ratelimit-limit-tokens"] = limit[0].ToString(CultureInfo.InvariantCulture);
        headers["x-ratelimit-remaining-requests"] = Math.Max(0, limit[1] - requests - 1).ToString(CultureInfo.InvariantCulture);
        headers["x-ratelimit-remaining-tokens"] = Math.Max(0, limit[0] - used - tokens).ToString(CultureInfo.InvariantCulture);
        string? what = requests >= limit[1] ? $"requests per min (RPM): Limit {limit[1]}, Used {requests}, Requested 1"
            : used + tokens > limit[0] ? $"tokens per min (TPM): Limit {limit[0]}, Used {used}, Requested {tokens}" : null;
        if (what is not null)
        {
            var wait = mine.Count > 0 ? Math.Max(1, (mine.Min(w => w.AtMs) + 60_000 - now + 999) / 1000) : 1;
            headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            return OpenAIErrors.Error(http, 429, "rate_limit_exceeded",
                $"Rate limit reached for {model} in organization {state.Behaviour.Organization} on {what}. Please try again in {wait}s. Visit https://platform.openai.com/account/rate-limits to learn more.",
                type: requests >= limit[1] ? "requests" : "tokens");
        }
        window.Add((now, model, tokens));
        return null;
    }

    // ---- prompts and tokens ----

    private static long Tokens(string text) => Math.Max(1, text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    private static string Content(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Join(" ", parts.Select(p => p is JsonObject o ? (string?)o["text"] ?? "" : p is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : "")),
        _ => "",
    };

    /// <summary>The prompt as text, one entry per message (chat) or input item (responses).</summary>
    private static List<string> Prompt(string api, JsonObject body) => api == "chat"
        ? (body["messages"] as JsonArray ?? []).Select(m => m is JsonObject o ? Content(o["content"]) : "").ToList()
        : body["input"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => [s],
            JsonArray items => items.Select(i => i is JsonObject o ? Content(o["content"]) : Content(i)).ToList(),
            _ => [],
        };

    internal static (string Text, long Input, long Output) CodexReply(string model, JsonObject body)
    {
        var prompt = Prompt("responses", body);
        var text = $"Emulated {model}: {Truncate(prompt.LastOrDefault() ?? "", 120)}";
        return (text, prompt.Sum(Tokens) + 7, Tokens(text));
    }

    private static List<string> Inputs(JsonObject body) => body["input"] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        JsonArray items => items.Select(i => i is JsonValue iv && iv.TryGetValue<string>(out var t) ? t : i?.ToJsonString() ?? "").ToList(),
        _ => [],
    };

    /// <summary>The reply and its token counts. A reasoning model spends 8 reasoning tokens, counted in
    /// <c>completion_tokens</c>/<c>output_tokens</c> as measured. A cap (<c>max_completion_tokens</c>,
    /// <c>max_output_tokens</c>) cuts the visible reply.</summary>
    private static (string Text, long Output, long Reasoning, bool Cut) Output(string api, JsonObject body, OpenAIModelSeed model, string text)
    {
        long reasoning = model.Reasoning ? 8 : 0;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var cap = body[api == "chat" ? "max_completion_tokens" : "max_output_tokens"] is JsonValue m && m.TryGetValue<long>(out var c) ? c
            : api == "chat" && body["max_tokens"] is JsonValue mt && mt.TryGetValue<long>(out var c2) ? c2 : (long?)null;
        var cut = false;
        if (cap is { } max && reasoning + words.Count > max)
        {
            reasoning = Math.Min(reasoning, max);
            words = words.Take((int)Math.Max(0, max - reasoning)).ToList();
            cut = true;
        }
        return (string.Join(' ', words), words.Count, reasoning, cut);
    }

    // ---- shapes ----

    private static JsonObject ChatUsage((long Input, long Cached, long Output, long Reasoning) u) => new()
    {
        ["prompt_tokens"] = u.Input, ["completion_tokens"] = u.Output + u.Reasoning, ["total_tokens"] = u.Input + u.Output + u.Reasoning,
        ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = u.Cached, ["cache_write_tokens"] = 0, ["audio_tokens"] = 0 },
        ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = u.Reasoning, ["audio_tokens"] = 0, ["accepted_prediction_tokens"] = 0, ["rejected_prediction_tokens"] = 0 },
    };

    private static JsonObject ResponseUsage((long Input, long Cached, long Output, long Reasoning) u) => new()
    {
        ["input_tokens"] = u.Input,
        ["input_tokens_details"] = new JsonObject
        {
            ["cached_tokens"] = u.Cached, ["cache_write_tokens"] = 0,
            ["cache_write_tokens_details"] = new JsonObject { ["ttl_12h_tokens"] = 0, ["ttl_30m_tokens"] = 0 },
        },
        ["output_tokens"] = u.Output + u.Reasoning,
        ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = u.Reasoning },
        ["total_tokens"] = u.Input + u.Output + u.Reasoning,
    };

    private static long Created => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>Measured: the answer names the model as asked (<c>gpt-6.1-terra</c>), not a dated snapshot.</summary>
    private static IResult ChatJson(string model, string text, (long, long, long, long) usage, bool cut) => Results.Json(new JsonObject
    {
        ["id"] = OpenAIEmulatorState.NewId("chatcmpl-", 29), ["object"] = "chat.completion", ["created"] = Created, ["model"] = model,
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text, ["refusal"] = null, ["annotations"] = new JsonArray() },
            ["finish_reason"] = cut ? "length" : "stop",
        }),
        ["usage"] = ChatUsage(usage), ["service_tier"] = "default", ["system_fingerprint"] = null,
    });

    private static string Sse(JsonObject chunk) => "data: " + chunk.ToJsonString() + "\n\n";

    /// <summary>Measured: the model in every chunk, an <c>obfuscation</c> field on each, the first delta carries the
    /// role, and with <c>include_usage</c> every chunk has <c>usage:null</c> and a last one has <c>choices:[]</c> and the usage.</summary>
    private static string ChatStream(string model, string text, (long, long, long, long) usage, bool cut, bool includeUsage, int chunkSize)
    {
        var id = OpenAIEmulatorState.NewId("chatcmpl-", 29);
        var created = Created;
        var events = new StringBuilder();
        JsonObject Chunk(JsonObject delta, string? finish)
        {
            var chunk = new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model, ["service_tier"] = "default", ["system_fingerprint"] = null,
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
            };
            if (includeUsage) chunk["usage"] = null;
            chunk["obfuscation"] = OpenAIEmulatorState.NewId("", 8);
            return chunk;
        }
        events.Append(Sse(Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "", ["refusal"] = null }, null)));
        for (var i = 0; i < text.Length; i += chunkSize)
            events.Append(Sse(Chunk(new JsonObject { ["content"] = text.Substring(i, Math.Min(chunkSize, text.Length - i)) }, null)));
        events.Append(Sse(Chunk(new JsonObject(), cut ? "length" : "stop")));
        if (includeUsage)
            events.Append(Sse(new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model, ["service_tier"] = "default", ["system_fingerprint"] = null,
                ["choices"] = new JsonArray(), ["usage"] = ChatUsage(usage), ["obfuscation"] = OpenAIEmulatorState.NewId("", 8),
            }));
        events.Append("data: [DONE]\n\n");
        return events.ToString();
    }

    private static JsonObject ResponseObject(string id, string model, string text, (long, long, long, long Reasoning) usage, bool cut, JsonObject body, string status, bool withOutput)
    {
        var output = new JsonArray();
        if (withOutput)
        {
            if (usage.Reasoning > 0) output.Add(new JsonObject { ["id"] = "rs_" + id[5..], ["type"] = "reasoning", ["summary"] = new JsonArray() });
            output.Add(new JsonObject
            {
                ["id"] = "msg_" + id[5..], ["type"] = "message", ["status"] = cut ? "incomplete" : "completed", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["annotations"] = new JsonArray(), ["logprobs"] = new JsonArray(), ["text"] = text }),
            });
        }
        return new JsonObject
        {
            ["id"] = id, ["object"] = "response", ["created_at"] = Created, ["status"] = status,
            ["error"] = null, ["incomplete_details"] = status == "incomplete" ? new JsonObject { ["reason"] = "max_output_tokens" } : null,
            ["max_output_tokens"] = body["max_output_tokens"]?.DeepClone(), ["model"] = model, ["output"] = output,
            ["store"] = body["store"] is JsonValue st && st.GetValueKind() == JsonValueKind.False ? false : true,
            ["usage"] = withOutput ? ResponseUsage(usage) : null,
        };
    }

    private static IResult ResponseJson(string model, string text, (long, long, long, long) usage, bool cut, JsonObject body)
    {
        var id = OpenAIEmulatorState.NewId("resp_", 48);
        return Results.Json(ResponseObject(id, model, text, usage, cut, body, cut ? "incomplete" : "completed", withOutput: true));
    }

    /// <summary>The Responses event stream, each event with its <c>sequence_number</c>.</summary>
    internal static string ResponseStream(string model, string text, (long, long, long, long) usage, bool cut, JsonObject body, int chunkSize)
    {
        var id = OpenAIEmulatorState.NewId("resp_", 48);
        var msg = "msg_" + id[5..];
        var events = new StringBuilder();
        var seq = 0;
        void Event(string type, JsonObject data)
        {
            data["type"] = type;
            data["sequence_number"] = seq++;
            events.Append("event: ").Append(type).Append('\n').Append("data: ").Append(data.ToJsonString()).Append("\n\n");
        }
        Event("response.created", new JsonObject { ["response"] = ResponseObject(id, model, "", usage, cut, body, "in_progress", withOutput: false) });
        Event("response.in_progress", new JsonObject { ["response"] = ResponseObject(id, model, "", usage, cut, body, "in_progress", withOutput: false) });
        Event("response.output_item.added", new JsonObject
        {
            ["output_index"] = 0,
            ["item"] = new JsonObject { ["id"] = msg, ["type"] = "message", ["status"] = "in_progress", ["role"] = "assistant", ["content"] = new JsonArray() },
        });
        Event("response.content_part.added", new JsonObject
        {
            ["item_id"] = msg, ["output_index"] = 0, ["content_index"] = 0,
            ["part"] = new JsonObject { ["type"] = "output_text", ["annotations"] = new JsonArray(), ["text"] = "" },
        });
        for (var i = 0; i < text.Length; i += chunkSize)
            Event("response.output_text.delta", new JsonObject
            {
                ["item_id"] = msg, ["output_index"] = 0, ["content_index"] = 0, ["delta"] = text.Substring(i, Math.Min(chunkSize, text.Length - i)),
                ["logprobs"] = new JsonArray(), ["obfuscation"] = OpenAIEmulatorState.NewId("", 8),
            });
        Event("response.output_text.done", new JsonObject { ["item_id"] = msg, ["output_index"] = 0, ["content_index"] = 0, ["text"] = text, ["logprobs"] = new JsonArray() });
        Event("response.content_part.done", new JsonObject
        {
            ["item_id"] = msg, ["output_index"] = 0, ["content_index"] = 0,
            ["part"] = new JsonObject { ["type"] = "output_text", ["annotations"] = new JsonArray(), ["text"] = text },
        });
        Event("response.output_item.done", new JsonObject
        {
            ["output_index"] = 0,
            ["item"] = new JsonObject
            {
                ["id"] = msg, ["type"] = "message", ["status"] = cut ? "incomplete" : "completed", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["annotations"] = new JsonArray(), ["text"] = text }),
            },
        });
        Event(cut ? "response.incomplete" : "response.completed", new JsonObject
        {
            ["response"] = ResponseObject(id, model, text, usage, cut, body, cut ? "incomplete" : "completed", withOutput: true),
        });
        return events.ToString();
    }

    /// <summary>Unit vectors, deterministic per text: <c>text-embedding-3-small</c> gives 1536 dimensions (measured),
    /// fewer with <c>dimensions</c>; <c>encoding_format: base64</c> packs little-endian float32.</summary>
    private static IResult Embeddings(HttpContext http, JsonObject body, OpenAIModelSeed model, string asked, long tokens)
    {
        var dims = model.Dimensions;
        if (body["dimensions"] is JsonValue d && d.TryGetValue<int>(out var wanted))
        {
            if (wanted < 1 || wanted > model.Dimensions)
                return OpenAIErrors.Error(http, 400, "invalid_value", $"Invalid value for 'dimensions' = {wanted}. Must be between 1 and {model.Dimensions}.", "dimensions");
            dims = wanted;
        }
        var base64 = (string?)body["encoding_format"] == "base64";
        var data = new JsonArray();
        var index = 0;
        foreach (var text in Inputs(body))
        {
            var vector = Vector(text, dims);
            JsonNode embedding = base64
                ? JsonValue.Create(Convert.ToBase64String(vector.SelectMany(BitConverter.GetBytes).ToArray()))
                : new JsonArray(vector.Select(v => (JsonNode)JsonValue.Create(v)).ToArray());
            data.Add(new JsonObject { ["object"] = "embedding", ["index"] = index++, ["embedding"] = embedding });
        }
        return Results.Json(new JsonObject
        {
            ["object"] = "list", ["data"] = data, ["model"] = asked,
            ["usage"] = new JsonObject { ["prompt_tokens"] = tokens, ["total_tokens"] = tokens },
        });
    }

    private static float[] Vector(string text, int dims)
    {
        var vector = new float[dims];
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var random = new Random(BitConverter.ToInt32(seed, 0));
        double norm = 0;
        for (var i = 0; i < dims; i++) { vector[i] = (float)(random.NextDouble() * 2 - 1); norm += vector[i] * vector[i]; }
        var scale = (float)(1 / Math.Sqrt(norm));
        for (var i = 0; i < dims; i++) vector[i] *= scale;
        return vector;
    }
}
