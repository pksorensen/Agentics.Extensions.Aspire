using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Scaleway;
using Aspire.Hosting.Scaleway.Emulator;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Scaleway Generative APIs for an AppHost:
/// <code>
/// var scaleway = builder.AddScaleway("scaleway")
///     .RunAsEmulator(e => e.WithPort(7772));
/// builder.AddProject&lt;Projects.Api&gt;("api").WithReference(scaleway);
/// </code>
/// Without <c>RunAsEmulator</c> (and always under publish) it is the real service, with the IAM API key as the secret
/// parameters <c>{name}-access-key</c> and <c>{name}-secret-key</c>.
/// </summary>
public static class ScalewayHostingExtensions
{
    /// <summary>The emulator image <see cref="RunAsEmulator"/> pulls when neither a source project nor a Dockerfile context is set.</summary>
    public const string DefaultImage = "ghcr.io/pksorensen/scaleway-emulator";

    /// <summary>The name of the key every Scaleway resource has: <c>{name}-access-key</c> / <c>{name}-secret-key</c>.</summary>
    public const string DefaultKeyName = "default";

    internal const int ContainerPort = 8080;
    internal const string ContainerData = "/data";
    internal const string CredentialsFile = "credentials.json";

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Adds Scaleway Generative APIs: the real service, with <c>{name}-access-key</c> and
    /// <c>{name}-secret-key</c> as secret parameters (an IAM API key, typically of an IAM application with
    /// <c>GenerativeApisModelAccess</c>). Call <see cref="RunAsEmulator"/> to run it locally instead.</summary>
    [AspireExport]
    public static IResourceBuilder<ScalewayResource> AddScaleway(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return AddCore(builder, name,
            builder.AddParameter($"{name}-access-key", secret: true).Resource,
            builder.AddParameter($"{name}-secret-key", secret: true).Resource, ownsParameters: true);
    }

