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
/// <para><see cref="Path"/> is a member path (<see cref="FieldPath"/>): a top-level member (<c>store</c>), a member
/// below one (<c>providerOptions.gateway</c>, <c>prompt_cache_options.ttl</c>), every element of an array
/// (<c>include[*]</c>, <c>messages[*].content[*].cache_control.ttl</c>), every member of an object
/// (<c>providerOptions.*</c>), or the elements of an array by a type member (<c>tools[*]{type}</c>: the types a caller
/// may send; <c>tools[*]{type=web_search_*}</c>: one family of them). <see cref="FieldAction.Strip"/> is for a top-level
/// member or one below one, <see cref="Insert"/> for top-level members only: a rule deeper than that refuses or allows,
/// so the passthrough plane never has to edit anything but the top two levels of a body. A <see cref="Locked"/> rule is the platform's own (an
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

    /// <summary>For a type rule (<c>tools[*]{type}</c>): requirements on an element of a type the platform accepts
    /// (an element of a type the list or an operator's family rule allows).</summary>
    public IReadOnlyList<TypeCondition> Conditions { get; init; } = [];

    /// <summary>The types a caller may send in an array of typed elements (<c>tools[*]{type}</c>). An entry is an exact
    /// type, a name with a date (<c>bash_*</c>: <c>bash_20250124</c>, see <see cref="FieldPath.Matches"/>) or null for an
    /// element without the type member. Anything else is refused, so a type the platform has not judged fails closed.
    /// Locked: an operator widens it with a family rule (<c>tools[*]{type=web_search_*}</c>, action allow), never by
    /// replacing the list.</summary>
    public static FieldRule Types(string arrayPath, string member, string reason, IEnumerable<string?> allowed, params TypeCondition[] conditions) =>
        new($"{arrayPath}{{{member}}}", FieldAction.Allow, reason)
        {
            Allowed = [.. allowed.Select(a => a is null ? null : (JsonNode)JsonValue.Create(a))], Conditions = conditions, Locked = true,
        };

    /// <summary>For a rule on a member of the elements of an array (<c>input[*].id</c>): the type member
    /// (<c>type</c>) that the element holding the member must lack, absent or null, for the rule to apply. An element
    /// that has it is judged by the array's type rules instead. Null: the rule applies to every element.</summary>
    public string? Untyped { get; init; }

    /// <summary><paramref name="member"/> refused on an element of <paramref name="arrayPath"/> that has no
    /// <paramref name="typeMember"/> (absent or null): an OpenAI <c>item_reference</c> may leave out its type, so an
    /// untyped <c>{"id":"msg_1"}</c> in <c>input</c> is one, while an untyped <c>{"role":…,"content":…}</c> is a
    /// message and carries no id.</summary>
    public static FieldRule RefuseUntyped(string arrayPath, string typeMember, string member, string reason)
    {
        var rule = new FieldRule($"{arrayPath}.{member}", FieldAction.Refuse, reason) { Untyped = typeMember };
        var steps = rule.Compiled.Steps;
        if (rule.Compiled.Predicate is not null || steps.Count < 2 || !steps[^2].Each || steps[^1].Name is null || steps[^1].Each)
            throw new FormatException($"'{rule.Path}': an untyped rule names one member of the elements of an array.");
        return rule;
    }

    /// <summary>One family of typed elements (<c>tools[*]{type=code_execution_*}</c>), refused.</summary>
    public static FieldRule RefuseType(string arrayPath, string member, string pattern, string reason, bool locked = false) =>
        new($"{arrayPath}{{{member}={pattern}}}", FieldAction.Refuse, reason) { Locked = locked };

    private FieldPath? _compiled;

    /// <summary><see cref="Path"/>, parsed.</summary>
    /// <exception cref="FormatException">Not a path of the grammar.</exception>
    public FieldPath Compiled => _compiled ??= FieldPath.Parse(Path);

    internal string Top => Compiled.Steps[0].Name!;
    internal string? Child => Compiled.IsSimple && Compiled.Steps.Count == 2 ? Compiled.Steps[1].Name : null;
}

