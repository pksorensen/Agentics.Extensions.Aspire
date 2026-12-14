using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>What the platform does with one request body member a caller sends.</summary>
public enum FieldAction
{
    /// <summary>Present (and not null): the platform's own 400, naming the member. Nothing is sent upstream.</summary>
    Refuse,
    /// <summary>Present (and not null): removed before the request goes upstream, on both planes (the passthrough plane
    /// deletes the member's bytes and leaves every other byte as it came). Only for a member that changes nothing about
    /// how the request is processed: an attribution id (spec §9.10 rule 3).</summary>
    Strip,
    /// <summary>Present with a value outside <see cref="FieldRule.Allowed"/>: refused like <see cref="Refuse"/>.
    /// Absent (or null) with an <see cref="FieldRule.Insert"/>: the platform adds that value, on both planes.</summary>
    Allow,
}

/// <summary>
/// One request body member that can change where a request is processed, what the model service keeps, what it
/// costs, how it is routed or who it is attributed to, and what the platform does when a caller sends it.
/// <para><see cref="Path"/> is a top-level member (<c>store</c>) or one level below one (<c>providerOptions.gateway</c>).
/// <see cref="Insert"/> is for top-level members only. A <see cref="Locked"/> rule is the platform's own (an
/// attribution id, a pinned region derived from a model's declared geography): an operator's <c>requestFields</c>
/// cannot relax it, and a configuration that tries stops the platform at start.</para>
/// </summary>
public sealed record FieldRule(string Path, FieldAction Action, string Reason)
{
    /// <summary>For <see cref="FieldAction.Allow"/>: the values a caller may send. Empty: none (only absent or null).</summary>
    public IReadOnlyList<JsonNode?> Allowed { get; init; } = [];

    /// <summary>For <see cref="FieldAction.Allow"/>: the value the platform sends when the caller sent none, because the
    /// model service's own default is not what the platform enforces. Never on a <c>count_tokens</c> request.</summary>
    public JsonNode? Insert { get; init; }

    /// <summary>The platform's own: an operator cannot change it.</summary>
    public bool Locked { get; init; }

    public static FieldRule Refuse(string path, string reason, bool locked = false) => new(path, FieldAction.Refuse, reason) { Locked = locked };

    public static FieldRule Strip(string path, string reason, bool locked = false) => new(path, FieldAction.Strip, reason) { Locked = locked };

    public static FieldRule Allow(string path, string reason, params JsonNode?[] values) => new(path, FieldAction.Allow, reason) { Allowed = values };

    /// <summary>Exactly <paramref name="value"/>: added when absent, any other value refused.</summary>
    public static FieldRule Pin(string path, JsonNode value, string reason, bool locked = false) =>
        new(path, FieldAction.Allow, reason) { Allowed = [value], Insert = value, Locked = locked };

    internal string Top => Path.IndexOf('.') is var i and > 0 ? Path[..i] : Path;
    internal string? Child => Path.IndexOf('.') is var i and > 0 ? Path[(i + 1)..] : null;
}

/// <summary>
/// The platform's check of compliance-affecting request members (region and residency, retention and stored state,
/// training, serving tier and priority, routing, attribution). One rule list per request, from three layers, later
/// ones replacing earlier ones by path:
/// <list type="number">
/// <item><see cref="Baseline"/>: what the protocol itself defines (OpenAI Responses stores by default; Anthropic
/// Messages has a fast mode and an inference region), for every upstream that speaks it, whatever its provider;</item>
/// <item>the upstream's provider (<see cref="INativeKeyProvider.RequestFields"/>): what that service adds (a
/// gateway's routing members, a pinned region from the model's geography);</item>
/// <item>the operator (<c>upstreams[].requestFields</c>): a field the operator allows, refuses or pins, never a
/// <see cref="FieldRule.Locked"/> one.</item>
/// </list>
/// The check runs on the raw body before the data plane is chosen, so the full and the passthrough plane enforce the
/// same thing. A caller that explicitly asks for something the platform does not allow gets the platform's 400 naming
/// the member: the request is never quietly changed into something the caller did not ask for. Only a member's
/// absence is filled in (<see cref="FieldRule.Insert"/>), and an attribution id, which changes nothing about how the
/// request is processed, is removed (<see cref="FieldAction.Strip"/>); on the passthrough plane both are byte edits,
/// as the model name is replaced there.
/// </summary>
public static class RequestFields
{
    public const string OwnedReason = "set by the platform; a request must not carry it.";