    /// <summary>Adds Scaleway Generative APIs with key parameters the AppHost already declares. Under
    /// <see cref="RunAsEmulator"/> they are left alone and the seeded keys are <c>{name}-emulator-access-key</c> and
    /// <c>{name}-emulator-secret-key</c>.</summary>
    [AspireExport("addScalewayWithKeys")]
    public static IResourceBuilder<ScalewayResource> AddScaleway(this IDistributedApplicationBuilder builder, [ResourceName] string name,
        IResourceBuilder<ParameterResource> accessKey, IResourceBuilder<ParameterResource> secretKey)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessKey);
        ArgumentNullException.ThrowIfNull(secretKey);
        return AddCore(builder, name, accessKey.Resource, secretKey.Resource, ownsParameters: false);
    }

    private static IResourceBuilder<ScalewayResource> AddCore(IDistributedApplicationBuilder builder, string name, ParameterResource access, ParameterResource secret,
        bool ownsParameters)
    {
        var resource = new ScalewayResource(name) { AccessKey = access, SecretKey = secret, OwnsParameters = ownsParameters };
        return builder.AddResource(resource)
            .ExcludeFromManifest()
            .WithIconName("BrainCircuit")
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Scaleway",
                State = new ResourceStateSnapshot("api.scaleway.ai", KnownResourceStateStyles.Info),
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
    /// Scopes requests to one Project: the base URL becomes <c>https://api.scaleway.ai/{project_id}/v1</c>. Needed when
    /// the key's policy grants Generative APIs on a Project other than the key's default one. Without
    /// <paramref name="projectId"/> the parameter <c>{name}-project-id</c> is created. Under <c>RunAsEmulator</c> that
    /// parameter holds the emulator's seeded Project id; one the AppHost passed is left alone.
    /// </summary>
    [AspireExport("withScalewayProjectId")]
    public static IResourceBuilder<ScalewayResource> WithProjectId(this IResourceBuilder<ScalewayResource> scaleway,
        IResourceBuilder<ParameterResource>? projectId = null)
    {
        ArgumentNullException.ThrowIfNull(scaleway);
        var resource = scaleway.Resource;
        if (resource.ProjectId is not null)
            throw new InvalidOperationException($"Scaleway '{resource.Name}' already has a Project id.");
        var app = scaleway.ApplicationBuilder;
        if (projectId is not null)
        {
            resource.ProjectId = projectId.Resource;
            return scaleway;
        }
        resource.OwnsProjectParameter = true;
        if (resource.Emulator is { } emulator)
        {
            emulator.ProjectIdValue ??= Guid.NewGuid().ToString();
            SaveCredentials(emulator);
            resource.ProjectId = emulator.ProjectParameter =
                app.AddParameter($"{resource.Name}-project-id", emulator.ProjectIdValue).WithParentRelationship(resource).Resource;
        }
        else resource.ProjectId = app.AddParameter($"{resource.Name}-project-id").Resource;
        return scaleway;
    }

    /// <summary>
    /// One more IAM API key with the same access, as the secret parameter <c>{name}-secret-key-{keyName}</c>: what a
    /// key pool spreads load over. Real: create the key in the Scaleway console (for the same IAM application, or
    /// another one in the same group) and set the parameter. Emulated: the key is seeded into the emulator, whichever
    /// of the two calls comes first.
    /// </summary>
    [AspireExport("addScalewayKey")]
    public static IResourceBuilder<ParameterResource> AddKey(this IResourceBuilder<ScalewayResource> scaleway, string keyName)
    {
        ArgumentNullException.ThrowIfNull(scaleway);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        var resource = scaleway.Resource;
        if (keyName == DefaultKeyName || resource.ExtraKeys.ContainsKey(keyName))
            throw new InvalidOperationException($"Scaleway '{resource.Name}' already has a key named '{keyName}'.");
        var app = scaleway.ApplicationBuilder;
        var parameterName = $"{resource.Name}-secret-key-{keyName}";
        IResourceBuilder<ParameterResource> parameter;
        if (resource.Emulator is { } emulator)
        {
            emulator.Credentials[keyName] = KeyFor(emulator, keyName);
            SaveCredentials(emulator);
            parameter = app.AddParameter(parameterName, emulator.Credentials[keyName].SecretKey, secret: true).WithParentRelationship(resource);
        }
        else parameter = app.AddParameter(parameterName, secret: true);
        resource.ExtraKeys[keyName] = parameter.Resource;
        return parameter;
    }

    /// <summary>The key name under which the emulator keeps the seeded admin key in <c>credentials.json</c>.</summary>
    internal const string AdminKeyName = "#admin";

    /// <summary>
    /// An IAM API key that may manage IAM in the Organization, as the secret parameter <c>{name}-admin-secret-key</c>:
    /// what a platform holds to mint a Scaleway key per registration (an IAM application, a group membership and an API
    /// key each). Real: an API key of an IAM application with <c>IAMManager</c> on the Organization (measured; narrower
    /// permission sets are untested), never the key the data plane uses. Emulated: a seeded key that authenticates on
    /// the emulator's IAM API and nowhere else. Pass <paramref name="secretKey"/> to use a parameter the AppHost declares.
    /// </summary>
    [AspireExport("addScalewayAdminKey")]
    public static IResourceBuilder<ParameterResource> AddAdminKey(this IResourceBuilder<ScalewayResource> scaleway,
        IResourceBuilder<ParameterResource>? secretKey = null)
    {
        ArgumentNullException.ThrowIfNull(scaleway);
        var resource = scaleway.Resource;
        if (resource.AdminKey is not null)
            throw new InvalidOperationException($"Scaleway '{resource.Name}' already has an admin key.");
        var app = scaleway.ApplicationBuilder;
        if (secretKey is not null)
        {
            resource.AdminKey = secretKey.Resource;
            return secretKey;
        }
        resource.OwnsAdminParameter = true;
        IResourceBuilder<ParameterResource> parameter;
        if (resource.Emulator is { } emulator)
        {
            emulator.Credentials[AdminKeyName] = KeyFor(emulator, AdminKeyName);
            SaveCredentials(emulator);
            parameter = app.AddParameter($"{resource.Name}-admin-secret-key", emulator.Credentials[AdminKeyName].SecretKey, secret: true).WithParentRelationship(resource);
        }
        else parameter = app.AddParameter($"{resource.Name}-admin-secret-key", secret: true);
        resource.AdminKey = parameter.Resource;
        return parameter;
    }

    /// <summary>
    /// Under <c>aspire start</c>, runs the Scaleway emulator (<c>{name}-emulator</c>) on one endpoint, <c>http</c>, and
    /// seeds it with the resource's keys, which become the values of <c>{name}-access-key</c>, <c>{name}-secret-key</c>
    /// and every <c>{name}-secret-key-{keyName}</c> (and of <c>{name}-project-id</c>). Under publish/deploy this does nothing.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<ScalewayResource> RunAsEmulator(this IResourceBuilder<ScalewayResource> scaleway,
        Action<ScalewayEmulatorBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(scaleway);
        var app = scaleway.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return scaleway;
        var resource = scaleway.Resource;
        if (resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{resource.Name}'.");

        var settings = new ScalewayEmulatorBuilder();
        configure?.Invoke(settings);
        var name = $"{resource.Name}-emulator";
        var dataDir = Path.GetFullPath(settings.DataDirectory is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "scaleway", resource.Name));
        Directory.CreateDirectory(dataDir);

        ScalewayEmulator emulator;
        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(settings.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(settings.SourceProject)
                ? settings.SourceProject : Path.Combine(app.AppHostDirectory, settings.SourceProject));
            var project = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: settings.Port, targetPort: settings.Port, name: ScalewayResource.HttpEndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");
            runner = project;
            emulator = new ScalewayEmulator(runner, settings, dataDir, container: false);
            Common(project, emulator, resource);
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(settings.DockerfileContext)
                ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(settings.DockerfileContext)
                    ? settings.DockerfileContext : Path.Combine(app.AppHostDirectory, settings.DockerfileContext)), settings.DockerfilePath)
                : app.AddContainer(name, settings.Image, settings.Tag ?? PackageVersion);
            container
                .WithHttpEndpoint(port: settings.Port, targetPort: ContainerPort, name: ScalewayResource.HttpEndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("ASPNETCORE_URLS", string.Create(CultureInfo.InvariantCulture, $"http://+:{ContainerPort}"))
                .WithBindMount(dataDir, ContainerData);
            runner = container;
            emulator = new ScalewayEmulator(runner, settings, dataDir, container: true);
            Common(container, emulator, resource);
        }
        runner.WithParentRelationship(resource);

        // credentials.json caches name -> key pair and the Project id, so a key a developer copied yesterday still
        // works today. Only the keys the AppHost declares now are seeded (ConfigureEmulator).
        (emulator.Credentials, emulator.ProjectIdValue) = LoadCredentials(dataDir);
        emulator.Credentials[DefaultKeyName] = KeyFor(emulator, DefaultKeyName);
        foreach (var keyName in resource.ExtraKeys.Keys) emulator.Credentials[keyName] = KeyFor(emulator, keyName);
        if (resource.OwnsAdminParameter) emulator.Credentials[AdminKeyName] = KeyFor(emulator, AdminKeyName);
        if (resource.OwnsProjectParameter) emulator.ProjectIdValue ??= Guid.NewGuid().ToString();
        SaveCredentials(emulator);

        // The real service's parameters would show "value missing" under aspire start: replace them with seeded ones.
        // Parameters the AppHost declared itself stay; the seeded ones get names of their own.
        var credentials = emulator.Credentials[DefaultKeyName];
        if (resource.OwnsParameters)
        {
            app.Resources.Remove(resource.AccessKey);
            app.Resources.Remove(resource.SecretKey);
        }
        var prefix = resource.OwnsParameters ? resource.Name : $"{resource.Name}-emulator";
        resource.AccessKey = app.AddParameter($"{prefix}-access-key", credentials.AccessKey, secret: true).WithParentRelationship(resource).Resource;
        resource.SecretKey = app.AddParameter($"{prefix}-secret-key", credentials.SecretKey, secret: true).WithParentRelationship(resource).Resource;
        foreach (var keyName in resource.ExtraKeys.Keys.ToList())
        {
            app.Resources.Remove(resource.ExtraKeys[keyName]);
            resource.ExtraKeys[keyName] = app.AddParameter($"{resource.Name}-secret-key-{keyName}", emulator.Credentials[keyName].SecretKey, secret: true)
                .WithParentRelationship(resource).Resource;
        }
        if (resource.OwnsAdminParameter && resource.AdminKey is { } admin)
        {
            app.Resources.Remove(admin);
            resource.AdminKey = app.AddParameter($"{resource.Name}-admin-secret-key", emulator.Credentials[AdminKeyName].SecretKey, secret: true)
                .WithParentRelationship(resource).Resource;
        }
        if (resource.OwnsProjectParameter && resource.ProjectId is { } declared)
        {
            app.Resources.Remove(declared);
            resource.ProjectId = emulator.ProjectParameter =
                app.AddParameter($"{resource.Name}-project-id", emulator.ProjectIdValue!).WithParentRelationship(resource).Resource;
        }

        resource.Emulator = emulator;
        scaleway.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
        return scaleway;
    }

    /// <summary>
    /// Gives a resource the service's settings: <c>{prefix}_API_KEY</c> (the secret key) and <c>{prefix}_BASE_URL</c>
    /// (OpenAI-compatible, ending in <c>/v1</c>), plus Scaleway's own <c>SCW_ACCESS_KEY</c>, <c>SCW_SECRET_KEY</c> and,
    /// with a Project, <c>SCW_DEFAULT_PROJECT_ID</c>. Waits for the emulator when there is one, and sets
    /// <c>{prefix}_EMULATOR=true</c>.
    /// </summary>
    [AspireExport("withScalewayReference")]
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<ScalewayResource> scaleway,
        string envPrefix = "SCALEWAY")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(scaleway);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var resource = scaleway.Resource;
        builder.WithReferenceRelationship(resource);
        if (resource.Emulator is { } emulator && builder is IResourceBuilder<IResourceWithWaitSupport> waits
            && !ReferenceEquals(builder.Resource, emulator.Runner.Resource))
            waits.WaitFor(emulator.Runner);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            env[$"{envPrefix}_API_KEY"] = resource.SecretKey;
            env[$"{envPrefix}_BASE_URL"] = resource.BaseUrl;
            env["SCW_ACCESS_KEY"] = resource.AccessKey;
            env["SCW_SECRET_KEY"] = resource.SecretKey;
            if (resource.ProjectId is { } project) env["SCW_DEFAULT_PROJECT_ID"] = project;
            if (resource.IsEmulated) env[$"{envPrefix}_EMULATOR"] = "true";
        });
        return builder;
    }

    // ------------------------------------------------------------------

    private static void Common<T>(IResourceBuilder<T> runner, ScalewayEmulator emulator, ScalewayResource resource)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        runner
            .WithHttpHealthCheck("/healthz", endpointName: ScalewayResource.HttpEndpointName)
            .WithEnvironment(ctx => ConfigureEmulator(resource, emulator, ctx))
            .WithUrlForEndpoint(ScalewayResource.HttpEndpointName, u => u.DisplayText = "Generative APIs")
            .ExcludeFromManifest();
    }

    internal static async Task ConfigureEmulator(ScalewayResource resource, ScalewayEmulator emulator, EnvironmentCallbackContext ctx)
    {
        var env = ctx.EnvironmentVariables;
        var settings = emulator.Settings;
        var declared = new[] { DefaultKeyName }.Concat(resource.ExtraKeys.Keys.Order(StringComparer.Ordinal)).ToList();
        // A Project id parameter the AppHost declared itself is honoured by the emulator: its value is the seeded Project.
        var projectId = emulator.ProjectIdValue;
        if (resource.ProjectId is { } project && !ReferenceEquals(project, emulator.ProjectParameter))
            projectId = await project.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false) ?? projectId;
        var seed = new ScalewaySeed(
            Keys: declared.Select(name =>
            {
                var c = emulator.Credentials[name];
                return new ScalewayKeySeed(name, c.AccessKey, c.SecretKey);
            }).ToList(),
            // The seeded Project, whether or not the AppHost scopes requests to it: /v1 is the key's default Project.
            ProjectId: projectId,
            Behaviour: new ScalewayBehaviour(
                RequestsPerMinute: settings.RequestsPerMinute,
                TokensPerMinute: settings.TokensPerMinute,
                Locked: settings.Locked,
                Models: settings.Models.Count > 0 ? settings.Models : null,
                ReplaceModels: settings.ReplaceModels,
                ChunkSize: settings.ChunkSize,
                ChunkDelayMs: settings.ChunkDelayMs,
                UserBudgets: settings.UserBudgets.Count > 0 ? settings.UserBudgets : null,
                Reroutes: settings.Reroutes.Count > 0 ? settings.Reroutes : null,
                PropagationSeconds: settings.PropagationSeconds,
                RevocationLagSeconds: settings.RevocationLagSeconds),
            AdminKeys: await AdminSeedAsync(resource, emulator, ctx.CancellationToken).ConfigureAwait(false));
        env[ScalewayEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        if (settings.Persist) env[ScalewayEmulatorExtensions.DataDirKey] = emulator.IsContainer ? ContainerData : emulator.DataDir;
    }

    /// <summary>The admin key the emulator accepts on its IAM API: the seeded one, or the value of a parameter the
    /// AppHost passed to <c>AddAdminKey</c>.</summary>
    private static async Task<IReadOnlyList<ScalewayKeySeed>?> AdminSeedAsync(ScalewayResource resource, ScalewayEmulator emulator, CancellationToken ct)
    {
        if (resource.AdminKey is not { } admin) return null;
        if (resource.OwnsAdminParameter && emulator.Credentials.TryGetValue(AdminKeyName, out var seeded))
            return [new ScalewayKeySeed("admin", seeded.AccessKey, seeded.SecretKey)];
        return await admin.GetValueAsync(ct).ConfigureAwait(false) is { Length: > 0 } value
            ? [new ScalewayKeySeed("admin", ScalewayState.NewAccessKey(), value)] : null;
    }

    private sealed record CredentialsFileShape(Dictionary<string, ScalewayCredential>? Keys, string? ProjectId);

    private static (Dictionary<string, ScalewayCredential>, string?) LoadCredentials(string dataDir)
    {
        var file = Path.Combine(dataDir, CredentialsFile);
        if (!File.Exists(file)) return (new(StringComparer.Ordinal), null);
        try
        {
            var stored = JsonSerializer.Deserialize<CredentialsFileShape>(File.ReadAllText(file), FileJson);
            return (new(stored?.Keys ?? [], StringComparer.Ordinal), Guid.TryParse(stored?.ProjectId, out _) ? stored!.ProjectId : null);
        }
        catch (JsonException) { return (new(StringComparer.Ordinal), null); }
    }

    private static ScalewayCredential KeyFor(ScalewayEmulator emulator, string keyName) =>
        emulator.Credentials.TryGetValue(keyName, out var k) && ScalewayState.IsAccessKey(k.AccessKey) && Guid.TryParse(k.SecretKey, out _)
            ? k : new ScalewayCredential(ScalewayState.NewAccessKey(), Guid.NewGuid().ToString());

    private static void SaveCredentials(ScalewayEmulator emulator) =>
        File.WriteAllText(Path.Combine(emulator.DataDir, CredentialsFile),
            JsonSerializer.Serialize(new CredentialsFileShape(emulator.Credentials, emulator.ProjectIdValue), FileJson));

    private static async Task MirrorEmulatorStateAsync(ScalewayResource scaleway, ScalewayEmulator emulator,
        ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
    {
        var runner = emulator.Runner.Resource;
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(scaleway, s => s with
            {
                ResourceType = "Scaleway (emulated)",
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
                    var root = await scaleway.BaseUrl.GetValueAsync(ct).ConfigureAwait(false);
                    urls = [new UrlSnapshot("Generative APIs", root ?? "", IsInternal: false)];
                }
                await notifications.PublishUpdateAsync(scaleway, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "scaleway.emulator"), new("scaleway.emulator", runner.Name)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Mirroring the Scaleway emulator state onto '{Scaleway}' failed.", scaleway.Name);
        }
    }

    internal static string PackageVersion { get; } =
        (typeof(ScalewayHostingExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}
