using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aspire.Hosting.Foundry.Emulator;

/// <summary>What the playback engine needs to know about a request, independent of
/// whether it arrived as Responses or Chat Completions.</summary>
internal sealed class ConversationView
{
    public required string Deployment { get; init; }
    public required IReadOnlyList<AdvertisedTool> Tools { get; init; }
    public required IReadOnlyList<string> UserTexts { get; init; }

    /// <summary>The agent's turns so far, oldest first: assistant messages and tool calls.</summary>
    public required IReadOnlyList<(string Kind, string? CallId)> History { get; init; }

    /// <summary>For each of <see cref="UserTexts"/>, how many <see cref="History"/> entries came before it.</summary>
    public required IReadOnlyList<int> UserAt { get; init; }

    /// <summary>The step the history says comes next — see <see cref="FoundryScenario"/>.</summary>
    public int HistoryStep => FoundryPlayback.HistoryStepFrom(History);

    /// <summary>The step the history says comes next, counting from a typed message: the one that
    /// started the scenario, when an earlier one in the thread matched none.</summary>
    public int StepSince(int user) => user == 0 ? HistoryStep : FoundryPlayback.HistoryStepFrom(History.Skip(UserAt[user]));
    public required string SessionKey { get; init; }
    public required long RequestBytes { get; init; }

    /// <summary>The agent's shell and working folder, from Codex's <c>&lt;environment_context&gt;</c>.
    /// Null when the request carries none.</summary>
    public string? Shell { get; init; }
    public string? Cwd { get; init; }

    /// <summary>The newest of the last typed message and the last tool output, for a gate's
    /// <see cref="FoundryScenarioStep.When"/>.</summary>
    public string? LastReply => Replies.Count > 0 ? Replies[^1] : null;

    /// <summary>Every typed message and tool output, oldest first, including those of the responses
    /// a <c>previous_response_id</c> chains on, for finding which project an earlier
    /// <see cref="FoundryScenarioCall.AskProject"/> was answered with.</summary>
    public IReadOnlyList<string> Replies { get; init; } = [];

    /// <summary>The call the request's input ends on the output of, if it ends on one, so a question
    /// that takes several model turns knows which of them comes next.</summary>
    public string? TrailingCallId { get; init; }

    /// <summary>Whether a tool search in the input found the portal's project picker.</summary>
    public bool PickerFound { get; init; }

    /// <summary>Whether Codex is in Plan mode, the one mode where it runs <c>request_user_input</c>. It
    /// offers the tool in every mode and refuses it outside Plan mode, so the offer says nothing.</summary>
    public bool PlanMode { get; init; }

    /// <summary>The projects the caller may work on, their own key's first. See <see cref="FoundryProjectChoice"/>.</summary>
    public IReadOnlyList<FoundryProjectChoice> Projects
    {
        get => _projects;
        set { _projects = value; _project = null; }
    }

