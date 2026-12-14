using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace AIPlatform.Emulator.Native;

/// <summary>One name a registration may send as <c>model</c> (a granted role or a granted platform model, spec
/// §9.4), and where API Management routes it.</summary>
/// <param name="Name">What the caller sends.</param>
/// <param name="Deployment">The model deployment behind API Management that serves it.</param>
/// <param name="PlatformModel">The platform model it resolves to (the unit of usage, spec §14.1).</param>
/// <param name="Geography">The platform model's geography, as the response header states it (spec §9.6).</param>
/// <param name="Protocols">The platform model's protocols (<c>openai.chat</c>, <c>anthropic.messages</c>, …).</param>
/// <param name="Rules">Per protocol, the request member rules of this model (<see cref="RequestFields"/>: the
/// baseline, the provider's and the operator's, merged). Only what differs from the baseline is written into the
/// policy; the baseline itself is in the fragment <c>aip-request-fields</c>. Null: the baseline alone.</param>
public sealed record AzureApimModel(string Name, string Deployment, string PlatformModel, string Geography, IReadOnlyList<string> Protocols,
    IReadOnlyDictionary<string, IReadOnlyList<FieldRule>>? Rules = null);

/// <summary>Everything API Management must know about one registration to serve it without asking the platform.</summary>
/// <param name="Blocked">Null, or the protocol code every request is refused with: <c>registration_suspended</c>
/// or <c>registration_pending</c> (spec §9.8).</param>
/// <param name="Betas">The <c>anthropic-beta</c> values a caller may send; null: any.</param>
public sealed record AzureApimRegistration(
    string Project, string App, string Stage, string PlatformUrl, DateTimeOffset CreatedAt, string? Blocked,
    long TokensPerMinute, long TokensPerMonth,
    IReadOnlyList<AzureApimModel> Models, IReadOnlyDictionary<string, string> Context, IReadOnlyList<string>? Betas = null);

/// <summary>
/// Writes the product policy of one registration. In API Management a registration is a <b>product</b> and each of
/// its credentials a <b>subscription</b> to that product, so limits and attribution are per registration (spec §9.7,
/// §14.1) while keys stay per credential (§8.8).
/// <para>The policy carries data only: one JSON variable, the token limits as literal numbers (the
/// <c>tokens-per-minute</c> attribute takes no expression), and one header statement per context key. All logic sits
/// in the fragment <c>aip-registration-gate</c> and the API policy (<c>samples/ai-platform/apim/policies</c>), which
/// are installed once and never change with a grant.</para>
/// <para>The result is a well-formed XML document; send it with <c>format: "xml"</c>.</para>
/// </summary>
public static class AzureApimPolicy
{
    public const string GateFragment = "aip-registration-gate";
    /// <summary>The fragment that judges request members (<see cref="RequestFields"/>), headers and the protocol path,
    /// and makes the body edits (the model's deployment name, an attribution id removed, a pinned member added).</summary>
    public const string FieldsFragment = "aip-request-fields";
    public const string RegistrationVariable = "aip-registration";

    /// <summary>The product that stands for a registration.
    /// API Management refuses anything but letters, digits and hyphens here (measured on a live instance), so the
    /// parts are joined with <c>--</c> and a short hash of the exact triple keeps two registrations apart even when
    /// their ids differ only in characters this mapping folds.</summary>
    public static string ProductId(string project, string app, string stage)
    {
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{project}\n{app}\n{stage}")))[..8];
        return $"aip-{Safe(project)}--{Safe(app)}--{Safe(stage)}-{hash}";
    }

    /// <summary>The counter that all of a registration's credentials share (<c>llm-token-limit</c>).</summary>
    public static string CounterKey(string project, string app, string stage) => ProductId(project, app, stage);

