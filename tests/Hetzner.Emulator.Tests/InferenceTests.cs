using System.Net;
using System.Text.Json.Nodes;
using static Hetzner.Emulator.Tests.Emulator;

namespace Hetzner.Emulator.Tests;

public sealed class InferenceTests
{
    [Fact]
    public async Task Models_lists_every_id_with_vllm_metadata()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(new HttpRequestMessage(HttpMethod.Get, "/v1/models") { Headers = { { "Authorization", $"Bearer {Key}" } } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("list", (string?)json["object"]);
        var ids = json["data"]!.AsArray().Select(m => (string)m!["id"]!).ToList();
        Assert.Equal(["Aleph-Alpha/Kolibri-1", "BAAI/bge-m3", "baai/bge-m3", "z-ai/glm-5.3", "z-ai/glm-5.3-flash", "zai-org/GLM-5.3", "zai-org/GLM-5.3-Flash"], ids);
        var kolibri = json["data"]![0]!;
        Assert.Equal("hetzner", (string?)kolibri["owned_by"]);
        Assert.Equal(262144, (int)kolibri["max_model_len"]!);
        Assert.True(Guid.TryParse(response.Headers.GetValues("x-request-id").Single(), out _));
    }

    [Fact]
    public async Task Chat_completion_has_vllm_shape_canonical_model_and_reasoning()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("Hvordan er vejret?", model: "z-ai/glm-5.3-flash")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rid = response.Headers.GetValues("x-request-id").Single();
        Assert.Equal($"chatcmpl-{rid}", (string?)json["id"]);
        Assert.Equal("chat.completion", (string?)json["object"]);
        Assert.Equal("zai-org/GLM-5.3-Flash", (string?)json["model"]);
        Assert.Null(json["system_fingerprint"]);
        var message = json["choices"]![0]!["message"]!;
        Assert.Equal("Jeg slår vejret op.", (string?)message["content"]);
        Assert.Contains("Aarhus", (string?)message["reasoning"]);
        var call = message["tool_calls"]![0]!;
        Assert.Equal("get_weather", (string?)call["function"]!["name"]);
        Assert.Equal("tool_calls", (string?)json["choices"]![0]!["finish_reason"]);
        var usage = json["usage"]!;
        Assert.True((int)usage["completion_tokens_details"]!["reasoning_tokens"]! > 0);
        Assert.NotNull(usage["prompt_tokens_details"]!["cached_tokens"]);
        Assert.Equal("vejr", response.Headers.GetValues("x-hetzner-emulator-scenario").Single());
    }

    [Fact]
    public async Task Chat_plays_the_next_step_after_a_tool_result()
    {
        using var emu = new Emulator();
        var (_, first) = await emu.SendJson(Post("/v1/chat/completions", Chat("Hvordan er vejret?")));
        var callId = (string)first["choices"]![0]!["message"]!["tool_calls"]![0]!["id"]!;
        var body = new
        {
            model = "zai-org/GLM-5.3-Flash",
            messages = new object[]
            {
                new { role = "user", content = "Hvordan er vejret?" },
                new { role = "assistant", content = "Jeg slår vejret op.", tool_calls = new[] { new { id = callId, type = "function", function = new { name = "get_weather", arguments = "{\"city\":\"Aarhus\"}" } } } },
                new { role = "tool", tool_call_id = callId, content = "12 grader, overskyet" },
            },
        };
        var (_, second) = await emu.SendJson(Post("/v1/chat/completions", body));
        Assert.Equal("Det er 12 grader og overskyet i Aarhus.", (string?)second["choices"]![0]!["message"]!["content"]);
        Assert.Equal("stop", (string?)second["choices"]![0]!["finish_reason"]);
    }

