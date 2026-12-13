using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Hetzner;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Hetzner's Inference API for an AppHost:
/// <code>
/// var hetzner = builder.AddHetzner("hetzner")
///     .RunAsEmulator(e => e.WithScenarios("scenarios").WithTokenLimit(20).WithVat(0.25).WithInferencePort(7774));
/// builder.AddProject&lt;Projects.Api&gt;("api").WithReference(hetzner);
/// </code>
/// Without <c>RunAsEmulator</c> (and always under publish) it is the real service, with the key and the API token
/// as the secret parameters <c>{name}-key</c> and <c>{name}-api-token</c>.
/// </summary>
public static class HetznerHostingExtensions
{
    /// <summary>The emulator image <see cref="RunAsEmulator"/> pulls when neither a source project nor a Dockerfile context is set.</summary>
    public const string DefaultImage = "ghcr.io/pksorensen/hetzner-emulator";

    internal const int ContainerInferencePort = 8080;
    internal const int ContainerManagementPort = 8081;
    internal const string ContainerData = "/data";
    internal const string ContainerScenarios = "/scenarios";
    internal const string CredentialsFile = "credentials.json";
    private static readonly string ContainerUrls = string.Create(CultureInfo.InvariantCulture,
        $"http://+:{ContainerInferencePort};http://+:{ContainerManagementPort}");

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Adds Hetzner's Inference API: the real service, with <c>{name}-key</c> and <c>{name}-api-token</c>
    /// as secret parameters. Call <see cref="RunAsEmulator"/> to run it locally instead.</summary>
    [AspireExport]
    public static IResourceBuilder<HetznerResource> AddHetzner(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return AddHetznerCore(builder, name,
            builder.AddParameter($"{name}-key", secret: true).Resource,
            builder.AddParameter($"{name}-api-token", secret: true).Resource,
            ownsParameters: true);
    }

