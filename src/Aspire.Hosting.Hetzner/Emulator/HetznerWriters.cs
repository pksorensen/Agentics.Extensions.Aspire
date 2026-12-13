using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.Foundry.Emulator;
using Microsoft.AspNetCore.Http;

namespace Aspire.Hosting.Hetzner.Emulator;

/// <summary>A planned turn as Hetzner serves it: the playback engine's items, the canonical model, the token
/// counts and whether <c>max_tokens</c> cut it short.</summary>
internal sealed class HetznerTurn
{
    public required TurnPlan Plan { get; init; }
    public required HetznerModel Model { get; init; }
    public required string RequestId { get; init; }
    public required long Input { get; init; }
    public required long Cached { get; init; }
    public required long Output { get; init; }
    public required long Reasoning { get; init; }

    /// <summary>The answer ran into <c>max_tokens</c>: its text is cut and its tool calls dropped.</summary>
    public bool Truncated { get; init; }

    public long Created { get; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public IEnumerable<PlannedItem> Items => Plan.Items;
    public string? ReasoningText => Plan.Items.OfType<PlannedReasoning>().Select(r => r.Text).DefaultIfEmpty().Aggregate((a, b) => a + "\n\n" + b);
    public string Text => string.Join("\n\n", Plan.Items.OfType<PlannedMessage>().Select(m => m.Text));

    public IReadOnlyList<(string Id, string Name, string Arguments)> Calls => Truncated ? [] : Plan.Items.Select(i => i switch
    {
        PlannedFunctionCall f => (f.CallId, f.Name, f.Arguments),
        PlannedCustomCall c => (c.CallId, c.Name, new JsonObject { ["input"] = c.Input }.ToJsonString(HetznerJson.Wire)),
        _ => (null!, null!, null!),
    }).Where(c => c.Item1 is not null).ToList();

    public IEnumerable<string> Chunks(string text)
    {
        var size = Math.Max(1, Plan.ChunkSize);
        for (var i = 0; i < text.Length; i += size) yield return text.Substring(i, Math.Min(size, text.Length - i));
    }

    public Task Pace(CancellationToken ct) => Plan.DelayMs > 0 ? Task.Delay(Plan.DelayMs, ct) : Task.CompletedTask;
}

internal static class HetznerJson
{
    /// <summary>Keep æøå and markup readable on the wire, as the real service does.</summary>
    public static readonly JsonSerializerOptions Wire = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Hex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static async Task Sse(HttpResponse response, string? eventName, JsonNode data, CancellationToken ct)
    {
        var text = eventName is null ? $"data: {data.ToJsonString(Wire)}\n\n" : $"event: {eventName}\ndata: {data.ToJsonString(Wire)}\n\n";
        await response.WriteAsync(text, Encoding.UTF8, ct);
        await response.Body.FlushAsync(ct);
    }

    public static void StartStream(HttpResponse response)
    {
        response.StatusCode = 200;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
    }
}

/// <summary>Chat Completions in vLLM's shape, which is what Hetzner runs: the reasoning beside the content
/// in <c>message.reasoning</c>, <c>id</c> = <c>chatcmpl-{x-request-id}</c>, <c>system_fingerprint: null</c>.</summary>
internal sealed class HetznerChatWriter(HetznerTurn turn)
{
    private string Id => "chatcmpl-" + turn.RequestId;
    private string FinishReason => turn.Truncated ? "length" : turn.Calls.Count > 0 ? "tool_calls" : "stop";

    private JsonObject Usage(long completion, long reasoning, bool final = true)
    {
        var usage = new JsonObject
        {
            ["prompt_tokens"] = turn.Input,
            ["total_tokens"] = turn.Input + completion,
            ["completion_tokens"] = completion,
            ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = reasoning },
        };
        if (final)
            usage["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = turn.Cached, ["created_cache_tokens"] = 0 };
        return usage;
    }