    [Fact]
    public async Task Chat_stream_carries_running_usage_reasoning_deltas_and_a_final_usage_chunk()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Post("/v1/chat/completions", Chat("Hvordan er vejret?", stream: true)));
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        var events = Sse(body);
        Assert.Equal("[DONE]", events[^1].Data);
        var chunks = events.SkipLast(1).Select(e => JsonNode.Parse(e.Data)!).ToList();
        Assert.All(chunks, c => Assert.NotNull(c["usage"]));
        Assert.Equal("assistant", (string?)chunks[0]["choices"]![0]!["delta"]!["role"]);
        Assert.Contains(chunks, c => c["choices"]!.AsArray().Count > 0 && c["choices"]![0]!["delta"]!["reasoning"] is not null);
        var text = string.Concat(chunks.Where(c => c["choices"]!.AsArray().Count > 0)
            .Select(c => (string?)c["choices"]![0]!["delta"]!["content"] ?? ""));
        Assert.Equal("Jeg slår vejret op.", text);
        var last = chunks[^1];
        Assert.Empty(last["choices"]!.AsArray());
        Assert.NotNull(last["usage"]!["prompt_tokens_details"]!["cached_tokens"]);
        Assert.Equal("tool_calls", (string?)chunks[^2]["choices"]![0]!["finish_reason"]);
        Assert.All(chunks, c => Assert.Equal("zai-org/GLM-5.3-Flash", (string?)c["model"]));
    }

    [Fact]
    public async Task Fallback_names_hetzner_not_foundry()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("Noget helt andet")));
        var content = (string)json["choices"]![0]!["message"]!["content"]!;
        Assert.Contains("Hetzner emulator", content);
        Assert.DoesNotContain("Foundry", content);
        Assert.Contains("Noget helt andet", content);
    }

    [Fact]
    public async Task Directive_header_picks_a_scenario()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej"), headers: new Dictionary<string, string> { ["x-hetzner-sim"] = "echo" }));
        Assert.Equal("hej", (string?)json["choices"]![0]!["message"]!["content"]);
        var (missing, _) = await emu.Send(Post("/v1/chat/completions", Chat("hej"), headers: new Dictionary<string, string> { ["x-hetzner-sim"] = "nope" }));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Model_scenario_and_token_scenario_apply_without_a_header()
    {
        using var emu = new Emulator(new Aspire.Hosting.Hetzner.HetznerBehaviour(ModelScenarios: new Dictionary<string, string> { ["Aleph-Alpha/Kolibri-1"] = "echo" }),
            tokens: [new("tangkraft-dev", Key), new("tangkraft-echo", SecondKey, Scenario: "echo")]);
        var (_, kolibri) = await emu.SendJson(Post("/v1/chat/completions", Chat("abc", model: "Aleph-Alpha/Kolibri-1")));
        Assert.Equal("abc", (string?)kolibri["choices"]![0]!["message"]!["content"]);
        var (_, viaToken) = await emu.SendJson(Post("/v1/chat/completions", Chat("xyz"), bearer: SecondKey));
        Assert.Equal("xyz", (string?)viaToken["choices"]![0]!["message"]!["content"]);
    }

    [Fact]
    public async Task Scenario_error_step_is_served_once_in_hetzners_plain_text_form()
    {
        using var emu = new Emulator();
        var (failed, body) = await emu.Send(Post("/v1/chat/completions", Chat("fejl nu")));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal("inference error: Unavailable - upstream busy", body);
        var (_, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("fejl nu")));
        Assert.Equal("Nu virker det.", (string?)json["choices"]![0]!["message"]!["content"]);
    }

    [Fact]
    public async Task Max_tokens_over_65536_is_clamped_not_refused_and_a_small_limit_cuts_the_answer()
    {
        using var emu = new Emulator();
        var (ok, _) = await emu.Send(Post("/v1/chat/completions", Chat("Hvordan er vejret?", maxTokens: 70000)));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var (_, cut) = await emu.SendJson(Post("/v1/chat/completions", Chat("lang tekst", maxTokens: 5)));
        Assert.Equal("length", (string?)cut["choices"]![0]!["finish_reason"]);
        Assert.Equal(5, (int)cut["usage"]!["completion_tokens"]!);
        Assert.True(((string)cut["choices"]![0]!["message"]!["content"]!).Length <= 20);
    }

    [Fact]
    public async Task Responses_returns_a_reasoning_text_item_and_hetzners_usage_details()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/responses", new { model = "zai-org/GLM-5.3", input = "Hvordan er vejret?" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("resp_", (string?)json["id"]);
        Assert.Equal(21, ((string)json["id"]!).Length);
        Assert.Equal("response", (string?)json["object"]);
        Assert.Equal("zai-org/GLM-5.3", (string?)json["model"]);
        Assert.False(json.ContainsKey("store"));
        Assert.Null(json["previous_response_id"]);
        var output = json["output"]!.AsArray();
        Assert.Equal("reasoning", (string?)output[0]!["type"]);
        Assert.StartsWith("rs_", (string?)output[0]!["id"]);
        Assert.Equal("reasoning_text", (string?)output[0]!["content"]![0]!["type"]);
        Assert.Contains(output, i => (string?)i!["type"] == "function_call");
        var usage = json["usage"]!;
        Assert.NotNull(usage["input_tokens_details"]!["cached_tokens"]);
        Assert.NotNull(usage["output_tokens_details"]!["reasoning_tokens"]);
        Assert.Equal(0, (int)usage["output_tokens_details"]!["tool_output_tokens"]!);
    }

    [Fact]
    public async Task Responses_with_max_output_tokens_hit_is_incomplete()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Post("/v1/responses", new { model = "zai-org/GLM-5.3", input = "lang tekst", max_output_tokens = 4 }));
        Assert.Equal("incomplete", (string?)json["status"]);
        Assert.Equal("max_output_tokens", (string?)json["incomplete_details"]!["reason"]);
    }

    [Fact]
    public async Task Responses_stream_ends_with_completed()
    {
        using var emu = new Emulator();
        var (_, body) = await emu.Send(Post("/v1/responses", new { model = "zai-org/GLM-5.3", input = "Hvordan er vejret?", stream = true }));
        var events = Sse(body);
        Assert.Equal("response.created", events[0].Event);
        Assert.Contains(events, e => e.Event == "response.reasoning_text.delta");
        Assert.Contains(events, e => e.Event == "response.output_text.delta");
        Assert.Equal("response.completed", events[^1].Event);
        var sequence = events.Select(e => (int)JsonNode.Parse(e.Data)!["sequence_number"]!).ToList();
        Assert.Equal(Enumerable.Range(0, sequence.Count), sequence);
    }

    [Fact]
    public async Task Responses_refuses_background_previous_response_id_and_get()
    {
        using var emu = new Emulator();
        var (background, b1) = await emu.SendJson(Post("/v1/responses", new { model = "zai-org/GLM-5.3", input = "hej", background = true }));
        Assert.Equal(HttpStatusCode.BadRequest, background.StatusCode);
        Assert.Equal("background", (string?)b1["error"]!["param"]);
        Assert.Contains("VLLM_ENABLE_RESPONSES_API_STORE", (string?)b1["error"]!["message"]);
        Assert.Equal(400, (int)b1["error"]!["code"]!);

        var (previous, p1) = await emu.SendJson(Post("/v1/responses", new { model = "zai-org/GLM-5.3", input = "hej", previous_response_id = "resp_123" }));
        Assert.Equal(HttpStatusCode.NotFound, previous.StatusCode);
        Assert.Equal("Response with id 'resp_123' not found.", (string?)p1["error"]!["message"]);
        Assert.Equal("response_id", (string?)p1["error"]!["param"]);

        var get = new HttpRequestMessage(HttpMethod.Get, "/v1/responses/resp_123");
        get.Headers.Authorization = new("Bearer", Key);
        var (got, body) = await emu.Send(get);
        Assert.Equal(HttpStatusCode.NotFound, got.StatusCode);
        Assert.Equal("route not found", body);
    }

    [Fact]
    public async Task Embeddings_are_deterministic_unit_vectors_of_1024()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/embeddings", new { model = "baai/bge-m3", input = new[] { "hej", "farvel" } }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("embd-" + response.Headers.GetValues("x-request-id").Single(), (string?)json["id"]);
        Assert.Equal("BAAI/bge-m3", (string?)json["model"]);
        var a = json["data"]![0]!["embedding"]!.AsArray().Select(x => (double)x!).ToArray();
        var b = json["data"]![1]!["embedding"]!.AsArray().Select(x => (double)x!).ToArray();
        Assert.Equal(1024, a.Length);
        Assert.Equal(1.0, Math.Sqrt(a.Sum(x => x * x)), 3);
        Assert.NotEqual(a, b);
        Assert.Equal(0, (int)json["usage"]!["completion_tokens"]!);

        var (_, again) = await emu.SendJson(Post("/v1/embeddings", new { model = "BAAI/bge-m3", input = "hej" }));
        Assert.Equal(a, again["data"]![0]!["embedding"]!.AsArray().Select(x => (double)x!).ToArray());
    }

    [Fact]
    public async Task Embeddings_refuse_a_chat_model_and_chat_refuses_the_embedding_model()
    {
        using var emu = new Emulator();
        var (e, _) = await emu.Send(Post("/v1/embeddings", new { model = "zai-org/GLM-5.3", input = "hej" }));
        Assert.Equal(HttpStatusCode.BadRequest, e.StatusCode);
        var (c, _) = await emu.Send(Post("/v1/chat/completions", Chat("hej", model: "BAAI/bge-m3")));
        Assert.Equal(HttpStatusCode.BadRequest, c.StatusCode);
    }

    [Fact]
    public async Task Messages_from_kolibri_start_with_a_thinking_block_and_name_the_full_model()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/messages", new
        {
            model = "Aleph-Alpha/Kolibri-1", max_tokens = 500,
            messages = new[] { new { role = "user", content = "Hej Kolibri" } },
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("message", (string?)json["type"]);
        Assert.Equal("Aleph-Alpha/Kolibri-1", (string?)json["model"]);
        Assert.StartsWith("chatcmpl-", (string?)json["id"]);
        var content = json["content"]!.AsArray();
        Assert.Equal("thinking", (string?)content[0]!["type"]);
        Assert.Matches("^[0-9a-f]{32}$", (string)content[0]!["signature"]!);
        Assert.Equal("text", (string?)content[1]!["type"]);
        Assert.Equal("end_turn", (string?)json["stop_reason"]);
        Assert.NotNull(json["usage"]!["cache_read_input_tokens"]);
        Assert.NotNull(json["usage"]!["cache_creation_input_tokens"]);
    }

    [Fact]
    public async Task Messages_tool_use_and_tool_result_round_trip()
    {
        using var emu = new Emulator();
        var (_, first) = await emu.SendJson(Post("/v1/messages", new
        {
            model = "zai-org/GLM-5.3-Flash", max_tokens = 500,
            tools = new[] { new { name = "get_weather", input_schema = new { type = "object" } } },
            messages = new[] { new { role = "user", content = "Hvordan er vejret?" } },
        }));
        Assert.Equal("tool_use", (string?)first["stop_reason"]);
        var use = first["content"]!.AsArray().Single(b => (string?)b!["type"] == "tool_use")!;
        Assert.Equal("Aarhus", (string?)use["input"]!["city"]);

        var (_, second) = await emu.SendJson(Post("/v1/messages", new
        {
            model = "zai-org/GLM-5.3-Flash", max_tokens = 500,
            messages = new object[]
            {
                new { role = "user", content = "Hvordan er vejret?" },
                new { role = "assistant", content = new object[] { new { type = "text", text = "Jeg slår vejret op." }, new { type = "tool_use", id = (string)use["id"]!, name = "get_weather", input = new { city = "Aarhus" } } } },
                new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = (string)use["id"]!, content = "12 grader" } } },
            },
        }));
        Assert.Equal("Det er 12 grader og overskyet i Aarhus.", (string?)second["content"]!.AsArray().Single(b => (string?)b!["type"] == "text")!["text"]);
    }

    [Fact]
    public async Task Messages_stream_has_thinking_then_signature_then_text_and_no_ping()
    {
        using var emu = new Emulator();
        var (_, body) = await emu.Send(Post("/v1/messages", new
        {
            model = "Aleph-Alpha/Kolibri-1", max_tokens = 500, stream = true,
            messages = new[] { new { role = "user", content = "Hej" } },
        }));
        var events = Sse(body);
        Assert.Equal("message_start", events[0].Event);
        Assert.DoesNotContain(events, e => e.Event == "ping");
        var start = JsonNode.Parse(events[1].Data)!;
        Assert.Equal("thinking", (string?)start["content_block"]!["type"]);
        var deltas = events.Where(e => e.Event == "content_block_delta").Select(e => (string)JsonNode.Parse(e.Data)!["delta"]!["type"]!).ToList();
        Assert.True(deltas.IndexOf("signature_delta") < deltas.IndexOf("text_delta"));
        Assert.Equal("message_delta", events[^2].Event);
        Assert.Equal("message_stop", events[^1].Event);
    }

    [Fact]
    public async Task Messages_rejects_x_api_key_even_when_it_is_a_valid_key()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Post("/v1/messages", new
        {
            model = "Aleph-Alpha/Kolibri-1", max_tokens = 10, messages = new[] { new { role = "user", content = "Hej" } },
        }, bearer: null, headers: new Dictionary<string, string> { ["x-api-key"] = Key, ["anthropic-version"] = "2023-06-01" }));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthorized", body);
        Assert.Null(response.Content.Headers.ContentType);
    }

    [Fact]
    public async Task Count_tokens_answers_with_context_management()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Post("/v1/messages/count_tokens", new
        {
            model = "zai-org/GLM-5.3", messages = new[] { new { role = "user", content = "Hej" } },
        }));
        var count = (int)json["input_tokens"]!;
        Assert.True(count > 0);
        Assert.Equal(count, (int)json["context_management"]!["original_input_tokens"]!);
    }

    [Fact]
    public async Task Two_keys_with_the_same_opening_share_no_cache()
    {
        using var emu = new Emulator();
        var history = string.Concat(Enumerable.Repeat("Tangkraft historik. ", 200));
        await emu.Send(Post("/v1/chat/completions", Chat(history)));
        var (_, other) = await emu.SendJson(Post("/v1/chat/completions", Chat(history), bearer: SecondKey));
        Assert.Equal(0, (int)other["usage"]!["prompt_tokens_details"]!["cached_tokens"]!);
    }

    [Fact]
    public async Task Cached_tokens_grow_when_a_conversation_is_resent()
    {
        using var emu = new Emulator();
        var history = string.Concat(Enumerable.Repeat("Tangkraft historik. ", 200));
        var (_, first) = await emu.SendJson(Post("/v1/chat/completions", Chat(history)));
        Assert.Equal(0, (int)first["usage"]!["prompt_tokens_details"]!["cached_tokens"]!);
        var (_, second) = await emu.SendJson(Post("/v1/chat/completions", Chat(history)));
        Assert.True((int)second["usage"]!["prompt_tokens_details"]!["cached_tokens"]! > 0);
    }
}