    /// <summary>Adds Hetzner's Inference API with parameters the AppHost already declares: the inference key
    /// (<c>hit_…</c>) and the Hetzner API token. Under <see cref="RunAsEmulator"/> they are left alone and the
    /// seeded credentials are the parameters <c>{name}-emulator-key</c> and <c>{name}-emulator-api-token</c>.</summary>
    [AspireExport("addHetznerWithParameters")]
    public static IResourceBuilder<HetznerResource> AddHetzner(this IDistributedApplicationBuilder builder, [ResourceName] string name,
        IResourceBuilder<ParameterResource> inferenceKey, IResourceBuilder<ParameterResource> apiToken)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(inferenceKey);
        ArgumentNullException.ThrowIfNull(apiToken);
        return AddHetznerCore(builder, name, inferenceKey.Resource, apiToken.Resource, ownsParameters: false);
    }

    private static IResourceBuilder<HetznerResource> AddHetznerCore(IDistributedApplicationBuilder builder, string name,
        ParameterResource inferenceKey, ParameterResource apiToken, bool ownsParameters)
    {
        var resource = new HetznerResource(name)
        {
            InferenceKey = inferenceKey,
            ApiToken = apiToken,
            OwnsParameters = ownsParameters,
        };
        return builder.AddResource(resource)
            .ExcludeFromManifest()
            .WithIconName("BrainCircuit")
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Hetzner",
                State = new ResourceStateSnapshot("inference.hetzner.com", KnownResourceStateStyles.Info),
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
    /// Under <c>aspire start</c>, runs the Hetzner emulator (<c>{name}-emulator</c>) with two endpoints,
    /// <c>inference</c> and <c>management</c>, and seeds it with one inference key and one API token, which become
    /// the values of <c>{name}-key</c> and <c>{name}-api-token</c>. Under publish/deploy this does nothing.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<HetznerResource> RunAsEmulator(this IResourceBuilder<HetznerResource> hetzner,
        Action<HetznerEmulatorBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(hetzner);
        var app = hetzner.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return hetzner;
        var resource = hetzner.Resource;
        if (resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{resource.Name}'.");

        var settings = new HetznerEmulatorBuilder();
        configure?.Invoke(settings);
        var name = $"{resource.Name}-emulator";
        var dataDir = Path.GetFullPath(settings.DataDirectory is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "hetzner", resource.Name));
        Directory.CreateDirectory(dataDir);
        var scenarios = settings.ScenarioDirectory is { } s
            ? Path.GetFullPath(Path.IsPathRooted(s) ? s : Path.Combine(app.AppHostDirectory, s))
            : null;
        if (scenarios is not null && !Directory.Exists(scenarios))
            throw new DirectoryNotFoundException($"Hetzner '{resource.Name}': no scenario folder at '{scenarios}'.");

        HetznerEmulator? emulator = null;
        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(settings.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(settings.SourceProject)
                ? settings.SourceProject : Path.Combine(app.AppHostDirectory, settings.SourceProject));
            var project = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: settings.InferencePort, targetPort: settings.InferencePort, name: HetznerResource.InferenceEndpointName,
                    isProxied: settings.InferencePort is null)
                .WithHttpEndpoint(port: settings.ManagementPort, targetPort: settings.ManagementPort, name: HetznerResource.ManagementEndpointName,
                    isProxied: settings.ManagementPort is null)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");
            var inference = project.GetEndpoint(HetznerResource.InferenceEndpointName);
            var management = project.GetEndpoint(HetznerResource.ManagementEndpointName);
            project.WithEnvironment("HETZNER_INFERENCE_PORT", inference.Property(EndpointProperty.TargetPort))
                .WithEnvironment("HETZNER_MANAGEMENT_PORT", management.Property(EndpointProperty.TargetPort));
            runner = project;
            emulator = new HetznerEmulator(runner, settings, dataDir, container: false);
            Common(project, emulator, scenarios);
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(settings.DockerfileContext)
                ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(settings.DockerfileContext)
                    ? settings.DockerfileContext : Path.Combine(app.AppHostDirectory, settings.DockerfileContext)), settings.DockerfilePath)
                : app.AddContainer(name, settings.Image, settings.Tag ?? PackageVersion);
            container
                .WithHttpEndpoint(port: settings.InferencePort, targetPort: ContainerInferencePort, name: HetznerResource.InferenceEndpointName,
                    isProxied: settings.InferencePort is null)
                .WithHttpEndpoint(port: settings.ManagementPort, targetPort: ContainerManagementPort, name: HetznerResource.ManagementEndpointName,
                    isProxied: settings.ManagementPort is null)
                .WithEnvironment("ASPNETCORE_URLS", ContainerUrls)
                .WithEnvironment("HETZNER_INFERENCE_PORT", ContainerInferencePort.ToString(CultureInfo.InvariantCulture))
                .WithEnvironment("HETZNER_MANAGEMENT_PORT", ContainerManagementPort.ToString(CultureInfo.InvariantCulture))
                .WithBindMount(dataDir, ContainerData);
            if (scenarios is not null) container.WithBindMount(scenarios, ContainerScenarios, isReadOnly: true);
            runner = container;
            emulator = new HetznerEmulator(runner, settings, dataDir, container: true);
            Common(container, emulator, scenarios);
        }

        emulator.Credentials = LoadCredentials(resource.Name, dataDir, settings);
        runner.WithParentRelationship(resource);

        // The real service's parameters would show "value missing" under aspire start: replace them with the seeded ones.
        // Parameters the AppHost declared itself stay; the seeded ones get names of their own.
        var prefix = resource.Name;
        if (resource.OwnsParameters)
        {
            app.Resources.Remove(resource.InferenceKey);
            app.Resources.Remove(resource.ApiToken);
        }
        else prefix += "-emulator";
        resource.InferenceKey = app.AddParameter($"{prefix}-key", emulator.Credentials.Tokens[0].Key, secret: true)
            .WithParentRelationship(resource).Resource;
        resource.ApiToken = app.AddParameter($"{prefix}-api-token", emulator.Credentials.ApiToken, secret: true)
            .WithParentRelationship(resource).Resource;

        resource.Emulator = emulator;
        hetzner.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
        return hetzner;
    }

    /// <summary>
    /// Gives a resource the four Hetzner settings: <c>{prefix}_INFERENCE_URL</c> and <c>{prefix}_API_URL</c> (base URLs
    /// ending in <c>/v1</c>), <c>{prefix}_INFERENCE_KEY</c> and <c>{prefix}_API_TOKEN</c>. Waits for the emulator when there is one.
    /// </summary>
    [AspireExport("withHetznerReference")]
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<HetznerResource> hetzner,
        string envPrefix = "HETZNER")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(hetzner);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var resource = hetzner.Resource;
        builder.WithReferenceRelationship(resource);
        if (resource.Emulator is { } emulator && builder is IResourceBuilder<IResourceWithWaitSupport> waits
            && !ReferenceEquals(builder.Resource, emulator.Runner.Resource))
            waits.WaitFor(emulator.Runner);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            env[$"{envPrefix}_INFERENCE_URL"] = resource.InferenceUrl;
            env[$"{envPrefix}_API_URL"] = resource.ManagementUrl;
            env[$"{envPrefix}_INFERENCE_KEY"] = resource.InferenceKey;
            env[$"{envPrefix}_API_TOKEN"] = resource.ApiToken;
            if (resource.IsEmulated) env[$"{envPrefix}_EMULATOR"] = "true";
        });
        return builder;
    }

    // ------------------------------------------------------------------

    private static void Common<T>(IResourceBuilder<T> runner, HetznerEmulator emulator, string? scenarios)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        runner
            .WithHttpHealthCheck("/healthz", endpointName: HetznerResource.ManagementEndpointName)
            .WithEnvironment(ctx => ConfigureEmulator(emulator, scenarios, ctx))
            .WithUrlForEndpoint(HetznerResource.InferenceEndpointName, u => u.DisplayText = "Inference")
            .WithUrlForEndpoint(HetznerResource.ManagementEndpointName, u => u.DisplayText = "Management")
            .ExcludeFromManifest();
    }

    private static Task ConfigureEmulator(HetznerEmulator emulator, string? scenarios, EnvironmentCallbackContext ctx)
    {
        var env = ctx.EnvironmentVariables;
        var settings = emulator.Settings;
        var creds = emulator.Credentials;
        var seed = new HetznerSeed(
            Tokens: creds.Tokens.Select(t => new HetznerTokenSeed(t.Name, t.Key, t.CostCap, Scenario: t.Scenario)).ToList(),
            ApiTokens: [creds.ApiToken],
            Behaviour: new HetznerBehaviour(
                TokenLimit: settings.TokenLimit,
                Vat: settings.Vat,
                RequestsPerMinute: settings.RequestsPerMinute,
                PropagationDelayMs: settings.PropagationDelayMs,
                ModelScenarios: settings.ModelScenarios.Count > 0 ? settings.ModelScenarios : null,
                ChunkSize: settings.ChunkSize,
                ChunkDelayMs: settings.ChunkDelayMs));
        env[Hetzner.Emulator.HetznerEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        if (settings.Persist) env["HETZNER_DATA_DIR"] = emulator.IsContainer ? ContainerData : emulator.DataDir;
        if (scenarios is not null) env["HETZNER_SCENARIOS_DIR"] = emulator.IsContainer ? ContainerScenarios : scenarios;
        return Task.CompletedTask;
    }

    /// <summary>The seeded credentials, generated on the first run and kept in the data directory, so the key a
    /// developer copied yesterday still works today. They open a local emulator and nothing else.</summary>
    internal static HetznerSeededCredentials LoadCredentials(string resourceName, string dataDir, HetznerEmulatorBuilder settings)
    {
        var file = Path.Combine(dataDir, CredentialsFile);
        HetznerSeededCredentials? stored = null;
        if (File.Exists(file))
        {
            try { stored = JsonSerializer.Deserialize<HetznerSeededCredentials>(File.ReadAllText(file), FileJson); }
            catch (JsonException) { stored = null; }
        }
        string KeyFor(string tokenName) =>
            stored?.Tokens.FirstOrDefault(t => t.Name == tokenName)?.Key is { Length: 52 } k ? k : Hetzner.Emulator.HetznerState.NewKey();

        var defaultName = TokenName($"aspire-{resourceName}");
        var tokens = new List<HetznerSeededTokenCredential>
        {
            new(defaultName, KeyFor(defaultName), settings.DefaultCostCap, settings.DefaultScenario),
        };
        foreach (var (name, cap, scenario) in settings.ExtraTokens)
        {
            var tokenName = TokenName(name);
            if (tokens.Any(t => t.Name == tokenName))
                throw new InvalidOperationException($"Hetzner '{resourceName}': the token name '{tokenName}' is used twice.");
            tokens.Add(new(tokenName, KeyFor(tokenName), cap, scenario));
        }
        if (tokens.Count > settings.TokenLimit)
            throw new InvalidOperationException($"Hetzner '{resourceName}': {tokens.Count} seeded tokens exceed the token limit of {settings.TokenLimit}.");

        var apiToken = stored?.ApiToken is { Length: 64 } a ? a
            : RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 64);
        var credentials = new HetznerSeededCredentials(apiToken, tokens);
        File.WriteAllText(file, JsonSerializer.Serialize(credentials, FileJson));
        return credentials;
    }

    /// <summary>A token name as Hetzner takes it: lower-case letters, digits, <c>.</c>, <c>_</c> and <c>-</c>.</summary>
    private static string TokenName(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? c : '-').ToArray();
        return new string(chars);
    }

    private static async Task MirrorEmulatorStateAsync(HetznerResource hetzner, HetznerEmulator emulator,
        ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
    {
        var runner = emulator.Runner.Resource;
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(hetzner, s => s with
            {
                ResourceType = "Hetzner (emulated)",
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
                    var inference = await hetzner.InferenceUrl.GetValueAsync(ct).ConfigureAwait(false);
                    var management = await hetzner.ManagementUrl.GetValueAsync(ct).ConfigureAwait(false);
                    urls = [new UrlSnapshot("Inference", inference ?? "", IsInternal: false), new UrlSnapshot("Management", management ?? "", IsInternal: false)];
                }
                await notifications.PublishUpdateAsync(hetzner, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "hetzner.emulator"), new("hetzner.emulator", runner.Name)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Mirroring the Hetzner emulator state onto '{Hetzner}' failed.", hetzner.Name);
        }
    }

    internal static string PackageVersion { get; } =
        (typeof(HetznerHostingExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}