    public JsonObject Final()
    {
        var message = new JsonObject
        {
            ["content"] = turn.Text.Length == 0 ? null : turn.Text,
            ["role"] = "assistant",
            ["refusal"] = null,
            ["annotations"] = null,
            ["audio"] = null,
            ["function_call"] = null,
            ["reasoning"] = turn.ReasoningText,
        };
        if (turn.Calls.Count > 0)
            message["tool_calls"] = new JsonArray(turn.Calls.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments },
            }).ToArray());
        var usage = Usage(turn.Output, turn.Reasoning);
        ((JsonObject)usage["prompt_tokens_details"]!)["multimodal_tokens"] = null;
        return new JsonObject
        {
            ["model"] = turn.Model.Name,
            ["usage"] = usage,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = message, ["index"] = 0, ["logprobs"] = null, ["finish_reason"] = FinishReason,
                ["stop_reason"] = null, ["token_ids"] = null, ["routed_experts"] = null, ["weight_versions"] = null,
            }),
            ["id"] = Id,
            ["object"] = "chat.completion",
            ["created"] = turn.Created,
            ["system_fingerprint"] = null,
            ["prompt_logprobs"] = null,
            ["prompt_token_ids"] = null,
            ["prompt_text"] = null,
            ["kv_transfer_params"] = null,
            ["ec_transfer_params"] = null,
            ["metrics"] = null,
        };
    }

    /// <summary>The chunk stream. With <c>stream_options.include_usage</c> every chunk carries the running
    /// usage, as Hetzner's do, and a last chunk with no choices carries the total.</summary>
    public async Task StreamAsync(HttpContext context, bool includeUsage)
    {
        var response = context.Response;
        HetznerJson.StartStream(response);
        var ct = context.RequestAborted;
        long completion = 0, reasoning = 0;
        // Spread the measured token counts over the deltas, so the running usage ends where the total does.
        var reasoningText = turn.ReasoningText ?? "";
        var text = turn.Text;
        var reasoningChunks = turn.Chunks(reasoningText).ToList();
        var textChunks = turn.Chunks(text).ToList();
        var calls = turn.Calls;
        var steps = Math.Max(1, reasoningChunks.Count + textChunks.Count + calls.Count);
        long Share(long total, int step) => total * step / steps;
        var step = 0;

        async Task Chunk(JsonObject delta, string? finish)
        {
            var choice = new JsonObject { ["index"] = 0, ["delta"] = delta, ["logprobs"] = null, ["finish_reason"] = finish };
            if (finish is not null) choice["stop_reason"] = null;
            var chunk = new JsonObject
            {
                ["id"] = Id, ["object"] = "chat.completion.chunk", ["created"] = turn.Created, ["model"] = turn.Model.Name,
                ["choices"] = new JsonArray(choice),
            };
            if (includeUsage) chunk["usage"] = Usage(completion, reasoning, final: false);
            await HetznerJson.Sse(response, null, chunk, ct);
        }

        await Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null);
        foreach (var piece in reasoningChunks)
        {
            step++;
            completion = Share(turn.Output, step);
            reasoning = Math.Min(turn.Reasoning, completion);
            await Chunk(new JsonObject { ["reasoning"] = piece }, null);
            await turn.Pace(ct);
        }
        reasoning = turn.Reasoning;
        foreach (var piece in textChunks)
        {
            step++;
            completion = Math.Max(reasoning, Share(turn.Output, step));
            await Chunk(new JsonObject { ["content"] = piece }, null);
            await turn.Pace(ct);
        }
        for (var i = 0; i < calls.Count; i++)
        {
            step++;
            completion = Math.Max(reasoning, Share(turn.Output, step));
            await Chunk(new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = i, ["id"] = calls[i].Id, ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = calls[i].Name, ["arguments"] = calls[i].Arguments },
                }),
            }, null);
        }
        completion = turn.Output;
        await Chunk(new JsonObject(), FinishReason);
        if (includeUsage)
        {
            var last = new JsonObject
            {
                ["id"] = Id, ["object"] = "chat.completion.chunk", ["created"] = turn.Created, ["model"] = turn.Model.Name,
                ["choices"] = new JsonArray(), ["usage"] = Usage(turn.Output, turn.Reasoning),
            };
            await HetznerJson.Sse(response, null, last, ct);
        }
        await response.WriteAsync("data: [DONE]\n\n", Encoding.UTF8, ct);
        await response.Body.FlushAsync(ct);
    }
}