/// <summary>A requirement on an accepted element of a typed array: an element whose type matches
/// <paramref name="Pattern"/> (and, with <paramref name="FromDate"/>, whose type is dated that day or later) must carry
/// <paramref name="Member"/> (a member path relative to the element) with exactly <paramref name="Value"/>.</summary>
public sealed record TypeCondition(string Pattern, string Member, JsonNode Value, string Reason, string? FromDate = null);

/// <summary>One step of a <see cref="FieldPath"/>: a named member (<see cref="Each"/>: and then every element of the
/// array it holds), or, with a null name, every member of an object.</summary>
public readonly record struct PathStep(string? Name, bool Each);

/// <summary>
/// A ruled member path. The grammar is a strict subset of JSONPath (so API Management can run the same rules with
/// <c>JToken.SelectTokens("$." + path)</c>), with no recursive descent: a <c>cache_control</c> or <c>type</c> inside a
/// tool's <c>input_schema</c> or a <c>tool_use</c>'s <c>input</c> is the caller's data and is never ruled.
/// <code>
/// path      = step *( "." step ) [ predicate ]
/// step      = name [ "[*]" ] / "*"           ; "*": every member of an object (not the first step)
/// predicate = "{" name [ "=" pattern ] "}"   ; only after a step with "[*]"
/// name      = 1*( ALPHA / DIGIT / "_" / "-" )
/// </code>
/// </summary>
public sealed record FieldPath(IReadOnlyList<PathStep> Steps, string? Predicate, string? Pattern)
{
    /// <summary>No wildcard and no predicate, and at most two levels: the paths the platform may strip (and, top-level
    /// only, insert).</summary>
    public bool IsSimple => Predicate is null && Steps.Count <= 2 && Steps.All(s => s.Name is not null && !s.Each);

    /// <summary>A type list (<c>tools[*]{type}</c>).</summary>
    public bool IsTypeList => Predicate is not null && Pattern is null;

    /// <summary>A type family (<c>tools[*]{type=web_search_*}</c>).</summary>
    public bool IsTypeFamily => Pattern is not null;

    /// <summary>The array part of a type rule (<c>tools[*]</c>), which its list and families share.</summary>
    public string Group => Predicate is null ? "" : string.Join('.', Steps.Select(s => s.Name + (s.Each ? "[*]" : ""))) + "{" + Predicate + "}";

