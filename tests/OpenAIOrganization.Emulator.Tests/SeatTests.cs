using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.OpenAIOrganization.Emulator;

namespace OpenAIOrganization.Emulator.Tests;

public sealed class SeatTests
{
    private const string Responses = "/backend-api/codex/responses";
    private const string Bundle = "/backend-api/wham/config/bundle";
    private const string Accounts = "/backend-api/wham/accounts/check";

    private static async Task<JsonObject> Create(Emulator emu, string email = "pilot@seat.test")
    {
        var (response, auth) = await emu.SendJson(Emulator.Post("/_emulator/seats", new { email, name = "Test Pilot" }));
        response.EnsureSuccessStatusCode();
        return auth;
    }

    private static string Access(JsonObject auth) => (string)auth["tokens"]!["access_token"]!;
    private static HttpRequestMessage Request(string? bearer) =>
        Emulator.Post(Responses, new { model = "gpt-emu", input = "say hi", stream = true }, bearer);

    private static string Codex(HttpResponseMessage response, string name) =>
        response.Headers.GetValues("x-codex-" + name).Single();

    [Fact]
    public async Task Workspace_discovery_and_both_signed_tokens_agree_on_the_seat_and_plan()
    {
        using var emu = new Emulator();
        var id = Guid.NewGuid();
        var (configured, workspace) = await emu.SendJson(Emulator.Request(HttpMethod.Put, "/_emulator/workspace",
            new { workspaceId = id, workspaceName = "Test Fleet", planType = "business" }));
        configured.EnsureSuccessStatusCode();
        Assert.Equal(id, workspace["id"]!.GetValue<Guid>());
        var auth = await Create(emu);
        Assert.Equal("chatgpt", (string?)auth["auth_mode"]);
        Assert.Equal(emu.Time.GetUtcNow(), auth["last_refresh"]!.GetValue<DateTimeOffset>());
        Assert.Equal(id, auth["tokens"]!["account_id"]!.GetValue<Guid>());
        Assert.NotEmpty((string)auth["tokens"]!["refresh_token"]!);
        var (_, seats) = await emu.Send(Emulator.Request(HttpMethod.Get, "/_emulator/seats"));
        var seat = Assert.Single(JsonNode.Parse(seats)!.AsArray())!;
        var user = (string)seat["userId"]!;
        Assert.NotEmpty(user);
        Assert.Equal("pilot@seat.test", (string?)seat["email"]);
        var (_, info) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/_emulator/workspace"));
        Assert.True(JsonNode.DeepEquals(info["seats"], JsonNode.Parse(seats)));

        var (_, jwks) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/.well-known/jwks.json", bearer: null));
        var key = Assert.Single(jwks["keys"]!.AsArray())!;
        Assert.Equal("RSA", (string?)key["kty"]);
        Assert.Null(key["d"]);
        using var rsa = RSA.Create(new RSAParameters
        {
            Modulus = Base64Url.DecodeFromChars((string)key["n"]!),
            Exponent = Base64Url.DecodeFromChars((string)key["e"]!),
        });
        foreach (var kind in new[] { "id_token", "access_token" })
        {
            var parts = ((string)auth["tokens"]![kind]!).Split('.');
            Assert.Equal(3, parts.Length);
            var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
            Assert.Equal("RS256", (string?)header["alg"]);
            Assert.NotEmpty((string)key["kid"]!);
            Assert.Equal((string?)key["kid"], (string?)header["kid"]);
            Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!;
            Assert.Equal("https://auth.openai.com", (string?)claims["iss"]);
            Assert.True((long)claims["exp"]! >= emu.Time.GetUtcNow().AddDays(30).ToUnixTimeSeconds());
            var identity = claims["https://api.openai.com/auth"]!;
            Assert.Equal(user, (string?)identity["user_id"]);
            Assert.Equal(user, (string?)identity["chatgpt_user_id"]);
            Assert.Equal(id, identity["chatgpt_account_id"]!.GetValue<Guid>());
            Assert.NotEmpty((string)identity["chatgpt_account_user_id"]!);
            Assert.Equal("business", (string?)identity["chatgpt_plan_type"]);
            Assert.True(JsonNode.DeepEquals(claims["https://api.openai.com/profile"],
                JsonSerializer.SerializeToNode(new { email = "pilot@seat.test", email_verified = true, name = "Test Pilot" })));
        }

        var check = Emulator.Request(HttpMethod.Get, Accounts, bearer: Access(auth));
        check.Headers.Add("chatgpt-account-id", Guid.NewGuid().ToString());
        var (_, discovered) = await emu.SendJson(check);
        Assert.True(JsonNode.DeepEquals(Assert.Single(discovered["accounts"]!.AsArray()), JsonSerializer.SerializeToNode(new
        {
            id, name = "Test Fleet", workspace_backend_origin = "NO_CONSTRAINT", account_routing_override = "NO_CONSTRAINT",
        })));
    }

