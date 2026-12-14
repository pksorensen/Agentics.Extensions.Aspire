namespace AIPlatform.Emulator;

/// <summary>
/// The platform's <c>anthropic-beta</c> allow-list (spec §9.1, §19.17 [D9.1-3]). <c>anthropic-beta</c> is a
/// platform-owned header: a beta flag can switch on a longer cache lifetime, server-side tools that call addresses
/// the caller names, files stored at the upstream or another price class. Every comma-separated value of a request
/// must be on the list, on <c>/anthropic</c> and on <c>/openai</c> alike (an upstream may read the header on its
/// OpenAI-compatible surface too), or the request is refused whole with <c>400 field_not_allowed</c>
/// naming the value, before any upstream is called. A list whose values are all allowed travels unchanged: the
/// platform never edits it.
/// <para>The list is the platform's <c>anthropicBetas</c>; absent, <see cref="Default"/>. An upstream whose
/// <c>native.settings.betas</c> is set (the hosting package's <c>AllowBeta</c>) has that list instead, for its own
/// models.</para>
/// </summary>
internal static class AnthropicBetas
{
    public const string Header = "anthropic-beta";

    /// <summary>
    /// Values that change how a response is produced or streamed, and none of the §9.10 classes (location,
    /// retention, price, data access): enough for Claude Code and the Anthropic SDKs' usual requests.
    /// <list type="bullet">
    /// <item><c>claude-code-20250219</c>: Claude Code's own marker, sent on every request it makes.</item>
    /// <item><c>interleaved-thinking-2025-05-14</c>: thinking between tool calls; tokens at the same price.</item>
    /// <item><c>fine-grained-tool-streaming-2025-05-14</c>: tool input streamed without buffering.</item>
    /// <item><c>token-efficient-tools-2025-02-19</c>: fewer output tokens for tool use.</item>
    /// <item><c>context-management-2025-06-27</c>: the upstream clears old tool results and thinking from the context
    /// of this request (context editing); nothing is kept, fetched or priced differently.</item>
    /// <item><c>thinking-token-count-2026-05-13</c>: a running estimate of thinking tokens in the stream when thinking
    /// is not displayed; a progress figure, nothing else.</item>
    /// <item><c>advanced-tool-use-2025-11-20</c>: tool search over the tools the request itself declares, tool use
    /// examples and programmatic tool calling. The header alone switches nothing on: the server-side tools it works
    /// with (code execution) are members of <c>tools</c> and are judged there, not by this list.</item>
    /// </list>
    /// The first request of Claude Code 2.1.347 sends <c>claude-code-20250219</c>, <c>interleaved-thinking-2025-05-14</c>,
    /// <c>context-management-2025-06-27</c>, <c>thinking-token-count-2026-05-13</c> and <c>advanced-tool-use-2025-11-20</c>
    /// (captured 2026-12-14); a list without any one of them refuses it, and Claude Code only falls back to fewer betas
    /// after the refusal.
    /// Deliberately not in it: a longer cache lifetime (retention), the Files API (state stored at the upstream),
    /// the MCP connector and server-side code execution or fetching (data access), a larger context window (a price
    /// class). An operator adds those consciously, or sets an empty list to allow none.
    /// </summary>
    public static readonly IReadOnlyList<string> Default =
    [
        "claude-code-20250219",
        "interleaved-thinking-2025-05-14",
        "fine-grained-tool-streaming-2025-05-14",
        "token-efficient-tools-2025-02-19",
        "context-management-2025-06-27",
        "thinking-token-count-2026-05-13",
        "advanced-tool-use-2025-11-20",
    ];

    /// <summary>The allow-list for a model on <paramref name="upstream"/>.</summary>
    public static IReadOnlyCollection<string> For(EmulatorConfig config, UpstreamConfig? upstream) =>
        upstream?.Native?.Settings.GetValueOrDefault("betas") is { } own
            ? Split(own)
            : config.AnthropicBetas ?? Default;

    /// <summary>The first value of the request's <c>anthropic-beta</c> headers that is not allowed, or null.</summary>
    public static string? Refused(IEnumerable<string?> header, IReadOnlyCollection<string> allowed) =>
        header.SelectMany(h => Split(h ?? "")).FirstOrDefault(v => !allowed.Contains(v, StringComparer.Ordinal));

    public static string[] Split(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>A configured list's values: one value each, without ',' or whitespace.</summary>
    public static List<string> Normalise(IEnumerable<string> values)
    {
        var list = new List<string>();
        foreach (var raw in values)
        {
            var value = raw?.Trim() ?? "";
            if (value.Length == 0 || value.Contains(',') || value.Any(char.IsWhiteSpace))
                throw new InvalidOperationException($"anthropicBetas: '{raw}' must be one beta value, without ',' or spaces.");
            if (!list.Contains(value, StringComparer.Ordinal)) list.Add(value);
        }
        return list;
    }
}
