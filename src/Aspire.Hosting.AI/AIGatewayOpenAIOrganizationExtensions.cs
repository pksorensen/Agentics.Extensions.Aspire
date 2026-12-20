using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>OpenAI as a model source from an <c>AddOpenAIOrganization(...)</c> resource (package
/// <c>Agentics.Extensions.Aspire.OpenAIOrganization</c>): the real API, or its emulator under <c>RunAsEmulator</c>.</summary>
public static class AIGatewayOpenAIOrganizationExtensions
{
    /// <summary>Use the real vendor origin for subscription plans without an API key.</summary>
    public static IResourceBuilder<AIGatewayResource> WithOpenAIOrganization(this IResourceBuilder<AIGatewayResource> gateway,
        Action<OpenAIOptions> configure)
    {
        var options = new OpenAIOptions();
        configure(options);
        if (options.ModelBuilder.Models.Count > 0 || options.PlanBuilder.Items.Count == 0)
            throw new DistributedApplicationException("Use the keyed overload for API models.");
        gateway.AddPlans(options.PlanBuilder.Items, null);
        return gateway;
    }

    /// <summary>
    /// Adds OpenAI as upstream <paramref name="name"/>, with the address and keys of an <c>AddOpenAIOrganization(...)</c>
    /// resource: the real API, or under <c>RunAsEmulator</c> the local emulator with its seeded project key and admin
    /// key, so every key mode (shared, pool, per registration, project per registration) runs with no OpenAI account
    /// and no money.
    /// <code>
    /// var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator();
    /// ai.WithOpenAIOrganization(openai, o =>
    /// {
    ///     o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 2.00m);
    ///     o.Models(m => m.Add("chat-fast", "gpt-6.1-terra").Embeddings("embed", "text-embedding-3-small"));
    /// });
    /// </code>
    /// <para>The URL and keys are read from the resource when the platform starts, as endpoint expressions, so the
    /// platform reaches an emulator on a dynamic port and from a container. The neutral catalog carries the URL as a
    /// string only where it is known up front: the real API, or an emulator on a pinned port (null otherwise).
    /// <see cref="OpenAIOptions.AdminKey"/> defaults to the resource's admin key whenever the platform mints, and in
    /// shared mode against an emulator (so the admin usage report works). The platform waits for the emulator.</para>
    /// <para>Named <c>WithOpenAIOrganization</c>, not <c>WithOpenAI</c>: <c>WithOpenAI(null, o => …)</c> is the
    /// parameter overload and must stay unambiguous.</para>
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithOpenAIOrganization(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<OpenAIOrganizationResource> openai, Action<OpenAIOptions> configure, string name = "openai")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(openai);
        ArgumentNullException.ThrowIfNull(configure);
        var resource = openai.Resource;
        var app = gateway.ApplicationBuilder;
        IResourceBuilder<ParameterResource>? ownAdminKey = null;

        var plansOnly = false;
        gateway.WithOpenAI(app.CreateResourceBuilder(resource.ApiKey), o =>
        {
            o.Organization = resource;
            configure(o);
            plansOnly = o.ModelBuilder.Models.Count == 0 && o.PlanBuilder.Items.Count > 0;
            if (o.ApiUrl is not null || o.AdminUrl is not null)
                throw new DistributedApplicationException(
                    $"Upstream '{name}' takes its URL from OpenAI organisation '{resource.Name}': leave ApiUrl and AdminUrl unset.");
            ownAdminKey = o.AdminKey;
            if (o.AdminKey is null && ((o.UpstreamKeys ?? OpenAIUpstreamKeys.Shared).Mode != OpenAIKeyMode.Shared || resource.IsEmulated))
                o.AdminKey = app.CreateResourceBuilder(resource.AdminKey);
            // A stand-in only until the binding below takes over: the verb wants an absolute URL.
            o.ApiUrl = resource.UrlLiteral ?? OpenAIOrganizationResource.ApiUrl;
        }, name);
        if (plansOnly) return gateway;

        var upstreams = gateway.Resource.Upstreams;
        var withAdmin = upstreams.Single(u => u.Id == name).Native?.AdminKey is not null;
        // The neutral catalog, from the resource as it is now; stamped again before start, in case RunAsEmulator came
        // after the verb. Unknown until start (an emulator on a dynamic port): null, as for Foundry.
        void Stamp()
        {
            var index = upstreams.FindIndex(u => u.Id == name);
            var declared = upstreams[index];
            var url = resource.UrlLiteral?.TrimEnd('/');
            var admin = withAdmin ? ownAdminKey?.Resource ?? resource.AdminKey : null;
            upstreams[index] = declared with
            {
                BaseUrl = url,
                ApiKeyParameter = resource.ApiKey.Name,
                ApiKey = resource.ApiKey,
                Native = declared.Native! with { AdminUrl = url, AdminKeyParameter = admin?.Name, AdminKey = admin },
            };
        }
        Stamp();

        gateway.Resource.UpstreamResourceBindings[name] = new AIGatewayResource.UpstreamResourceBinding(
            BaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}/v1") : OpenAIOrganizationResource.ApiUrl,
            AnthropicBaseUrl: () => null,
            // The Admin API is under the same /v1, at /organization.
            AdminUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}/v1") : OpenAIOrganizationResource.ApiUrl,
            ApiKey: () => resource.ApiKey,
            AdminKey: () => withAdmin ? ownAdminKey?.Resource ?? resource.AdminKey : null);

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
}