    [Fact]
    public async Task Only_a_current_access_token_authenticates_the_backend()
    {
        using var emu = new Emulator();
        var auth = await Create(emu);
        var token = Access(auth);
        var path = $"/_emulator/seats/{Assert.Single(emu.State.Seats).UserId}/token";
        foreach (var invalid in new[] { null, Emulator.ProjectKey, "unknown", token + "x", (string?)auth["tokens"]!["id_token"] })
            Assert.Equal(401, (int)(await emu.Send(Request(invalid))).Response.StatusCode);
        foreach (var route in new[] { Accounts, Bundle, "/backend-api/codex/models", Responses })
            Assert.Equal(401, (int)(await emu.Send(Emulator.Request(HttpMethod.Get, route))).Response.StatusCode);
        Assert.Equal(401, (int)(await emu.Send(Emulator.Request(HttpMethod.Get, "/v1/models", bearer: token))).Response.StatusCode);

        var (_, next) = await emu.SendJson(Emulator.Request(HttpMethod.Post, path));
        Assert.NotEqual(token, Access(next));
        Assert.Equal(401, (int)(await emu.Send(Request(token))).Response.StatusCode);
        Assert.Equal(204, (int)(await emu.Send(Emulator.Request(HttpMethod.Delete, path))).Response.StatusCode);
        Assert.Equal(401, (int)(await emu.Send(Request(Access(next)))).Response.StatusCode);
        var (_, last) = await emu.SendJson(Emulator.Request(HttpMethod.Post, path));
        emu.Time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(401, (int)(await emu.Send(Request(Access(last)))).Response.StatusCode);
        Assert.Empty(emu.State.SeatCalls);
    }

    [Fact]
    public async Task Invalid_and_duplicate_seats_are_refused()
    {
        using var emu = new Emulator();
        foreach (var email in new[] { "invalid", "pilot@seat.example" })
            Assert.Equal(400, (int)(await emu.Send(Emulator.Post("/_emulator/seats", new { email, name = "Test Pilot" }))).Response.StatusCode);
        await Create(emu);
        var (duplicate, _) = await emu.Send(Emulator.Post("/_emulator/seats", new { email = "PILOT@seat.test", name = "Other" }));
        Assert.Equal(409, (int)duplicate.StatusCode);
        Assert.Single(emu.State.Seats);
    }

