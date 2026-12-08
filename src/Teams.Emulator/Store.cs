using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Teams.Emulator;

/// <summary>A person, as the tenant named them when they signed in (or as a bot addressed them).</summary>
public sealed record Person(string ObjectId, string Name, string? Upn)
{
    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));
    /// <summary>Teams' channel account id for a user: <c>29:</c> + an opaque id.</summary>
    public string ChannelId => "29:" + ObjectId;
}

/// <summary>One message in a chat: a person's, or a bot's (possibly still streaming).</summary>
public sealed class ChatMessage
{
    public required string Id { get; init; }
    public required string ConversationId { get; init; }
    /// <summary><c>user</c> or <c>bot</c>.</summary>
    public required string Role { get; init; }
    public required string FromId { get; init; }
    public required string FromName { get; init; }
    public string? Text { get; set; }
    public string? TextFormat { get; set; }
    public JsonArray? Attachments { get; set; }
    public string? AttachmentLayout { get; set; }
    public JsonObject? Value { get; set; }
    public string? ReplyToId { get; set; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Edited { get; set; }
    public bool Deleted { get; set; }
    /// <summary>Teams streaming: <c>informative</c>, <c>streaming</c> or <c>final</c>; null for an ordinary message.</summary>
    public string? StreamState { get; set; }
    public string? Informative { get; set; }
    public int StreamSequence { get; set; }
    /// <summary>Set when the bot did not take the message, so the client can say so.</summary>
    public string? DeliveryError { get; set; }
}

public sealed class Conversation
{
    public required string Id { get; init; }
    public required string BotAppId { get; init; }
    public required Person User { get; set; }
    public string ConversationType { get; init; } = "personal";
    public DateTimeOffset Created { get; init; } = DateTimeOffset.UtcNow;
    public bool Installed { get; set; }
    public List<ChatMessage> Messages { get; init; } = [];
}

/// <summary>An event for the browser: a message created or changed, or a bot typing.</summary>
public sealed record ClientEvent(string Type, string ConversationId, ChatMessage? Message = null, string? FromName = null);

/// <summary>
/// Conversations, people and the live feed to browsers. In memory, written to
/// <c>conversations.json</c> in the data directory after each change so a restart keeps the chats.
/// </summary>
public sealed class ChatStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, Conversation> _conversations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Person> _people = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, (string UserId, Channel<ClientEvent> Channel)> _subscribers = new();
    private readonly string? _file;
    private long _lastId;
    private int _saveScheduled;

    public ChatStore(EmulatorConfig config, ILogger<ChatStore> logger)
    {
        if (config.DataDir is { } dir)
        {
            Directory.CreateDirectory(dir);
            _file = Path.Combine(dir, "conversations.json");
            try
            {
                if (File.Exists(_file) && JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(_file), Json) is { } snap)
                {
                    foreach (var c in snap.Conversations) _conversations[c.Id] = c;
                    foreach (var p in snap.People) _people[p.ObjectId] = p;
                }
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "Could not read {File}; starting with no chats.", _file);
            }
        }
    }

    public static string PersonalConversationId(string botAppId, string userObjectId)
    {
        // Teams' personal-chat ids look like "a:1x…": opaque, stable per bot and user.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{botAppId}|{userObjectId.ToLowerInvariant()}"));
        return "a:" + Convert.ToBase64String(hash, 0, 24).Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Activity ids are millisecond timestamps in Teams; kept unique and increasing here.</summary>
    public string NewActivityId()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        while (true)
        {
            var last = Interlocked.Read(ref _lastId);
            var next = Math.Max(now, last + 1);
            if (Interlocked.CompareExchange(ref _lastId, next, last) == last) return next.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public void Remember(Person person)
    {
        lock (_gate)
        {
            _people[person.ObjectId] = person;
            foreach (var c in _conversations.Values.Where(c => c.User.ObjectId.Equals(person.ObjectId, StringComparison.OrdinalIgnoreCase)))
                c.User = person;
        }
        ScheduleSave();
    }

    public Person? FindPerson(string idOrChannelId)
    {
        var id = idOrChannelId.StartsWith("29:", StringComparison.Ordinal) ? idOrChannelId[3..] : idOrChannelId;
        lock (_gate) return _people.TryGetValue(id, out var p) ? p : null;
    }

    /// <summary>The personal chat between a person and a bot, created on first use.
    /// Returns whether it was new, so the caller can send the bot its install event.</summary>
    public (Conversation Conversation, bool Created) GetOrCreatePersonal(string botAppId, Person user)
    {
        var id = PersonalConversationId(botAppId, user.ObjectId);
        lock (_gate)
        {
            if (_conversations.TryGetValue(id, out var existing)) return (existing, false);
            var created = new Conversation { Id = id, BotAppId = botAppId, User = user };
            _conversations[id] = created;
            ScheduleSave();
            return (created, true);
        }
    }

    public Conversation? Find(string conversationId)
    {
        lock (_gate) return _conversations.TryGetValue(conversationId, out var c) ? c : null;
    }

    public IReadOnlyList<Conversation> ForUser(string objectId)
    {
        lock (_gate)
            return _conversations.Values.Where(c => c.User.ObjectId.Equals(objectId, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public ChatMessage? FindMessage(Conversation conversation, string id)
    {
        lock (_gate) return conversation.Messages.FirstOrDefault(m => m.Id == id);
    }

    public List<ChatMessage> Snapshot(Conversation conversation)
    {
        lock (_gate) return conversation.Messages.Where(m => !m.Deleted).ToList();
    }

    public void Add(Conversation conversation, ChatMessage message)
    {
        lock (_gate) conversation.Messages.Add(message);
        Changed(conversation, message);
    }

    /// <summary>Applies a change under the store's lock, then tells the browsers.</summary>
    public T Mutate<T>(Conversation conversation, ChatMessage message, Func<ChatMessage, T> change)
    {
        T result;
        lock (_gate) result = change(message);
        Changed(conversation, message);
        return result;
    }

    public void Typing(Conversation conversation, string fromName) =>
        Publish(conversation, new ClientEvent("typing", conversation.Id, FromName: fromName));

    private void Changed(Conversation conversation, ChatMessage message)
    {
        Publish(conversation, new ClientEvent("message", conversation.Id, message));
        ScheduleSave();
    }

    private void Publish(Conversation conversation, ClientEvent evt)
    {
        foreach (var (_, sub) in _subscribers)
            if (sub.UserId.Equals(conversation.User.ObjectId, StringComparison.OrdinalIgnoreCase))
                sub.Channel.Writer.TryWrite(evt);
    }

    public (Guid Id, ChannelReader<ClientEvent> Reader) Subscribe(string userObjectId)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<ClientEvent>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        _subscribers[id] = (userObjectId, channel);
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id) => _subscribers.TryRemove(id, out _);

    private void ScheduleSave()
    {
        if (_file is null || Interlocked.Exchange(ref _saveScheduled, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);
            Interlocked.Exchange(ref _saveScheduled, 0);
            string json;
            lock (_gate) json = JsonSerializer.Serialize(new StoreFile(_conversations.Values.ToList(), _people.Values.ToList()), Json);
            var temp = _file + ".tmp";
            await File.WriteAllTextAsync(temp, json).ConfigureAwait(false);
            File.Move(temp, _file, overwrite: true);
        });
    }

    private sealed record StoreFile(List<Conversation> Conversations, List<Person> People);
}
