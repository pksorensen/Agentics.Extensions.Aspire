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
public sealed record AzureApimModel(string Name, string Deployment, string PlatformModel, string Geography, IReadOnlyList<string> Protocols);

/// <summary>Everything API Management must know about one registration to serve it without asking the platform.</summary>
/// <param name="Blocked">Null, or the protocol code every request is refused with: <c>registration_suspended</c>
/// or <c>registration_pending</c> (spec §9.8).</param>
public sealed record AzureApimRegistration(
    string Project, string App, string Stage, string PlatformUrl, DateTimeOffset CreatedAt, string? Blocked,
    long TokensPerMinute, long TokensPerMonth,
    IReadOnlyList<AzureApimModel> Models, IReadOnlyDictionary<string, string> Context);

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
            models[model.Name] = new JsonObject
            {
                ["d"] = model.Deployment, ["p"] = model.PlatformModel, ["g"] = model.Geography,
                ["protocols"] = new JsonArray(model.Protocols.Select(p => (JsonNode)p).ToArray()),
            };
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
        var json = document.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return EscapeInStrings(json);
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
            new XElement("include-fragment", new XAttribute("fragment-id", GateFragment)));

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
