using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>What <see cref="AIGatewayOpenAIProjectsExtensions.WithOpenAIProjects"/> lets an AppHost say.</summary>
public sealed class AIOpenAIProjectsOptions
{
    /// <summary>The OpenAI project of a registration is named <c>{prefix}:{project}/{app}/{stage}</c>. Default
    /// <c>aip</c>. Give each platform that shares one OpenAI organisation its own prefix (a twin and production).</summary>
    public string? ProjectPrefix { get; set; }

    /// <summary>The data residency a new project is created with, e.g. <c>EU_STORAGE_PROCESSING</c>. It cannot be
    /// changed afterwards, and the upstream's base URL must be the matching regional one.</summary>
    public string? Residency { get; set; }

    /// <summary>How often usage is read per credential, in seconds. Default 60.</summary>
    public int? UsageIntervalSeconds { get; set; }

    /// <summary>Where the Admin API is, when not under the upstream's base URL (<c>{baseUrl}/organization</c>).</summary>
    public string? AdminUrl { get; set; }
}

/// <summary>
/// OpenAI with keys of its own (mode B), one project per registration: the <c>project</c> setting of OpenAI's
/// upstream-key toggle. New AppHosts use <c>WithOpenAI(apiKey, o =&gt; o.UpstreamKeys = OpenAIUpstreamKeys.ProjectPerRegistration())</c>,
/// which offers the other modes too (<see cref="OpenAIUpstreamKeys"/>). the platform keeps one OpenAI project per registration and one service
/// account with one key per credential, through OpenAI's organisation Admin API.
/// <code>
/// ai.WithOpenAI(openAiKey, m => m.Model("chat-anywhere", "gpt-5-mini", "gpt-5-mini", ["unknown"]))
///   .WithOpenAIProjects(openAiAdminKey);
/// </code>
/// The admin key is organisation-wide: it can create and read every project and key of the organisation, not
/// only the platform's. Give the platform an organisation of its own where that matters.
/// </summary>
public static class AIGatewayOpenAIProjectsExtensions
{
    /// <summary>The value of <c>native.kind</c> the platform's OpenAI provider answers to.</summary>
    public const string Kind = "openai";

    /// <summary>
    /// Says that the OpenAI upstream <paramref name="upstream"/> (declared with <c>WithOpenAI</c>) gets a native key
    /// per platform credential. <paramref name="adminKey"/> is an OpenAI admin key (<c>sk-admin-…</c>), a secret
    /// parameter. The key value is chosen by OpenAI, so only <see cref="AINativeKeys.Mirrored"/> is possible.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithOpenAIProjects(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> adminKey, string upstream = "openai", Action<AIOpenAIProjectsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(adminKey);
        var options = new AIOpenAIProjectsOptions();
        configure?.Invoke(options);
        if (options.UsageIntervalSeconds is < 0)
            throw new ArgumentOutOfRangeException(nameof(configure), "UsageIntervalSeconds cannot be negative.");
        // The project-per-registration mode of the OpenAI provider (see WithOpenAI(apiKey, o => …) for the others).
        // The prefix stays "aip" by default, so a platform that ran before the toggle existed keeps its projects.
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["upstreamKeys"] = "project",
            ["projectPrefix"] = string.IsNullOrWhiteSpace(options.ProjectPrefix) ? "aip" : options.ProjectPrefix.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(options.Residency)) settings["residency"] = options.Residency.Trim();
        if (options.UsageIntervalSeconds is { } seconds) settings["usageIntervalSeconds"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return gateway.WithNativeKeys(upstream, Kind, adminKey, options.AdminUrl, AINativeKeys.Mirrored, settings);
    }
}
