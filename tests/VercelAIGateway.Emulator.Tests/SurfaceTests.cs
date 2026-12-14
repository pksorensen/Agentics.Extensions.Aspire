using System.Net;
using System.Text.Json.Nodes;
using static VercelAIGateway.Emulator.Tests.Emulator;

namespace VercelAIGateway.Emulator.Tests;

/// <summary>The four inference surfaces and count_tokens, each in the shape measured from the real gateway on
/// 2026-12-13/14 (vercel-findings.md §3, vercel-live-measurements.md §2).</summary>
public sealed class SurfaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Chat_completion_carries_a_gen_id_the_billing_fields_and_a_system_fingerprint()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat()));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("^gen_01[0-9A-HJKMNP-TV-Z]{24}$", json["id"]!.GetValue<string>());
        Assert.Equal("chat.completion", json["object"]!.GetValue<string>());
        Assert.Equal("openai/gpt-5-mini", json["model"]!.GetValue<string>());
        Assert.StartsWith("fp_", json["system_fingerprint"]!.GetValue<string>());
        var choice = json["choices"]![0]!;
        Assert.Null(choice["logprobs"]);
        Assert.True(choice.AsObject().ContainsKey("logprobs"));
        Assert.Equal("stop", choice["finish_reason"]!.GetValue<string>());
        Assert.Equal("assistant", choice["message"]!["role"]!.GetValue<string>());
        Assert.Equal("azure", choice["message"]!["provider_metadata"]!["gateway"]!["routing"]!["resolvedProvider"]!.GetValue<string>());

        var usage = json["usage"]!.AsObject();
        foreach (var member in new[] { "prompt_tokens", "completion_tokens", "total_tokens", "cost", "is_byok", "prompt_tokens_details", "cost_details",
                     "completion_tokens_details", "cache_creation_input_tokens", "market_cost", "gateway_cost" })
            Assert.True(usage.ContainsKey(member), $"usage.{member}");
        Assert.False(usage["is_byok"]!.GetValue<bool>());
        Assert.True(usage["cost"]!.GetValue<double>() > 0);
        Assert.Null(usage["cost_details"]!["upstream_inference_cost"]);
        Assert.False(usage.ContainsKey("surcharge_cost"));   // only with attribution
    }

    [Fact]
    public async Task Chat_without_messages_is_a_400_naming_the_messages_param_ahead_of_the_rate_limit()
    {
        await using var e = await StartAsync();
        for (var i = 0; i < 7; i++)   // past the free tier's 5 a minute: validation comes first, as measured
        {
            var (response, json) = await e.SendJson(Post("/v1/chat/completions", new JsonObject { ["model"] = "openai/gpt-5-mini" }));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("Invalid input: expected array, received undefined", json["error"]!["message"]!.GetValue<string>());
            Assert.Equal("invalid_request_error", json["error"]!["type"]!.GetValue<string>());
            Assert.Equal("messages", json["error"]!["param"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Chat_stream_is_role_then_content_then_a_finish_chunk_with_usage_then_done_with_X_Generation_Id()
    {
        await using var e = await StartAsync();
        var (response, body) = await e.Send(Post("/v1/chat/completions", Chat(stream: true)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        var id = response.Headers.GetValues("X-Generation-Id").Single();
        var events = Sse(body);
        Assert.Equal("[DONE]", events[^1].Data);
        var chunks = events.SkipLast(1).Select(x => JsonNode.Parse(x.Data)!).ToList();
        Assert.All(chunks, c => Assert.Equal(id, c["id"]!.GetValue<string>()));
        Assert.All(chunks, c => Assert.True(c["choices"]![0]!.AsObject().ContainsKey("logprobs") && c.AsObject().ContainsKey("system_fingerprint")));
        Assert.Equal("assistant", chunks[0]["choices"]![0]!["delta"]!["role"]!.GetValue<string>());
        var text = string.Concat(chunks.Select(c => c["choices"]![0]!["delta"]!["content"]?.GetValue<string>()));
        Assert.Equal("Emulated reply from openai/gpt-5-mini.", text);
        Assert.Equal("stop", chunks[^1]["choices"]![0]!["finish_reason"]!.GetValue<string>());
        Assert.True(chunks[^1]["usage"]!["cost"]!.GetValue<double>() > 0);
    }

    [Fact]
    public async Task Responses_usage_carries_no_cost_and_the_stream_ends_in_response_completed()
    {
        await using var e = await StartAsync();
        var plain = await e.SendJson(Post("/v1/responses", new JsonObject { ["model"] = "openai/gpt-5-mini", ["input"] = "Sig hej." }));
        Assert.Equal(HttpStatusCode.OK, plain.Response.StatusCode);
        Assert.Equal("completed", plain.Json["status"]!.GetValue<string>());
        var usage = plain.Json["usage"]!.AsObject();
        Assert.Equal(["input_tokens", "output_tokens", "total_tokens", "input_tokens_details", "output_tokens_details"], usage.Select(p => p.Key));
        Assert.Equal("output_text", plain.Json["output"]![0]!["content"]![0]!["type"]!.GetValue<string>());

        var (_, body) = await e.Send(Post("/v1/responses", new JsonObject { ["model"] = "openai/gpt-5-mini", ["input"] = "Sig hej.", ["stream"] = true }));
        var names = Sse(body).Select(x => x.Event).ToList();
        Assert.Equal(["response.created", "response.in_progress", "response.output_item.added", "response.content_part.added"], names.Take(4));
        Assert.Contains("response.output_text.delta", names);
        Assert.Equal("response.completed", names[^1]);
        var completed = JsonNode.Parse(Sse(body)[^1].Data)!;
        Assert.Equal("gpt-5-mini", completed["response"]!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Previous_response_id_is_accepted_and_not_recalled()
    {
        await using var e = await StartAsync();
        var first = await e.SendJson(Post("/v1/responses", new JsonObject { ["model"] = "openai/gpt-5-mini", ["input"] = "Husk ordet Tangkraft." }));
        var second = await e.SendJson(Post("/v1/responses", new JsonObject
        {
            ["model"] = "openai/gpt-5-mini", ["input"] = "Hvilket ord?", ["previous_response_id"] = first.Json["id"]!.GetValue<string>(),
        }));
        Assert.Equal(HttpStatusCode.OK, second.Response.StatusCode);
        Assert.DoesNotContain("Tangkraft", second.Json["output"]!.ToJsonString());
    }

    [Fact]
    public async Task Messages_takes_x_api_key_and_reports_input_and_output_tokens_only()
    {
        await using var e = await StartAsync();
        var request = Post("/v1/messages", new JsonObject
        {
            ["model"] = "openai/gpt-5-mini", ["max_tokens"] = 64,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hallo" }),
        }, bearer: null, headers: new Dictionary<string, string> { ["x-api-key"] = Key, ["anthropic-version"] = "2023-06-01" });
        var (response, json) = await e.SendJson(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("message", json["type"]!.GetValue<string>());
        Assert.Equal("end_turn", json["stop_reason"]!.GetValue<string>());
        Assert.Equal(["input_tokens", "output_tokens"], json["usage"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task Messages_stream_runs_message_start_blocks_message_delta_message_stop()
    {
        await using var e = await StartAsync();
        var (_, body) = await e.Send(Post("/v1/messages", new JsonObject
        {
            ["model"] = "openai/gpt-5-mini", ["max_tokens"] = 64, ["stream"] = true,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hallo" }),
        }));
        var events = Sse(body);
        var names = events.Select(x => x.Event).Distinct().ToList();
        Assert.Equal(["message_start", "content_block_start", "content_block_delta", "content_block_stop", "message_delta", "message_stop"], names);
        var start = JsonNode.Parse(events[0].Data)!["message"]!;
        Assert.Null(start["stop_reason"]);
        Assert.Equal(0, start["usage"]!["input_tokens"]!.GetValue<int>());
        var delta = JsonNode.Parse(events.Single(x => x.Event == "message_delta").Data)!;
        Assert.Equal("end_turn", delta["delta"]!["stop_reason"]!.GetValue<string>());
        Assert.True(delta["delta"]!.AsObject().ContainsKey("stop_sequence"));
        Assert.True(delta["usage"]!["input_tokens"]!.GetValue<int>() > 0);
    }

    [Fact]
    public async Task Count_tokens_answers_input_tokens_without_billing()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/messages/count_tokens", new JsonObject
        {
            ["model"] = "openai/gpt-5-mini", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hallo verden" }),
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(json["input_tokens"]!.GetValue<long>() > 0);
        Assert.Equal(0m, e.State.TotalUsed);
    }

    [Fact]
    public async Task Embeddings_usage_is_prompt_and_total_tokens_only()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/embeddings", new JsonObject { ["model"] = "mistral/mistral-embed", ["input"] = new JsonArray("Tangkraft", "Havnen") }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, json["data"]!.AsArray().Count);
        Assert.Equal(1024, json["data"]![0]!["embedding"]!.AsArray().Count);
        Assert.Equal(["prompt_tokens", "total_tokens"], json["usage"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task A_language_model_on_the_embeddings_route_is_a_400()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/embeddings", new JsonObject { ["model"] = "openai/gpt-5-mini", ["input"] = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request_error", json["error"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_wrong_key_is_401_authentication_error_in_the_gateway_error_shape()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat(), bearer: "vck_nope"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("authentication_error", json["error"]!["type"]!.GetValue<string>());
        Assert.True(json["error"]!.AsObject().ContainsKey("param"));
        Assert.Empty(e.State.Generations);
    }

    [Fact]
    public async Task An_unknown_model_is_404_model_not_found()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat(model: "tangkraft/none")));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("model_not_found", json["error"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gateway_headers_are_on_every_answer_including_errors()
    {
        await using var e = await StartAsync();
        foreach (var request in new[] { Post("/v1/chat/completions", Chat()), Post("/v1/chat/completions", Chat(), bearer: "x"), Get("/v1/models", null) })
        {
            var (response, _) = await e.Send(request);
            Assert.Equal("Vercel", response.Headers.Server.ToString());
            Assert.StartsWith("fra1::", response.Headers.GetValues("x-vercel-id").Single());
            Assert.Equal("MISS", response.Headers.GetValues("x-vercel-cache").Single());
            Assert.Equal(request.RequestUri!.AbsolutePath, response.Headers.GetValues("x-matched-path").Single());
            Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Contains("ai-reporting-user", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
            Assert.Contains("retry-after", response.Headers.GetValues("Access-Control-Expose-Headers").Single());
            Assert.StartsWith("max-age=63072000", response.Headers.GetValues("Strict-Transport-Security").Single());
        }
    }
}
