using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.OpenAIOrganization.Emulator;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// An OpenAI API organisation for an AppHost:
/// <code>
/// var openai = builder.AddOpenAIOrganization("openai")
///     .RunAsEmulator(e => e.WithProtectedProject("Tangkraft production").WithPort(7772));
/// builder.AddProject&lt;Projects.Api&gt;("api").WithReference(openai);
/// </code>
/// Without <c>RunAsEmulator</c> (and always under publish) it is the real API, with the project key and the admin key
/// as the secret parameters <c>{name}-key</c> and <c>{name}-admin-key</c>.
/// </summary>
public static class OpenAIOrganizationHostingExtensions
{
    /// <summary>The emulator image <see cref="RunAsEmulator"/> pulls when neither a source project nor a Dockerfile context is set.</summary>
    public const string DefaultImage = "ghcr.io/pksorensen/openai-emulator";

    internal const int ContainerPort = 8080;
    internal const string ContainerData = "/data";
    internal const string CredentialsFile = "credentials.json";

    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Adds an OpenAI organisation: the real API, with <c>{name}-key</c> (a project key) and
    /// <c>{name}-admin-key</c> (an admin key) as secret parameters. Call <see cref="RunAsEmulator"/> to run it locally instead.</summary>
    [AspireExport]
    public static IResourceBuilder<OpenAIOrganizationResource> AddOpenAIOrganization(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return AddCore(builder, name,
            builder.AddParameter($"{name}-key", secret: true).Resource,
            builder.AddParameter($"{name}-admin-key", secret: true).Resource,
            ownsParameters: true);
    }

