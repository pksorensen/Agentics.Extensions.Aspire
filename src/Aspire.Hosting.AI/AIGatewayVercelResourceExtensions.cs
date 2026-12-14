using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>Vercel AI Gateway as an upstream, taken from an <c>AddVercelAIGateway(...)</c> resource.</summary>
public static class AIGatewayVercelResourceExtensions
{
    /// <summary>
    /// Adds Vercel AI Gateway as upstream <paramref name="name"/>, with the address and keys of an
    /// <c>AddVercelAIGateway(...)</c> resource: the real gateway, or under <c>RunAsEmulator</c> the local emulator with
    /// its seeded keys, so the whole chain runs with no Vercel account and no credit.
    /// <code>
    /// var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator();
    /// ai.WithVercelAIGateway(vercel, v =>
    /// {
    ///     v.UpstreamKeys = VercelUpstreamKeys.Pool(vercel.AddKey("pool-b"));
    ///     v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini"));
    /// });
    /// </code>
    /// <para>The URLs and keys are read from the resource when the platform starts, as endpoint expressions, so the
    /// platform reaches an emulator on a dynamic port and from a container. The neutral catalog carries the URLs as
    /// strings only where they are known up front: the real gateway, or an emulator on a pinned port (null otherwise).
    /// Pool keys made with <c>AddKey</c> follow the resource when <c>RunAsEmulator</c> replaces them with seeded ones,
    /// whichever was called first. The platform waits for the emulator.</para>
    /// </summary>
    [AspireExport("withVercelAIGatewayResource", MethodName = "withVercelAIGatewayResource", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithVercelAIGateway(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<VercelAIGatewayResource> vercel, Action<VercelOptions> configure, string name = "vercel")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(vercel);
        ArgumentNullException.ThrowIfNull(configure);
        var resource = vercel.Resource;
        var app = gateway.ApplicationBuilder;

        gateway.WithVercelAIGateway(app.CreateResourceBuilder(resource.ApiKey), v =>
        {
            configure(v);
            if (v.BaseUrl is not null)
                throw new DistributedApplicationException($"Upstream '{name}' takes its URL from Vercel AI Gateway resource '{resource.Name}': leave BaseUrl unset.");
            // A stand-in only until the binding below takes over: the verb wants an absolute URL.
            v.BaseUrl = resource.RootUrlLiteral ?? AIGatewayVercelExtensions.GatewayUrl;
        }, name);

        var upstreams = gateway.Resource.Upstreams;
        // The neutral catalog, from the resource as it is now; stamped again before start, in case RunAsEmulator or
        // AddKey came after the verb. Unknown until start (an emulator on a dynamic port): null, as for Foundry.
        void Stamp()
        {
            var index = upstreams.FindIndex(u => u.Id == name);
            var declared = upstreams[index];
            var root = resource.RootUrlLiteral?.TrimEnd('/');
            var native = declared.Native!;
            // A pool key the resource replaced (RunAsEmulator seeds them) is found again by its parameter name.
            var pool = native.PoolKeys?.Select(p => resource.Keys.Values.FirstOrDefault(k => k.Name == p.Name) ?? p).ToList();
            upstreams[index] = declared with
            {
                BaseUrl = root is null ? null : root + "/v1",
                AnthropicBaseUrl = root,
                AnthropicAtStart = root is null,
                ApiKeyParameter = resource.ApiKey.Name,
                ApiKey = resource.ApiKey,
                Native = native with { PoolKeys = pool, PoolKeyParameters = pool?.Select(p => p.Name).ToList() },
            };
        }
        Stamp();

        gateway.Resource.UpstreamResourceBindings[name] = new AIGatewayResource.UpstreamResourceBinding(
            BaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}/v1") : $"{VercelAIGatewayResource.RealRootUrl}/v1",
            AnthropicBaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}") : VercelAIGatewayResource.RealRootUrl,
            AdminUrl: () => null,
            ApiKey: () => resource.ApiKey,
            AdminKey: () => null);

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
