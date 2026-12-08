using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Teams.Emulator;

/// <summary>Who is signed in to which browser. Cookie → person, in memory: a restart signs everyone out.</summary>
public sealed class Sessions
{
    public const string Cookie = "teams_emulator_session";
    private readonly ConcurrentDictionary<string, Person> _sessions = new(StringComparer.Ordinal);
    public readonly ConcurrentDictionary<string, (string Nonce, string ReturnTo, DateTimeOffset Expires)> PendingSignIns = new(StringComparer.Ordinal);

    public Person? Current(HttpContext http) =>
        http.Request.Cookies.TryGetValue(Cookie, out var id) && _sessions.TryGetValue(id, out var p) ? p : null;

    public void SignIn(HttpContext http, Person person)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _sessions[id] = person;
        http.Response.Cookies.Append(Cookie, id, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });
    }

    public void SignOut(HttpContext http)
    {
        if (http.Request.Cookies.TryGetValue(Cookie, out var id)) _sessions.TryRemove(id, out _);
        http.Response.Cookies.Delete(Cookie, new CookieOptions { Path = "/" });
    }
}

/// <summary>The web client's routes: sign-in, the installed apps, chats, messages and the live feed.</summary>
public static class Client
{
    public const string TenantClientName = "tenant";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/signin", SignInStart);
        app.MapPost("/signin", SignInLocal);
        app.MapGet("/signin/callback", SignInCallback);
        app.MapGet("/signout", (HttpContext http, Sessions sessions) => { sessions.SignOut(http); return Results.Redirect("/signin"); });