    /// <summary>Adds an OpenAI organisation with parameters the AppHost already declares: a project key
    /// (<c>sk-proj-…</c>) and an admin key (<c>sk-admin-…</c>). Under <see cref="RunAsEmulator"/> they are left alone and
    /// the seeded keys are the parameters <c>{name}-emulator-key</c> and <c>{name}-emulator-admin-key</c>.</summary>
    [AspireExport("addOpenAIOrganizationWithParameters")]
    public static IResourceBuilder<OpenAIOrganizationResource> AddOpenAIOrganization(this IDistributedApplicationBuilder builder, [ResourceName] string name,
        IResourceBuilder<ParameterResource> apiKey, IResourceBuilder<ParameterResource> adminKey)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(apiKey);
        ArgumentNullException.ThrowIfNull(adminKey);
        return AddCore(builder, name, apiKey.Resource, adminKey.Resource, ownsParameters: false);
    }

    private static IResourceBuilder<OpenAIOrganizationResource> AddCore(IDistributedApplicationBuilder builder, string name,
        ParameterResource apiKey, ParameterResource adminKey, bool ownsParameters)
    {
        var resource = new OpenAIOrganizationResource(name) { ApiKey = apiKey, AdminKey = adminKey, OwnsParameters = ownsParameters };
        return builder.AddResource(resource)
            .ExcludeFromManifest()
            .WithIconName("BrainCircuit")
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "OpenAIOrganization",
                State = new ResourceStateSnapshot("api.openai.com", KnownResourceStateStyles.Info),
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
    /// Under <c>aspire start</c>, runs the OpenAI organisation emulator (<c>{name}-emulator</c>) on one endpoint,
    /// <c>http</c>, and seeds it with an admin key and a default project holding one project key, which become the
    /// values of <c>{name}-admin-key</c> and <c>{name}-key</c>. Under publish/deploy this does nothing.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<OpenAIOrganizationResource> RunAsEmulator(this IResourceBuilder<OpenAIOrganizationResource> openai,
        Action<OpenAIOrganizationEmulatorBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(openai);
        var app = openai.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return openai;
        var resource = openai.Resource;
        if (resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{resource.Name}'.");

        var settings = new OpenAIOrganizationEmulatorBuilder();
        configure?.Invoke(settings);
        var name = $"{resource.Name}-emulator";
        var dataDir = Path.GetFullPath(settings.DataDirectory is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "openai", resource.Name));
        Directory.CreateDirectory(dataDir);

        OpenAIOrganizationEmulator emulator;
        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(settings.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(settings.SourceProject)
                ? settings.SourceProject : Path.Combine(app.AppHostDirectory, settings.SourceProject));
            var project = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: settings.Port, targetPort: settings.Port, name: OpenAIOrganizationResource.EndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");
            runner = project;
            emulator = new OpenAIOrganizationEmulator(runner, settings, dataDir, container: false);
            Common(project, emulator);
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(settings.DockerfileContext)
                ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(settings.DockerfileContext)
                    ? settings.DockerfileContext : Path.Combine(app.AppHostDirectory, settings.DockerfileContext)), settings.DockerfilePath)
                : app.AddContainer(name, settings.Image, settings.Tag ?? PackageVersion);
            container
                .WithHttpEndpoint(port: settings.Port, targetPort: ContainerPort, name: OpenAIOrganizationResource.EndpointName,
                    isProxied: settings.Port is null)
                .WithEnvironment("ASPNETCORE_URLS", string.Create(CultureInfo.InvariantCulture, $"http://+:{ContainerPort}"))
                .WithBindMount(dataDir, ContainerData);
            runner = container;
            emulator = new OpenAIOrganizationEmulator(runner, settings, dataDir, container: true);
            Common(container, emulator);
        }

        emulator.Credentials = LoadCredentials(dataDir);
        runner.WithParentRelationship(resource);

        // The real API's parameters would show "value missing" under aspire start: replace them with the seeded ones.
        // Parameters the AppHost declared itself stay; the seeded ones get names of their own.
        var prefix = resource.Name;
        if (resource.OwnsParameters)
        {
            app.Resources.Remove(resource.ApiKey);
            app.Resources.Remove(resource.AdminKey);
        }
        else prefix += "-emulator";
        resource.ApiKey = app.AddParameter($"{prefix}-key", emulator.Credentials.ProjectKey, secret: true)
            .WithParentRelationship(resource).Resource;
        resource.AdminKey = app.AddParameter($"{prefix}-admin-key", emulator.Credentials.AdminKey, secret: true)
            .WithParentRelationship(resource).Resource;

        resource.Emulator = emulator;
        openai.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
        return openai;
    }

    /// <summary>
    /// Gives a resource the OpenAI settings: <c>{prefix}_BASE_URL</c> (ending in <c>/v1</c>; the Admin API is under its
    /// <c>/organization</c>), <c>{prefix}_API_KEY</c> and <c>{prefix}_ADMIN_KEY</c>, and <c>{prefix}_EMULATOR=true</c>
    /// against the emulator. Waits for the emulator when there is one.
    /// </summary>
    [AspireExport("withOpenAIOrganizationReference")]
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<OpenAIOrganizationResource> openai,
        string envPrefix = "OPENAI")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(openai);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var resource = openai.Resource;
        builder.WithReferenceRelationship(resource);
        if (resource.Emulator is { } emulator && builder is IResourceBuilder<IResourceWithWaitSupport> waits
            && !ReferenceEquals(builder.Resource, emulator.Runner.Resource))
            waits.WaitFor(emulator.Runner);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            env[$"{envPrefix}_BASE_URL"] = resource.Url;
            env[$"{envPrefix}_API_KEY"] = resource.ApiKey;
            env[$"{envPrefix}_ADMIN_KEY"] = resource.AdminKey;
            if (resource.IsEmulated) env[$"{envPrefix}_EMULATOR"] = "true";
        });
        return builder;
    }

    // ------------------------------------------------------------------

    private static void Common<T>(IResourceBuilder<T> runner, OpenAIOrganizationEmulator emulator)
        where T : IResourceWithEnvironment, IResourceWithEndpoints
    {
        runner
            .WithHttpHealthCheck("/healthz", endpointName: OpenAIOrganizationResource.EndpointName)
            .WithEnvironment(ctx => ConfigureEmulator(emulator, ctx))
            .WithUrlForEndpoint(OpenAIOrganizationResource.EndpointName, u => u.DisplayText = "API")
            .ExcludeFromManifest();
    }

    internal static OpenAIEmulatorSeed BuildSeed(OpenAIOrganizationEmulator emulator)
    {
        var settings = emulator.Settings;
        var creds = emulator.Credentials;
        var projects = new List<OpenAIProjectSeed>
        {
            new(creds.ProjectId, settings.ProjectName, settings.Residency,
                Keys: [new OpenAIKeySeed("aspire-default", creds.ProjectKey, settings.DefaultKeySpendLimitCents)]),
        };
        if (settings.ProtectedProjectName is { } protectedName)
            projects.Add(new OpenAIProjectSeed(creds.ProtectedProjectId, protectedName, Protected: true));
        return new OpenAIEmulatorSeed(
            AdminKeys: [creds.AdminKey],
            Projects: projects,
            Behaviour: new OpenAIBehaviour(
                Models: settings.Models.Count > 0
                    ? settings.Models.Select(m => new OpenAIModelSeed(m.Id, m.Reasoning, m.Embedding, m.Dimensions, m.Input, m.Input / 10, m.Output)).ToList()
                    : null,
                RetiredModels: settings.ReplaceRetired ? [.. settings.RetiredModels] : null,
                UsageLagSeconds: settings.UsageLagSeconds,
                ProjectListLagMs: settings.ProjectListLagMs,
                AllowListReachesExistingKeys: settings.AllowListReachesExistingKeys,
                CreditUsd: settings.CreditUsd,
                RefuseProtectedWrites: settings.RefuseProtectedWrites,
                ChunkSize: settings.ChunkSize)) { SeatPlan = settings.SeatPlan };
    }

    private static Task ConfigureEmulator(OpenAIOrganizationEmulator emulator, EnvironmentCallbackContext ctx)
    {
        var env = ctx.EnvironmentVariables;
        env[OpenAIEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(BuildSeed(emulator));
        if (emulator.Settings.Persist) env["OPENAI_DATA_DIR"] = emulator.IsContainer ? ContainerData : emulator.DataDir;
        else if (emulator.IsContainer) env["OPENAI_DATA_DIR"] = "";
        return Task.CompletedTask;
    }

    /// <summary>The seeded keys and project ids, generated on the first run and kept in the data directory, so the key
    /// a developer copied yesterday still works today. They open a local emulator and nothing else.</summary>
    internal static OpenAISeededCredentials LoadCredentials(string dataDir)
    {
        var file = Path.Combine(dataDir, CredentialsFile);
        OpenAISeededCredentials? stored = null;
        if (File.Exists(file))
        {
            try { stored = JsonSerializer.Deserialize<OpenAISeededCredentials>(File.ReadAllText(file), FileJson); }
            catch (JsonException) { stored = null; }
        }
        var credentials = new OpenAISeededCredentials(
            AdminKey: stored?.AdminKey is { Length: > 9 } a && a.StartsWith("sk-admin-", StringComparison.Ordinal) ? a : OpenAIEmulatorState.NewAdminKey(),
            ProjectId: stored?.ProjectId is { Length: > 5 } p && p.StartsWith("proj_", StringComparison.Ordinal) ? p : OpenAIEmulatorState.NewId("proj_", 24),
            ProjectKey: stored?.ProjectKey is { Length: > 8 } k && k.StartsWith("sk-proj-", StringComparison.Ordinal) ? k : OpenAIEmulatorState.NewProjectKey(),
            ProtectedProjectId: stored?.ProtectedProjectId is { Length: > 5 } pp && pp.StartsWith("proj_", StringComparison.Ordinal) ? pp : OpenAIEmulatorState.NewId("proj_", 24));
        File.WriteAllText(file, JsonSerializer.Serialize(credentials, FileJson));
        return credentials;
    }

    private static async Task MirrorEmulatorStateAsync(OpenAIOrganizationResource openai, OpenAIOrganizationEmulator emulator,
        ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
    {
        var runner = emulator.Runner.Resource;
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(openai, s => s with
            {
                ResourceType = "OpenAIOrganization (emulated)",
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
                    urls = [new UrlSnapshot("API", await openai.Url.GetValueAsync(ct).ConfigureAwait(false) ?? "", IsInternal: false)];
                await notifications.PublishUpdateAsync(openai, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name is not ("openai.emulator" or "openai.project")),
                        new("openai.emulator", runner.Name), new("openai.project", emulator.ProjectId)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Mirroring the OpenAI emulator state onto '{OpenAI}' failed.", openai.Name);
        }
    }

    internal static string PackageVersion { get; } =
        (typeof(OpenAIOrganizationHostingExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}
