using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.AnthropicOrganization.Emulator;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// An Anthropic organisation for an AppHost:
/// <code>
/// var anthropic = builder.AddAnthropicOrganization("anthropic")
///     .WithAdminKey()
///     .RunAsEmulator(e => e.WithReportingLag(0).WithPort(7775));
/// builder.AddProject&lt;Projects.Api&gt;("api").WithReference(anthropic);
/// </code>
/// Without <c>RunAsEmulator</c> (and always under publish) it is the real API, with the key as the secret parameter
/// <c>{name}-key</c> (and <c>{name}-admin-key</c>, <c>{name}-key-{pool}</c> when asked for).
/// <para>Named <c>…Organization</c> because that is what the admin key, user profiles and cost reports belong to, and
/// so as not to take the plain <c>AddAnthropic</c> a first-party integration may want.</para>
/// </summary>
public static class AnthropicOrganizationHostingExtensions
{
    /// <summary>The emulator image <see cref="RunAsEmulator"/> pulls when neither a source project nor a Dockerfile context is set.</summary>
    public const string DefaultImage = "ghcr.io/pksorensen/anthropic-emulator";

    internal const int ContainerPort = 8080;
    internal const string ContainerData = "/data";
    internal const string CredentialsFile = "credentials.json";
    internal const string AdminRole = "admin";

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Adds an Anthropic organisation: the real API, with <c>{name}-key</c> as a secret parameter. Call
    /// <see cref="RunAsEmulator"/> to run it locally instead.</summary>
    [AspireExport]
    public static IResourceBuilder<AnthropicOrganizationResource> AddAnthropicOrganization(this IDistributedApplicationBuilder builder,
        [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = builder.AddParameter($"{name}-key", secret: true).Resource;
        var org = AddCore(builder, name, key, ownsParameters: true);
        org.Resource.Roles[key] = "";
        org.Resource.Owned.Add(key);
        return org;
    }

    /// <summary>Adds an Anthropic organisation with an inference key the AppHost already declares. Under
    /// <see cref="RunAsEmulator"/> it is left alone and the seeded key is the parameter <c>{name}-emulator-key</c>.</summary>
    [AspireExport("addAnthropicOrganizationWithKey")]
    public static IResourceBuilder<AnthropicOrganizationResource> AddAnthropicOrganization(this IDistributedApplicationBuilder builder,
        [ResourceName] string name, IResourceBuilder<ParameterResource> apiKey)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(apiKey);
        var org = AddCore(builder, name, apiKey.Resource, ownsParameters: false);
        org.Resource.Roles[apiKey.Resource] = "";
        return org;
    }

