using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>
/// Anthropic as a model source from an <c>AddAnthropicOrganization(...)</c> resource: the real API, or under
/// <c>RunAsEmulator</c> the local emulator with its seeded keys, so the whole chain (attribution, pool keys, key
/// status, usage and cost) runs with no Anthropic account and no money.
/// </summary>
public static class AIGatewayAnthropicOrganizationExtensions
{
    /// <summary>Use the real vendor origin for subscription plans without an API key.</summary>
    public static IResourceBuilder<AIGatewayResource> WithAnthropic(this IResourceBuilder<AIGatewayResource> gateway,
        Action<AnthropicOptions> configure)
    {
        var options = new AnthropicOptions();
        configure(options);
        if (options.ModelBuilder.Models.Count > 0 || options.PlanBuilder.Items.Count == 0)
            throw new DistributedApplicationException("Use the keyed overload for API models.");
        gateway.AddPlans(options.PlanBuilder.Items, null);
        return gateway;
    }

    /// <summary>
    /// Adds Anthropic as upstream <paramref name="name"/>, with the origin and keys of an
    /// <c>AddAnthropicOrganization(...)</c> resource.
    /// <code>
    /// var anthropic = builder.AddAnthropicOrganization("anthropic").WithAdminKey().WithPoolKey("b").RunAsEmulator();
    /// ai.WithAnthropic(anthropic, a =>
    /// {
    ///     a.UpstreamKeys = anthropic.PoolUpstreamKeys();
    ///     a.Models(m => m.Add("chat-fast", "claude-haiku-5-5"));
    /// });
    /// </code>
    /// <para>The origin and keys are read from the resource when the platform starts, as endpoint expressions, so the
    /// platform reaches an emulator on a dynamic port and from a container. The neutral catalog carries the origin as a
    /// string only where it is known up front: the real API, or an emulator on a pinned port (null otherwise).
    /// <see cref="AnthropicOptions.AdminKey"/> defaults to the resource's admin key when it has one (always under the
    /// emulator). Pool keys of the resource given before <c>RunAsEmulator</c> are replaced by their seeded successors.
    /// The platform waits for the emulator.</para>
    /// </summary>
    [AspireExport("withAnthropicResource", MethodName = "withAnthropicResource", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithAnthropic(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<AnthropicOrganizationResource> anthropic, Action<AnthropicOptions> configure, string name = "anthropic")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(anthropic);
        ArgumentNullException.ThrowIfNull(configure);
        var resource = anthropic.Resource;
        var app = gateway.ApplicationBuilder;
        ParameterResource? ownAdmin = null;

        var plansOnly = false;
        gateway.WithAnthropic(app.CreateResourceBuilder(resource.ApiKey), a =>
        {
            a.Organization = resource;
            configure(a);
            plansOnly = a.ModelBuilder.Models.Count == 0 && a.PlanBuilder.Items.Count > 0;
            if (a.Origin is not null || a.AdminUrl is not null)
                throw new DistributedApplicationException(
                    $"Upstream '{name}' takes its URLs from Anthropic resource '{resource.Name}': leave Origin and AdminUrl unset.");
            ownAdmin = a.AdminKey?.Resource;
            if (a.AdminKey is null && resource.AdminKey is { } admin) a.AdminKey = app.CreateResourceBuilder(admin);
            // A stand-in only until the binding below takes over: the verb wants an absolute URL.
            a.Origin = resource.UrlLiteral ?? AIGatewayAnthropicExtensions.DefaultOrigin;
        }, name);
        if (plansOnly) return gateway;

        ParameterResource? Admin() => ownAdmin is { } own ? resource.Current(own) : resource.AdminKey;

        var upstreams = gateway.Resource.Upstreams;
        // The neutral catalog, from the resource as it is now; stamped again before start, in case RunAsEmulator or
        // WithAdminKey came after the verb. Unknown until start (an emulator on a dynamic port): null, as for Foundry.
        void Stamp()
        {
            var index = upstreams.FindIndex(u => u.Id == name);
            var declared = upstreams[index];
            var root = resource.UrlLiteral;
            var admin = Admin();
            var pool = declared.Native!.PoolKeys?.Select(resource.Current).ToList();
            upstreams[index] = declared with
            {
                BaseUrl = root is null ? null : root + "/v1",
                AnthropicBaseUrl = root,
                AnthropicAtStart = root is null,
                ApiKeyParameter = resource.ApiKey.Name,
                ApiKey = resource.ApiKey,
                Native = declared.Native with
                {
                    AdminUrl = root is null ? null : root + "/v1/organizations",
                    AdminKeyParameter = admin?.Name,
                    AdminKey = admin,
                    PoolKeys = pool,
                    PoolKeyParameters = pool?.Select(p => p.Name).ToList(),
                },
            };
        }
        Stamp();

        gateway.Resource.UpstreamResourceBindings[name] = new AIGatewayResource.UpstreamResourceBinding(
            BaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}/v1") : AnthropicOrganizationResource.ApiOrigin + "/v1",
            AnthropicBaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}") : AnthropicOrganizationResource.ApiOrigin,
            AdminUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}/v1/organizations") : AnthropicOrganizationResource.ApiOrigin + "/v1/organizations",
            ApiKey: () => resource.ApiKey,
            AdminKey: Admin);

        // The platform waits for the emulator, whichever of RunAsEmulator was called first.
        app.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            Stamp();
            if (resource.Emulator is { } emulator && gateway.Resource.Emulator is { } platform)
                AIGatewayHostingExtensions.AddWait(platform, app, emulator.Runner.Resource);
            return Task.CompletedTask;
        });
        return gateway;
    }

    /// <summary>Every pool key of the resource (<c>WithPoolKey</c>) as <see cref="AnthropicUpstreamKeys.Pool"/>.</summary>
    public static AnthropicUpstreamKeys PoolUpstreamKeys(this IResourceBuilder<AnthropicOrganizationResource> anthropic)
    {
        ArgumentNullException.ThrowIfNull(anthropic);
        var keys = anthropic.Resource.PoolKeys.Values.Select(anthropic.ApplicationBuilder.CreateResourceBuilder).ToArray();
        if (keys.Length == 0)
            throw new DistributedApplicationException($"Anthropic '{anthropic.Resource.Name}' has no pool keys: add them with WithPoolKey(\"b\").");
        return AnthropicUpstreamKeys.Pool(keys);
    }
}