    /// <summary>An end-user id at the model service (spec §9.10 rule 3): platform-owned whether or not the platform
    /// sets one, because a caller could otherwise name a person to a third party. Removed on both planes: it changes
    /// nothing about how the request is processed, and standard SDKs and coding CLIs send one on their own (Claude
    /// Code sends <c>metadata.user_id</c> on every request), so refusing it would refuse them.</summary>
    public const string AttributionReason = "an end-user id is reported to the model service; it is set by the platform, never by a request";

    private static readonly FieldRule[] Responses =
    [
        FieldRule.Pin("store", false, "a stored response is kept by the model service (OpenAI: 30 days of application state); this platform keeps nothing there"),
        FieldRule.Allow("background", "background mode keeps the response at the model service", false),
        FieldRule.Refuse("previous_response_id", "it reads a response stored at the model service, which this platform does not store (store is false)"),
        FieldRule.Refuse("conversation", "a conversation is state stored at the model service"),
        FieldRule.Refuse("prompt", "it names a prompt stored in the model service account, which every registration of this upstream shares"),
        FieldRule.Allow("service_tier", "another service tier changes the price and how the request is processed", "auto", "default"),
        FieldRule.Strip("user", AttributionReason, locked: true),
        FieldRule.Strip("safety_identifier", AttributionReason, locked: true),
    ];

    private static readonly FieldRule[] Chat =
    [
        FieldRule.Allow("store", "a stored completion is kept by the model service", false),
        FieldRule.Allow("service_tier", "another service tier changes the price and how the request is processed", "auto", "default"),
        // Azure OpenAI "on your data": the service itself calls a search index or database the caller names.
        FieldRule.Refuse("data_sources", "it makes the model service read from a data source the caller names"),
        FieldRule.Strip("user", AttributionReason, locked: true),
        FieldRule.Strip("safety_identifier", AttributionReason, locked: true),
    ];

    private static readonly FieldRule[] Messages =
    [
        FieldRule.Strip("user_profile_id", AttributionReason, locked: true),
        FieldRule.Refuse("inference_geo", "where inference runs follows the model's declared geography; this upstream offers no choice"),
        FieldRule.Allow("speed", "fast mode is priced at a premium", "standard"),
        FieldRule.Allow("service_tier", "priority capacity is the operator's commitment", "auto", "standard_only"),
        FieldRule.Strip("metadata.user_id", AttributionReason, locked: true),
    ];

    /// <summary>Every member any protocol's baseline rules (location, retention, price, data access, attribution).
    /// An operator may tighten or widen their values, but may not have the platform remove one of them nor relay it
    /// without a rule (spec §9.10 rule 2): a configuration that tries stops the platform at start.</summary>
    public static readonly IReadOnlySet<string> BaselinePaths =
        new HashSet<string>(Responses.Concat(Chat).Concat(Messages).Select(r => r.Path), StringComparer.Ordinal);

    /// <summary>The rules every upstream gets for <paramref name="protocol"/>.</summary>
    public static IReadOnlyList<FieldRule> Baseline(string protocol) => protocol switch
    {
        "openai.responses" => Responses,
        "openai.chat" => Chat,
        DataPlane.Anthropic => Messages,
        _ => [],
    };

