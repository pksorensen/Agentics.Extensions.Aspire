using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Teams.Emulator;

/// <summary>
/// The Teams half of the Bot Framework protocol: activities posted to a bot's messaging endpoint,
/// and the Bot Connector REST API (<c>/v3/conversations/…</c>) the bot answers through.
/// </summary>
public sealed class Connector(EmulatorConfig config, ChatStore store, BotAuth auth, IHttpClientFactory http, ILogger<Connector> logger)
{
    public const string ClientName = "bot";
    public const string AdaptiveCard = "application/vnd.microsoft.card.adaptive";

    public BotApp? Bot(string botAppId) =>
        config.Bots.FirstOrDefault(b => string.Equals(b.BotAppId, botAppId, StringComparison.OrdinalIgnoreCase)
            || string.Equals("28:" + b.BotAppId, botAppId, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------
    // To the bot
    // ------------------------------------------------------------------

    /// <summary>The activity Teams posts when a person adds the app to their personal scope.</summary>
    public Task InstallAsync(string publicUrl, Conversation conversation)
    {
        var bot = Bot(conversation.BotAppId)!;
        var activity = Envelope(publicUrl, conversation, bot, "conversationUpdate", store.NewActivityId());
        activity["membersAdded"] = new JsonArray(new JsonObject { ["id"] = "28:" + bot.BotAppId });
        var install = Envelope(publicUrl, conversation, bot, "installationUpdate", store.NewActivityId());
        install["action"] = "add";
        return Task.Run(async () =>
        {
            await PostAsync(bot, install, null, conversation).ConfigureAwait(false);
            await PostAsync(bot, activity, null, conversation).ConfigureAwait(false);
        });
    }

    /// <summary>A person's message (or an <c>Action.Submit</c>, which Teams sends as a message
    /// carrying <c>value</c>). Delivered in the background: a bot that streams its answer keeps
    /// the POST open for as long as the answer takes.</summary>
    public void Deliver(string publicUrl, Conversation conversation, ChatMessage message)
    {
        var bot = Bot(conversation.BotAppId)!;
        var activity = Envelope(publicUrl, conversation, bot, "message", message.Id);
        if (message.Text is { } text) { activity["text"] = text; activity["textFormat"] = "plain"; }
        if (message.Value is { } value) activity["value"] = value.DeepClone();
        if (message.ReplyToId is { } replyTo) activity["replyToId"] = replyTo;
        activity["attachments"] = new JsonArray();
        _ = Task.Run(() => PostAsync(bot, activity, message, conversation));
    }

    /// <summary><c>Action.Execute</c>: an <c>adaptiveCard/action</c> invoke. When the bot answers
    /// with a card, the card it was pressed on is replaced, as Teams does.</summary>
    public async Task<JsonNode?> InvokeAsync(string publicUrl, Conversation conversation, ChatMessage source, JsonObject action)
    {
        var bot = Bot(conversation.BotAppId)!;
        var activity = Envelope(publicUrl, conversation, bot, "invoke", store.NewActivityId());
        activity["name"] = "adaptiveCard/action";
        activity["replyToId"] = source.Id;
        activity["value"] = new JsonObject { ["action"] = action.DeepClone(), ["trigger"] = "manual" };
        var body = await PostAsync(bot, activity, null, conversation).ConfigureAwait(false);
        if (body?["value"] is JsonObject card && (string?)body["type"] == AdaptiveCard)
        {
            store.Mutate(conversation, source, m =>
            {
                m.Attachments = new JsonArray(new JsonObject { ["contentType"] = AdaptiveCard, ["content"] = card.DeepClone() });
                m.Edited = DateTimeOffset.UtcNow;
                return 0;
            });
        }
        return body;
    }

    private JsonObject Envelope(string publicUrl, Conversation conversation, BotApp bot, string type, string id)
    {
        var user = conversation.User;
        var now = DateTimeOffset.UtcNow;
        return new JsonObject
        {
            ["type"] = type,
            ["id"] = id,
            ["timestamp"] = now.ToString("O"),
            ["localTimestamp"] = now.ToLocalTime().ToString("O"),
            ["localTimezone"] = TimeZoneInfo.Local.Id,
            ["serviceUrl"] = publicUrl + "/",
            ["channelId"] = "msteams",
            ["from"] = new JsonObject { ["id"] = user.ChannelId, ["name"] = user.Name, ["aadObjectId"] = user.ObjectId },
            ["conversation"] = new JsonObject
            {
                ["conversationType"] = conversation.ConversationType,
                ["tenantId"] = config.TenantId,
                ["id"] = conversation.Id,
            },
            ["recipient"] = new JsonObject { ["id"] = "28:" + bot.BotAppId, ["name"] = bot.ShortName },
            ["entities"] = new JsonArray(new JsonObject
            {
                ["type"] = "clientInfo",
                ["locale"] = "en-US",
                ["country"] = "US",
                ["platform"] = "Web",
                ["timezone"] = TimeZoneInfo.Local.Id,
            }),
            ["channelData"] = new JsonObject { ["tenant"] = new JsonObject { ["id"] = config.TenantId } },
            ["locale"] = "en-US",
        };
    }

    private async Task<JsonNode?> PostAsync(BotApp bot, JsonObject activity, ChatMessage? source, Conversation conversation)
    {
        if (string.IsNullOrEmpty(bot.MessagingEndpoint))
        {
            Fail(source, conversation, $"{bot.ShortName} has no messaging endpoint.");
            return null;
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, bot.MessagingEndpoint)
            {
                Content = new StringContent(activity.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            var serviceUrl = ((string?)activity["serviceUrl"])!.TrimEnd('/');
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.ChannelToken(serviceUrl, bot.BotAppId));
            using var response = await http.CreateClient(ClientName).SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("{Bot} answered {Status} to a {Type} activity: {Body}", bot.ShortName, (int)response.StatusCode, activity["type"], Trim(text));
                Fail(source, conversation, $"{bot.ShortName} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                return null;
            }
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning("Could not deliver a {Type} activity to {Bot} at {Endpoint}: {Error}", activity["type"], bot.ShortName, bot.MessagingEndpoint, error.Message);
            Fail(source, conversation, $"{bot.ShortName} could not be reached.");
            return null;
        }
    }

    private void Fail(ChatMessage? source, Conversation conversation, string error)
    {
        if (source is null) return;
        store.Mutate(conversation, source, m => m.DeliveryError = error);
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;

    // ------------------------------------------------------------------
    // From the bot: the Bot Connector API
    // ------------------------------------------------------------------

    public static void Map(IEndpointRouteBuilder app)
    {
        var v3 = app.MapGroup("/v3/conversations");
        v3.MapPost("", CreateConversation);
        v3.MapPost("/{conversationId}/activities", (string conversationId, HttpContext http, Connector c) => c.SendAsync(conversationId, null, http));
        v3.MapPost("/{conversationId}/activities/{activityId}", (string conversationId, string activityId, HttpContext http, Connector c) => c.SendAsync(conversationId, activityId, http));
        v3.MapPut("/{conversationId}/activities/{activityId}", (string conversationId, string activityId, HttpContext http, Connector c) => c.UpdateAsync(conversationId, activityId, http));
        v3.MapDelete("/{conversationId}/activities/{activityId}", (string conversationId, string activityId, Connector c) => c.Delete(conversationId, activityId));
        v3.MapGet("/{conversationId}/members", (string conversationId, Connector c) => c.Members(conversationId));
        v3.MapGet("/{conversationId}/pagedmembers", (string conversationId, Connector c) =>
            c.Members(conversationId) is IValueHttpResult { Value: JsonArray members } ? Results.Json(new { members }) : Results.NotFound());
        v3.MapGet("/{conversationId}/members/{memberId}", (string conversationId, string memberId, Connector c) => c.Member(conversationId, memberId));
        v3.MapGet("/{conversationId}/activities/{activityId}/members", (string conversationId, string activityId, Connector c) => c.Members(conversationId));
    }

    /// <summary><c>POST /v3/conversations</c>: proactive messaging. Teams answers with the personal
    /// chat between the bot and the member, creating it if needed.</summary>
    private static async Task<IResult> CreateConversation(HttpContext http, Connector c, ChatStore store, EmulatorConfig config)
    {
        var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject;
        if (body is null) return Error(400, "BadArgument", "A conversation needs a body.");
        var botId = (string?)body["bot"]?["id"];
        var bot = botId is null ? config.Bots.FirstOrDefault() : c.Bot(botId);
        if (bot is null) return Error(404, "BotNotFound", $"No bot '{botId}' is installed in this emulator.");
        if ((bool?)body["isGroup"] == true) return Error(400, "BadArgument", "The emulator supports personal chats only.");
        var member = body["members"]?.AsArray().FirstOrDefault()?.AsObject();
        var memberId = (string?)member?["aadObjectId"] ?? (string?)member?["id"];
        if (memberId is null) return Error(400, "BadArgument", "A personal conversation needs one member.");

        var person = store.FindPerson(memberId)
            ?? new Person(memberId.StartsWith("29:") ? memberId[3..] : memberId, (string?)member?["name"] ?? memberId, null);
        store.Remember(person);
        var (conversation, _) = store.GetOrCreatePersonal(bot.BotAppId, person);
        conversation.Installed = true;

        string? activityId = null;
        if (body["activity"] is JsonObject activity)
            activityId = c.Accept(conversation, bot, activity, null).Id;

        return Results.Json(new { id = conversation.Id, activityId, serviceUrl = Urls.Public(http, config) + "/" }, statusCode: 201);
    }

    private async Task<IResult> SendAsync(string conversationId, string? replyToId, HttpContext http)
    {
        var conversation = store.Find(conversationId);
        if (conversation is null) return Error(404, "ConversationNotFound", "Conversation not found.");
        if (await JsonNode.ParseAsync(http.Request.Body) is not JsonObject activity) return Error(400, "BadArgument", "An activity is required.");
        var bot = Bot(conversation.BotAppId)!;
        var (id, status, error) = Accept(conversation, bot, activity, replyToId);
        return error ?? Results.Json(id is null ? new JsonObject() : new JsonObject { ["id"] = id }, statusCode: status);
    }

    /// <summary>Takes one activity from the bot. Returns the id it got, the status Teams answers
    /// with, or an error the way Teams words it.</summary>
    internal (string? Id, int Status, IResult? Error) Accept(Conversation conversation, BotApp bot, JsonObject activity, string? replyToId)
    {
        var type = (string?)activity["type"] ?? "message";
        var stream = (activity["entities"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(e => string.Equals((string?)e["type"], "streaminfo", StringComparison.OrdinalIgnoreCase));
        var text = (string?)activity["text"];

        if (stream is not null) return AcceptStream(conversation, bot, activity, stream, type, text, replyToId);

        switch (type)
        {
            case "typing":
                store.Typing(conversation, bot.ShortName);
                return (null, 200, null);
            case "message":
                var message = new ChatMessage
                {
                    Id = store.NewActivityId(),
                    ConversationId = conversation.Id,
                    Role = "bot",
                    FromId = "28:" + bot.BotAppId,
                    FromName = bot.ShortName,
                    Text = text,
                    TextFormat = (string?)activity["textFormat"],
                    Attachments = (activity["attachments"] as JsonArray)?.DeepClone().AsArray(),
                    AttachmentLayout = (string?)activity["attachmentLayout"],
                    ReplyToId = replyToId ?? (string?)activity["replyToId"],
                };
                if (string.IsNullOrEmpty(text) && (message.Attachments is null || message.Attachments.Count == 0))
                    return (null, 400, Error(400, "BadArgument", "A message needs text or an attachment."));
                store.Add(conversation, message);
                return (message.Id, 201, null);
            default:
                // conversationUpdate, event, … from a bot: accepted, nothing to show.
                return (store.NewActivityId(), 200, null);
        }
    }

    private (string? Id, int Status, IResult? Error) AcceptStream(Conversation conversation, BotApp bot, JsonObject activity,
        JsonObject stream, string type, string? text, string? replyToId)
    {
        var streamType = ((string?)stream["streamType"])?.ToLowerInvariant() ?? "streaming";
        var streamId = (string?)stream["streamId"];
        var sequence = (int?)stream["streamSequence"] ?? 0;

        if (streamId is null)
        {
            // Opening a stream: a typing activity carrying the first update or chunk.
            if (type != "typing") return (null, 400, Error(400, "BadRequest", "A stream is opened with a typing activity."));
            if (string.IsNullOrEmpty(text)) return (null, 400, Error(400, "BadRequest", "Start streaming activities should include text"));
            var message = new ChatMessage
            {
                Id = store.NewActivityId(),
                ConversationId = conversation.Id,
                Role = "bot",
                FromId = "28:" + bot.BotAppId,
                FromName = bot.ShortName,
                Text = streamType == "informative" ? "" : text,
                Informative = streamType == "informative" ? text : null,
                StreamState = streamType == "informative" ? "informative" : "streaming",
                StreamSequence = sequence,
                ReplyToId = replyToId ?? (string?)activity["replyToId"],
            };
            store.Add(conversation, message);
            return (message.Id, 201, null);
        }

        var existing = store.FindMessage(conversation, streamId);
        if (existing is null) return (null, 404, Error(404, "NotFound", "Stream not found."));
        if (existing.StreamState == "final")
            return (null, 403, Error(403, "ContentStreamNotAllowed", "Content stream is not allowed on an already completed streamed message"));

        if (type == "message" && streamType == "final")
        {
            store.Mutate(conversation, existing, m =>
            {
                m.Text = text ?? m.Text;
                m.TextFormat = (string?)activity["textFormat"] ?? m.TextFormat;
                m.Attachments = (activity["attachments"] as JsonArray)?.DeepClone().AsArray() ?? m.Attachments;
                m.StreamState = "final";
                m.Informative = null;
                return 0;
            });
            return (existing.Id, 200, null);
        }

        // Requests that arrive out of order are dropped, the latest sequence wins.
        if (sequence != 0 && sequence <= existing.StreamSequence)
            return (null, 202, Error(202, "ContentStreamSequenceOrderPreConditionFailed", "PreCondition failed exception when processing streaming activity."));

        if (streamType == "informative")
        {
            // Ignored once content has started, as in Teams.
            store.Mutate(conversation, existing, m =>
            {
                m.StreamSequence = sequence;
                if (string.IsNullOrEmpty(m.Text)) m.Informative = text;
                return 0;
            });
            return (null, 202, null);
        }

        var previous = existing.Text ?? "";
        if (text is null || !text.StartsWith(previous, StringComparison.Ordinal))
            return (null, 403, Error(403, "ContentStreamNotAllowed", "Request streamed content should contain the previously streamed content"));
        store.Mutate(conversation, existing, m =>
        {
            m.Text = text;
            m.Informative = null;
            m.StreamState = "streaming";
            m.StreamSequence = sequence;
            return 0;
        });
        return (null, 202, null);
    }

    private async Task<IResult> UpdateAsync(string conversationId, string activityId, HttpContext http)
    {
        var conversation = store.Find(conversationId);
        var message = conversation is null ? null : store.FindMessage(conversation, activityId);
        if (conversation is null || message is null) return Error(404, "NotFound", "Activity not found.");
        if (await JsonNode.ParseAsync(http.Request.Body) is not JsonObject activity) return Error(400, "BadArgument", "An activity is required.");
        store.Mutate(conversation, message, m =>
        {
            if (activity.ContainsKey("text")) m.Text = (string?)activity["text"];
            if (activity["textFormat"] is { } f) m.TextFormat = (string?)f;
            if (activity.ContainsKey("attachments")) m.Attachments = (activity["attachments"] as JsonArray)?.DeepClone().AsArray();
            m.Edited = DateTimeOffset.UtcNow;
            return 0;
        });
        return Results.Json(new { id = activityId });
    }

    private IResult Delete(string conversationId, string activityId)
    {
        var conversation = store.Find(conversationId);
        var message = conversation is null ? null : store.FindMessage(conversation, activityId);
        if (conversation is null || message is null) return Error(404, "NotFound", "Activity not found.");
        store.Mutate(conversation, message, m => m.Deleted = true);
        return Results.Ok();
    }

    private IResult Members(string conversationId)
    {
        var conversation = store.Find(conversationId);
        if (conversation is null) return Error(404, "ConversationNotFound", "Conversation not found.");
        return Results.Json(new JsonArray(MemberJson(conversation.User)));
    }

    private IResult Member(string conversationId, string memberId)
    {
        var conversation = store.Find(conversationId);
        if (conversation is null) return Error(404, "ConversationNotFound", "Conversation not found.");
        var user = conversation.User;
        return memberId == user.ChannelId || string.Equals(memberId, user.ObjectId, StringComparison.OrdinalIgnoreCase)
            ? Results.Json(MemberJson(user))
            : Error(404, "MemberNotFoundInConversation", "The member is not in this conversation.");
    }

    private JsonObject MemberJson(Person user) => new()
    {
        ["id"] = user.ChannelId,
        ["name"] = user.Name,
        ["aadObjectId"] = user.ObjectId,
        ["email"] = user.Upn,
        ["userPrincipalName"] = user.Upn,
        ["tenantId"] = config.TenantId,
        ["userRole"] = "user",
    };

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = new { code, message } }, statusCode: status);
}
