using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI;

/// <summary>
/// The spec §15 variables for one binding (contracts C§6.1). URLs are objects: a string, or a
/// <see cref="ReferenceExpression"/> that Aspire rewrites per network for containers.
/// </summary>
internal static class AIPlatformBinding
{
    public static string Prefix(string bindingName) => AIPlatformIds.EncodeVariablePart(bindingName);

    /// <summary>Build-time checks: two roles that encode alike are a configuration error (spec §15.1).</summary>
    public static void Validate(RegistrationSpec spec)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, _, _) in spec.Roles)
        {
            var encoded = AIPlatformIds.EncodeVariablePart(name);
            if (seen.TryGetValue(encoded, out var other))
                throw new DistributedApplicationException(
                    $"Model roles '{other}' and '{name}' of '{spec.ResourceName}' both become {Prefix(spec.BindingName)}_MODELNAME_{encoded} (spec §15.1). Rename one.");
            seen[encoded] = name;
        }
        if (!spec.Roles.Any(r => r.Name == spec.DefaultRole))
            throw new DistributedApplicationException(
                $"Default role '{spec.DefaultRole}' of '{spec.ResourceName}' is not one of its roles ({string.Join(", ", spec.Roles.Select(r => r.Name))}).");
    }

    /// <summary><paramref name="under"/> maps a path suffix to the URL the app reaches: a string or an expression.</summary>
    public static Dictionary<string, object> Variables(RegistrationSpec spec, RegistrationResult result, Func<string, object> under)
    {
        var n = Prefix(spec.BindingName);
        var openAI = under("/openai/v1");
        var vars = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [$"{n}_URI"] = openAI,
            [$"{n}_ENDPOINT"] = openAI,
            [$"{n}_KEY"] = result.Key,
            [$"{n}_MODELNAME"] = spec.DefaultRole,
            [$"{n}_MODELS"] = string.Join(",", spec.Roles.Select(r => r.Name)),
            // The platform id, not a network-rewritten URL: it is for logs, support and the browser.
            [$"{n}_PLATFORMURL"] = result.PlatformId,
            [$"{n}_PROJECT"] = spec.Project,
            [$"{n}_APP"] = spec.App,
            [$"{n}_STAGE"] = spec.Stage,
        };
        foreach (var (name, _, _) in spec.Roles)
            vars[$"{n}_MODELNAME_{AIPlatformIds.EncodeVariablePart(name)}"] = name;

        if (spec.Families.Contains("openai"))
        {
            vars["OPENAI_BASE_URL"] = openAI;
            vars["OPENAI_API_KEY"] = result.Key;
        }
        if (spec.Families.Contains("anthropic"))
        {
            var anthropic = under("/anthropic");
            vars[$"{n}_ANTHROPICURI"] = anthropic;
            vars["ANTHROPIC_BASE_URL"] = anthropic;
            vars["ANTHROPIC_AUTH_TOKEN"] = result.Key;
            vars["ANTHROPIC_API_KEY"] = "";
            var model = result.AnthropicRoles.Contains(spec.DefaultRole) ? spec.DefaultRole : result.AnthropicRoles[0];
            foreach (var alias in AnthropicModelVariables) vars[alias] = model;
        }
        return vars;
    }

    public static readonly string[] AnthropicModelVariables =
    [
        "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL",
        "ANTHROPIC_DEFAULT_HAIKU_MODEL", "CLAUDE_CODE_SUBAGENT_MODEL",
    ];

    /// <summary>
    /// Families no binding on the app asked for are still written, empty, so nothing leaks in from
    /// the developer's shell, which executables inherit (contracts C§6.1).
    /// </summary>
    public static void BlankUnclaimedFamilies(IDictionary<string, object> env, IEnumerable<string> claimedFamilies)
    {
        var claimed = claimedFamilies.ToHashSet(StringComparer.Ordinal);
        if (!claimed.Contains("openai"))
        {
            env["OPENAI_BASE_URL"] = "";
            env["OPENAI_API_KEY"] = "";
        }
        if (!claimed.Contains("anthropic"))
        {
            env["ANTHROPIC_BASE_URL"] = "";
            env["ANTHROPIC_AUTH_TOKEN"] = "";
            env["ANTHROPIC_API_KEY"] = "";
        }
    }

    /// <summary>A loopback host a container cannot reach becomes <c>host.docker.internal</c> (spec §15.5).</summary>
    public static string ForContainer(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (uri.Host is not ("localhost" or "127.0.0.1" or "[::1]" or "::1")) return url;
        var builder = new UriBuilder(uri) { Host = "host.docker.internal" };
        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