    /// <summary>The rules of one request: baseline, then provider, then operator, by path.</summary>
    public static IReadOnlyList<FieldRule> Merge(IEnumerable<FieldRule> baseline, IEnumerable<FieldRule> provider, IEnumerable<FieldRule>? operatorRules,
        IReadOnlySet<string>? removedByOperator = null)
    {
        var byPath = new Dictionary<string, FieldRule>(StringComparer.Ordinal);
        foreach (var r in baseline) byPath[r.Path] = r;
        foreach (var r in provider) byPath[r.Path] = r;
        foreach (var path in removedByOperator ?? new HashSet<string>())
            if (byPath.TryGetValue(path, out var existing) && !existing.Locked) byPath.Remove(path);
        foreach (var r in operatorRules ?? [])
            if (!byPath.TryGetValue(r.Path, out var existing) || !existing.Locked) byPath[r.Path] = r;
        return byPath.Values.ToList();
    }

    /// <summary>The outcome of <see cref="Check"/>.</summary>
    /// <param name="Field">The refused member, or null when the request may go.</param>
    /// <param name="Message">The 400's message.</param>
    /// <param name="Strip">Members to remove (both planes).</param>
    /// <param name="Inserts">Top-level members to add (or whose null to replace).</param>
    public sealed record Verdict(string? Field, string? Message, IReadOnlyList<string> Strip, IReadOnlyList<(string Member, JsonNode Value)> Inserts)
    {
        public static readonly Verdict Pass = new(null, null, [], []);
        public bool Refused => Field is not null;
        /// <summary>The body is malformed for the check (a ruled member named twice, a body the reader cannot walk):
        /// spec §9.8 <c>invalid_request</c>, not <c>field_not_allowed</c>.</summary>
        public bool Malformed { get; init; }
        /// <summary>The protocol code of a refusal (spec §9.8).</summary>
        public string? Code => !Refused ? null : Malformed ? "invalid_request" : "field_not_allowed";
        public bool Changes => Strip.Count > 0 || Inserts.Count > 0;
    }

    private readonly record struct Slice(int Start, int Length);

