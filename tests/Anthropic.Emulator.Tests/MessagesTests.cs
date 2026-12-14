using System.Text.Json.Nodes;

namespace Anthropic.Emulator.Tests;

/// <summary>The Messages API, count_tokens and models, one test per measured behaviour.</summary>
public sealed class MessagesTests
{
    [Fact]
    public async Task Messages_answers_deterministically_with_usage_and_the_organization_header()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Messages(Emulator.Message("Hej fra Tangkraft")));
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("message", (string?)json["type"]);
        Assert.StartsWith("msg_01", (string?)json["id"]);
        Assert.Equal("claude-haiku-5-5", (string?)json["model"]);
        Assert.Equal("You said: Hej fra Tangkraft", (string?)json["content"]![0]!["text"]);
        Assert.Equal("end_turn", (string?)json["stop_reason"]);
        Assert.True((long)json["usage"]!["input_tokens"]! > 0);
        Assert.True((long)json["usage"]!["output_tokens"]! > 0);
        Assert.Equal(0, (long)json["usage"]!["cache_read_input_tokens"]!);
        Assert.NotNull(json["usage"]!["cache_creation"]);
        Assert.StartsWith("req_01", response.Headers.GetValues("request-id").Single());
        Assert.True(response.Headers.Contains("anthropic-organization-id"));
        Assert.True(response.Headers.Contains("anthropic-ratelimit-requests-limit"));

        var (_, again) = await emu.SendJson(emu.Messages(Emulator.Message("Hej fra Tangkraft")));
        Assert.Equal((string?)json["content"]![0]!["text"], (string?)again["content"]![0]!["text"]);
        Assert.Equal((long)json["usage"]!["input_tokens"]!, (long)again["usage"]!["input_tokens"]!);
    }

    [Fact]
    public async Task Streamed_messages_arrive_in_the_measured_event_order_with_usage_in_message_delta()
    {
        using var emu = new Emulator(new Aspire.Hosting.AnthropicOrganization.AnthropicBehaviour(ChunkSize: 5));
        var (response, body) = await emu.Send(emu.Messages(Emulator.Message("one two three four", stream: true)));
        Assert.Equal(200, (int)response.StatusCode);
        Assert.StartsWith("text/event-stream", response.Content.Headers.ContentType!.ToString());
        var events = Emulator.Sse(body).Where(e => e.Event != "ping").ToList();
        var names = events.Select(e => e.Event).Distinct().ToList();
        Assert.Equal(["message_start", "content_block_start", "content_block_delta", "content_block_stop", "message_delta", "message_stop"], names);
        Assert.True(events.Count(e => e.Event == "content_block_delta") > 1);
        var text = string.Concat(events.Where(e => e.Event == "content_block_delta").Select(e => (string)JsonNode.Parse(e.Data)!["delta"]!["text"]!));
        Assert.Equal("You said: one two three four", text);
        var delta = JsonNode.Parse(events.Single(e => e.Event == "message_delta").Data)!;
        Assert.Equal("end_turn", (string?)delta["delta"]!["stop_reason"]);
        Assert.True((long)delta["usage"]!["output_tokens"]! > 0);
        Assert.True((long)delta["usage"]!["input_tokens"]! > 0);
    }

    [Fact]
    public async Task Max_tokens_cuts_the_reply_with_stop_reason_max_tokens()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(emu.Messages(Emulator.Message("a long sentence that will not fit in two tokens", maxTokens: 2)));
        Assert.Equal("max_tokens", (string?)json["stop_reason"]);
        Assert.Equal(2, (long)json["usage"]!["output_tokens"]!);
    }

    [Fact]
    public async Task Unknown_model_is_404_not_found_error_naming_the_model()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Messages(Emulator.Message("hi", model: "claude-imaginary-9")));
        Emulator.AssertError(response, json, 404, "not_found_error", "model: claude-imaginary-9");
    }

    [Fact]
    public async Task An_unknown_top_level_field_is_refused_by_name()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Messages(new
        {
            model = "claude-haiku-5-5", max_tokens = 10, messages = new[] { new { role = "user", content = "hi" } }, colour = "orange",
        }));
        Emulator.AssertError(response, json, 400, "invalid_request_error", "colour: Extra inputs are not permitted");
    }

    [Fact]
    public async Task Max_tokens_is_required()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Messages(new { model = "claude-haiku-5-5", messages = new[] { new { role = "user", content = "hi" } } }));
        Emulator.AssertError(response, json, 400, "invalid_request_error", "max_tokens");
    }

    [Fact]
    public async Task Count_tokens_counts_input_and_refuses_stream()
    {
        using var emu = new Emulator();
        var count = Emulator.Request(HttpMethod.Post, "/v1/messages/count_tokens",
            new { model = "claude-haiku-5-5", messages = new[] { new { role = "user", content = "Hej fra Tangkraft" } } }, emu.Key);
        var (response, json) = await emu.SendJson(count);
        Assert.Equal(200, (int)response.StatusCode);
        var (_, message) = await emu.SendJson(emu.Messages(Emulator.Message("Hej fra Tangkraft")));
        Assert.Equal((long)message["usage"]!["input_tokens"]!, (long)json["input_tokens"]!);

        var streamed = Emulator.Request(HttpMethod.Post, "/v1/messages/count_tokens",
            new { model = "claude-haiku-5-5", stream = true, messages = new[] { new { role = "user", content = "hi" } } }, emu.Key);
        var (refused, error) = await emu.SendJson(streamed);
        Emulator.AssertError(refused, error, 400, "invalid_request_error", "stream: Extra inputs are not permitted");
        Assert.Single(emu.State.Ledger);
    }

    [Fact]
    public async Task Anthropic_version_header_is_required()
    {
        using var emu = new Emulator();
        var request = Emulator.Request(HttpMethod.Post, "/v1/messages", Emulator.Message("hi"), emu.Key, version: false);
        var (response, json) = await emu.SendJson(request);
        Emulator.AssertError(response, json, 400, "invalid_request_error", "anthropic-version");
    }

    [Fact]
    public async Task Models_lists_the_seeded_catalogue_with_after_id_paging()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/v1/models?limit=2", key: emu.Key));
        Assert.Equal(200, (int)response.StatusCode);
        var ids = json["data"]!.AsArray().Select(m => (string)m!["id"]!).ToList();
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5"], ids);
        Assert.True((bool)json["has_more"]!);
        var (_, next) = await emu.SendJson(Emulator.Request(HttpMethod.Get, $"/v1/models?limit=1000&after_id={json["last_id"]}", key: emu.Key));
        Assert.Contains("claude-haiku-5-5", next["data"]!.AsArray().Select(m => (string)m!["id"]!));
        Assert.False((bool)next["has_more"]!);
        Assert.Equal("model", (string?)next["data"]![0]!["type"]);
    }

    [Fact]
    public async Task Chat_completions_answers_openai_shaped_and_names_x_request_id()
    {
        using var emu = new Emulator();
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
            {
                model = "claude-haiku-5-5",
                messages = new object[] { new { role = "system", content = "Be brief." }, new { role = "user", content = "Hej" } },
            }), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", emu.Key);
        var (response, json) = await emu.SendJson(request);
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("chat.completion", (string?)json["object"]);
        Assert.Equal("You said: Hej", (string?)json["choices"]![0]!["message"]!["content"]);
        Assert.Equal("stop", (string?)json["choices"]![0]!["finish_reason"]);
        Assert.True((long)json["usage"]!["prompt_tokens"]! > 0);
        Assert.True(response.Headers.Contains("x-request-id"));
    }

    [Fact]
    public async Task Chat_completions_sends_the_six_openai_named_rate_limit_headers_and_no_anthropic_ones()
    {
        using var emu = new Emulator();
        var request = Emulator.Request(HttpMethod.Post, "/v1/chat/completions",
            new { model = "claude-haiku-5-5", messages = new[] { new { role = "user", content = "Hej" } } }, emu.Key, version: false);
        var (response, _) = await emu.Send(request);
        Assert.Equal(200, (int)response.StatusCode);
        foreach (var kind in new[] { "limit", "remaining", "reset" })
            foreach (var what in new[] { "requests", "tokens" })
                Assert.True(response.Headers.Contains($"x-ratelimit-{kind}-{what}"), $"x-ratelimit-{kind}-{what}");
        Assert.Equal(6, response.Headers.Count(h => h.Key.StartsWith("x-ratelimit-", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(response.Headers, h => h.Key.StartsWith("anthropic-ratelimit-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Chat_completions_streams_with_an_include_usage_chunk_and_done()
    {
        using var emu = new Emulator();
        var request = Emulator.Request(HttpMethod.Post, "/v1/chat/completions", new
        {
            model = "claude-haiku-5-5", stream = true, stream_options = new { include_usage = true },
            messages = new[] { new { role = "user", content = "Hej" } },
        }, emu.Key, version: false);
        var (_, body) = await emu.Send(request);
        var events = Emulator.Sse(body);
        Assert.Equal("[DONE]", events[^1].Data);
        var usage = JsonNode.Parse(events[^2].Data)!;
        Assert.Empty(usage["choices"]!.AsArray());
        Assert.True((long)usage["usage"]!["completion_tokens"]! > 0);
    }

    [Fact]
    public async Task Chat_completions_refuses_n_above_one_and_get()
    {
        using var emu = new Emulator();
        var many = Emulator.Request(HttpMethod.Post, "/v1/chat/completions",
            new { model = "claude-haiku-5-5", n = 2, messages = new[] { new { role = "user", content = "Hej" } } }, emu.Key, version: false);
        var (response, json) = await emu.SendJson(many);
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Equal("invalid_request_error", (string?)json["error"]!["type"]);
        var (get, _) = await emu.Send(Emulator.Request(HttpMethod.Get, "/v1/chat/completions", key: emu.Key));
        Assert.Equal(405, (int)get.StatusCode);
    }

    [Fact]
    public async Task Responses_api_does_not_exist()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Emulator.Request(HttpMethod.Post, "/v1/responses", new { model = "claude-haiku-5-5", input = "hi" }, emu.Key));
        Emulator.AssertError(response, json, 404, "not_found_error");
    }

    [Fact]
    public async Task Spent_credit_is_402_billing_error_for_every_key()
    {
        using var emu = new Emulator(new Aspire.Hosting.AnthropicOrganization.AnthropicBehaviour(CreditBalanceCents: 0));
        var (response, json) = await emu.SendJson(emu.Messages(Emulator.Message("hi")));
        Emulator.AssertError(response, json, 402, "billing_error", "credit balance");
        var (other, otherJson) = await emu.SendJson(emu.Messages(Emulator.Message("hi"), emu.SecondKey));
        Emulator.AssertError(other, otherJson, 402, "billing_error");
    }

    [Fact]
    public async Task An_injected_fault_answers_once_with_the_anthropic_envelope()
    {
        using var emu = new Emulator();
        emu.State.AddFault(new Aspire.Hosting.AnthropicOrganization.Emulator.AnthropicFault(529, Path: "/v1/messages", RetryAfterSeconds: 3));
        var (response, json) = await emu.SendJson(emu.Messages(Emulator.Message("hi")));
        Emulator.AssertError(response, json, 529, "overloaded_error");
        Assert.Equal("3", response.Headers.GetValues("retry-after").Single());
        var (ok, _) = await emu.Send(emu.Messages(Emulator.Message("hi")));
        Assert.Equal(200, (int)ok.StatusCode);
    }
}