/// <summary>The Responses API as Hetzner serves it: never stored (no <c>store</c> in the answer, no
/// <c>previous_response_id</c>), reasoning as <c>reasoning_text</c> content rather than a summary.</summary>
internal sealed class HetznerResponsesWriter(HetznerTurn turn, JsonObject request)
{
    private readonly string _id = "resp_" + HetznerJson.Hex(8);
    private int _sequence;
    private readonly List<(PlannedItem Item, string Id)> _items = turn.Plan.Items
        .Where(i => i is PlannedReasoning or PlannedMessage || (!turn.Truncated && i is PlannedFunctionCall or PlannedCustomCall))
        .Select(i => (i, i switch { PlannedReasoning => "rs_" + HetznerJson.Hex(8), PlannedMessage => "msg_" + HetznerJson.Hex(8), _ => "fc_" + HetznerJson.Hex(8) }))
        .ToList();

    private string Status => turn.Truncated ? "incomplete" : "completed";

    private JsonObject Usage() => new()
    {
        ["input_tokens"] = turn.Input,
        ["output_tokens"] = turn.Output,
        ["input_tokens_details"] = new JsonObject
        {
            ["cached_tokens"] = turn.Cached, ["cache_write_tokens"] = 0,
            ["input_tokens_per_turn"] = new JsonArray(), ["cached_tokens_per_turn"] = new JsonArray(),
        },
        ["output_tokens_details"] = new JsonObject
        {
            ["reasoning_tokens"] = turn.Reasoning, ["tool_output_tokens"] = 0,
            ["output_tokens_per_turn"] = new JsonArray(), ["tool_output_tokens_per_turn"] = new JsonArray(),
        },
        ["total_tokens"] = turn.Input + turn.Output,
    };

    private JsonObject Envelope(string status, JsonArray output, bool done)
    {
        var tools = request["tools"] as JsonArray;
        return new JsonObject
        {
            ["id"] = _id,
            ["status"] = status,
            ["output"] = output,
            ["model"] = turn.Model.Name,
            ["service_tier"] = "auto",
            ["usage"] = done ? Usage() : null,
            ["created_at"] = turn.Created,
            ["incomplete_details"] = done && turn.Truncated ? new JsonObject { ["reason"] = "max_output_tokens" } : null,
            ["instructions"] = request["instructions"]?.DeepClone(),
            ["metadata"] = request["metadata"]?.DeepClone(),
            ["object"] = "response",
            ["parallel_tool_calls"] = request["parallel_tool_calls"]?.DeepClone() ?? true,
            ["temperature"] = request["temperature"]?.DeepClone() ?? 1.0,
            ["tool_choice"] = request["tool_choice"]?.DeepClone() ?? (tools is { Count: > 0 } ? "auto" : "none"),
            ["tools"] = tools?.DeepClone() ?? new JsonArray(),
            ["top_p"] = request["top_p"]?.DeepClone() ?? 0.95,
            ["background"] = false,
            ["max_output_tokens"] = request["max_output_tokens"]?.DeepClone(),
            ["max_tool_calls"] = null,
            ["previous_response_id"] = null,
            ["prompt"] = null,
            ["prompt_cache_key"] = request["prompt_cache_key"]?.DeepClone(),
            ["reasoning"] = request["reasoning"]?.DeepClone(),
            ["safety_identifier"] = request["safety_identifier"]?.DeepClone(),
            ["text"] = null,
            ["top_logprobs"] = null,
            ["truncation"] = "disabled",
            ["user"] = request["user"]?.DeepClone(),
            ["presence_penalty"] = 0.0,
            ["frequency_penalty"] = 0.0,
        };
    }

