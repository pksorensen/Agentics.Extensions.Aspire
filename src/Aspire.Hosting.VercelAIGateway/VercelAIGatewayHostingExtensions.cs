using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.VercelAIGateway;
using Aspire.Hosting.VercelAIGateway.Emulator;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Vercel AI Gateway for an AppHost:
/// <code>
/// var gateway = builder.AddVercelAIGateway("vercel")
///     .RunAsEmulator(e => e.WithBalance(5).WithPort(7772));
/// builder.AddProject&lt;Projects.Api&gt;("api").WithReference(gateway);
/// </code>
/// Without <c>RunAsEmulator</c> (and always under publish) it is the real gateway, with its key as the secret
/// parameter <c>{name}-key</c>.
/// </summary>
public static class VercelAIGatewayHostingExtensions
{
    /// <summary>The emulator image <see cref="RunAsEmulator"/> pulls when neither a source project nor a Dockerfile context is set.</summary>
    public const string DefaultImage = "ghcr.io/pksorensen/vercel-ai-gateway-emulator";

    /// <summary>The name of the key every gateway resource has: <c>{name}-key</c>.</summary>
    public const string DefaultKeyName = "default";

    internal const int ContainerPort = 8080;
    internal const string ContainerData = "/data";
    internal const string CredentialsFile = "credentials.json";
    /// <summary>The entry in credentials.json that holds the emulator's account token (not a key name: keys cannot start with '@').</summary>
    internal const string AccountTokenEntry = "@account-token";

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Adds Vercel AI Gateway: the real gateway, with <c>{name}-key</c> as a secret parameter. Call
    /// <see cref="RunAsEmulator"/> to run it locally instead.</summary>
    [AspireExport]
    public static IResourceBuilder<VercelAIGatewayResource> AddVercelAIGateway(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return AddCore(builder, name, builder.AddParameter($"{name}-key", secret: true).Resource, ownsParameters: true);
    }