    /// <summary>Judges one request body against <paramref name="rules"/> without building the document: only the
    /// members the rules name are read. A ruled member named twice is refused (the platform would judge one and the
    /// upstream might use the other).</summary>
    public static Verdict Check(ReadOnlySpan<byte> json, IReadOnlyList<FieldRule> rules, bool passthrough, bool countOnly)
    {
        if (rules.Count == 0) return Verdict.Pass;
        var tops = new HashSet<string>(rules.Select(r => r.Top), StringComparer.Ordinal);
        var found = new Dictionary<string, Slice>(StringComparer.Ordinal);
        try
        {
            var reader = new Utf8JsonReader(json);
            // Not an object: ModelPeek.Read already refused it (a request body is a JSON object).
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return Verdict.Pass;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                var name = reader.GetString()!;
                reader.Read();
                if (tops.Contains(name))
                {
                    if (found.ContainsKey(name)) return new Verdict(name, $"{name}: named more than once.", [], []) { Malformed = true };
                    var start = (int)reader.TokenStartIndex;
                    reader.Skip();
                    found[name] = new Slice(start, (int)reader.BytesConsumed - start);
                }
                else reader.Skip();
            }
        }
        // Fail closed: a body the reader cannot walk (too deep, NaN, comments, a bad escape in a name) is not sent on
        // unjudged. ModelPeek.Read, which uses the same reader, already answers such a body with a 400 before this
        // check runs; this is the second lock, not the first.
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            return new Verdict("body", "The request body is not JSON this platform can read; nothing was sent.", [], []) { Malformed = true };
        }

        var strip = new List<string>();
        var inserts = new List<(string, JsonNode)>();
        foreach (var rule in rules)
        {
            JsonNode? value = null;
            var present = false;
            if (found.TryGetValue(rule.Top, out var slice))
            {
                JsonNode? top;
                // The slice is valid JSON (the reader walked it), so a parse failure is a member named twice inside it.
                try { top = JsonNode.Parse(json.Slice(slice.Start, slice.Length)); }
                catch (JsonException) { return new Verdict(rule.Top, $"{rule.Top}: a member is named more than once.", [], []) { Malformed = true }; }
                if (rule.Child is null) (value, present) = (top, top is not null);
                else if (top is JsonObject parent)
                {
                    try
                    {
                        // A duplicate member inside the parent throws on first access.
                        if (parent.Count(p => p.Key == rule.Child) > 1) return new Verdict(rule.Path, $"{rule.Path}: named more than once.", [], []) { Malformed = true };
                        value = parent[rule.Child];
                        present = value is not null;
                    }
                    catch (ArgumentException) { return new Verdict(rule.Path, $"{rule.Path}: named more than once.", [], []) { Malformed = true }; }
                }
            }

            switch (rule.Action)
            {
                case FieldAction.Refuse when present:
                    return new Verdict(rule.Path, $"{rule.Path}: {rule.Reason}", [], []);
                case FieldAction.Strip when present:
                    strip.Add(rule.Path);
                    break;
                case FieldAction.Allow when present && !rule.Allowed.Any(a => JsonNode.DeepEquals(a, value)):
                    var allowed = rule.Allowed.Count == 0 ? "leave it out" : "allowed: " + string.Join(", ", rule.Allowed.Select(Show));
                    return new Verdict(rule.Path, $"{rule.Path}: {Show(value)} is not allowed on this platform; {rule.Reason} ({allowed}).", [], []);
                case FieldAction.Allow when !present && rule.Insert is not null && rule.Child is null && !countOnly:
                    inserts.Add((rule.Path, rule.Insert));
                    break;
            }
        }
        return strip.Count == 0 && inserts.Count == 0 ? Verdict.Pass : new Verdict(null, null, strip, inserts);
    }

    /// <summary>Full plane: the verdict's removals and insertions on the parsed body.</summary>
    public static void Apply(JsonObject body, Verdict verdict)
    {
        foreach (var path in verdict.Strip)
        {
            var dot = path.IndexOf('.');
            if (dot < 0) body.Remove(path);
            else if (body[path[..dot]] is JsonObject parent)
            {
                parent.Remove(path[(dot + 1)..]);
                if (parent.Count == 0) body.Remove(path[..dot]);
            }
        }
        foreach (var (member, value) in verdict.Inserts) body[member] = value.DeepClone();
    }

    /// <summary>Passthrough plane: the verdict as bytes. A stripped member is deleted with the comma that joined it to
    /// its neighbour (an object it leaves empty stays, as <c>{}</c>); a member sent as <c>null</c> has its value
    /// replaced; an absent one is put first in the object. Every other byte is as it came.</summary>
    /// <exception cref="InvalidOperationException">A member to strip was not found exactly once: the body is never
    /// sent with a member the verdict removes (the caller answers it as unreadable).</exception>
    public static byte[] Apply(byte[] json, Verdict verdict)
    {
        if (!verdict.Changes) return json;
        var stripTop = new HashSet<string>(StringComparer.Ordinal);
        var stripChild = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var path in verdict.Strip)
            if (path.IndexOf('.') < 0) stripTop.Add(path);
        var covered = 0;   // a child whose parent goes too is removed with it
        foreach (var path in verdict.Strip)
        {
            var dot = path.IndexOf('.');
            if (dot < 0) continue;
            if (stripTop.Contains(path[..dot])) covered++;
            else
            {
                if (!stripChild.TryGetValue(path[..dot], out var children)) stripChild[path[..dot]] = children = new HashSet<string>(StringComparer.Ordinal);
                children.Add(path[(dot + 1)..]);
            }
        }

        var splices = new List<(int Start, int Length, byte[] Bytes)>();
        var reader = new Utf8JsonReader(json);
        reader.Read();
        var open = (int)reader.TokenStartIndex + 1;
        var removed = 0;
        var nulls = new Dictionary<string, Slice>(StringComparer.Ordinal);
        var top = Members(ref reader, 1, (ref Utf8JsonReader r, string name) =>
        {
            if (r.TokenType == JsonTokenType.Null) nulls[name] = new Slice((int)r.TokenStartIndex, 4);
            if (r.TokenType == JsonTokenType.StartObject && stripChild.TryGetValue(name, out var children))
            {
                var inner = Members(ref r, 2, null);
                removed += Delete(inner, children, splices);
            }
            else r.Skip();
        });
        removed += Delete(top, stripTop, splices);
        if (removed + covered != verdict.Strip.Count)
            throw new InvalidOperationException($"Expected to remove {verdict.Strip.Count} member(s), found {removed}.");

        var remaining = top.Count - top.Count(m => stripTop.Contains(m.Name));
        var head = new StringBuilder();
        foreach (var (member, value) in verdict.Inserts)
        {
            var bytes = Encoding.UTF8.GetBytes(value.ToJsonString());
            if (nulls.TryGetValue(member, out var slice)) splices.Add((slice.Start, slice.Length, bytes));
            else
            {
                if (head.Length > 0) head.Append(',');
                head.Append(JsonSerializer.Serialize(member)).Append(':').Append(value.ToJsonString());
            }
        }
        if (head.Length > 0)
        {
            if (remaining > 0) head.Append(',');
            splices.Add((open, 0, Encoding.UTF8.GetBytes(head.ToString())));
        }
        var result = new List<byte>(json.Length + 64);
        var at = 0;
        // An insertion (length 0) before a deletion that starts at the same byte.
        foreach (var (start, length, bytes) in splices.OrderBy(s => s.Start).ThenBy(s => s.Length))
        {
            if (start < at) throw new InvalidOperationException("Overlapping edits.");
            result.AddRange(json.AsSpan(at, start - at).ToArray());
            result.AddRange(bytes);
            at = start + length;
        }
        result.AddRange(json.AsSpan(at).ToArray());
        return result.ToArray();
    }

    /// <summary>One member of an object as bytes: from the opening quote of its name to the end of its value.</summary>
    private readonly record struct Member(string Name, int NameStart, int ValueEnd);

    private delegate void OnValue(ref Utf8JsonReader reader, string name);

    /// <summary>The members of the object the reader is on (its StartObject token, at <paramref name="depth"/> - 1),
    /// in order; leaves the reader on the object's EndObject. <paramref name="onValue"/>, when given, is called on each
    /// value's first token and must leave the reader on its last.</summary>
    private static List<Member> Members(ref Utf8JsonReader reader, int depth, OnValue? onValue)
    {
        var members = new List<Member>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == depth - 1) break;
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != depth) continue;
            var name = reader.GetString()!;
            var nameStart = (int)reader.TokenStartIndex;
            reader.Read();
            if (onValue is null) reader.Skip();
            else onValue(ref reader, name);
            members.Add(new Member(name, nameStart, (int)reader.BytesConsumed));
        }
        return members;
    }

    /// <summary>Byte ranges that delete the named members of one object with their joining commas, by run of adjacent
    /// removed members, so that two deletions never overlap: a run followed by a kept member is deleted up to that
    /// member's name; a run at the end, from the end of the kept member before it; a run that is every member, from
    /// the first name to the last value (the whitespace inside the braces stays).</summary>
    private static int Delete(List<Member> members, HashSet<string> names, List<(int, int, byte[])> splices)
    {
        if (names.Count == 0) return 0;
        var count = 0;
        for (var i = 0; i < members.Count; i++)
        {
            if (!names.Contains(members[i].Name)) continue;
            var first = i;
            while (i + 1 < members.Count && names.Contains(members[i + 1].Name)) i++;
            var last = i;
            count += last - first + 1;
            var (from, to) = last + 1 < members.Count ? (members[first].NameStart, members[last + 1].NameStart)
                : first > 0 ? (members[first - 1].ValueEnd, members[last].ValueEnd)
                : (members[first].NameStart, members[last].ValueEnd);
            splices.Add((from, to - from, []));
        }
        return count;
    }

    private static string Show(JsonNode? value) => value is null ? "null" : value.ToJsonString();
}
