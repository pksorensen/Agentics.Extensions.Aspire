using System.Net;
using System.Text.Json.Nodes;
using static OpenAIOrganization.Emulator.Tests.Emulator;

namespace OpenAIOrganization.Emulator.Tests;

/// <summary>The data plane, one test per measured behaviour (openai-live-measurements.md, 2026-12-13).</summary>
public sealed class DataPlaneTests
{
    [Fact]
    public async Task Chat_answer_names_the_requested_model_not_a_dated_snapshot()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("Hej fra Tangkraft")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("gpt-6.1-terra", (string?)json["model"]);
        Assert.Equal("chat.completion", (string?)json["object"]);
        var message = json["choices"]![0]!["message"]!.AsObject();
        Assert.Equal("assistant", (string?)message["role"]);
        Assert.Null(message["refusal"]);
        Assert.Empty(message["annotations"]!.AsArray());
        Assert.Contains("Hej fra Tangkraft", (string?)message["content"]);
    }

    [Fact]
    public async Task Chat_usage_counts_reasoning_inside_completion_tokens_with_every_detail_field()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("one two three")));
        var usage = json["usage"]!.AsObject();
        var reasoning = (long)usage["completion_tokens_details"]!["reasoning_tokens"]!;
        Assert.True(reasoning > 0);
        Assert.True((long)usage["completion_tokens"]! > reasoning);
        Assert.Equal((long)usage["prompt_tokens"]! + (long)usage["completion_tokens"]!, (long)usage["total_tokens"]!);
        foreach (var f in new[] { "cached_tokens", "cache_write_tokens", "audio_tokens" }) Assert.NotNull(usage["prompt_tokens_details"]![f]);
        foreach (var f in new[] { "reasoning_tokens", "audio_tokens", "accepted_prediction_tokens", "rejected_prediction_tokens" }) Assert.NotNull(usage["completion_tokens_details"]![f]);
    }

    [Fact]
    public async Task Max_tokens_on_a_gpt_6_model_is_400_unsupported_parameter()
    {
        using var emu = new Emulator();
        var body = Chat("hej");
        body["max_tokens"] = 50;
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = Error(json);
        Assert.Equal("unsupported_parameter", (string?)error["code"]);
        Assert.Equal("max_tokens", (string?)error["param"]);
        Assert.Equal("invalid_request_error", (string?)error["type"]);
        Assert.Equal("Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.", (string?)error["message"]);
    }

    [Fact]
    public async Task Max_completion_tokens_is_accepted_and_a_cut_answer_finishes_with_length()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("a long prompt about wind farms", maxCompletionTokens: 10)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("length", (string?)json["choices"]![0]!["finish_reason"]);
        Assert.True((long)json["usage"]!["completion_tokens"]! <= 10);
    }

    [Fact]
    public async Task Chat_stream_names_the_model_in_every_chunk_and_ends_with_a_usage_chunk_without_choices()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Post("/v1/chat/completions", Chat("stream this please", stream: true)));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var events = Sse(body);
        Assert.Equal("[DONE]", events[^1].Data);
        var chunks = events.SkipLast(1).Select(e => JsonNode.Parse(e.Data)!.AsObject()).ToList();
        Assert.All(chunks, c =>
        {
            Assert.Equal("gpt-6.1-terra", (string?)c["model"]);
            Assert.Equal("chat.completion.chunk", (string?)c["object"]);
            Assert.NotNull(c["obfuscation"]);
            Assert.True(c.ContainsKey("usage"));
        });
        var first = chunks[0]["choices"]![0]!["delta"]!.AsObject();
        Assert.Equal("assistant", (string?)first["role"]);
        Assert.Equal("", (string?)first["content"]);
        Assert.True(first.ContainsKey("refusal"));
        var last = chunks[^1];
        Assert.Empty(last["choices"]!.AsArray());
        Assert.True((long)last["usage"]!["total_tokens"]! > 0);
        Assert.All(chunks.SkipLast(1), c => Assert.Null(c["usage"]));
    }

    [Theory]
    [InlineData("gpt-5")]
    [InlineData("gpt-5-mini")]
    public async Task Retired_model_is_404_model_not_found_deprecated(string model)
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej", model)));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = Error(json);
        Assert.Equal("model_not_found", (string?)error["code"]);
        Assert.Equal($"The model `{model}` has been deprecated, learn more here: https://platform.openai.com/docs/deprecations", (string?)error["message"]);
    }

    [Fact]
    public async Task Unknown_model_is_404_model_not_found()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej", "gpt-9-imaginary")));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("model_not_found", (string?)Error(json)["code"]);
    }

    [Fact]
    public async Task Models_lists_the_current_models_and_not_the_retired_ones()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Request(HttpMethod.Get, "/v1/models"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = json["data"]!.AsArray().Select(m => (string)m!["id"]!).ToList();
        Assert.Equal(["gpt-6.1-terra", "gpt-6.2-sol", "text-embedding-3-small"], ids);
    }

    [Fact]
    public async Task Responses_usage_has_input_and_output_details_and_status_completed()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/responses", new { model = "gpt-6.2-sol", input = "Hvad er vindstyrken?" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("completed", (string?)json["status"]);
        Assert.Equal("gpt-6.2-sol", (string?)json["model"]);
        var usage = json["usage"]!.AsObject();
        Assert.NotNull(usage["input_tokens_details"]!["cache_write_tokens_details"]!["ttl_12h_tokens"]);
        Assert.NotNull(usage["input_tokens_details"]!["cache_write_tokens_details"]!["ttl_30m_tokens"]);
        Assert.True((long)usage["output_tokens_details"]!["reasoning_tokens"]! > 0);
        Assert.Equal((long)usage["input_tokens"]! + (long)usage["output_tokens"]!, (long)usage["total_tokens"]!);
        var message = json["output"]!.AsArray().Single(o => (string?)o!["type"] == "message")!;
        Assert.Contains("vindstyrken", (string?)message["content"]![0]!["text"]);
    }

    [Fact]
    public async Task Responses_stream_ends_with_response_completed_carrying_the_usage()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Post("/v1/responses", new { model = "gpt-6.1-terra", input = "stream", stream = true }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = Sse(body);
        Assert.Equal("response.created", events[0].Event);
        Assert.Contains(events, e => e.Event == "response.output_text.delta");
        var done = JsonNode.Parse(events[^1].Data)!;
        Assert.Equal("response.completed", events[^1].Event);
        Assert.True((long)done["response"]!["usage"]!["total_tokens"]! > 0);
        var sequence = events.Select(e => (int)JsonNode.Parse(e.Data)!["sequence_number"]!).ToList();
        Assert.Equal(Enumerable.Range(0, events.Count), sequence);
    }

    [Fact]
    public async Task Embeddings_have_1536_dimensions_and_prompt_token_usage()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/embeddings", new { model = "text-embedding-3-small", input = new[] { "vind", "sol og vind" } }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, json["data"]!.AsArray().Count);
        Assert.Equal(1536, json["data"]![0]!["embedding"]!.AsArray().Count);
        Assert.Equal((long)json["usage"]!["prompt_tokens"]!, (long)json["usage"]!["total_tokens"]!);
        Assert.Equal(4, (long)json["usage"]!["prompt_tokens"]!);

        var (_, shorter) = await emu.SendJson(Post("/v1/embeddings", new { model = "text-embedding-3-small", input = "vind", dimensions = 256, encoding_format = "base64" }));
        Assert.Equal(256 * 4, Convert.FromBase64String((string)shorter["data"]![0]!["embedding"]!).Length);
    }

    [Fact]
    public async Task Admin_key_on_the_data_plane_is_403_with_error_as_a_plain_string()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Request(HttpMethod.Get, "/v1/models", bearer: AdminKey));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.StartsWith("You have insufficient permissions for this operation. Missing scopes: api.model.read.", (string?)json["error"]);
    }

    [Fact]
    public async Task Deleted_key_is_refused_at_once_invalid_api_key_on_models_and_token_invalidated_on_chat()
    {
        using var emu = new Emulator();
        var (_, keyId, key) = await emu.ServiceAccount();
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), key))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Admin(HttpMethod.Delete, $"/projects/{ProjectId}/api_keys/{keyId}"))).Response.StatusCode);

        var (models, modelsJson) = await emu.SendJson(Request(HttpMethod.Get, "/v1/models", bearer: key));
        Assert.Equal(HttpStatusCode.Unauthorized, models.StatusCode);
        var error = Error(modelsJson);
        Assert.Equal("invalid_api_key", (string?)error["code"]);
        Assert.DoesNotContain(key, (string?)error["message"]);
        Assert.Contains(key[..8] + "*********" + key[^4..], (string?)error["message"]);

        var (chat, chatJson) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej"), key));
        Assert.Equal(HttpStatusCode.Unauthorized, chat.StatusCode);
        Assert.Equal("token_invalidated", (string?)chatJson["error"]!["code"]);
        Assert.Null(chatJson["error"]!["type"]);
        Assert.Equal("Your API key has been invalidated.", (string?)chatJson["error"]!["message"]);
        Assert.Equal(401, (int)chatJson["status"]!);
    }

    [Fact]
    public async Task New_service_account_key_works_at_once()
    {
        using var emu = new Emulator();
        var (_, _, key) = await emu.ServiceAccount();
        var (response, _) = await emu.Send(Post("/v1/chat/completions", Chat("hej"), key));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_key_is_401_invalid_api_key()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej"), "sk-proj-NotAKeyAtAll00000000000000000"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_api_key", (string?)Error(json)["code"]);
    }

    [Fact]
    public async Task Spend_limit_reached_is_429_insufficient_quota_an_unmeasured_answer()
    {
        // Enforcement was never observed live: this is the emulator's documented choice, not OpenAI's measured one.
        using var emu = new Emulator(spendLimitCents: 1);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
        var keyId = emu.State.Projects[ProjectId].Keys.Values.Single().Id;
        var (injected, _) = await emu.Send(Post("/_emulator/usage", new { keyId, model = "gpt-6.1-terra", input = 10_000, output = 0 }, bearer: null));
        Assert.Equal(HttpStatusCode.OK, injected.StatusCode);

        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej")));
        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        var error = Error(json);
        Assert.Equal("insufficient_quota", (string?)error["code"]);
        Assert.Equal("insufficient_quota", (string?)error["type"]);

        // Next month the key works again.
        emu.Time.Advance(TimeSpan.FromDays(20));
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
    }

    [Fact]
    public async Task Organisation_out_of_credit_is_429_insufficient_quota()
    {
        using var emu = new Emulator(new Aspire.Hosting.OpenAIOrganization.Emulator.OpenAIBehaviour(CreditUsd: 0m));
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej")));
        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Equal("insufficient_quota", (string?)Error(json)["code"]);
    }

    [Fact]
    public async Task Requests_past_the_project_rate_limit_are_429_rate_limit_exceeded_with_retry_after()
    {
        using var emu = new Emulator();
        var (set, setJson) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/rate_limits/rl-gpt-6.1-terra", new { max_requests_per_1_minute = 1 }));
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal(1, (int)setJson["max_requests_per_1_minute"]!);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej")));
        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Equal("rate_limit_exceeded", (string?)Error(json)["code"]);
        Assert.NotNull(response.Headers.RetryAfter);
        emu.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
    }

    [Fact]
    public async Task Unknown_route_is_404_invalid_url_with_a_null_code()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Post("/v1/messages", new { model = "gpt-6.1-terra" }));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = Error(json);
        Assert.Null(error["code"]);
        Assert.Equal("Invalid URL (POST /v1/messages)", (string?)error["message"]);
    }
}
