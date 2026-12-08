using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Teams.Emulator.Tests;

/// <summary>
/// The Bot Connector side of the emulator, driven the way a bot drives Teams. The streaming
/// payloads are the ones in Microsoft's "Stream bot messages" REST walkthrough.
/// </summary>
public sealed class ConnectorTests : IAsyncLifetime
{
    private const string BotAppId = "6f1c2d4e-8a3b-4c5d-9e7f-0a1b2c3d4e5f";
    private const string Person = "0b6a1f2e-3c4d-4e5f-8a9b-0c1d2e3f4a5b";
    private readonly string _dataDir = Path.Combine(AppContext.BaseDirectory, "data-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        var seed = new JsonObject
        {
            ["name"] = "teams",
            ["bots"] = new JsonArray(new JsonObject
            {
                ["botAppId"] = BotAppId,
                // Nothing listens here: deliveries to the bot fail in the background, which these tests don't need.
                ["endpoint"] = "http://127.0.0.1:9/api/messages",
                ["manifest"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["short"] = "Tangkraft Helper" },
                    ["bots"] = new JsonArray(new JsonObject { ["botId"] = BotAppId, ["isNotificationOnly"] = false }),
                },
            }),
        };
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("TEAMS_EMULATOR_JSON", seed.ToJsonString());
            b.UseSetting("TEAMS_EMULATOR_DATA_DIR", _dataDir);
        });
        _http = _factory.CreateClient();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    private async Task<string> CreateConversationAsync()
    {
        var response = await _http.PostAsJsonAsync("/v3/conversations", new
        {
            bot = new { id = "28:" + BotAppId },
            members = new[] { new { id = "29:" + Person, aadObjectId = Person, name = "Mikkel Lund" } },
            channelData = new { tenant = new { id = "7a3f0c55-2b1e-4d8a-9c6f-0e1d2c3b4a59" } },
            isGroup = false,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.EndsWith("/", (string)body["serviceUrl"]!);
        return (string)body["id"]!;
    }

    private Task<HttpResponseMessage> Post(string conversationId, object activity) =>
        _http.PostAsJsonAsync($"/v3/conversations/{Uri.EscapeDataString(conversationId)}/activities", activity);

    private static object Typing(string text, string streamType, int? sequence, string? streamId = null) => new
    {
        type = "typing",
        text,
        entities = new[] { new { type = "streaminfo", streamType, streamSequence = sequence, streamId } },
    };

    [Fact]
    public async Task Proactive_create_returns_the_same_personal_chat_every_time()
    {
        var first = await CreateConversationAsync();
        var second = await CreateConversationAsync();
        Assert.Equal(first, second);
        Assert.StartsWith("a:", first);

        var members = await _http.GetFromJsonAsync<JsonArray>($"/v3/conversations/{Uri.EscapeDataString(first)}/members");
        Assert.Equal(Person, (string?)members![0]!["aadObjectId"]);
    }

    [Fact]
    public async Task A_message_gets_an_id_and_can_be_updated_and_deleted()
    {
        var conversation = await CreateConversationAsync();
        var sent = await Post(conversation, new { type = "message", text = "Hello" });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        var id = (string)(await sent.Content.ReadFromJsonAsync<JsonObject>())!["id"]!;

        var path = $"/v3/conversations/{Uri.EscapeDataString(conversation)}/activities/{id}";
        var updated = await _http.PutAsJsonAsync(path, new { type = "message", text = "Hello again" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("a:nope", new { type = "message", text = "x" })).StatusCode);
    }

    [Fact]
    public async Task A_stream_opens_with_201_continues_with_202_and_closes_with_a_final_message()
    {
        var conversation = await CreateConversationAsync();

        var open = await Post(conversation, Typing("Searching through documents…", "informative", 1));
        Assert.Equal(HttpStatusCode.Created, open.StatusCode);
        var streamId = (string)(await open.Content.ReadFromJsonAsync<JsonObject>())!["id"]!;

        var update = await Post(conversation, Typing("A brown fox", "streaming", 2, streamId));
        Assert.Equal(HttpStatusCode.Accepted, update.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await Post(conversation, Typing("A brown fox jumped over the fence", "streaming", 3, streamId))).StatusCode);

        var final = await Post(conversation, new
        {
            type = "message",
            text = "A brown fox jumped over the fence.",
            entities = new[] { new { type = "streaminfo", streamId, streamType = "final" } },
        });
        Assert.True(final.IsSuccessStatusCode, $"final answered {(int)final.StatusCode}");

        // After the final message the stream is closed.
        var late = await Post(conversation, Typing("A brown fox jumped over the fence. More", "streaming", 4, streamId));
        Assert.Equal(HttpStatusCode.Forbidden, late.StatusCode);
        Assert.Equal("ContentStreamNotAllowed", (string?)(await late.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]);
    }

    [Fact]
    public async Task A_stream_update_must_contain_what_was_streamed_before()
    {
        var conversation = await CreateConversationAsync();
        var open = await Post(conversation, Typing("A brown fox", "streaming", 1));
        Assert.Equal(HttpStatusCode.Created, open.StatusCode);
        var streamId = (string)(await open.Content.ReadFromJsonAsync<JsonObject>())!["id"]!;

        var replaced = await Post(conversation, Typing("Something else entirely", "streaming", 2, streamId));
        Assert.Equal(HttpStatusCode.Forbidden, replaced.StatusCode);
        Assert.Equal("ContentStreamNotAllowed", (string?)(await replaced.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]);
    }

    [Fact]
    public async Task An_out_of_order_stream_update_is_rejected_with_202_and_an_error()
    {
        var conversation = await CreateConversationAsync();
        var open = await Post(conversation, Typing("A", "streaming", 1));
        var streamId = (string)(await open.Content.ReadFromJsonAsync<JsonObject>())!["id"]!;
        Assert.Equal(HttpStatusCode.Accepted, (await Post(conversation, Typing("A brown", "streaming", 3, streamId))).StatusCode);

        var stale = await Post(conversation, Typing("A brown fox", "streaming", 2, streamId));
        Assert.Equal(HttpStatusCode.Accepted, stale.StatusCode);
        Assert.Equal("ContentStreamSequenceOrderPreConditionFailed", (string?)(await stale.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]);
    }

    [Fact]
    public async Task The_signing_keys_are_published_where_the_metadata_says()
    {
        var metadata = await _http.GetFromJsonAsync<JsonObject>("/botframework/v1/.well-known/openidconfiguration");
        Assert.EndsWith("/botframework", (string)metadata!["issuer"]!);
        var keys = await _http.GetFromJsonAsync<JsonObject>(new Uri((string)metadata["jwks_uri"]!).PathAndQuery);
        var key = keys!["keys"]![0]!;
        Assert.Equal("RSA", (string?)key["kty"]);
        Assert.Contains("msteams", key["endorsements"]!.AsArray().Select(e => (string?)e));
    }
}