    /// <summary>The project the conversation picked: the one a reply gives the number of in the numbered
    /// list, the latest such reply winning, else the one whose label a reply names, longest label first.
    /// The number goes first because other replies (a tool's output, the list itself) can name every
    /// project, and then the longest label won whatever the person typed. Worked out once, since every
    /// substitution in a turn asks.</summary>
    public FoundryProjectChoice? Project => (_project ??= new(
        Replies.Select(r => int.TryParse(r.Trim().TrimEnd('.'), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Where(n => n >= 1 && n <= Projects.Count)
            .Select(n => Projects[n - 1])
            .LastOrDefault()
        ?? Projects
            .OrderByDescending(p => p.Label.Length)
            .FirstOrDefault(p => Replies.Any(r => r.Contains(p.Label, StringComparison.OrdinalIgnoreCase))))).Value;

    private IReadOnlyList<FoundryProjectChoice> _projects = [];
    private StrongBox<FoundryProjectChoice?>? _project;

    /// <summary>Codex on Windows runs every command in PowerShell, where a bash heredoc fails.</summary>
    public bool IsPowerShell => Shell is { } s
        && (s.Contains("powershell", StringComparison.OrdinalIgnoreCase) || s.Contains("pwsh", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A tool the agent offered. An MCP server's tools arrive grouped in a namespace.</summary>
internal sealed record AdvertisedTool(string Name, string Kind, string? Description = null, string? Namespace = null);

/// <summary>A project a caller holds a key for, from that key's <c>context</c>: its name, the remote it
/// pushes to, and where the portal says what its PROD runs.</summary>
public sealed record FoundryProjectChoice(string Label, string? GitRemote, string? PipelineUrl = null)
{
    /// <summary>The caller's projects: every key with a <c>label</c> held by the same person, their
    /// own key first, then by name. Three at most, which is what <c>request_user_input</c> takes.</summary>
    internal static IReadOnlyList<FoundryProjectChoice> For(FoundryState state, FoundryCaller caller)
    {
        if (string.IsNullOrEmpty(caller.UserPrincipal)) return [];
        static FoundryProjectChoice? Of(FoundryApiKeySeed k) =>
            k.Context?.TryGetValue("label", out var label) == true && label.Length > 0
                ? new FoundryProjectChoice(label, k.Context.GetValueOrDefault("gitRemote"), k.Context.GetValueOrDefault("pipelineUrl"))
                : null;
        var keys = state.GatewayKeys.Values
            .Where(k => string.Equals(k.UserPrincipal, caller.UserPrincipal, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => string.Equals(k.SubscriptionId, caller.SubscriptionId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(k => k.Name, StringComparer.Ordinal);
        return keys.Select(Of).OfType<FoundryProjectChoice>().DistinctBy(p => p.Label).Take(3).ToList();
    }
}

internal abstract record PlannedItem(string Id);
internal sealed record PlannedReasoning(string Id, string Text) : PlannedItem(Id);
internal sealed record PlannedMessage(string Id, string Text) : PlannedItem(Id);
internal sealed record PlannedFunctionCall(string Id, string CallId, string Name, string Arguments, string? Namespace = null) : PlannedItem(Id);
internal sealed record PlannedToolSearchCall(string Id, string CallId, string Query) : PlannedItem(Id);
internal sealed record PlannedCustomCall(string Id, string CallId, string Name, string Input) : PlannedItem(Id);

internal sealed class TurnPlan
{
    public List<PlannedItem> Items { get; } = [];
    public FoundryScenarioError? Error { get; init; }
    public string? Scenario { get; init; }
    public int Step { get; init; }
    public FoundryScenarioUsage? UsageOverride { get; init; }
    public int ChunkSize { get; init; } = 24;
    public int DelayMs { get; init; }
}

/// <summary>
/// Turns (scenario, conversation) into the next assistant turn. Holds one piece of
/// state only: which error steps have already been served to a session, because an
/// error leaves no trace in the history the client re-sends and would otherwise be
/// served forever.
/// </summary>
public sealed class FoundryPlayback(FoundryScenarioStore scenarios)
{
    internal const string CallIdPrefix = "call_sim_";
    private static readonly Regex StepMarker = new(@"^call_sim_s(\d+)_", RegexOptions.Compiled);

    // A project question asked through the portal's MCP app takes three model turns: search for the picker,
    // call it, then wait for the pick. The call ids of the first two carry which one was made.
    private static readonly Regex PickerMarker = new(@"^call_sim_s(\d+)_(find|pick)_", RegexOptions.Compiled);
    private readonly ConcurrentDictionary<string, byte> _servedErrors = new(StringComparer.Ordinal);

    // How many times a session was answered by a closed gate. Each of those answers is an
    // assistant message in the history the client re-sends, and must not count as a step.
    private readonly ConcurrentDictionary<string, int> _gateWaits = new(StringComparer.Ordinal);

    public FoundryScenarioStore Scenarios => scenarios;

    /// <summary>Directive grammar shared with the agent gateway's Anthropic simulator:
    /// <c>echo</c>, <c>scenario:&lt;name&gt;</c>.</summary>
    internal TurnPlan Plan(ConversationView view, string? directive, string? deploymentScenario, int chunkSize, int delayMs)
    {
        FoundryScenario? scenario = null;
        Match? trigger = null;
        if (!string.IsNullOrWhiteSpace(directive))
        {
            var name = directive.StartsWith("scenario:", StringComparison.OrdinalIgnoreCase) ? directive[9..] : directive;
            scenario = scenarios.Find(name.Trim());
            if (scenario is null)
                return new TurnPlan { Error = new FoundryScenarioError { Status = 404, Code = "scenario_not_found", Message = $"No emulator scenario named '{name}'." } };
        }
        else if (!string.IsNullOrWhiteSpace(deploymentScenario))
        {
            scenario = scenarios.Find(deploymentScenario);
        }

        var firstUser = view.UserTexts.FirstOrDefault() ?? "";
        // The scenario starts at the first typed message that triggers one, so a thread whose opening
        // message misses (a typo) still picks it up when a later one names it.
        var startUser = 0;
        for (var i = 0; scenario is null && i < view.UserTexts.Count; i++)
        {
            if (scenarios.MatchTrigger(view.UserTexts[i], view.Deployment) is not { } hit) continue;
            scenario = hit.Scenario;
            trigger = hit.Match;
            startUser = i;
        }
        if (trigger is null && scenario?.Trigger?.PromptRegex is { Length: > 0 } pattern)
        {
            var m = Regex.Match(firstUser, pattern);
            if (m.Success) trigger = m;
        }

        if (scenario is null) return Fallback(view, chunkSize, delayMs, null);

        var waitKey = $"{view.SessionKey}|{scenario.Name}";
        if (PickerTurn(view, scenario, waitKey, chunkSize, delayMs) is { } picker) return picker;
        var index = view.StepSince(startUser) - (_gateWaits.TryGetValue(waitKey, out var waits) ? waits : 0);
        // Skip error steps this session has already been given.
        while (index < scenario.Steps.Count && scenario.Steps[index].Error is not null &&
               _servedErrors.ContainsKey($"{view.SessionKey}|{scenario.Name}|{index}"))
            index++;

        if (index >= scenario.Steps.Count)
        {
            switch (scenario.OnExhausted.ToLowerInvariant())
            {
                case "last" when scenario.Steps.Count > 0:
                    index = scenario.Steps.Count - 1;
                    break;
                case "error":
                    return new TurnPlan { Scenario = scenario.Name, Step = index, Error = new FoundryScenarioError { Status = 400, Code = "scenario_exhausted", Message = $"Scenario '{scenario.Name}' has no step {index}." } };
                default:
                    return Fallback(view, chunkSize, delayMs, scenario.Name);
            }
        }

        var step = scenario.Steps[index];
        if (step.When is { Length: > 0 } when && !Regex.IsMatch(view.LastReply ?? "", when))
        {
            _gateWaits.AddOrUpdate(waitKey, 1, (_, n) => n + 1);
            step = step.Otherwise is { } otherwise
                ? new FoundryScenarioStep { Text = otherwise.Text, Reasoning = otherwise.Reasoning, Usage = otherwise.Usage }
                : new FoundryScenarioStep { Text = "Jeg venter på dit svar." };
        }

        if (step.Error is { } error)
        {
            _servedErrors[$"{view.SessionKey}|{scenario.Name}|{index}"] = 0;
            return new TurnPlan { Scenario = scenario.Name, Step = index, Error = error };
        }

        var plan = new TurnPlan
        {
            Scenario = scenario.Name,
            Step = index,
            UsageOverride = step.Usage,
            ChunkSize = step.ChunkSize ?? chunkSize,
            DelayMs = step.DelayMs ?? delayMs,
        };

        string Sub(string text) => Substitute(text, view, trigger, index);
        if (!string.IsNullOrEmpty(step.Reasoning))
            plan.Items.Add(new PlannedReasoning(NewId("rs"), Sub(step.Reasoning)));
        if (!string.IsNullOrEmpty(step.Text))
            plan.Items.Add(new PlannedMessage(NewId("msg"), Sub(step.Text)));

        var n = 0;
        foreach (var call in step.Calls)
        {
            var callId = $"{CallIdPrefix}s{index}_{n++}_{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
            if (ResolveCall(call, view, callId, Sub, scenario.Picker) is not { } item) continue;
            // A question asked in the chat joins the step's text: every assistant message counts as a
            // turn, so a second one would put the next request a step past the gate that reads its answer.
            if (item is PlannedMessage asked && plan.Items.Count > 0 && plan.Items[^1] is PlannedMessage said)
                plan.Items[^1] = said with { Text = $"{said.Text}\n\n{asked.Text}" };
            else
                plan.Items.Add(item);
        }
        return plan;
    }

    /// <summary>The turn after one of the picker's own calls: the call to the picker once the search
    /// found it, then the question again under the app, where the reply answers it. That last message
    /// is an assistant turn the history counts, so it is booked as a gate wait.</summary>
    private TurnPlan? PickerTurn(ConversationView view, FoundryScenario scenario, string waitKey, int chunkSize, int delayMs)
    {
        if (view.TrailingCallId is not { } trailing || PickerMarker.Match(trailing) is not { Success: true } m) return null;
        var index = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        if (index >= scenario.Steps.Count || scenario.Steps[index].Calls.Select(c => c.AskProject).OfType<FoundryScenarioAsk>().FirstOrDefault() is not { } ask)
            return null;

        var plan = new TurnPlan { Scenario = scenario.Name, Step = index, ChunkSize = chunkSize, DelayMs = delayMs };
        string Sub(string text) => Substitute(text, view, null, index);
        if (m.Groups[2].Value == "find" && view.PickerFound)
        {
            plan.Items.Add(new PlannedFunctionCall(NewId("fc"), PickerCallId(index, "pick"), FoundryMcp.PickerTool, "{}", FoundryMcp.Namespace));
            return plan;
        }

        _gateWaits.AddOrUpdate(waitKey, 1, (_, n) => n + 1);
        var lead = m.Groups[2].Value == "pick" ? Sub(scenario.Picker.Lead) : null;
        plan.Items.Add(new PlannedMessage(NewId("msg"), AskProjectInText(ask, view, Sub, scenario.Picker, lead)));
        return plan;
    }

    private static string PickerCallId(int step, string turn) =>
        $"{CallIdPrefix}s{step.ToString(CultureInfo.InvariantCulture)}_{turn}_{RandomNumberGenerator.GetHexString(8, lowercase: true)}";

    private static TurnPlan Fallback(ConversationView view, int chunkSize, int delayMs, string? scenario)
    {
        var last = view.UserTexts.LastOrDefault();
        var text = string.IsNullOrWhiteSpace(last)
            ? "This is the Foundry emulator. No scenario matched, so this is a placeholder reply."
            : $"[Foundry emulator · {view.Deployment}] No scenario matched. You said: {Truncate(last, 400)}";
        var plan = new TurnPlan { Scenario = scenario, Step = -1, ChunkSize = chunkSize, DelayMs = delayMs };
        plan.Items.Add(new PlannedMessage(NewId("msg"), text));
        return plan;
    }

    private static PlannedItem? ResolveCall(FoundryScenarioCall call, ConversationView view, string callId, Func<string, string> sub, FoundryScenarioPicker picker)
    {
        var tools = view.Tools;
        AdvertisedTool? Find(params string[] names) =>
            names.Select(n => tools.FirstOrDefault(t => t.Name.Equals(n, StringComparison.OrdinalIgnoreCase)))
                 .FirstOrDefault(t => t is not null);

        if (call.Function is { Length: > 0 } fn)
        {
            var name = fn.StartsWith("$toolMatching:", StringComparison.Ordinal)
                ? tools.FirstOrDefault(t => t.Name.Contains(fn[14..], StringComparison.OrdinalIgnoreCase))?.Name ?? fn[14..]
                : fn;
            var args = call.Arguments is null ? "{}" : sub(call.Arguments.ToJsonString(FoundryDataPlane.Wire));
            var tool = Find(name);
            return tool?.Kind == "custom"
                ? new PlannedCustomCall(NewId("ctc"), callId, name, call.Arguments is JsonValue v && v.TryGetValue<string>(out var s) ? sub(s) : args)
                : new PlannedFunctionCall(NewId("fc"), callId, name, args);
        }

        if (call.HomeTool is { Length: > 0 } home)
        {
            if (!tools.Any(t => t.Namespace == FoundryMcp.Namespace && t.Name == home)) return null;
            var args = call.Arguments is null ? "{}" : sub(call.Arguments.ToJsonString(FoundryDataPlane.Wire));
            return new PlannedFunctionCall(NewId("fc"), callId, home, args, FoundryMcp.Namespace);
        }

        if (call.AskProject is { } ask)
        {
            var step = int.Parse(StepMarker.Match(callId).Groups[1].Value, CultureInfo.InvariantCulture);
            if (tools.Any(t => t.Namespace == FoundryMcp.Namespace && t.Name == FoundryMcp.PickerTool))
                return new PlannedFunctionCall(NewId("fc"), PickerCallId(step, "pick"), FoundryMcp.PickerTool, "{}", FoundryMcp.Namespace);
            if (HasPicker(view))
                return new PlannedToolSearchCall(NewId("ts"), PickerCallId(step, "find"), FoundryMcp.PickerTool);
            return view.PlanMode && Find("request_user_input") is { } input
                ? new PlannedFunctionCall(NewId("fc"), callId, input.Name, Json(AskProject(ask, view, sub)))
                : new PlannedMessage(NewId("msg"), AskProjectInText(ask, view, sub, picker));
        }

        if (call.ApplyPatch is { Length: > 0 } patch)
            return Patch(sub(patch));

        if (call.WriteFile is { } file)
        {
            var path = sub(file.Path);
            var content = sub(file.Content);
            if (Find("apply_patch") is not null)
            {
                var body = new StringBuilder();
                body.Append("*** Begin Patch\n*** Add File: ").Append(path).Append('\n');
                foreach (var line in content.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
                    body.Append('+').Append(line).Append('\n');
                body.Append("*** End Patch\n");
                return Patch(body.ToString());
            }
            if (view.IsPowerShell) return Shell(PowerShellWrite(path, content));
            var dir = Path.GetDirectoryName(path.Replace('\\', '/'));
            var marker = "FOUNDRY_EMULATOR_EOF";
            var script = (string.IsNullOrEmpty(dir) ? "" : $"mkdir -p '{dir}' && ") +
                         $"cat > '{path}' <<'{marker}'\n{content.TrimEnd('\n')}\n{marker}";
            return Shell(script);
        }

        if (view.IsPowerShell && call.PowerShell is { Length: > 0 } ps)
            return Shell(sub(ps));
        if (call.Shell is { Length: > 0 } command)
            return Shell(sub(command));

        return new PlannedFunctionCall(NewId("fc"), callId, "noop", "{}");

        PlannedItem Patch(string body)
        {
            var tool = Find("apply_patch");
            if (tool?.Kind == "custom") return new PlannedCustomCall(NewId("ctc"), callId, tool.Name, body);
            if (tool is not null) return new PlannedFunctionCall(NewId("fc"), callId, tool.Name, Json(new JsonObject { ["input"] = body }));
            // No apply_patch tool: Codex still intercepts `apply_patch` run through its shell.
            return Shell($"apply_patch <<'PATCH'\n{body.TrimEnd('\n')}\nPATCH");
        }

        PlannedItem Shell(string command)
        {
            if (Find("exec_command") is { } exec)
                return new PlannedFunctionCall(NewId("fc"), callId, exec.Name, Json(new JsonObject { ["cmd"] = command }));
            if (Find("shell", "container.exec", "shell_command") is { } shell)
                return new PlannedFunctionCall(NewId("fc"), callId, shell.Name,
                    shell.Name == "shell_command"
                        ? Json(new JsonObject { ["command"] = command })
                        : Json(new JsonObject { ["command"] = Argv(command) }));
            if (Find("local_shell") is { } local)
                return new PlannedFunctionCall(NewId("fc"), callId, local.Name, Json(new JsonObject { ["command"] = Argv(command) }));
            return new PlannedFunctionCall(NewId("fc"), callId, "exec_command", Json(new JsonObject { ["cmd"] = command }));
        }

        JsonArray Argv(string command) => view.IsPowerShell
            ? new JsonArray("powershell.exe", "-NoProfile", "-Command", command)
            : new JsonArray("bash", "-lc", command);
    }

    /// <summary>
    /// A file write PowerShell runs. The content goes in a literal here-string, so it reads like the
    /// file in the agent's transcript; a line that would close the here-string early falls back to
    /// base64. WriteAllText writes UTF-8 without a BOM, which Set-Content in Windows PowerShell does not.
    /// </summary>
    internal static string PowerShellWrite(string path, string content)
    {
        static string Quote(string s) => "'" + s.Replace("'", "''") + "'";
        var normalized = content.Replace("\r\n", "\n").TrimEnd('\n') + "\n";
        var dir = Path.GetDirectoryName(path.Replace('\\', '/'));
        var mkdir = string.IsNullOrEmpty(dir) ? "" : $"New-Item -ItemType Directory -Force -Path {Quote(dir)} | Out-Null\n";
        var target = $"(Join-Path (Get-Location) {Quote(path)})";
        if (normalized.Split('\n').Any(l => l.StartsWith("'@", StringComparison.Ordinal)))
        {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized));
            return mkdir + $"[System.IO.File]::WriteAllBytes({target}, [Convert]::FromBase64String('{b64}'))";
        }
        return mkdir + $"[System.IO.File]::WriteAllText({target}, @'\n{normalized}'@)";
    }

    private static string Json(JsonNode node) => node.ToJsonString(FoundryDataPlane.Wire);

    // Without a model catalogue Codex defers MCP tools behind tool_search, whose description names each
    // connected server. With one, as the portal's setup writes, they arrive as a namespace and are called directly.
    private static bool HasPicker(ConversationView view) =>
        view.Tools.Any(t => t.Kind == "tool_search" && t.Description is { } d &&
            Regex.IsMatch(d, $@"^- {Regex.Escape(FoundryMcp.ServerName)}\s*$", RegexOptions.Multiline));

    // request_user_input wants two or three options. With one project the second is a way out, with
    // none the question still asks, so the scenario's gate can take a typed answer instead.
    private static JsonObject AskProject(FoundryScenarioAsk ask, ConversationView view, Func<string, string> sub)
    {
        var options = new JsonArray();
        foreach (var p in view.Projects)
            options.Add(new JsonObject { ["label"] = p.Label, ["description"] = sub(ask.OptionDescription) });
        if (options.Count < 2)
            options.Add(new JsonObject { ["label"] = sub(ask.Other), ["description"] = sub(ask.OtherDescription) });
        if (options.Count < 2)
            options.Add(new JsonObject { ["label"] = "Skip", ["description"] = "Answer in the chat instead." });
        return new JsonObject
        {
            ["questions"] = new JsonArray(new JsonObject
            {
                ["id"] = ask.Id,
                ["header"] = sub(ask.Header),
                ["question"] = sub(ask.Question),
                ["options"] = options,
            }),
        };
    }

    // Codex offers request_user_input in Plan mode only, so outside it the same question is asked in the
    // chat, numbered, and the next reply answers it with a number or a name. Under the portal's picker the list
    // is the way to answer when the app does not render, and leads with a pointer to it instead.
    private static string AskProjectInText(FoundryScenarioAsk ask, ConversationView view, Func<string, string> sub, FoundryScenarioPicker picker, string? lead = null)
    {
        var text = new StringBuilder(lead ?? sub(ask.Question));
        for (var i = 0; i < view.Projects.Count; i++)
            text.Append(CultureInfo.InvariantCulture, $"\n{i + 1}. **{view.Projects[i].Label}**");
        text.Append(view.Projects.Count > 0 ? lead is null ? "\n\n" + sub(picker.Otherwise) : "" : $"\n\n{sub(ask.OtherDescription)}");
        return text.ToString();
    }

    private static string Substitute(string text, ConversationView view, Match? trigger, int step)
    {
        var first = view.UserTexts.FirstOrDefault() ?? "";
        var prompt = trigger is { Groups.Count: > 1 } && trigger.Groups[1].Success ? trigger.Groups[1].Value.Trim() : first;
        return text
            .Replace("$lastUserText", view.UserTexts.LastOrDefault() ?? "", StringComparison.Ordinal)
            .Replace("$firstUserText", first, StringComparison.Ordinal)
            .Replace("$prompt", prompt, StringComparison.Ordinal)
            .Replace("$slug", Slug(prompt), StringComparison.Ordinal)
            .Replace("$model", view.Deployment, StringComparison.Ordinal)
            .Replace("$step", step.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("$cwdUrl", FileUrl(view.Cwd), StringComparison.Ordinal)
            .Replace("$projectRemote", view.Project?.GitRemote ?? "", StringComparison.Ordinal)
            .Replace("$projectName", view.Project?.Label ?? "", StringComparison.Ordinal);
    }

    /// <summary>The working folder as a <c>file://</c> URL, which Codex's chat links open. Empty when unknown.</summary>
    internal static string FileUrl(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "";
        var path = cwd.Trim().Replace('\\', '/').TrimEnd('/');
        var encoded = string.Join('/', path.Split('/').Select(Uri.EscapeDataString)).Replace("%3A", ":", StringComparison.Ordinal);
        return path.StartsWith('/') ? "file://" + encoded : "file:///" + encoded;
    }

    internal static string Slug(string text)
    {
        var slug = Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9æøå]+", "-").Trim('-');
        slug = slug.Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa");
        return slug.Length == 0 ? "app" : slug.Length > 40 ? slug[..40].TrimEnd('-') : slug;
    }

    internal static string NewId(string prefix) => $"{prefix}_{RandomNumberGenerator.GetHexString(24, lowercase: true)}";

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>The step implied by a history: each assistant message is one turn,
    /// and a tool call stamped by this emulator says exactly which step produced it.</summary>
    internal static int HistoryStepFrom(IEnumerable<(string Kind, string? CallId)> history)
    {
        var index = 0;
        foreach (var (kind, callId) in history)
        {
            if (kind == "assistant") index++;
            else if (kind == "call" && callId is not null && StepMarker.Match(callId) is { Success: true } m &&
                     int.TryParse(m.Groups[1].Value, out var stepped))
                index = Math.Max(index, stepped + 1);
            else if (kind == "call") index++;
        }
        return index;
    }

    /// <summary>The history in short: <c>u</c> a typed message, <c>a</c> an assistant message, <c>c3</c> a call
    /// this emulator made in step 3 and <c>c?</c> one it did not make.</summary>
    internal static string Describe(ConversationView view)
    {
        var parts = new List<string>();
        for (var i = 0; i <= view.History.Count; i++)
        {
            parts.AddRange(view.UserAt.Where(at => at == i).Select(_ => "u"));
            if (i == view.History.Count) break;
            var (kind, callId) = view.History[i];
            parts.Add(kind == "assistant" ? "a"
                : callId is not null && StepMarker.Match(callId) is { Success: true } m ? "c" + m.Groups[1].Value
                : "c?");
        }
        return parts.Count == 0 ? "(empty)" : string.Join(' ', parts);
    }

    internal static string SessionKeyFrom(string? explicitKey, IEnumerable<string> userTexts)
    {
        if (!string.IsNullOrWhiteSpace(explicitKey)) return explicitKey;
        var first = userTexts.FirstOrDefault() ?? "";
        return "h:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first)))[..16];
    }
}