    private static IResourceBuilder<AnthropicOrganizationResource> AddCore(IDistributedApplicationBuilder builder, string name,
        ParameterResource apiKey, bool ownsParameters)
    {
        var resource = new AnthropicOrganizationResource(name) { ApiKey = apiKey, OwnsParameters = ownsParameters };
        return builder.AddResource(resource)
            .ExcludeFromManifest()
            .WithIconName("BrainCircuit")
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Anthropic",
                State = new ResourceStateSnapshot("api.anthropic.com", KnownResourceStateStyles.Info),
                Properties = [],
            })
            .OnInitializeResource((r, e, ct) =>
            {
                if (r.Emulator is { } emulator)
                    _ = Task.Run(() => MirrorEmulatorStateAsync(r, emulator, e.Notifications, e.Logger, ct), ct);
                return Task.CompletedTask;
            });
    }

    /// <summary>Gives the organisation an Admin API key: the secret parameter <c>{name}-admin-key</c> (seeded under the
    /// emulator, where the organisation always has one). Needed for key status, usage and cost reports.</summary>
    [AspireExport]
    public static IResourceBuilder<AnthropicOrganizationResource> WithAdminKey(this IResourceBuilder<AnthropicOrganizationResource> anthropic)
    {
        ArgumentNullException.ThrowIfNull(anthropic);
        var resource = anthropic.Resource;
        if (resource.AdminKey is not null) return anthropic;
        var app = anthropic.ApplicationBuilder;
        var name = $"{resource.Name}-admin-key";
        resource.AdminKey = resource.Emulator is { } emulator
            ? app.AddParameter(name, emulator.Credentials.AdminKey, secret: true).WithParentRelationship(resource).Resource
            : app.AddParameter(name, secret: true).Resource;
        if (resource.Emulator is null) resource.Owned.Add(resource.AdminKey);
        resource.Roles[resource.AdminKey] = AdminRole;
        return anthropic;
    }

    /// <summary>Gives the organisation an Admin API key the AppHost already declares. Under the emulator it is left
    /// alone and the seeded admin key is <c>{name}-emulator-admin-key</c>.</summary>
    [AspireExport("withAnthropicOrganizationAdminKey")]
    public static IResourceBuilder<AnthropicOrganizationResource> WithAdminKey(this IResourceBuilder<AnthropicOrganizationResource> anthropic,
        IResourceBuilder<ParameterResource> adminKey)
    {
        ArgumentNullException.ThrowIfNull(anthropic);
        ArgumentNullException.ThrowIfNull(adminKey);
        var resource = anthropic.Resource;
        if (resource.Emulator is not null)
        {
            // Already emulated: the seeded admin key stays; the AppHost's parameter is remembered as the admin role.
            resource.Roles[adminKey.Resource] = AdminRole;
            return anthropic;
        }
        if (resource.AdminKey is { } previous && resource.Owned.Remove(previous)) anthropic.ApplicationBuilder.Resources.Remove(previous);
        resource.AdminKey = adminKey.Resource;
        resource.Roles[adminKey.Resource] = AdminRole;
        return anthropic;
    }

    /// <summary>One more inference key of the organisation, for a platform that spreads requests over a pool: the
    /// secret parameter <c>{name}-key-{pool}</c> (seeded under the emulator). Read it from
    /// <see cref="AnthropicOrganizationResource.PoolKeys"/>.</summary>
    [AspireExport]
    public static IResourceBuilder<AnthropicOrganizationResource> WithPoolKey(this IResourceBuilder<AnthropicOrganizationResource> anthropic,
        string pool)
    {
        ArgumentNullException.ThrowIfNull(anthropic);
        ArgumentException.ThrowIfNullOrWhiteSpace(pool);
        if (!pool.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("A pool key's name is letters, digits, '-' and '_'.", nameof(pool));
        var resource = anthropic.Resource;
        if (resource.PoolKeyMap.ContainsKey(pool)) throw new InvalidOperationException($"Anthropic '{resource.Name}' already has pool key '{pool}'.");
        var app = anthropic.ApplicationBuilder;
        ParameterResource key;
        if (resource.Emulator is { } emulator)
        {
            var secret = SeedKey(resource.Name, emulator, KeyName(resource.Name, pool));
            key = app.AddParameter($"{resource.Name}-key-{pool}", secret, secret: true).WithParentRelationship(resource).Resource;
        }
        else
        {
            key = app.AddParameter($"{resource.Name}-key-{pool}", secret: true).Resource;
            resource.Owned.Add(key);
        }
        resource.PoolKeyMap[pool] = key;
        resource.Roles[key] = pool;
        return anthropic;
    }

    /// <summary>
    /// Under <c>aspire start</c>, runs the Anthropic emulator (<c>{name}-emulator</c>) on one endpoint, <c>api</c>, and
    /// seeds it with an inference key, an admin key and a key per pool name, which become the values of the
    /// resource's parameters. Under publish/deploy this does nothing.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AnthropicOrganizationResource> RunAsEmulator(this IResourceBuilder<AnthropicOrganizationResource> anthropic,
        Action<AnthropicOrganizationEmulatorBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(anthropic);
        var app = anthropic.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return anthropic;
        var resource = anthropic.Resource;
        if (resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{resource.Name}'.");

        var settings = new AnthropicOrganizationEmulatorBuilder();
        configure?.Invoke(settings);
        var name = $"{resource.Name}-emulator";
        var dataDir = Path.GetFullPath(settings.DataDirectory is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "anthropic", resource.Name));
        Directory.CreateDirectory(dataDir);

        AnthropicOrganizationEmulator emulator;
        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(settings.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(settings.SourceProject)
                ? settings.SourceProject : Path.Combine(app.AppHostDirectory, settings.SourceProject));
            var project = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: settings.Port, targetPort: settings.Port, name: AnthropicOrganizationResource.EndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");
            runner = project;
            emulator = new AnthropicOrganizationEmulator(runner, settings, dataDir, container: false);
            Common(project, emulator);
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(settings.DockerfileContext)
                ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(settings.DockerfileContext)
                    ? settings.DockerfileContext : Path.Combine(app.AppHostDirectory, settings.DockerfileContext)), settings.DockerfilePath)
                : app.AddContainer(name, settings.Image, settings.Tag ?? PackageVersion);
            container
                .WithHttpEndpoint(port: settings.Port, targetPort: ContainerPort, name: AnthropicOrganizationResource.EndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("ASPNETCORE_URLS", string.Create(CultureInfo.InvariantCulture, $"http://+:{ContainerPort}"))
                .WithBindMount(dataDir, ContainerData);
            runner = container;
            emulator = new AnthropicOrganizationEmulator(runner, settings, dataDir, container: true);
            Common(container, emulator);
        }

        var names = new List<string> { KeyName(resource.Name, null) };
        names.AddRange(resource.PoolKeyMap.Keys.Select(p => KeyName(resource.Name, p)));
        names.AddRange(settings.ExtraKeys.Select(k => k.Name));
        emulator.Credentials = LoadCredentials(resource.Name, dataDir, names);
        runner.WithParentRelationship(resource);

        // The real API's parameters would show "value missing" under aspire start: replace them with the seeded ones.
        // Parameters the AppHost declared itself stay; the seeded ones get names of their own.
        ParameterResource Seeded(ParameterResource? old, string suffix, string value)
        {
            var foreign = old is not null && !resource.Owned.Remove(old);
            if (old is not null && !foreign) app.Resources.Remove(old);
            var parameterName = foreign ? $"{resource.Name}-emulator-{suffix}" : $"{resource.Name}-{suffix}";
            return app.AddParameter(parameterName, value, secret: true).WithParentRelationship(resource).Resource;
        }
        string Secret(string keyName) => emulator.Credentials.Keys.First(k => k.Name == keyName).Key;

        resource.ApiKey = Seeded(resource.ApiKey, "key", Secret(KeyName(resource.Name, null)));
        resource.Roles[resource.ApiKey] = "";
        resource.AdminKey = Seeded(resource.AdminKey, "admin-key", emulator.Credentials.AdminKey);
        resource.Roles[resource.AdminKey] = AdminRole;
        foreach (var pool in resource.PoolKeyMap.Keys.ToList())
        {
            var seeded = Seeded(resource.PoolKeyMap[pool], $"key-{pool}", Secret(KeyName(resource.Name, pool)));
            resource.PoolKeyMap[pool] = seeded;
            resource.Roles[seeded] = pool;
        }

        resource.Emulator = emulator;
        anthropic.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
        return anthropic;
    }

    /// <summary>
    /// Gives a resource the organisation's settings, as the Anthropic SDKs read them: <c>{prefix}_BASE_URL</c> (the
    /// origin, without <c>/v1</c>) and <c>{prefix}_API_KEY</c>; and <c>{prefix}_ADMIN_URL</c>/<c>{prefix}_ADMIN_KEY</c>
    /// when there is an admin key. Waits for the emulator when there is one.
    /// </summary>
    [AspireExport("withAnthropicOrganizationReference")]
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<AnthropicOrganizationResource> anthropic,
        string envPrefix = "ANTHROPIC")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(anthropic);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var resource = anthropic.Resource;
        builder.WithReferenceRelationship(resource);
        if (resource.Emulator is { } emulator && builder is IResourceBuilder<IResourceWithWaitSupport> waits
            && !ReferenceEquals(builder.Resource, emulator.Runner.Resource))
            waits.WaitFor(emulator.Runner);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            env[$"{envPrefix}_BASE_URL"] = resource.Url;
            env[$"{envPrefix}_API_KEY"] = resource.ApiKey;
            if (resource.AdminKey is { } admin)
            {
                env[$"{envPrefix}_ADMIN_URL"] = resource.AdminUrl;
                env[$"{envPrefix}_ADMIN_KEY"] = admin;
            }
            if (resource.IsEmulated) env[$"{envPrefix}_EMULATOR"] = "true";
        });
        return builder;
    }

    // ------------------------------------------------------------------

    /// <summary>The key's name in the organisation, as the Console shows it.</summary>
    internal static string KeyName(string resourceName, string? pool) => pool is null ? $"aspire-{resourceName}" : $"aspire-{resourceName}-{pool}";

    private static void Common<T>(IResourceBuilder<T> runner, AnthropicOrganizationEmulator emulator)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        runner
            .WithHttpHealthCheck("/healthz", endpointName: AnthropicOrganizationResource.EndpointName)
            .WithEnvironment(ctx => ConfigureEmulator(emulator, ctx))
            .WithUrlForEndpoint(AnthropicOrganizationResource.EndpointName, u => u.DisplayText = "API")
            .ExcludeFromManifest();
    }

    internal static AnthropicSeed Seed(AnthropicOrganizationEmulator emulator)
    {
        var settings = emulator.Settings;
        var creds = emulator.Credentials;
        var extra = settings.ExtraKeys.ToDictionary(k => k.Name, StringComparer.Ordinal);
        return new AnthropicSeed(
            Keys: creds.Keys.Select(k => extra.TryGetValue(k.Name, out var e)
                ? new AnthropicKeySeed(k.Name, k.Key, e.Status, e.Role)
                : new AnthropicKeySeed(k.Name, k.Key)).ToList(),
            AdminKeys: [creds.AdminKey],
            Models: settings.Models.Values.ToList(),
            Profiles: settings.Profiles.Select(p => new AnthropicProfileSeed(p)).ToList(),
            Behaviour: new AnthropicBehaviour(
                ReportingLagSeconds: settings.ReportingLagSeconds,
                CreditBalanceCents: settings.CreditBalanceCents,
                ChunkSize: settings.ChunkSize,
                ChunkDelayMs: settings.ChunkDelayMs)) { SeatPlan = settings.SeatPlan };
    }

    private static Task ConfigureEmulator(AnthropicOrganizationEmulator emulator, EnvironmentCallbackContext ctx)
    {
        var env = ctx.EnvironmentVariables;
        env[AnthropicEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(Seed(emulator));
        if (emulator.Settings.Persist) env["ANTHROPIC_DATA_DIR"] = emulator.IsContainer ? ContainerData : emulator.DataDir;
        return Task.CompletedTask;
    }

    private static bool IsEmulatorKey(string? key) => key is { Length: > 40 } && key.StartsWith(AnthropicState.KeyPrefix, StringComparison.Ordinal);
    private static bool IsEmulatorAdminKey(string? key) => key is { Length: > 40 } && key.StartsWith(AnthropicState.AdminKeyPrefix, StringComparison.Ordinal);
    private static string Hint(string key) => key[..14] + key[^4..];

    /// <summary>The seeded keys, generated on the first run and kept in the data directory, so the key a developer
    /// copied yesterday still works today. They open a local emulator and nothing else. No two share a
    /// <c>partial_key_hint</c> (first 14 and last 4 characters), which is how a platform tells pool keys apart.</summary>
    internal static AnthropicSeededCredentials LoadCredentials(string resourceName, string dataDir, IReadOnlyList<string> keyNames)
    {
        var file = Path.Combine(dataDir, CredentialsFile);
        AnthropicSeededCredentials? stored = null;
        if (File.Exists(file))
        {
            try { stored = JsonSerializer.Deserialize<AnthropicSeededCredentials>(File.ReadAllText(file), FileJson); }
            catch (JsonException) { stored = null; }
        }
        if (keyNames.Distinct(StringComparer.Ordinal).Count() != keyNames.Count)
            throw new InvalidOperationException($"Anthropic '{resourceName}': a key name is used twice ({string.Join(", ", keyNames)}).");

        var keys = new List<AnthropicSeededKey>();
        var hints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var keyName in keyNames)
        {
            var key = stored?.Keys?.FirstOrDefault(k => k.Name == keyName)?.Key;
            while (!IsEmulatorKey(key) || !hints.Add(Hint(key!))) key = AnthropicState.NewKey();
            keys.Add(new AnthropicSeededKey(keyName, key!));
        }
        var admin = IsEmulatorAdminKey(stored?.AdminKey) ? stored!.AdminKey : AnthropicState.NewAdminKey();
        var credentials = new AnthropicSeededCredentials(admin, keys);
        File.WriteAllText(file, JsonSerializer.Serialize(credentials, FileJson));
        return credentials;
    }

    /// <summary>A key seeded after <c>RunAsEmulator</c> (a pool key added later): kept beside the others.</summary>
    private static string SeedKey(string resourceName, AnthropicOrganizationEmulator emulator, string keyName)
    {
        var names = emulator.Credentials.Keys.Select(k => k.Name).Append(keyName).ToList();
        emulator.Credentials = LoadCredentials(resourceName, emulator.DataDir, names);
        return emulator.Credentials.Keys.Single(k => k.Name == keyName).Key;
    }

    private static async Task MirrorEmulatorStateAsync(AnthropicOrganizationResource anthropic, AnthropicOrganizationEmulator emulator,
        ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
    {
        var runner = emulator.Runner.Resource;
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(anthropic, s => s with
            {
                ResourceType = "Anthropic (emulated)",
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
                    var url = await anthropic.Url.GetValueAsync(ct).ConfigureAwait(false);
                    urls = [new UrlSnapshot("API", url ?? "", IsInternal: false)];
                }
                await notifications.PublishUpdateAsync(anthropic, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "anthropic.emulator"), new("anthropic.emulator", runner.Name)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Mirroring the Anthropic emulator state onto '{Anthropic}' failed.", anthropic.Name);
        }
    }

    internal static string PackageVersion { get; } =
        (typeof(AnthropicOrganizationHostingExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}
