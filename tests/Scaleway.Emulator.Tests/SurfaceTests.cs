using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.Scaleway;
using Aspire.Hosting.Scaleway.Emulator;

namespace Scaleway.Emulator.Tests;

/// <summary>The emulator's Generative APIs surface. The authentication answers are the ones measured against
/// api.scaleway.ai on 2026-12-14, byte for byte; the rest follows Scaleway's documentation.</summary>
public sealed class SurfaceTests
{
    // Measured, byte for byte.
    private const string Missing = """{"error":{"code":401,"message":"missing 'Authorization' header","type":"unauthorized","param":""}}""";
    private const string Forbidden = """{"error":{"code":403,"message":"insufficient permissions to access the resource","type":"forbidden","param":""}}""";

    private static void AssertServiceHeaders(HttpResponseMessage response)
    {
        Assert.Equal("envoy", string.Join(",", response.Headers.Server.Select(s => s.ToString())));
        Assert.True(Guid.TryParse(response.Headers.GetValues("x-request-id").Single(), out _));
    }

    [Fact]
    public async Task Authentication_answers_as_measured_on_every_route()
    {
        await using var e = await Emulator.StartAsync();
        foreach (var path in new[] { "/v1/models", $"/{Emulator.Project}/v1/models", "/v1/nothing-here" })
        {
            var (none, noneBody) = await e.Send(Emulator.Get(path, bearer: null));
            Assert.Equal((HttpStatusCode.Unauthorized, Missing), (none.StatusCode, noneBody));
            AssertServiceHeaders(none);
            var (bad, badBody) = await e.Send(Emulator.Get(path, bearer: Guid.NewGuid().ToString()));
            Assert.Equal((HttpStatusCode.Forbidden, Forbidden), (bad.StatusCode, badBody));
            AssertServiceHeaders(bad);
            Assert.False(bad.Headers.Contains("x-ratelimit-limit-requests"));
        }
        // The access key is not the bearer: only the secret key is.
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Get("/v1/models", bearer: Emulator.AccessKey))).Response.StatusCode);
        // A Project the key cannot use answers like a bad key.
        var (other, otherBody) = await e.Send(Emulator.Post($"/{Guid.NewGuid()}/v1/chat/completions", Emulator.Chat()));
        Assert.Equal((HttpStatusCode.Forbidden, Forbidden), (other.StatusCode, otherBody));
        // A revoked key, too.
        Assert.True(e.State.SetKey("tangkraft-dev", revoked: true, resetUsage: false));
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
        // An unknown route with a good key: documented 404.
        Assert.Equal(HttpStatusCode.NotFound, (await e.Send(Emulator.Get("/v1/nothing-here", bearer: Emulator.SecondKey))).Response.StatusCode);
    }

    [Fact]
    public async Task Models_list_the_serverless_catalogue_on_both_paths()
    {
        await using var e = await Emulator.StartAsync();
        foreach (var path in new[] { "/v1/models", $"/{Emulator.Project}/v1/models" })
        {
            var (response, json) = await e.SendJson(Emulator.Get(path));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var ids = json["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
            Assert.Contains("mistral-small-3.2-24b-instruct-2506", ids);
            Assert.Contains("bge-multilingual-gemma2", ids);
            Assert.All(json["data"]!.AsArray(), m => Assert.Equal("scaleway", m!["owned_by"]!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task Chat_responses_and_embeddings_answer_with_usage_and_the_rate_limit_headers()
    {
        await using var e = await Emulator.StartAsync();
        var (chat, chatJson) = await e.SendJson(Emulator.Post($"/{Emulator.Project}/v1/chat/completions", Emulator.Chat()));
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        AssertServiceHeaders(chat);
        Assert.Equal("Emulated reply from mistral-small-3.2-24b-instruct-2506.", chatJson["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.True(chatJson["usage"]!["total_tokens"]!.GetValue<long>() > 0);
        Assert.Equal("600", chat.Headers.GetValues("x-ratelimit-limit-requests").Single());
        Assert.Equal("1000000", chat.Headers.GetValues("x-ratelimit-limit-tokens").Single());

        var (stream, streamBody) = await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(stream: true)));
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType!.MediaType);
        var events = Emulator.Sse(streamBody);
        Assert.Equal("[DONE]", events[^1].Data);
        Assert.NotNull(JsonNode.Parse(events[^2].Data)!["usage"]);

        var (responses, responsesJson) = await e.SendJson(Emulator.Post("/v1/responses", new JsonObject { ["model"] = "gpt-oss-120b", ["input"] = "Sig hej." }));
        Assert.Equal(HttpStatusCode.OK, responses.StatusCode);
        Assert.Equal(("response", "completed", false), (responsesJson["object"]!.GetValue<string>(), responsesJson["status"]!.GetValue<string>(), responsesJson["store"]!.GetValue<bool>()));
        var (_, responsesStream) = await e.Send(Emulator.Post("/v1/responses", new JsonObject { ["model"] = "gpt-oss-120b", ["input"] = "Sig hej.", ["stream"] = true }));
        Assert.Equal("response.completed", Emulator.Sse(responsesStream)[^1].Event);

        var (embed, embedJson) = await e.SendJson(Emulator.Post("/v1/embeddings", new JsonObject { ["model"] = "bge-multilingual-gemma2", ["input"] = new JsonArray("a", "b") }));
        Assert.Equal(HttpStatusCode.OK, embed.StatusCode);
        Assert.Equal(2, embedJson["data"]!.AsArray().Count);
        Assert.Equal(3584, embedJson["data"]![0]!["embedding"]!.AsArray().Count);

        var seen = e.State.Requests.Last();
        Assert.Equal(("/v1/embeddings", "tangkraft-dev", 200), (seen.Path, seen.KeyName, seen.Status));
        Assert.DoesNotContain("authorization", seen.Headers.Keys);
        Assert.Equal(Emulator.Project, e.State.Requests.First().ProjectInPath);
    }

    [Fact]
    public async Task Model_and_route_errors_are_422_in_the_documented_shapes()
    {
        await using var e = await Emulator.StartAsync();
        var (unknown, unknownJson) = await e.SendJson(Emulator.Post("/v1/chat/completions", Emulator.Chat(model: "tangkraft-havn-1")));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "model_not_found"), (unknown.StatusCode, unknownJson["error"]!["type"]!.GetValue<string>()));
        var (missing, missingJson) = await e.SendJson(Emulator.Post("/v1/chat/completions", new JsonObject { ["messages"] = new JsonArray() }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "missing_model"), (missing.StatusCode, missingJson["error"]!["type"]!.GetValue<string>()));

        // The documentation's own example body.
        var (_, completions) = await e.Send(Emulator.Post("/v1/completions", new JsonObject { ["model"] = "qwen3-coder-30b-a3b-instruct", ["prompt"] = "x" }));
        Assert.Equal("""{"error":{"code":422,"message":"endpoint '/v1/completions' is not supported for model 'qwen3-coder-30b-a3b-instruct'","type":"route_not_supported","param":""}}""", completions);
        var (embedChat, _) = await e.SendJson(Emulator.Post("/v1/chat/completions", Emulator.Chat(model: "bge-multilingual-gemma2")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, embedChat.StatusCode);

        // Older models answer in the legacy shape.
        var (legacy, legacyJson) = await e.SendJson(Emulator.Post("/v1/responses", new JsonObject { ["model"] = "llama-3.3-70b-instruct", ["input"] = "x" }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "error", "route_not_supported"),
            (legacy.StatusCode, legacyJson["object"]!.GetValue<string>(), legacyJson["type"]!.GetValue<string>()));

        var (noMessages, _) = await e.SendJson(Emulator.Post("/v1/chat/completions", new JsonObject { ["model"] = "gpt-oss-120b" }));
        Assert.Equal(HttpStatusCode.BadRequest, noMessages.StatusCode);
        var (tool, toolJson) = await e.SendJson(Emulator.Post("/v1/responses", new JsonObject
        {
            ["model"] = "gpt-oss-120b", ["input"] = "x", ["tools"] = new JsonArray(new JsonObject { ["type"] = "web_search" }),
        }));
        Assert.Equal(HttpStatusCode.BadRequest, tool.StatusCode);
        Assert.Contains("function", toolJson["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_locked_account_a_user_budget_and_the_Project_rate_limit()
    {
        await using var e = await Emulator.StartAsync(new ScalewayBehaviour(RequestsPerMinute: 2));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
        var (limited, limitedJson) = await e.SendJson(Emulator.Post("/v1/chat/completions", Emulator.Chat()));
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate_limit_exceeded"), (limited.StatusCode, limitedJson["error"]!["type"]!.GetValue<string>()));
        e.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);

        e.State.SetAccount(locked: true, requestsPerMinute: 0, tokensPerMinute: null);
        var (locked, lockedJson) = await e.SendJson(Emulator.Post("/v1/chat/completions", Emulator.Chat()));
        Assert.Equal((HttpStatusCode.Locked, "model_locked"), (locked.StatusCode, lockedJson["error"]!["type"]!.GetValue<string>()));
        e.State.SetAccount(locked: false, requestsPerMinute: null, tokensPerMinute: null);

        // A user budget is per Project and model, one value for every key, each key counting its own use (documented).
        e.Time.Advance(TimeSpan.FromMinutes(1));
        e.State.SetAccount(null, requestsPerMinute: 0, null, userBudgets: new Dictionary<string, long?> { ["mistral-small-3.2-24b-instruct-2506"] = 50 });
        for (var i = 0; i < 20 && (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), Emulator.SecondKey))).Response.StatusCode == HttpStatusCode.OK; i++) { }
        Assert.Equal(HttpStatusCode.Locked, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), Emulator.SecondKey))).Response.StatusCode);
        // The other key has its own allowance of the same value, and other models have no budget.
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/embeddings", new JsonObject { ["model"] = "bge-multilingual-gemma2", ["input"] = "x" }, Emulator.SecondKey))).Response.StatusCode);
        // A budget of 0 locks the model for every key (documented 423).
        e.State.SetAccount(null, null, null, userBudgets: new Dictionary<string, long?> { ["mistral-small-3.2-24b-instruct-2506"] = 0 });
        Assert.Equal(HttpStatusCode.Locked, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
        e.State.SetAccount(null, null, null, userBudgets: new Dictionary<string, long?> { ["mistral-small-3.2-24b-instruct-2506"] = null });
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
    }

    [Fact]
    public async Task A_rerouted_model_answers_under_the_id_of_the_model_that_served_it()
    {
        await using var e = await Emulator.StartAsync();
        e.State.SetAccount(null, null, null, reroutes: new Dictionary<string, string?> { ["mistral-small-3.2-24b-instruct-2506"] = "mistral-small-3.3-24b-instruct-2512" });
        var (answer, json) = await e.SendJson(Emulator.Post("/v1/chat/completions", Emulator.Chat()));
        Assert.Equal((HttpStatusCode.OK, "mistral-small-3.3-24b-instruct-2512"), (answer.StatusCode, json["model"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Injected_faults_and_the_control_plane()
    {
        await using var e = await Emulator.StartAsync();
        var (added, _) = await e.Send(Emulator.Post("/_emulator/faults", new ScalewayFault(503, Count: 1, RetryAfterSeconds: 7), bearer: null));
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var (faulted, _) = await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, faulted.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), faulted.Headers.RetryAfter!.Delta);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);

        var (_, keys) = await e.Send(Emulator.Get("/_emulator/keys", bearer: null));
        Assert.Contains(Emulator.AccessKey, keys);
        Assert.DoesNotContain(Emulator.Key, keys);
        var (_, account) = await e.Send(Emulator.Get("/_emulator/account", bearer: null));
        Assert.Contains(Emulator.Project, account);
        var (revoke, _) = await e.Send(Emulator.Post("/_emulator/keys/tangkraft-dev", new { revoked = true }, bearer: null));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
    }

    [Fact]
    public async Task Usage_survives_a_restart_with_a_data_dir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "scw-state-" + Guid.NewGuid().ToString("n"));
        try
        {
            await using (var e = await Emulator.StartAsync(dataDir: dir))
                Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat()))).Response.StatusCode);
            await using var again = await Emulator.StartAsync(dataDir: dir);
            var key = again.State.Keys.Single(k => k.Name == "tangkraft-dev");
            Assert.True(key.TokensUsed > 0);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