    private static JsonObject Item(PlannedItem item, string id, bool done) => item switch
    {
        PlannedReasoning r => new JsonObject
        {
            ["type"] = "reasoning", ["id"] = id, ["summary"] = new JsonArray(),
            ["content"] = done ? new JsonArray(new JsonObject { ["type"] = "reasoning_text", ["text"] = r.Text }) : new JsonArray(),
        },
        PlannedMessage m => new JsonObject
        {
            ["type"] = "message", ["id"] = id, ["role"] = "assistant", ["status"] = done ? "completed" : "in_progress",
            ["content"] = done
                ? new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = m.Text, ["annotations"] = new JsonArray(), ["logprobs"] = null })
                : new JsonArray(),
        },
        PlannedFunctionCall f => new JsonObject
        {
            ["type"] = "function_call", ["id"] = id, ["call_id"] = f.CallId, ["name"] = f.Name,
            ["arguments"] = done ? f.Arguments : "", ["status"] = done ? "completed" : "in_progress",
        },
        PlannedCustomCall c => new JsonObject
        {
            ["type"] = "function_call", ["id"] = id, ["call_id"] = c.CallId, ["name"] = c.Name,
            ["arguments"] = done ? new JsonObject { ["input"] = c.Input }.ToJsonString(HetznerJson.Wire) : "",
            ["status"] = done ? "completed" : "in_progress",
        },
        _ => throw new InvalidOperationException(),
    };

    public JsonObject Final() => Envelope(Status, new JsonArray(_items.Select(i => (JsonNode)Item(i.Item, i.Id, true)).ToArray()), true);

    public async Task StreamAsync(HttpContext context)
    {
        var response = context.Response;
        HetznerJson.StartStream(response);
        var ct = context.RequestAborted;
        Task Send(string type, JsonObject payload)
        {
            var data = new JsonObject { ["type"] = type, ["sequence_number"] = _sequence++ };
            foreach (var (k, v) in payload) data[k] = v?.DeepClone();
            return HetznerJson.Sse(response, type, data, ct);
        }

        await Send("response.created", new JsonObject { ["response"] = Envelope("in_progress", [], false) });
        await Send("response.in_progress", new JsonObject { ["response"] = Envelope("in_progress", [], false) });
        for (var index = 0; index < _items.Count; index++)
        {
            var (item, id) = _items[index];
            await Send("response.output_item.added", new JsonObject { ["output_index"] = index, ["item"] = Item(item, id, false) });
            switch (item)
            {
                case PlannedReasoning r:
                    foreach (var piece in turn.Chunks(r.Text))
                    {
                        await Send("response.reasoning_text.delta", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["content_index"] = 0, ["delta"] = piece });
                        await turn.Pace(ct);
                    }
                    await Send("response.reasoning_text.done", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["content_index"] = 0, ["text"] = r.Text });
                    break;
                case PlannedMessage m:
                    var empty = new JsonObject { ["type"] = "output_text", ["text"] = "", ["annotations"] = new JsonArray(), ["logprobs"] = null };
                    await Send("response.content_part.added", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["content_index"] = 0, ["part"] = empty });
                    foreach (var piece in turn.Chunks(m.Text))
                    {
                        await Send("response.output_text.delta", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["content_index"] = 0, ["delta"] = piece, ["logprobs"] = new JsonArray() });
                        await turn.Pace(ct);
                    }
                    await Send("response.output_text.done", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["content_index"] = 0, ["text"] = m.Text, ["logprobs"] = new JsonArray() });
                    await Send("response.content_part.done", new JsonObject
                    {
                        ["item_id"] = id, ["output_index"] = index, ["content_index"] = 0,
                        ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = m.Text, ["annotations"] = new JsonArray(), ["logprobs"] = null },
                    });
                    break;
                default:
                    var args = Item(item, id, true)["arguments"]!.GetValue<string>();
                    foreach (var piece in turn.Chunks(args))
                        await Send("response.function_call_arguments.delta", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["delta"] = piece });
                    await Send("response.function_call_arguments.done", new JsonObject { ["item_id"] = id, ["output_index"] = index, ["arguments"] = args });
                    break;
            }
            await Send("response.output_item.done", new JsonObject { ["output_index"] = index, ["item"] = Item(item, id, true) });
        }
        await Send(turn.Truncated ? "response.incomplete" : "response.completed", new JsonObject { ["response"] = Final() });
    }
}

/// <summary>The Anthropic Messages API as Hetzner serves it: <c>id</c> = <c>chatcmpl-{x-request-id}</c>, a
/// <c>thinking</c> block with a 32-hex <c>signature</c> before the text, no <c>ping</c> events.</summary>
internal sealed class HetznerMessagesWriter(HetznerTurn turn)
{
    private string Id => "chatcmpl-" + turn.RequestId;
    private string StopReason => turn.Truncated ? "max_tokens" : turn.Calls.Count > 0 ? "tool_use" : "end_turn";