    private static string Safe(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value) builder.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        return builder.ToString().Trim('-') is { Length: > 0 } t ? t : "x";
    }

    /// <summary>The JSON document the gate reads. Strings from a registration (context values, display names) must
    /// never be read as policy syntax, so <c>@</c>, <c>{</c> and <c>}</c> inside string values are written as <c>\u</c>
    /// escapes, and structural braces never stand two in a row: the text then holds no <c>@(</c> expression and no
    /// <c>{{named value}}</c> reference.</summary>
    public static string RegistrationJson(AzureApimRegistration registration, string contextPrefix)
    {
        var models = new JsonObject();
        foreach (var model in registration.Models)
        {
            var entry = models[model.Name] = new JsonObject
            {
                ["d"] = model.Deployment, ["p"] = model.PlatformModel, ["g"] = model.Geography,
                ["protocols"] = new JsonArray(model.Protocols.Select(p => (JsonNode)p).ToArray()),
            };
            var fields = new JsonObject();
            foreach (var (protocol, rules) in (model.Rules ?? new Dictionary<string, IReadOnlyList<FieldRule>>()).OrderBy(p => p.Key, StringComparer.Ordinal))
                if (Delta(protocol, rules) is { } delta) fields[protocol] = delta;
            if (fields.Count > 0) entry["fields"] = fields;
        }
        var context = new JsonObject();
        foreach (var (key, value) in registration.Context.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (Ids.IsContextKey(key)) context[key] = value;
        var document = new JsonObject
        {
            ["project"] = registration.Project, ["app"] = registration.App, ["stage"] = registration.Stage,
            ["platform"] = registration.PlatformUrl, ["prefix"] = contextPrefix,
            ["created"] = registration.CreatedAt.ToUnixTimeSeconds(),
            ["blocked"] = registration.Blocked ?? "",
            ["models"] = models, ["context"] = context,
        };
        if (registration.Betas is { } betas) document["betas"] = new JsonArray(betas.Select(b => (JsonNode)b).ToArray());
        var json = document.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return EscapeInStrings(json);
    }

    /// <summary>One rule as the fragment reads it: <c>p</c> path, <c>a</c> refuse/strip/allow, <c>r</c> reason,
    /// <c>v</c> allowed values, <c>i</c> the value added when absent, <c>c</c> a type list's conditions (<c>t</c>
    /// pattern, <c>m</c> member, <c>v</c> value, <c>r</c> reason, <c>f</c> from date). <c>u</c>: the type member an element must lack for the rule
    /// to apply (<see cref="FieldRule.Untyped"/>). Lock state is not written: an
    /// operator rule that would relax a locked one stops the platform at start, so what arrives here is final.</summary>
    public static JsonObject RuleJson(FieldRule rule)
    {
        var json = new JsonObject { ["p"] = rule.Path, ["a"] = rule.Action.ToString().ToLowerInvariant(), ["r"] = rule.Reason };
        if (rule.Action == FieldAction.Allow) json["v"] = new JsonArray(rule.Allowed.Select(v => v?.DeepClone()).ToArray());
        if (rule.Insert is not null) json["i"] = rule.Insert.DeepClone();
        if (rule.Untyped is not null) json["u"] = rule.Untyped;
        if (rule.Conditions.Count > 0)
            json["c"] = new JsonArray(rule.Conditions.Select(c =>
            {
                var condition = new JsonObject { ["t"] = c.Pattern, ["m"] = c.Member, ["v"] = c.Value.DeepClone(), ["r"] = c.Reason };
                if (c.FromDate is not null) condition["f"] = c.FromDate;
                return (JsonNode)condition;
            }).ToArray());
        return json;
    }

    /// <summary>The platform's baseline rules per protocol, as the fragment <c>aip-request-fields</c> embeds them
    /// (<c>samples/ai-platform/apim/policies/request-fields.baseline.json</c>; the test suite keeps it in step).</summary>
    public static string BaselineJson()
    {
        var document = new JsonObject();
        foreach (var protocol in RequestFields.Protocols)
            document[protocol] = new JsonArray(RequestFields.Baseline(protocol).Select(r => (JsonNode)RuleJson(r)).ToArray());
        return EscapeInStrings(document.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    /// <summary>What <paramref name="rules"/> change against the baseline of <paramref name="protocol"/>: the rules
    /// that are new or differ (<c>set</c>) and the baseline paths they no longer have (<c>drop</c>). Null: nothing.</summary>
    private static JsonObject? Delta(string protocol, IReadOnlyList<FieldRule> rules)
    {
        var baseline = RequestFields.Baseline(protocol).ToDictionary(r => r.Path, r => RuleJson(r).ToJsonString(), StringComparer.Ordinal);
        var paths = rules.Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
        var set = rules.Where(r => !baseline.TryGetValue(r.Path, out var same) || same != RuleJson(r).ToJsonString()).Select(r => (JsonNode)RuleJson(r)).ToArray();
        var drop = baseline.Keys.Where(p => !paths.Contains(p)).Select(p => (JsonNode)p).ToArray();
        if (set.Length == 0 && drop.Length == 0) return null;
        var delta = new JsonObject();
        if (set.Length > 0) delta["set"] = new JsonArray(set);
        if (drop.Length > 0) delta["drop"] = new JsonArray(drop);
        return delta;
    }

    private static string EscapeInStrings(string json)
    {
        var builder = new StringBuilder(json.Length + 16);
        var inString = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString && c == '\\') { builder.Append(c).Append(json[++i]); continue; }
            if (c == '"') inString = !inString;
            if (inString && (c is '@' or '{' or '}')) builder.Append("\\u").Append(((int)c).ToString("x4"));
            // Two closing braces in a row are legal JSON structure; kept apart so the text holds no "}}" either.
            else if (c == '}' && builder.Length > 0 && builder[^1] == '}') builder.Append(' ').Append(c);
            else builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>The product policy. <paramref name="contextPrefix"/> is discovery's
    /// <c>callerContext.headerPrefix</c> (spec §9.5).</summary>
    public static string Product(AzureApimRegistration registration, string contextPrefix)
    {
        var inbound = new XElement("inbound",
            new XElement("base"),
            new XElement("set-variable", new XAttribute("name", RegistrationVariable), new XAttribute("value", RegistrationJson(registration, contextPrefix))),
            new XElement("include-fragment", new XAttribute("fragment-id", GateFragment)),
            new XElement("include-fragment", new XAttribute("fragment-id", FieldsFragment)));

        // Spec §9.5: the registration's context keys go upstream. A key is a header name here, so it is checked
        // again; the value is read from the JSON variable at run time and never appears as policy text.
        foreach (var key in registration.Context.Keys.Where(Ids.IsContextKey).Order(StringComparer.Ordinal))
            inbound.Add(new XElement("set-header", new XAttribute("name", contextPrefix + key), new XAttribute("exists-action", "override"),
                new XElement("value", $"@((string)((JObject)context.Variables[\"aip-reg\"])[\"context\"][\"{key}\"])")));

        // Spec §8.7 / §9.7: one counter per registration, shared by all its keys. 0 means no limit of that kind.
        if (registration.TokensPerMinute > 0 || registration.TokensPerMonth > 0)
        {
            var limit = new XElement("llm-token-limit", new XAttribute("counter-key", CounterKey(registration.Project, registration.App, registration.Stage)));
            if (registration.TokensPerMinute > 0) limit.Add(new XAttribute("tokens-per-minute", registration.TokensPerMinute));
            if (registration.TokensPerMonth > 0)
            {
                limit.Add(new XAttribute("token-quota", registration.TokensPerMonth));
                limit.Add(new XAttribute("token-quota-period", "Monthly"));
            }
            limit.Add(new XAttribute("estimate-prompt-tokens", "false"));
            limit.Add(new XAttribute("retry-after-variable-name", "aip-retry-after"));
            inbound.Add(limit);
        }

        var policies = new XElement("policies",
            inbound,
            new XElement("backend", new XElement("base")),
            new XElement("outbound", new XElement("base")),
            new XElement("on-error", new XElement("base")));
        return policies.ToString(SaveOptions.None);
    }
}