        var api = app.MapGroup("/api");
        api.MapGet("/me", (HttpContext http, Sessions s, EmulatorConfig config) => s.Current(http) is { } p
            ? Results.Json(new { p.ObjectId, p.Name, p.Upn, p.Initials, emulator = config.Name, signInWithTenant = config.SignIn is not null })
            : Results.Unauthorized());
        api.MapGet("/apps", (EmulatorConfig config) => Results.Json(config.Bots.Select(AppJson)));
        api.MapGet("/apps/{botAppId}/icon", (string botAppId, Connector c) =>
            c.Bot(botAppId)?.ColorIcon is { } icon ? Results.File(icon, "image/png") : Results.NotFound());
        api.MapGet("/chats", Chats);
        api.MapGet("/chats/{conversationId}/messages", Messages);
        api.MapPost("/chats/{conversationId}/messages", Send);
        api.MapPost("/chats/{conversationId}/messages/{messageId}/execute", Execute);
        api.MapGet("/events", Events);
    }

    private static object AppJson(BotApp b) => new
    {
        b.BotAppId,
        b.ShortName,
        b.FullName,
        b.Description,
        b.AccentColor,
        b.Conversational,
        commands = b.Commands,
        icon = b.ColorIcon is null ? null : $"/api/apps/{b.BotAppId}/icon",
    };

    // ------------------------------------------------------------------
    // Sign-in
    // ------------------------------------------------------------------

    private static IResult SignInStart(HttpContext http, EmulatorConfig config, Sessions sessions, string? returnTo)
    {
        returnTo = SafeReturn(returnTo);
        if (config.SignIn is not { } signIn)
            return Results.Content(Pages.LocalSignIn(config, returnTo), "text/html; charset=utf-8");

        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        sessions.PendingSignIns[state] = (nonce, returnTo, DateTimeOffset.UtcNow.AddMinutes(10));
        var url = $"{signIn.Authority}/oauth2/v2.0/authorize?client_id={Uri.EscapeDataString(signIn.ClientId)}"
            + $"&response_type=code&response_mode=query&scope={Uri.EscapeDataString("openid profile email")}"
            + $"&redirect_uri={Uri.EscapeDataString(RedirectUri(http, config))}&state={state}&nonce={nonce}";
        return Results.Redirect(url);
    }

    private static async Task<IResult> SignInLocal(HttpContext http, EmulatorConfig config, Sessions sessions, ChatStore store)
    {
        if (config.SignIn is not null) return Results.BadRequest("Sign-in goes through the tenant.");
        var form = await http.Request.ReadFormAsync();
        var name = form["name"].ToString().Trim();
        if (name.Length == 0) return Results.Redirect("/signin");
        var email = form["email"].ToString().Trim();
        var person = new Person(ObjectIdFor(email.Length > 0 ? email : name), name, email.Length > 0 ? email : null);
        store.Remember(person);
        sessions.SignIn(http, person);
        return Results.Redirect(SafeReturn(form["returnTo"].ToString()));
    }

    private static async Task<IResult> SignInCallback(HttpContext http, EmulatorConfig config, Sessions sessions, ChatStore store,
        IHttpClientFactory clients, ILoggerFactory logs, string? code, string? state, string? error, string? error_description)
    {
        if (config.SignIn is not { } signIn) return Results.Redirect("/signin");
        if (error is not null) return Results.Content(Pages.Error($"The tenant refused the sign-in: {error_description ?? error}"), "text/html; charset=utf-8", statusCode: 400);
        if (state is null || !sessions.PendingSignIns.TryRemove(state, out var pending) || pending.Expires < DateTimeOffset.UtcNow || code is null)
            return Results.Redirect("/signin");

        // The code is redeemed server-side, straight from the tenant's token endpoint over the
        // backchannel, so the id_token is taken as issued rather than re-validated here.
        using var response = await clients.CreateClient(TenantClientName).PostAsync($"{signIn.Authority}/oauth2/v2.0/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri(http, config),
                ["client_id"] = signIn.ClientId,
                ["client_secret"] = signIn.ClientSecret,
                ["scope"] = "openid profile email",
            }));
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        if (!response.IsSuccessStatusCode || (string?)body?["id_token"] is not { } idToken)
        {
            logs.CreateLogger("Teams.Emulator.SignIn").LogWarning("Token exchange failed: {Status} {Body}", (int)response.StatusCode, body?.ToJsonString());
            return Results.Content(Pages.Error("The tenant did not issue a token. See the emulator's log."), "text/html; charset=utf-8", statusCode: 502);
        }

        var claims = JsonNode.Parse(Encoding.UTF8.GetString(Base64Url(idToken.Split('.')[1])))!.AsObject();
        if ((string?)claims["nonce"] is { } nonce && nonce != pending.Nonce) return Results.Redirect("/signin");
        var oid = (string?)claims["oid"] ?? (string?)claims["sub"] ?? throw new InvalidDataException("The id_token has no oid.");
        var person = new Person(oid, (string?)claims["name"] ?? oid, (string?)claims["preferred_username"] ?? (string?)claims["email"]);
        store.Remember(person);
        sessions.SignIn(http, person);
        return Results.Redirect(pending.ReturnTo);
    }

    private static string RedirectUri(HttpContext http, EmulatorConfig config) => $"{Urls.Public(http, config)}/signin/callback";

    private static string SafeReturn(string? returnTo) =>
        !string.IsNullOrEmpty(returnTo) && returnTo.StartsWith('/') && !returnTo.StartsWith("//") ? returnTo : "/";

    internal static string ObjectIdFor(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("teams-emulator-user:" + key.ToLowerInvariant()));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x40);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString();
    }

    private static byte[] Base64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    // ------------------------------------------------------------------
    // Chats
    // ------------------------------------------------------------------

    /// <summary>The signed-in person's chats: one personal chat per installed bot. Opening the
    /// client is what "adds" the apps, so a first visit sends each bot its install events.</summary>
    private static async Task<IResult> Chats(HttpContext http, Sessions sessions, ChatStore store, Connector connector, EmulatorConfig config)
    {
        if (sessions.Current(http) is not { } me) return Results.Unauthorized();
        var publicUrl = Urls.Public(http, config);
        foreach (var bot in config.Bots)
        {
            var (conversation, _) = store.GetOrCreatePersonal(bot.BotAppId, me);
            if (!conversation.Installed)
            {
                conversation.Installed = true;
                await connector.InstallAsync(publicUrl, conversation);
            }
        }
        var chats = store.ForUser(me.ObjectId).Select(c =>
        {
            var bot = connector.Bot(c.BotAppId);
            var last = store.Snapshot(c).LastOrDefault();
            return new
            {
                id = c.Id,
                c.BotAppId,
                title = bot?.ShortName ?? "Bot",
                last = last is null ? null : new { last.Role, preview = Preview(last), last.Timestamp },
                updated = last?.Timestamp ?? c.Created,
            };
        }).OrderByDescending(c => c.updated);
        return Results.Json(chats, Json);
    }

    private static string Preview(ChatMessage m) =>
        !string.IsNullOrWhiteSpace(m.Text) ? (m.Text.Length > 80 ? m.Text[..80] + "…" : m.Text)
        : m.Attachments is { Count: > 0 } ? "Card"
        : m.Informative ?? "";

    private static IResult Messages(string conversationId, HttpContext http, Sessions sessions, ChatStore store)
    {
        if (Own(conversationId, http, sessions, store) is not { } conversation) return Results.NotFound();
        return Results.Json(store.Snapshot(conversation), Json);
    }

    private static async Task<IResult> Send(string conversationId, HttpContext http, Sessions sessions, ChatStore store, Connector connector, EmulatorConfig config)
    {
        if (Own(conversationId, http, sessions, store) is not { } conversation) return Results.NotFound();
        var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject;
        var text = ((string?)body?["text"])?.Trim();
        var value = body?["value"] as JsonObject;
        if (string.IsNullOrEmpty(text) && value is null) return Results.BadRequest();
        var me = conversation.User;
        var message = new ChatMessage
        {
            Id = store.NewActivityId(),
            ConversationId = conversation.Id,
            Role = "user",
            FromId = me.ChannelId,
            FromName = me.Name,
            Text = string.IsNullOrEmpty(text) ? null : text,
            Value = value,
            ReplyToId = (string?)body?["replyToId"],
        };
        // A card submit is sent to the bot but not shown as a bubble, as in Teams.
        if (message.Text is not null) store.Add(conversation, message);
        connector.Deliver(Urls.Public(http, config), conversation, message);
        return Results.Json(message, Json);
    }

    private static async Task<IResult> Execute(string conversationId, string messageId, HttpContext http, Sessions sessions, ChatStore store, Connector connector, EmulatorConfig config)
    {
        if (Own(conversationId, http, sessions, store) is not { } conversation) return Results.NotFound();
        var source = store.FindMessage(conversation, messageId);
        if (source is null || await JsonNode.ParseAsync(http.Request.Body) is not JsonObject action) return Results.NotFound();
        var result = await connector.InvokeAsync(Urls.Public(http, config), conversation, source, action);
        return Results.Json(result ?? new JsonObject());
    }

    private static Conversation? Own(string conversationId, HttpContext http, Sessions sessions, ChatStore store) =>
        sessions.Current(http) is { } me && store.Find(conversationId) is { } c
        && c.User.ObjectId.Equals(me.ObjectId, StringComparison.OrdinalIgnoreCase) ? c : null;

    private static async Task Events(HttpContext http, Sessions sessions, ChatStore store)
    {
        if (sessions.Current(http) is not { } me) { http.Response.StatusCode = 401; return; }
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        var (id, reader) = store.Subscribe(me.ObjectId);
        try
        {
            await http.Response.WriteAsync(": connected\n\n", http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            while (!http.RequestAborted.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    var evt = await reader.ReadAsync(timeout.Token);
                    await http.Response.WriteAsync($"data: {JsonSerializer.Serialize(evt, Json)}\n\n", http.RequestAborted);
                }
                catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
                {
                    await http.Response.WriteAsync(": keep-alive\n\n", http.RequestAborted);
                }
                await http.Response.Body.FlushAsync(http.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            store.Unsubscribe(id);
        }
    }
}
