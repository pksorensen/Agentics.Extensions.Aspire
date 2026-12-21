using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>
/// The <c>fake</c> upstream kind: a scripted model inside the platform, no network and no key. It speaks each
/// protocol natively (OpenAI chat and responses, Anthropic Messages, streamed and not), so a platform model on
/// it may list any of them. The answer is the upstream's <c>reply</c> template; the default names the upstream
/// and the upstream model, which makes routing visible to a test. Token counts are deterministic estimates.
/// </summary>
internal static class FakeLlm
{
    public const string DefaultReply = "Hello from {upstream} ({model}) over {protocol}.";

    public static HttpResponseMessage Respond(UpstreamConfig upstream, ModelConfig model, string protocol, JsonObject body, bool stream)
    {
        var text = Render(upstream.Reply ?? DefaultReply, upstream, model, protocol, body);
        var input = EstimateInput(body);
        var output = Math.Max(1, (text.Length + 3) / 4);
        var id = Ids.Random(12);
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var upstreamModel = model.Deployment;

        if (!stream)
        {
            JsonObject json = protocol switch
            {
                "openai.responses" => new JsonObject
                {
                    ["id"] = "resp_" + id, ["object"] = "response", ["created_at"] = created, ["status"] = "completed", ["model"] = upstreamModel,
                    ["output"] = new JsonArray(ResponsesMessage(id, text)),
                    ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output },
                },
                DataPlane.Anthropic => new JsonObject
                {
                    ["id"] = "msg_" + id, ["type"] = "message", ["role"] = "assistant", ["model"] = upstreamModel,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["stop_reason"] = "end_turn", ["stop_sequence"] = null,
                    ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output },
                },
                _ => new JsonObject
                {
                    ["id"] = "chatcmpl-" + id, ["object"] = "chat.completion", ["created"] = created, ["model"] = upstreamModel,
                    ["choices"] = new JsonArray(new JsonObject
                    {
                        ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }, ["finish_reason"] = "stop",
                    }),
                    ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
                },
            };
            return Json(json);
        }

        var sse = new StringBuilder();
        void Event(string? name, JsonObject data)
        {
            if (name is not null) sse.Append("event: ").Append(name).Append('\n');
            sse.Append("data: ").Append(data.ToJsonString(Wire.Options)).Append("\n\n");
        }
        var pieces = Pieces(text);
        switch (protocol)
        {
            case "openai.responses":
            {
                // The whole sequence of the API: a client such as Codex shows a text only inside an item it was told about.
                var messageId = "msg_" + id;
                var seq = 0;
                void Send(string type, JsonObject data)
                {
                    data["type"] = type;
                    data["sequence_number"] = seq++;
                    Event(type, data);
                }
                JsonObject Part(string partText) => new() { ["type"] = "output_text", ["text"] = partText, ["annotations"] = new JsonArray() };
                var response = new JsonObject
                {
                    ["id"] = "resp_" + id, ["object"] = "response", ["created_at"] = created, ["status"] = "in_progress", ["model"] = upstreamModel, ["output"] = new JsonArray(),
                };
                Send("response.created", new JsonObject { ["response"] = response.DeepClone() });
                Send("response.in_progress", new JsonObject { ["response"] = response.DeepClone() });
                Send("response.output_item.added", new JsonObject
                {
                    ["output_index"] = 0,
                    ["item"] = new JsonObject { ["type"] = "message", ["id"] = messageId, ["status"] = "in_progress", ["role"] = "assistant", ["content"] = new JsonArray() },
                });
                Send("response.content_part.added", new JsonObject { ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0, ["part"] = Part("") });
                foreach (var p in pieces)
                    Send("response.output_text.delta", new JsonObject { ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0, ["delta"] = p });
                Send("response.output_text.done", new JsonObject { ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0, ["text"] = text });
                Send("response.content_part.done", new JsonObject { ["item_id"] = messageId, ["output_index"] = 0, ["content_index"] = 0, ["part"] = Part(text) });
                Send("response.output_item.done", new JsonObject { ["output_index"] = 0, ["item"] = ResponsesMessage(id, text) });
                response["status"] = "completed";
                response["output"] = new JsonArray(ResponsesMessage(id, text));
                response["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output };
                Send("response.completed", new JsonObject { ["response"] = response });
                break;
            }
            case DataPlane.Anthropic:
            {
                Event("message_start", new JsonObject
                {
                    ["type"] = "message_start",
                    ["message"] = new JsonObject
                    {
                        ["id"] = "msg_" + id, ["type"] = "message", ["role"] = "assistant", ["model"] = upstreamModel, ["content"] = new JsonArray(),
                        ["stop_reason"] = null, ["stop_sequence"] = null,
                        ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = 1 },
                    },
                });
                Event("content_block_start", new JsonObject
                {
                    ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" },
                });
                foreach (var p in pieces)
                    Event("content_block_delta", new JsonObject
                    {
                        ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = p },
                    });
                Event("content_block_stop", new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 });
                Event("message_delta", new JsonObject
                {
                    ["type"] = "message_delta",
                    ["delta"] = new JsonObject { ["stop_reason"] = "end_turn", ["stop_sequence"] = null },
                    ["usage"] = new JsonObject { ["output_tokens"] = output },
                });
                Event("message_stop", new JsonObject { ["type"] = "message_stop" });
                break;
            }
            default:
            {
                JsonObject Chunk(JsonObject delta, string? finish) => new()
                {
                    ["id"] = "chatcmpl-" + id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = upstreamModel,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
                };
                Event(null, Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null));
                foreach (var p in pieces) Event(null, Chunk(new JsonObject { ["content"] = p }, null));
                Event(null, Chunk(new JsonObject(), "stop"));
                var includeUsage = body["stream_options"]?["include_usage"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
                if (includeUsage)
                    Event(null, new JsonObject
                    {
                        ["id"] = "chatcmpl-" + id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = upstreamModel,
                        ["choices"] = new JsonArray(),
                        ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
                    });
                sse.Append("data: [DONE]\n\n");
                break;
            }
        }
        var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse.ToString(), Encoding.UTF8) };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return message;
    }

    /// <summary><c>POST /v1/messages/count_tokens</c> on a fake model.</summary>
    public static HttpResponseMessage CountTokens(JsonObject body) => Json(new JsonObject { ["input_tokens"] = EstimateInput(body) });

    private static JsonObject ResponsesMessage(string id, string text) => new()
    {
        ["type"] = "message", ["id"] = "msg_" + id, ["status"] = "completed", ["role"] = "assistant",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray() }),
    };

    private static HttpResponseMessage Json(JsonObject json)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(Wire.Options), Encoding.UTF8) };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return message;
    }

    private static string Render(string template, UpstreamConfig upstream, ModelConfig model, string protocol, JsonObject body)
    {
        var prompt = LastUserText(body);
        if (prompt.Length > 200) prompt = prompt[..200];
        return template.Replace("{upstream}", upstream.Id).Replace("{model}", model.Deployment).Replace("{platformModel}", model.Id)
            .Replace("{protocol}", protocol).Replace("{prompt}", prompt);
    }

    /// <summary>The last user text in chat <c>messages</c>, Messages <c>messages</c>, or responses <c>input</c>.</summary>
    internal static string LastUserText(JsonObject body)
    {
        if (body["input"] is JsonValue s && s.TryGetValue<string>(out var str)) return str;
        var list = body["messages"] as JsonArray ?? body["input"] as JsonArray;
        foreach (var item in (list ?? []).Reverse())
        {
            if (item is not JsonObject m || Grants.Str(m["role"]) != "user") continue;
            if (m["content"] is JsonValue v && v.TryGetValue<string>(out var text)) return text;
            if (m["content"] is JsonArray parts)
                return string.Concat(parts.OfType<JsonObject>().Select(p => Grants.Str(p["text"]) ?? ""));
        }
        return "";
    }

    private static int EstimateInput(JsonObject body)
    {
        var chars = (body["messages"] ?? body["input"])?.ToJsonString().Length ?? 0;
        chars += body["system"]?.ToJsonString().Length ?? 0;
        return Math.Max(1, (chars + 3) / 4);
    }

    private static IEnumerable<string> Pieces(string text)
    {
        // Three-ish deltas, split on spaces, so a client sees a real stream.
        var words = text.Split(' ');
        var size = Math.Max(1, (words.Length + 2) / 3);
        for (var i = 0; i < words.Length; i += size)
        {
            var piece = string.Join(' ', words.Skip(i).Take(size));
            yield return i + size < words.Length ? piece + " " : piece;
        }
    }
}