    [Theory]
    [InlineData("team")]
    [InlineData("business")]
    [InlineData("enterprise")]
    public async Task Managed_bundle_is_empty_by_default_and_visible_only_on_managed_plans(string plan)
    {
        using var emu = new Emulator(seatPlan: new(plan));
        var token = Access(await Create(emu));
        var (response, body) = await emu.Send(Emulator.Request(HttpMethod.Get, Bundle, bearer: token));
        if (plan == "team") Assert.Equal(404, (int)response.StatusCode);
        else
        {
            response.EnsureSuccessStatusCode();
            foreach (var section in new[] { "config_toml", "requirements_toml" })
                Assert.Empty(JsonNode.Parse(body)![section]!["enterprise_managed"]!.AsArray());
        }
        var bundle = new
        {
            config_toml = new { enterprise_managed = new[] { new { id = "cfg", name = "Defaults", contents = "model = \"gpt-emu\"" } } },
            requirements_toml = new { enterprise_managed = new[] { new { id = "req", name = "Policy", contents = "allowed_sandbox_modes = [\"read-only\"]" } } },
        };
        var (updated, _) = await emu.Send(Emulator.Request(HttpMethod.Put, "/_emulator/config/bundle", bundle));
        updated.EnsureSuccessStatusCode();
        var (fetch, result) = await emu.Send(Emulator.Request(HttpMethod.Get, Bundle, bearer: token));
        if (plan == "team") Assert.Equal(404, (int)fetch.StatusCode);
        else Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(bundle), JsonNode.Parse(result)));
    }

    [Fact]
    public async Task Models_and_optional_client_probes_do_not_spend_quota()
    {
        using var emu = new Emulator();
        var token = Access(await Create(emu));
        var (response, models) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/backend-api/codex/models?client_version=0.170.0", bearer: token));
        response.EnsureSuccessStatusCode();
        Assert.Empty(models["models"]!.AsArray());
        foreach (var route in new[] { "codex/responses", "wham/settings/user", "ps/plugins/list", "ps/mcp", "codex/analytics-events/events" })
        {
            var method = route.EndsWith("/events") ? HttpMethod.Post : HttpMethod.Get;
            var (probe, _) = await emu.Send(Emulator.Request(method, "/backend-api/" + route, bearer: token));
            Assert.Equal(404, (int)probe.StatusCode);
        }
        Assert.Empty(emu.State.SeatCalls);
    }

    [Fact]
    public async Task Malformed_requests_are_recorded_without_spending_quota()
    {
        using var emu = new Emulator();
        var token = Access(await Create(emu));
        foreach (var body in new object[] { "{", new { input = "hello" }, new { model = "gpt-emu" } })
        {
            var (response, _) = await emu.SendJson(Emulator.Post(Responses, body, token));
            Assert.Equal(400, (int)response.StatusCode);
            Assert.Equal("0", Codex(response, "primary-used-percent"));
        }
        Assert.Equal(3, emu.State.SeatCalls.Count);
        Assert.All(emu.State.SeatCalls, c =>
        {
            Assert.Equal(400, c.Status);
            Assert.Equal(0m, c.WeightedTokens);
        });
    }

    [Fact]
    public async Task Responses_stream_and_metering_agree_and_never_bill_the_api_project()
    {
        using var emu = new Emulator(new OpenAIBehaviour(CreditUsd: 0), seatPlan: new("enterprise"));
        var token = Access(await Create(emu));
        var request = Request(token);
        request.Headers.Add("x-client-request-id", "client");
        request.Headers.Add("conversation_id", "conversation");
        request.Headers.Add("session-id", "session");
        request.Headers.Add("thread-id", "thread");
        request.Headers.Add("chatgpt-account-id", "another-workspace");
        var (response, stream) = await emu.Send(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        var events = Emulator.Sse(stream);
        Assert.Equal("response.created", events.First().Event);
        Assert.Equal("response.completed", events.Last().Event);
        var completed = JsonNode.Parse(events.Last().Data)!["response"]!;
        Assert.Equal("Emulated gpt-emu: say hi", (string?)completed["output"]![0]!["content"]![0]!["text"]);
        var (_, log) = await emu.Send(Emulator.Request(HttpMethod.Get, "/_emulator/seat-calls"));
        var call = Assert.Single(JsonNode.Parse(log)!.AsArray())!;
        Assert.Equal(Assert.Single(emu.State.Seats).UserId, (string?)call["userId"]);
        Assert.Equal(emu.State.SeatPlan.WorkspaceId, call["workspaceId"]!.GetValue<Guid>());
        Assert.Equal(emu.Time.GetUtcNow(), call["at"]!.GetValue<DateTimeOffset>());
        Assert.Equal("gpt-emu", (string?)call["model"]);
        Assert.Equal("client", (string?)call["clientRequestId"]);
        Assert.Equal("conversation", (string?)call["conversationId"]);
        Assert.Equal("session", (string?)call["sessionId"]);
        Assert.Equal("thread", (string?)call["threadId"]);
        Assert.Equal((long)completed["usage"]!["input_tokens"]!, (long)call["inputTokens"]!);
        Assert.Equal((long)completed["usage"]!["output_tokens"]!, (long)call["outputTokens"]!);
        Assert.Equal(5.8m, (decimal)call["weightedTokens"]!);
        Assert.Equal("enterprise", Codex(response, "plan-type"));
        Assert.Equal("false", Codex(response, "credits-has-credits"));
        Assert.Equal("false", Codex(response, "credits-unlimited"));
        Assert.Equal("0", Codex(response, "credits-balance"));
        Assert.Empty(emu.State.Usage);
        Assert.Empty(emu.State.Seen);
    }

    [Fact]
    public async Task Rolling_limits_are_per_seat_and_refuse_at_one_hundred_percent_without_charging_retries()
    {
        using var emu = new Emulator(seatPlan: new(Primary5h: 23.2m, Secondary7d: 34.8m,
            ModelWeights: new Dictionary<string, decimal> { ["gpt-emu"] = 2m }));
        var token = Access(await Create(emu));
        var other = Access(await Create(emu, "crew@seat.test"));
        var now = emu.Time.GetUtcNow();
        var (first, _) = await emu.Send(Request(token));
        first.EnsureSuccessStatusCode();
        Assert.Equal("50", Codex(first, "primary-used-percent"));
        Assert.Equal("33", Codex(first, "secondary-used-percent"));
        Assert.Equal("300", Codex(first, "primary-window-minutes"));
        Assert.Equal("10080", Codex(first, "secondary-window-minutes"));
        Assert.Equal(now.AddHours(5).ToUnixTimeSeconds(), long.Parse(Codex(first, "primary-reset-at")));
        Assert.Equal(now.AddDays(7).ToUnixTimeSeconds(), long.Parse(Codex(first, "secondary-reset-at")));
        Assert.Equal(11.6m, Assert.Single(emu.State.SeatCalls).WeightedTokens);
        async Task Limited(string window, int minutes)
        {
            var (response, json) = await emu.SendJson(Request(token));
            Assert.Equal(429, (int)response.StatusCode);
            Assert.Equal("100", Codex(response, window + "-used-percent"));
            var error = json["error"]!;
            Assert.Equal("usage_limit_reached", (string?)error["type"]);
            Assert.Equal("team", (string?)error["plan_type"]);
            Assert.Equal(minutes, (int)error["limit_window_minutes"]!);
            Assert.Equal(now.AddMinutes(minutes).ToUnixTimeSeconds(), (long)error["resets_at"]!);
            Assert.Equal(429, emu.State.SeatCalls.Last().Status);
            Assert.Equal(0m, emu.State.SeatCalls.Last().WeightedTokens);
        }
        await Limited("primary", 300);
        await Limited("primary", 300);
        (await emu.Send(Request(other))).Response.EnsureSuccessStatusCode();
        emu.Time.Advance(TimeSpan.FromHours(5));
        var (weekly, _) = await emu.Send(Request(token));
        Assert.Equal("50", Codex(weekly, "primary-used-percent"));
        Assert.Equal("66", Codex(weekly, "secondary-used-percent"));
        emu.Time.Advance(TimeSpan.FromHours(5));
        await Limited("secondary", 10080);
        emu.Time.Advance(TimeSpan.FromDays(7));
        var (reset, _) = await emu.Send(Request(token));
        Assert.Equal("33", Codex(reset, "secondary-used-percent"));
    }

    [Fact]
    public async Task Seeded_seats_signing_key_and_revocation_survive_restarts()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        var plan = new OpenAISeatPlan("enterprise", "Test Fleet", [new("pilot@seat.test", "Test Pilot")]);
        try
        {
            string token, user;
            JsonObject jwks;
            using (var emu = new Emulator(dataDir: dir, seatPlan: plan))
            {
                user = Assert.Single(emu.State.Seats).UserId;
                var (_, auth) = await emu.SendJson(Emulator.Request(HttpMethod.Post, $"/_emulator/seats/{user}/token"));
                token = Access(auth);
                (_, jwks) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/.well-known/jwks.json"));
                (await emu.Send(Request(token))).Response.EnsureSuccessStatusCode();
            }
            using (var emu = new Emulator(dataDir: dir, seatPlan: plan))
            {
                Assert.Equal(user, Assert.Single(emu.State.Seats).UserId);
                Assert.Equal(emu.State.SeatPlan.WorkspaceId, Assert.Single(emu.State.SeatCalls).WorkspaceId);
                Assert.Equal(user, emu.State.FindSeat(token)!.UserId);
                var (_, restored) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/.well-known/jwks.json"));
                Assert.True(JsonNode.DeepEquals(jwks, restored));
                Assert.True(emu.State.RevokeToken(user));
            }
            using (var emu = new Emulator(dataDir: dir, seatPlan: plan))
                Assert.Null(emu.State.FindSeat(token));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