    /// <summary>What the thinking block says: the scenario's reasoning; for Kolibri, which always thinks, a
    /// line derived from the prompt when the scenario gives none.</summary>
    private string? Thinking => turn.ReasoningText ?? (turn.Model.AlwaysThinks ? "The user wrote a message. I will answer it directly." : null);

    private readonly string _signature = HetznerJson.Hex(16);

    private JsonObject Usage(long output) => new()
    {
        ["input_tokens"] = turn.Input - turn.Cached,
        ["output_tokens"] = output,
        ["cache_creation_input_tokens"] = 0,
        ["cache_read_input_tokens"] = turn.Cached,
    };

    private static JsonNode Input(string arguments)
    {
        try { return JsonNode.Parse(arguments) as JsonObject ?? new JsonObject { ["input"] = arguments }; }
        catch (JsonException) { return new JsonObject { ["input"] = arguments }; }
    }

    public JsonObject Final()
    {
        var content = new JsonArray();
        if (Thinking is { } thinking) content.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = thinking, ["signature"] = _signature });
        if (turn.Text.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = turn.Text });
        foreach (var call in turn.Calls)
            content.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = Input(call.Arguments) });
        return new JsonObject
        {
            ["id"] = Id, ["type"] = "message", ["role"] = "assistant", ["model"] = turn.Model.Name,
            ["stop_reason"] = StopReason, ["stop_sequence"] = null, ["usage"] = Usage(turn.Output), ["content"] = content,
        };
    }

    public async Task StreamAsync(HttpContext context)
    {
        var response = context.Response;
        HetznerJson.StartStream(response);
        var ct = context.RequestAborted;
        Task Send(string type, JsonObject payload)
        {
            var data = new JsonObject { ["type"] = type };
            foreach (var (k, v) in payload) data[k] = v?.DeepClone();
            return HetznerJson.Sse(response, type, data, ct);
        }

        await Send("message_start", new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["id"] = Id, ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(), ["model"] = turn.Model.Name,
                ["stop_reason"] = null, ["stop_sequence"] = null,
                ["usage"] = new JsonObject { ["input_tokens"] = turn.Input - turn.Cached, ["output_tokens"] = 0 },
            },
        });
        var index = 0;
        if (Thinking is { } thinking)
        {
            await Send("content_block_start", new JsonObject { ["content_block"] = new JsonObject { ["type"] = "thinking", ["thinking"] = "" }, ["index"] = index });
            foreach (var piece in turn.Chunks(thinking))
            {
                await Send("content_block_delta", new JsonObject { ["delta"] = new JsonObject { ["type"] = "thinking_delta", ["thinking"] = piece }, ["index"] = index });
                await turn.Pace(ct);
            }
            await Send("content_block_delta", new JsonObject { ["delta"] = new JsonObject { ["type"] = "signature_delta", ["signature"] = _signature }, ["index"] = index });
            await Send("content_block_stop", new JsonObject { ["index"] = index++ });
        }
        if (turn.Text.Length > 0)
        {
            await Send("content_block_start", new JsonObject { ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" }, ["index"] = index });
            foreach (var piece in turn.Chunks(turn.Text))
            {
                await Send("content_block_delta", new JsonObject { ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece }, ["index"] = index });
                await turn.Pace(ct);
            }
            await Send("content_block_stop", new JsonObject { ["index"] = index++ });
        }
        foreach (var call in turn.Calls)
        {
            await Send("content_block_start", new JsonObject
            {
                ["content_block"] = new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = new JsonObject() },
                ["index"] = index,
            });
            var json = Input(call.Arguments).ToJsonString(HetznerJson.Wire);
            foreach (var piece in turn.Chunks(json))
                await Send("content_block_delta", new JsonObject { ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = piece }, ["index"] = index });
            await Send("content_block_stop", new JsonObject { ["index"] = index++ });
        }
        await Send("message_delta", new JsonObject
        {
            ["delta"] = new JsonObject { ["stop_reason"] = StopReason, ["stop_sequence"] = null },
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = turn.Input - turn.Cached, ["output_tokens"] = turn.Output,
                ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = turn.Cached,
            },
        });
        await Send("message_stop", new JsonObject());
    }
}