    public static FieldPath Parse(string path)
    {
        if (string.IsNullOrEmpty(path)) throw new FormatException("A path is not empty.");
        string? predicate = null, pattern = null;
        var body = path;
        var brace = path.IndexOf('{');
        if (brace >= 0)
        {
            if (!path.EndsWith('}')) throw new FormatException($"'{path}': a predicate {{member}} or {{member=pattern}} ends the path.");
            var inner = path[(brace + 1)..^1];
            body = path[..brace];
            var eq = inner.IndexOf('=');
            predicate = eq < 0 ? inner : inner[..eq];
            pattern = eq < 0 ? null : inner[(eq + 1)..];
            if (!IsName(predicate)) throw new FormatException($"'{path}': the predicate names one member.");
            if (pattern is not null && (pattern.Length == 0 || pattern.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '*')) || pattern.IndexOf('*') is var star and >= 0 && star != pattern.Length - 1))
                throw new FormatException($"'{path}': a type pattern is a name, or a name ending in '*'.");
        }
        var steps = new List<PathStep>();
        foreach (var part in body.Split('.'))
        {
            if (part == "*") { steps.Add(new PathStep(null, false)); continue; }
            var each = part.EndsWith("[*]", StringComparison.Ordinal);
            var name = each ? part[..^3] : part;
            if (!IsName(name)) throw new FormatException($"'{path}': '{part}' is not a member name, a name with [*], or *.");
            steps.Add(new PathStep(name, each));
        }
        if (steps[0].Name is null) throw new FormatException($"'{path}': the first step names a member.");
        if (predicate is not null && !steps[^1].Each) throw new FormatException($"'{path}': a predicate follows an array step ([*]).");
        return new FieldPath(steps, predicate, pattern);
    }

    private static bool IsName(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>Whether <paramref name="type"/> is one of <paramref name="pattern"/>. In a type list (<paramref name="list"/>)
    /// <c>name_*</c> means the name and a date: <c>name_</c>, at most one more word and <c>_</c>, then <c>yyyyMMdd</c> or
    /// <c>yyyy_MM_dd</c> (<c>bash_20250124</c>, <c>tool_search_tool_regex_20251119</c>) — so a list never admits a type
    /// that merely starts like one it names. In a family <c>name*</c> is any type that starts with <c>name</c>.</summary>
    public static bool Matches(string pattern, string type, bool list)
    {
        if (!pattern.EndsWith('*')) return string.Equals(pattern, type, StringComparison.Ordinal);
        var prefix = pattern[..^1];
        if (!type.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return !list || DatedTail.IsMatch(type[prefix.Length..]);
    }

    private static readonly System.Text.RegularExpressions.Regex DatedTail =
        new(@"^(?:[a-z0-9]+_)?(?:[0-9]{8}|[0-9]{4}_[0-9]{2}_[0-9]{2})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The date of a dated type (<c>web_search_20260209</c>: <c>20260209</c>), or null.</summary>
    public static string? DateOf(string type)
    {
        var m = TrailingDate.Match(type);
        return m.Success ? m.Groups[1].Value.Replace("_", "") : null;
    }

    private static readonly System.Text.RegularExpressions.Regex TrailingDate =
        new(@"([0-9]{8}|[0-9]{4}_[0-9]{2}_[0-9]{2})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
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

    // Reasons shared by the rules below. Spec §9.10: a member that changes where a request runs, what the model
    // service keeps, what it costs or how it is routed is refused by name, never quietly changed.
    private const string StoredState = "it uses state stored in the model service account, which every registration of this upstream shares";
    private const string NotZdr = "the model service keeps its state (not covered by zero data retention)";
    private const string ThirdParty = "the model service would send the conversation to a server the caller names";
    private const string CacheWrite = "a longer cache lifetime costs more per cached token and keeps the prompt at the model service for longer";

    /// <summary>The OpenAI tool types that run in the caller's own process. Hosted tools (file search, code interpreter,
    /// web search, image generation, remote MCP) are families below, refused unless the operator allows one.</summary>
    private static readonly string[] OpenAIClientTools =
        ["function", "custom", "namespace", "tool_search", "apply_patch", "local_shell", "computer", "computer_use_preview", "clock", "shell"];

    private static readonly string[] Includable =
    [
        "web_search_call.action.sources", "web_search_call.results", "code_interpreter_call.outputs", "computer_call_output.output.image_url",
        "file_search_call.results", "message.input_image.image_url", "message.output_text.logprobs", "reasoning.encrypted_content",
    ];

    /// <summary>The tools a Responses request may offer at <paramref name="array"/>: client tools by a type list,
    /// OpenAI's hosted tools as families, refused. <c>tools[*]</c>, and <c>input[*].tools[*]</c>: a
    /// <c>tool_search_output</c> item hands the model more tools, which the service then runs like the request's own.</summary>
    private static FieldRule[] OpenAITools(string array) =>
    [
        FieldRule.Types(array, "type", "hosted tools run at the model service; client-side tools are allowed", OpenAIClientTools,
            new TypeCondition("shell", "environment.type", "local", "a hosted shell runs in a container at the model service")),
        FieldRule.RefuseType(array, "type", "mcp", ThirdParty + " (remote MCP servers and connectors)", locked: true),
        FieldRule.RefuseType(array, "type", "code_interpreter", "a code interpreter container keeps files at the model service and runs in the US or the EU only"),
        FieldRule.RefuseType(array, "type", "file_search", "vector stores are " + StoredState),
        FieldRule.RefuseType(array, "type", "web_search*", "hosted web search is billed per call, and its location defaults to the US"),
        FieldRule.RefuseType(array, "type", "image_generation", "image generation calls another model, at its own price"),
        FieldRule.RefuseType(array, "type", "programmatic_tool_calling", "programmatic tool calling is not yet judged by this platform"),
    ];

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
        // Prompt caching. Absent is not neutral at OpenAI (an organisation without zero data retention caches for 24h);
        // the OpenAI provider pins in_memory, every other upstream relays absence.
        FieldRule.Allow("prompt_cache_retention", "a 24-hour prompt cache keeps the prompt's key/value tensors at the model service, possibly outside the region", "in_memory"),
        FieldRule.Allow("prompt_cache_options.ttl", CacheWrite, "30m"),
        FieldRule.Allow("input[*].content[*].prompt_cache_breakpoint.ttl", CacheWrite, "30m"),
        FieldRule.Refuse("prompt_cache_options.comparison_response_id", "it reads a response stored at the model service"),
        FieldRule.Refuse("background_options", "a background response is kept at the model service"),
        FieldRule.Refuse("storage_routing", "it moves what the model service stores to storage the caller names", locked: true),
        FieldRule.Allow("access_programs.cyber", "another safety program changes how the request is processed", "standard"),
        FieldRule.Allow("include[*]", "it is not an output this platform knows", [.. Includable.Select(v => (JsonNode?)v)]),
        FieldRule.Allow("context_management[*].type", "it is not a context edit this platform knows", "compaction"),
        FieldRule.RefuseType("input[*]", "type", "item_reference", "it names an item stored at the model service"),
        // An item reference may leave out its type ({"id":"msg_1"}); an untyped message has a role and no id.
        FieldRule.RefuseUntyped("input[*]", "type", "id", "an item without a type that names an id is a reference to an item stored at the model service"),
        FieldRule.Refuse("input[*].content[*].file_id", "a file uploaded to the model service is " + StoredState),
        FieldRule.Refuse("input[*].content[*].video_id", "a video uploaded to the model service is " + StoredState),
        // A tool call's output: a list of input_text/input_image/input_file (function_call_output,
        // custom_tool_call_output), or one screenshot (computer_call_output).
        FieldRule.Refuse("input[*].output[*].file_id", "a file uploaded to the model service is " + StoredState),
        FieldRule.Refuse("input[*].output.file_id", "a file uploaded to the model service is " + StoredState),
        FieldRule.Allow("input[*].output[*].prompt_cache_breakpoint.ttl", CacheWrite, "30m"),
        .. OpenAITools("tools[*]"),
        .. OpenAITools("input[*].tools[*]"),
    ];

    private static readonly FieldRule[] Chat =
    [
        FieldRule.Allow("store", "a stored completion is kept by the model service", false),
        FieldRule.Allow("service_tier", "another service tier changes the price and how the request is processed", "auto", "default"),
        // Azure OpenAI "on your data": the service itself calls a search index or database the caller names.
        FieldRule.Refuse("data_sources", "it makes the model service read from a data source the caller names"),
        FieldRule.Strip("user", AttributionReason, locked: true),
        FieldRule.Strip("safety_identifier", AttributionReason, locked: true),
        FieldRule.Allow("prompt_cache_retention", "a 24-hour prompt cache keeps the prompt's key/value tensors at the model service, possibly outside the region", "in_memory"),
        FieldRule.Allow("prompt_cache_options.ttl", CacheWrite, "30m"),
        FieldRule.Refuse("web_search_options", "hosted web search is billed per call, and its location defaults to the US"),
        FieldRule.Refuse("audio", "audio output is kept at the model service for up to 24 hours"),
        FieldRule.Allow("modalities[*]", "audio output is kept at the model service for up to 24 hours", "text", "image"),
        FieldRule.Refuse("messages[*].audio.id", "it names audio stored at the model service"),
        FieldRule.Refuse("messages[*].content[*].file.file_id", "a file uploaded to the model service is " + StoredState),
        FieldRule.Types("tools[*]", "type", "only function and custom tools exist on Chat Completions", ["function", "custom"]),
    ];

    /// <summary>The Anthropic tool types that run in the caller's own process, or at the service under zero data
    /// retention. Server tools that keep state or are billed per call are families below.</summary>
    private static readonly string?[] AnthropicClientTools =
    [
        null, "custom", "bash_*", "text_editor_*", "memory_*", "computer_*", "computer_toolset_*", "browser_toolset_*",
        "tool_search_tool_*", "wait_*",
    ];

    /// <summary>Every place a Messages request carries a content block (each may hold a <c>cache_control</c>, and an
    /// image or a document a <c>source</c>): a message's block; a block in a tool result, a search result or an MCP
    /// tool result; a block of a document whose source is <c>content</c>, at the top or in a tool result; the text
    /// of a search result in a tool result; and the document a web fetch result holds, with its content source.</summary>
    private static readonly string[] ContentBlocks =
    [
        "messages[*].content[*]",
        "messages[*].content[*].content[*]",
        "messages[*].content[*].source.content[*]",
        "messages[*].content[*].content[*].content[*]",
        "messages[*].content[*].content[*].source.content[*]",
        "messages[*].content[*].content.content",
        "messages[*].content[*].content.content.source.content[*]",
    ];

    /// <summary>Where a Messages request carries a <c>cache_control</c>: at the top (automatic caching), on a system
    /// block, on every content block (<see cref="ContentBlocks"/>), and on a tool.</summary>
    private static readonly string[] CacheControlTtl =
    [
        "cache_control.ttl", "system[*].cache_control.ttl", .. ContentBlocks.Select(b => b + ".cache_control.ttl"), "tools[*].cache_control.ttl",
    ];

    private static readonly FieldRule[] Messages =
    [
        FieldRule.Strip("user_profile_id", AttributionReason, locked: true),
        FieldRule.Refuse("inference_geo", "where inference runs follows the model's declared geography; this upstream offers no choice"),
        FieldRule.Allow("speed", "fast mode is priced at a premium", "standard"),
        FieldRule.Allow("service_tier", "priority capacity is the operator's commitment", "auto", "standard_only"),
        FieldRule.Strip("metadata.user_id", AttributionReason, locked: true),
        // A one-hour cache write costs 2x the input price (five minutes: 1.25x) and keeps the prompt for an hour.
        .. CacheControlTtl.Select(p => FieldRule.Allow(p, CacheWrite, "5m")),
        FieldRule.Refuse("container", "a code execution container and its files are kept at the model service for 30 days, and skills are " + StoredState),
        FieldRule.Refuse("mcp_servers", ThirdParty + "; not covered by zero data retention", locked: true),
        FieldRule.Refuse("thread", "a thread is kept at the model service (up to an hour); " + NotZdr),
        FieldRule.Refuse("fallbacks", "a fallback model is outside the grant and has its own price", locked: true),
        FieldRule.Refuse("fallback_credit_token", "it reprices this request with a token from another one"),
        FieldRule.Refuse("billing_policy", "who pays for a request is set by the platform", locked: true),
        FieldRule.Refuse("diagnostics.previous_message_id", "it links this request to an earlier one at the model service, which keeps a fingerprint"),
        FieldRule.Types("tools[*]", "type", "server tools that keep state, call another model or are billed per call are refused unless the operator allows them; client tools are allowed", AnthropicClientTools,
            new TypeCondition("web_search_*", "allowed_callers", new JsonArray("direct"), "from this version on, search may be called from code execution, which is not covered by zero data retention", FromDate: "20260209"),
            new TypeCondition("web_fetch_*", "allowed_callers", new JsonArray("direct"), "from this version on, fetch may be called from code execution, which is not covered by zero data retention", FromDate: "20260209")),
        FieldRule.RefuseType("tools[*]", "type", "web_search_*", "server web search is billed per call"),
        FieldRule.RefuseType("tools[*]", "type", "web_fetch_*", "server web fetch makes the model service fetch what the conversation names"),
        FieldRule.RefuseType("tools[*]", "type", "code_execution_*", "a code execution container is kept at the model service for 30 days; " + NotZdr),
        FieldRule.RefuseType("tools[*]", "type", "advisor_*", "the advisor calls a second model, at its own price"),
        FieldRule.RefuseType("tools[*]", "type", "mcp_toolset", ThirdParty, locked: true),
        FieldRule.Allow("tools[*].allowed_callers", "a tool called from code execution keeps its container at the model service for 30 days; " + NotZdr, new JsonArray("direct")),
        // A source the model service reads: inline data, or (url) one it fetches. A file is the Files API.
        .. ContentBlocks.Select(b => FieldRule.Allow(b + ".source.type", "a file uploaded to the model service is " + StoredState, "base64", "text", "content", "url")),
        FieldRule.RefuseType("messages[*].content[*]", "type", "container_upload", "it puts a file uploaded to the model service into a container; " + StoredState),
    ];

    /// <summary>Every member any protocol's baseline rules (location, retention, price, data access, attribution).
    /// An operator may tighten or widen their values, but may not have the platform remove one of them nor relay it
    /// without a rule (spec §9.10 rule 2): a configuration that tries stops the platform at start.</summary>
    public static readonly IReadOnlySet<string> BaselinePaths =
        new HashSet<string>(Responses.Concat(Chat).Concat(Messages).Select(r => r.Path), StringComparer.Ordinal);

    /// <summary>The protocols with a baseline.</summary>
    public static readonly IReadOnlyList<string> Protocols = ["openai.chat", "openai.responses", DataPlane.Anthropic];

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
            if (!rule.Compiled.IsSimple) continue;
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
        if (rules.Any(r => !r.Compiled.IsSimple) && Deep(json, rules) is { } refused) return refused;
        return strip.Count == 0 && inserts.Count == 0 ? Verdict.Pass : new Verdict(null, null, strip, inserts);
    }

    /// <summary>A member named twice in an object on a ruled path.</summary>
    private sealed class DuplicateMemberException(string path) : Exception(path)
    {
        public string Path { get; } = path;
    }

    /// <summary>The rules below the top two levels, on the whole body. Every object the walk passes through is checked
    /// for the member it steps into being named twice; nothing the rules do not name is looked at, so a <c>type</c> or
    /// <c>cache_control</c> inside a tool's schema or a tool call's input is never judged.</summary>
    private static Verdict? Deep(ReadOnlySpan<byte> json, IReadOnlyList<FieldRule> rules)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json.ToArray()); }
        catch (JsonException) { return new Verdict("body", "The request body is not JSON this platform can read; nothing was sent.", [], []) { Malformed = true }; }
        using (document)
        {
            var root = document.RootElement;
            var groups = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var rule in rules)
                {
                    var path = rule.Compiled;
                    if (path.IsSimple) continue;
                    if (path.Predicate is not null)
                    {
                        if (groups.Add(path.Group) && Group(root, path, rules) is { } typed) return typed;
                        continue;
                    }
                    var found = new List<(JsonElement Value, string At)>();
                    if (rule.Untyped is { } typeMember) Untyped(root, path.Steps, typeMember, found);
                    else Walk(root, path.Steps, 0, "", found);
                    foreach (var (value, at) in found)
                    {
                        switch (rule.Action)
                        {
                            case FieldAction.Refuse:
                                return new Verdict(at, $"{at}: {rule.Reason}", [], []);
                            case FieldAction.Allow when !rule.Allowed.Any(a => a is not null && JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(a))):
                                return NotAllowed(at, value, rule);
                            case FieldAction.Strip:
                                // FieldRule's contract: a strip deeper than two levels is refused, never half-applied.
                                return new Verdict(at, $"{at}: {rule.Reason}", [], []);
                        }
                    }
                }
            }
            catch (DuplicateMemberException e) { return new Verdict(e.Path, $"{e.Path}: named more than once.", [], []) { Malformed = true }; }
        }
        return null;
    }

    private static Verdict NotAllowed(string at, JsonElement value, FieldRule rule)
    {
        var allowed = rule.Allowed.Count == 0 ? "leave it out" : "allowed: " + string.Join(", ", rule.Allowed.Select(Show));
        return new Verdict(at, $"{at}: {Show(value)} is not allowed on this platform; {rule.Reason} ({allowed}).", [], []);
    }

    /// <summary>Every value at <paramref name="steps"/> from <paramref name="node"/>, with its path in the form
    /// <c>JToken.Path</c> gives (<c>messages[0].content[1].cache_control.ttl</c>). Null is absent at every depth; a step
    /// into something that is not an object (or, with [*], not an array) finds nothing.</summary>
    private static void Walk(JsonElement node, IReadOnlyList<PathStep> steps, int i, string at, List<(JsonElement, string)> found)
    {
        if (node.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
        if (i == steps.Count) { found.Add((node, at)); return; }
        if (node.ValueKind != JsonValueKind.Object) return;
        var step = steps[i];
        if (step.Name is null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in node.EnumerateObject())
                if (!seen.Add(p.Name)) throw new DuplicateMemberException(Join(at, p.Name));
            foreach (var p in node.EnumerateObject()) Walk(p.Value, steps, i + 1, Join(at, p.Name), found);
            return;
        }
        if (Single(node, step.Name, at) is not { } child) return;
        var here = Join(at, step.Name);
        if (!step.Each) { Walk(child, steps, i + 1, here, found); return; }
        if (child.ValueKind != JsonValueKind.Array) return;
        var k = 0;
        foreach (var element in child.EnumerateArray()) Walk(element, steps, i + 1, $"{here}[{k++}]", found);
    }

    /// <summary>The values of the last step of <paramref name="steps"/> on the elements (the step before, an array)
    /// that have no <paramref name="typeMember"/> or have it null; a non-null value only, as <see cref="Walk"/>.</summary>
    private static void Untyped(JsonElement root, IReadOnlyList<PathStep> steps, string typeMember, List<(JsonElement, string)> found)
    {
        var elements = new List<(JsonElement Value, string At)>();
        Walk(root, [.. steps.Take(steps.Count - 1)], 0, "", elements);
        foreach (var (element, at) in elements)
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            if (Single(element, typeMember, at) is { ValueKind: not JsonValueKind.Null }) continue;
            if (Single(element, steps[^1].Name!, at) is { ValueKind: not JsonValueKind.Null } value) found.Add((value, Join(at, steps[^1].Name!)));
        }
    }

    /// <summary>The one member <paramref name="name"/> of an object, or null; named twice throws.</summary>
    private static JsonElement? Single(JsonElement node, string name, string at)
    {
        JsonElement? value = null;
        foreach (var p in node.EnumerateObject())
        {
            if (!p.NameEquals(name)) continue;
            if (value is not null) throw new DuplicateMemberException(Join(at, name));
            value = p.Value;
        }
        return value;
    }

    private static string Join(string at, string name) => at.Length == 0 ? name : at + "." + name;

    /// <summary>The elements of a typed array (<c>tools[*]</c>) against the type list and the families of its group.
    /// The most specific family that matches an element's type (the longest pattern) decides; with none, the list
    /// does. An accepted element must meet the list's conditions. With a list, the array is judged strictly: not an
    /// array, an element that is not an object, or a type that is not a string is refused (a list that cannot be
    /// applied does not let anything through).</summary>
    private static Verdict? Group(JsonElement root, FieldPath anyOf, IReadOnlyList<FieldRule> rules)
    {
        var members = rules.Where(r => r.Compiled.Predicate is not null && r.Compiled.Group == anyOf.Group).ToList();
        var list = members.FirstOrDefault(r => r.Compiled.IsTypeList);
        var families = members.Where(r => r.Compiled.IsTypeFamily).OrderByDescending(r => r.Compiled.Pattern!.Length).ToList();
        var steps = anyOf.Steps;
        var arrays = new List<(JsonElement Value, string At)>();
        // To the arrays themselves: the last step without its [*].
        Walk(root, [.. steps.Take(steps.Count - 1), new PathStep(steps[^1].Name, false)], 0, "", arrays);
        var member = anyOf.Predicate!;
        foreach (var (array, at) in arrays)
        {
            if (array.ValueKind != JsonValueKind.Array)
            {
                if (list is null) continue;
                return new Verdict(at, $"{at}: must be an array on this platform; {list.Reason}.", [], []);
            }
            var k = 0;
            foreach (var element in array.EnumerateArray())
            {
                var here = $"{at}[{k++}]";
                if (element.ValueKind != JsonValueKind.Object)
                {
                    if (list is null) continue;
                    return new Verdict(here, $"{here}: must be an object on this platform; {list.Reason}.", [], []);
                }
                var typeAt = here + "." + member;
                var value = Single(element, member, here);
                string? type = null;
                if (value is { ValueKind: not JsonValueKind.Null } v)
                {
                    if (v.ValueKind != JsonValueKind.String)
                    {
                        if (list is null) continue;
                        return new Verdict(typeAt, $"{typeAt}: {Show(v)} is not allowed on this platform; {list.Reason}.", [], []);
                    }
                    type = v.GetString()!;
                }
                var family = type is null ? null : families.FirstOrDefault(f => FieldPath.Matches(f.Compiled.Pattern!, type, list: false));
                if (family is { Action: FieldAction.Refuse })
                    return new Verdict(typeAt, $"{typeAt}: \"{type}\" is not allowed on this platform; {family.Reason}.", [], []);
                if (family is null && list is not null
                    && !list.Allowed.Any(a => a is null ? type is null : type is not null && FieldPath.Matches(a.GetValue<string>(), type, list: true)))
                {
                    var shown = type is null ? $"an element without \"{member}\"" : $"\"{type}\"";
                    return new Verdict(typeAt, $"{typeAt}: {shown} is not allowed on this platform; {list.Reason}.", [], []);
                }
                if (type is null || list is null) continue;
                foreach (var condition in list.Conditions)
                {
                    if (!FieldPath.Matches(condition.Pattern, type, list: false)) continue;
                    if (condition.FromDate is { } from && string.CompareOrdinal(FieldPath.DateOf(type) ?? "", from) < 0) continue;
                    var found = new List<(JsonElement, string)>();
                    Walk(element, FieldPath.Parse(condition.Member).Steps, 0, here, found);
                    if (found.Count != 1 || !JsonElement.DeepEquals(found[0].Item1, JsonSerializer.SerializeToElement(condition.Value)))
                    {
                        var memberAt = here + "." + condition.Member;
                        return new Verdict(memberAt, $"{memberAt}: \"{type}\" needs {condition.Member} {condition.Value.ToJsonString()} on this platform; {condition.Reason}.", [], []);
                    }
                }
            }
        }
        return null;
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

    private static string Show(JsonElement value) => value.GetRawText() is { Length: > 80 } long_ ? long_[..77] + "..." : value.GetRawText();
}
