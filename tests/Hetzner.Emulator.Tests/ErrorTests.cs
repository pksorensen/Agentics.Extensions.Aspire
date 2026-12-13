using System.Net;
using System.Text;
using Aspire.Hosting.Hetzner;
using Aspire.Hosting.Hetzner.Emulator;
using static Hetzner.Emulator.Tests.Emulator;

namespace Hetzner.Emulator.Tests;

/// <summary>Error bodies as measured against the real service on 2026-12-13, except where marked inferred.</summary>
public sealed class ErrorTests
{
    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/embeddings")]
    public async Task Unknown_or_missing_key_is_a_bare_401(string path)
    {
        using var emu = new Emulator();
        foreach (var bearer in new[] { "hit_unknown", null })
        {
            var (response, body) = await emu.Send(Post(path, Chat("hej"), bearer: bearer));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("unauthorized", body);
            Assert.Null(response.Content.Headers.ContentType);
        }
    }

    [Fact]
    public async Task Unknown_model_with_a_valid_key_is_a_401_in_plain_text()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Post("/v1/chat/completions", Chat("hej", model: "gpt-unknown")));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("inference error: Unauthorized - unauthorized", body);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task The_key_is_checked_before_the_model()
    {
        using var emu = new Emulator();
        var (_, body) = await emu.Send(Post("/v1/chat/completions", Chat("hej", model: "gpt-unknown"), bearer: "hit_unknown"));
        Assert.Equal("unauthorized", body);
    }

    [Fact]
    public async Task Malformed_json_and_missing_messages_match_the_measured_bodies()
    {
        using var emu = new Emulator();
        var (bad, badBody) = await emu.Send(Post("/v1/chat/completions", "{\"model\":"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("inference error: BadRequest - failed to parse request body: unexpected end of JSON input", badBody);
        Assert.Equal("text/plain", bad.Content.Headers.ContentType!.MediaType);

        var (invalid, invalidBody) = await emu.Send(Post("/v1/chat/completions", new { model = "zai-org/GLM-5.3" }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("{\"error\":{\"message\":\"error extracting request body: invalid chat completions request: must have valid messages field\",\"type\":\"invalid_request_error\",\"code\":400}}", invalidBody);
    }

    [Fact]
    public async Task Hundred_and_first_request_in_a_minute_is_429_with_retry_after_per_model_per_key()
    {
        using var emu = new Emulator(new HetznerBehaviour(RequestsPerMinute: 3));
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
        var (limited, body) = await emu.Send(Post("/v1/chat/completions", Chat("hej")));
        Assert.Equal((HttpStatusCode)429, limited.StatusCode);
        Assert.Equal("inference error: ResourceExhausted - rate limit exceeded", body);
        Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter!.Delta);

        // An alias shares the bucket; another model and another key have their own.
        Assert.Equal((HttpStatusCode)429, (await emu.Send(Post("/v1/chat/completions", Chat("hej", model: "z-ai/glm-5.3-flash")))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej", model: "zai-org/GLM-5.3")))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: SecondKey))).Response.StatusCode);

        emu.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
    }

    [Fact]
    public async Task Cost_cap_reached_is_429_token_limit_exceeded_until_the_month_turns()
    {
        using var emu = new Emulator();
        // tangkraft-ci has cost_cap 1.00: 2.5M output tokens on GLM-5.3-Flash at 0.40/M is 1.00.
        var token = emu.State.Tokens.Single(t => t.Name == "tangkraft-ci");
        emu.State.Record(token, HetznerCatalog.Find(HetznerCatalog.GlmFlash)!, 0, 0, 2_500_000);
        var (capped, body) = await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: SecondKey));
        Assert.Equal((HttpStatusCode)429, capped.StatusCode);
        Assert.Equal("inference error: ResourceExhausted - token limit exceeded", body);
        // The cap is per key, not per model, and the other key is unaffected.
        Assert.Equal((HttpStatusCode)429, (await emu.Send(Post("/v1/embeddings", new { model = "BAAI/bge-m3", input = "hej" }, bearer: SecondKey))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);

        emu.Time.Advance(TimeSpan.FromDays(20));
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: SecondKey))).Response.StatusCode);
    }

    [Fact]
    public async Task Body_over_32_mib_is_413()
    {
        using var emu = new Emulator();
        var big = new string('a', (int)HetznerCatalog.MaxRequestBytes + 16);
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent($"{{\"model\":\"zai-org/GLM-5.3\",\"messages\":[{{\"role\":\"user\",\"content\":\"{big}\"}}]}}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", Key);
        var (response, body) = await emu.Send(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.StartsWith("inference error: RequestEntityTooLarge", body);
    }

    [Fact]
    public async Task Injected_fault_is_served_then_cleared()
    {
        using var emu = new Emulator();
        emu.State.AddFault(new HetznerFault(Status: 502, Count: 1));
        var (failed, body) = await emu.Send(Post("/v1/chat/completions", Chat("hej")));
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Equal("inference error: Unavailable - injected failure", body);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
    }

    [Fact]
    public async Task Unknown_route_is_route_not_found()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(new HttpRequestMessage(HttpMethod.Get, "/v1/nothing"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("route not found", body);
    }
}