    /// <summary>Adds Vercel AI Gateway with a key parameter the AppHost already declares. Under <see cref="RunAsEmulator"/>
    /// it is left alone and the seeded key is the parameter <c>{name}-emulator-key</c>.</summary>
    [AspireExport("addVercelAIGatewayWithKey")]
    public static IResourceBuilder<VercelAIGatewayResource> AddVercelAIGateway(this IDistributedApplicationBuilder builder, [ResourceName] string name,
        IResourceBuilder<ParameterResource> apiKey)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(apiKey);
        return AddCore(builder, name, apiKey.Resource, ownsParameters: false);
    }

    private static IResourceBuilder<VercelAIGatewayResource> AddCore(IDistributedApplicationBuilder builder, string name, ParameterResource key, bool ownsParameters)
    {
        var resource = new VercelAIGatewayResource(name) { ApiKey = key, OwnsParameters = ownsParameters };
        return builder.AddResource(resource)
            .ExcludeFromManifest()
            .WithIconName("BrainCircuit")
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "VercelAIGateway",
                State = new ResourceStateSnapshot("ai-gateway.vercel.sh", KnownResourceStateStyles.Info),
                Properties = [],
            })
            .OnInitializeResource((r, e, ct) =>
            {
                if (r.Emulator is { } emulator)
                    _ = Task.Run(() => MirrorEmulatorStateAsync(r, emulator, e.Notifications, e.Logger, ct), ct);
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// One more AI Gateway key of the same team, as the secret parameter <c>{name}-key-{keyName}</c>: what a key pool
    /// spreads load over. Real: create the key in the Vercel dashboard and set the parameter. Emulated: the key is
    /// seeded into the emulator, whichever of the two calls comes first.
    /// </summary>
    [AspireExport("addVercelAIGatewayKey")]
    public static IResourceBuilder<ParameterResource> AddKey(this IResourceBuilder<VercelAIGatewayResource> gateway, string keyName)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        var resource = gateway.Resource;
        if (keyName.StartsWith('@')) throw new ArgumentException("A key name cannot start with '@'.", nameof(keyName));
        if (keyName == DefaultKeyName || resource.ExtraKeys.ContainsKey(keyName))
            throw new InvalidOperationException($"Vercel AI Gateway '{resource.Name}' already has a key named '{keyName}'.");
        var app = gateway.ApplicationBuilder;
        var parameterName = $"{resource.Name}-key-{keyName}";
        IResourceBuilder<ParameterResource> parameter;
        if (resource.Emulator is { } emulator)
        {
            emulator.Credentials[keyName] = KeyFor(emulator, keyName);
            SaveCredentials(emulator);
            parameter = app.AddParameter(parameterName, emulator.Credentials[keyName], secret: true).WithParentRelationship(resource);
        }
        else parameter = app.AddParameter(parameterName, secret: true);
        resource.ExtraKeys[keyName] = parameter.Resource;
        return parameter;
    }

    /// <summary>
    /// A Vercel account access token, as the secret parameter <c>{name}-account-token</c> or one the AppHost passes:
    /// what a platform needs to mint an AI Gateway key per registration (and to clean up the keys it minted). Create
    /// it at vercel.com/account/settings/tokens, scoped to the team that owns the gateway. Under <c>RunAsEmulator</c> the
    /// emulator makes one up and accepts only that on its account API (<c>/v2/teams</c>, <c>/v1/api-keys</c>).
    /// </summary>
    [AspireExport("withVercelAccountToken")]
    public static IResourceBuilder<VercelAIGatewayResource> WithAccountToken(this IResourceBuilder<VercelAIGatewayResource> gateway,
        IResourceBuilder<ParameterResource>? accountToken = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var resource = gateway.Resource;
        var app = gateway.ApplicationBuilder;
        if (accountToken is { Resource.Secret: false })
            throw new DistributedApplicationException($"The Vercel account token '{accountToken.Resource.Name}' must be a secret parameter.");
        if (resource.AccountToken is { } old && resource.OwnsAccountToken) app.Resources.Remove(old);
        if (resource.Emulator is { } emulator)
        {
            // The AppHost's own parameter stays as it is; the emulator's token gets a name of its own.
            resource.AccountToken = app.AddParameter(accountToken is null ? $"{resource.Name}-account-token" : $"{resource.Name}-emulator-account-token",
                EmulatedAccountToken(emulator), secret: true).WithParentRelationship(resource).Resource;
            resource.OwnsAccountToken = accountToken is null;
        }
        else
        {
            resource.AccountToken = accountToken?.Resource ?? app.AddParameter($"{resource.Name}-account-token", secret: true).WithParentRelationship(resource).Resource;
            resource.OwnsAccountToken = accountToken is null;
        }
        return gateway;
    }

    /// <summary>
    /// Under <c>aspire start</c>, runs the Vercel AI Gateway emulator (<c>{name}-emulator</c>) on one endpoint,
    /// <c>http</c>, and seeds it with the gateway's keys, which become the values of <c>{name}-key</c> and every
    /// <c>{name}-key-{keyName}</c>. Under publish/deploy this does nothing.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<VercelAIGatewayResource> RunAsEmulator(this IResourceBuilder<VercelAIGatewayResource> gateway,
        Action<VercelAIGatewayEmulatorBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var app = gateway.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return gateway;
        var resource = gateway.Resource;
        if (resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{resource.Name}'.");

        var settings = new VercelAIGatewayEmulatorBuilder();
        configure?.Invoke(settings);
        var name = $"{resource.Name}-emulator";
        var dataDir = Path.GetFullPath(settings.DataDirectory is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "vercel-ai-gateway", resource.Name));
        Directory.CreateDirectory(dataDir);

        VercelAIGatewayEmulator emulator;
        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(settings.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(settings.SourceProject)
                ? settings.SourceProject : Path.Combine(app.AppHostDirectory, settings.SourceProject));
            var project = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: settings.Port, targetPort: settings.Port, name: VercelAIGatewayResource.HttpEndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");
            runner = project;
            emulator = new VercelAIGatewayEmulator(runner, settings, dataDir, container: false);
            Common(project, emulator, resource);
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(settings.DockerfileContext)
                ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(settings.DockerfileContext)
                    ? settings.DockerfileContext : Path.Combine(app.AppHostDirectory, settings.DockerfileContext)), settings.DockerfilePath)
                : app.AddContainer(name, settings.Image, settings.Tag ?? PackageVersion);
            container
                .WithHttpEndpoint(port: settings.Port, targetPort: ContainerPort, name: VercelAIGatewayResource.HttpEndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("ASPNETCORE_URLS", string.Create(CultureInfo.InvariantCulture, $"http://+:{ContainerPort}"))
                .WithBindMount(dataDir, ContainerData);
            runner = container;
            emulator = new VercelAIGatewayEmulator(runner, settings, dataDir, container: true);
            Common(container, emulator, resource);
        }
        runner.WithParentRelationship(resource);

        // credentials.json is a cache of name -> key, so a key a developer copied yesterday still works today. Only the
        // keys the AppHost declares now are seeded (ConfigureEmulator): a key whose AddKey was removed stops working.
        emulator.Credentials = LoadCredentials(dataDir);
        emulator.Credentials[DefaultKeyName] = KeyFor(emulator, DefaultKeyName);
        foreach (var keyName in resource.ExtraKeys.Keys) emulator.Credentials[keyName] = KeyFor(emulator, keyName);
        SaveCredentials(emulator);

        // The real gateway's parameters would show "value missing" under aspire start: replace them with the seeded ones.
        // A key parameter the AppHost declared itself stays; the seeded one gets a name of its own.
        if (resource.OwnsParameters) app.Resources.Remove(resource.ApiKey);
        var keyParameter = resource.OwnsParameters ? $"{resource.Name}-key" : $"{resource.Name}-emulator-key";
        resource.ApiKey = app.AddParameter(keyParameter, emulator.Credentials[DefaultKeyName], secret: true).WithParentRelationship(resource).Resource;
        foreach (var keyName in resource.ExtraKeys.Keys.ToList())
        {
            app.Resources.Remove(resource.ExtraKeys[keyName]);
            resource.ExtraKeys[keyName] = app.AddParameter($"{resource.Name}-key-{keyName}", emulator.Credentials[keyName], secret: true)
                .WithParentRelationship(resource).Resource;
        }

        if (resource.AccountToken is { } token)
        {
            var own = resource.OwnsAccountToken;
            if (own) app.Resources.Remove(token);
            resource.AccountToken = app.AddParameter(own ? $"{resource.Name}-account-token" : $"{resource.Name}-emulator-account-token",
                EmulatedAccountToken(emulator), secret: true).WithParentRelationship(resource).Resource;
        }

        resource.Emulator = emulator;
        gateway.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
        return gateway;
    }

    /// <summary>
    /// Gives a resource the gateway's settings: <c>{prefix}_API_KEY</c>, <c>{prefix}_BASE_URL</c> (OpenAI-compatible,
    /// ending in <c>/v1</c>) and <c>{prefix}_ANTHROPIC_BASE_URL</c> (the root, for an Anthropic client). Waits for the
    /// emulator when there is one, and sets <c>{prefix}_EMULATOR=true</c>.
    /// </summary>
    [AspireExport("withVercelAIGatewayReference")]
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<VercelAIGatewayResource> gateway,
        string envPrefix = "AI_GATEWAY")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var resource = gateway.Resource;
        builder.WithReferenceRelationship(resource);
        if (resource.Emulator is { } emulator && builder is IResourceBuilder<IResourceWithWaitSupport> waits
            && !ReferenceEquals(builder.Resource, emulator.Runner.Resource))
            waits.WaitFor(emulator.Runner);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            env[$"{envPrefix}_API_KEY"] = resource.ApiKey;
            env[$"{envPrefix}_BASE_URL"] = resource.BaseUrl;
            env[$"{envPrefix}_ANTHROPIC_BASE_URL"] = resource.RootUrl;
            if (resource.IsEmulated) env[$"{envPrefix}_EMULATOR"] = "true";
        });
        return builder;
    }

    // ------------------------------------------------------------------

    private static void Common<T>(IResourceBuilder<T> runner, VercelAIGatewayEmulator emulator, VercelAIGatewayResource resource)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        runner
            .WithHttpHealthCheck("/healthz", endpointName: VercelAIGatewayResource.HttpEndpointName)
            .WithEnvironment(ctx => ConfigureEmulator(resource, emulator, ctx))
            .WithUrlForEndpoint(VercelAIGatewayResource.HttpEndpointName, u => u.DisplayText = "Gateway")
            .ExcludeFromManifest();
    }

    internal static Task ConfigureEmulator(VercelAIGatewayResource resource, VercelAIGatewayEmulator emulator, EnvironmentCallbackContext ctx)
    {
        var env = ctx.EnvironmentVariables;
        var settings = emulator.Settings;
        // Checked here, not in RunAsEmulator, so a budget may name a key AddKey declares after RunAsEmulator.
        var declared = new[] { DefaultKeyName }.Concat(resource.ExtraKeys.Keys.Order(StringComparer.Ordinal)).ToList();
        foreach (var budgeted in settings.Budgets.Keys)
            if (!declared.Contains(budgeted, StringComparer.Ordinal))
                throw new InvalidOperationException($"Vercel AI Gateway '{resource.Name}': WithKeyBudget names '{budgeted}', which is not a key (AddKey it).");
        var seed = new VercelAIGatewaySeed(
            Keys: declared.Select(name => new VercelAIGatewayKeySeed(name, emulator.Credentials[name], settings.Budgets.TryGetValue(name, out var b) ? b : null)).ToList(),
            Behaviour: new VercelAIGatewayBehaviour(
                BalanceUsd: settings.Balance,
                FreeTier: settings.FreeTier,
                RequestsPerMinutePerModel: settings.RequestsPerMinutePerModel,
                PaidOnlyModels: settings.PaidOnlyModels,
                Models: settings.Models.Count > 0 ? settings.Models : null,
                ReplaceCatalogue: settings.ReplaceCatalogue,
                SpendReport: settings.SpendReport,
                AttributionWriteCostUsd: settings.AttributionWriteCost,
                GenerationLookupDelayMs: settings.GenerationLookupDelayMs,
                ChunkSize: settings.ChunkSize,
                ChunkDelayMs: settings.ChunkDelayMs,
                KeyActivationDelayMs: settings.KeyActivationDelayMs,
                KeyRevocationDelayMs: settings.KeyRevocationDelayMs),
            AccountToken: resource.AccountToken is null ? null : EmulatedAccountToken(emulator));
        env[VercelAIGatewayEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        if (settings.Persist) env[VercelAIGatewayEmulatorExtensions.DataDirKey] = emulator.IsContainer ? ContainerData : emulator.DataDir;
        return Task.CompletedTask;
    }

    private static Dictionary<string, string> LoadCredentials(string dataDir)
    {
        var file = Path.Combine(dataDir, CredentialsFile);
        if (!File.Exists(file)) return new(StringComparer.Ordinal);
        try
        {
            return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file), FileJson) ?? [], StringComparer.Ordinal);
        }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }

    /// <summary>The emulator's account token, kept in credentials.json beside the keys so it survives a restart.</summary>
    private static string EmulatedAccountToken(VercelAIGatewayEmulator emulator)
    {
        if (emulator.Credentials.TryGetValue(AccountTokenEntry, out var token) && token.StartsWith("emu_acct_", StringComparison.Ordinal)) return token;
        emulator.Credentials[AccountTokenEntry] = token = "emu_acct_" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20));
        SaveCredentials(emulator);
        return token;
    }

    private static string KeyFor(VercelAIGatewayEmulator emulator, string keyName) =>
        emulator.Credentials.TryGetValue(keyName, out var k) && k.StartsWith("vck_", StringComparison.Ordinal) && k.Length == 52 ? k : VercelAIGatewayState.NewKey();

    private static void SaveCredentials(VercelAIGatewayEmulator emulator) =>
        File.WriteAllText(Path.Combine(emulator.DataDir, CredentialsFile), JsonSerializer.Serialize(emulator.Credentials, FileJson));

    private static async Task MirrorEmulatorStateAsync(VercelAIGatewayResource gateway, VercelAIGatewayEmulator emulator,
        ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
    {
        var runner = emulator.Runner.Resource;
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(gateway, s => s with
            {
                ResourceType = "VercelAIGateway (emulated)",
                State = new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info),
            }).ConfigureAwait(false);
            await foreach (var evt in notifications.WatchAsync(ct).ConfigureAwait(false))
            {
                if (!ReferenceEquals(evt.Resource, runner)) continue;
                var state = evt.Snapshot.State?.Text;
                ResourceStateSnapshot mirrored = state == KnownResourceStates.Running && evt.Snapshot.HealthStatus == HealthStatus.Healthy
                    ? new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success)
                    : state is { } st && KnownResourceStates.TerminalStates.Contains(st)
                        ? new ResourceStateSnapshot(st, KnownResourceStateStyles.Error)
                        : new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info);
                if (mirrored.Text == last) continue;
                last = mirrored.Text;
                var urls = ImmutableArray<UrlSnapshot>.Empty;
                if (mirrored.Text == KnownResourceStates.Running)
                {
                    var root = await gateway.BaseUrl.GetValueAsync(ct).ConfigureAwait(false);
                    urls = [new UrlSnapshot("Gateway", root ?? "", IsInternal: false)];
                }
                await notifications.PublishUpdateAsync(gateway, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "vercel.emulator"), new("vercel.emulator", runner.Name)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Mirroring the Vercel AI Gateway emulator state onto '{Gateway}' failed.", gateway.Name);
        }
    }

    internal static string PackageVersion { get; } =
        (typeof(VercelAIGatewayHostingExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}
