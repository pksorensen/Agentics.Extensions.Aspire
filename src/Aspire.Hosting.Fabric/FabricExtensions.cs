using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Microsoft Fabric and Power BI semantic models for an AppHost:
/// <code>
/// var fabric = builder.AddFabric("fabric").RunAsEmulator(o => o.HostPort = 7480).WithTenant(tenant);
/// var sales = fabric.AddWorkspace("Sales Analytics").WithMember("anne@tangkraft.test", FabricRoles.Admin)
///     .AddSemanticModel("sales", "models/sales.pbip").WithGeneratedRows(5000);
/// builder.AddProject&lt;Projects.Kpi&gt;("kpi").WithReference(sales);
/// </code>
/// Under <c>aspire start</c> the app talks to the emulator; under <c>aspire publish</c> it gets
/// <c>api.powerbi.com</c> and the real workspace and dataset ids as parameters.
/// </summary>
public static class FabricExtensions
{
    /// <summary>The emulator image <see cref="RunAsEmulator"/> pulls when neither a source project nor a Dockerfile context is set.</summary>
    public const string DefaultImage = "ghcr.io/pksorensen/fabric-emulator";

    internal const int ContainerPort = 8080;
    internal const string ContainerData = "/data";
    internal const string ContainerModels = "/models";

    /// <summary>The Power BI service's first-party app, as Entra knows it.</summary>
    public const string PowerBiAppId = "00000009-0000-0000-c000-000000000000";
    public const string PowerBiAppIdUri = "https://analysis.windows.net/powerbi/api";
    public const string FabricAppIdUri = "https://api.fabric.microsoft.com";

    /// <summary>Delegated scopes and app roles the tenant registers for the Power BI API.</summary>
    public static readonly string[] PowerBiPermissions =
        ["Tenant.Read.All", "Tenant.ReadWrite.All", "Dataset.Read.All", "Dataset.ReadWrite.All", "Workspace.Read.All", "Workspace.ReadWrite.All"];

    /// <summary>Adds Fabric / Power BI. Add workspaces and models to it, and run it locally with <see cref="RunAsEmulator"/>.</summary>
    public static IResourceBuilder<FabricResource> AddFabric(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddResource(new FabricResource(name))
            .ExcludeFromManifest()
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Fabric",
                State = new ResourceStateSnapshot("Not emulated", KnownResourceStateStyles.Info),
                Properties = [],
            })
            .OnInitializeResource((resource, e, ct) =>
            {
                if (resource.Emulator is { } emulator)
                    _ = Task.Run(() => MirrorEmulatorStateAsync(resource, emulator, e.Notifications, e.Logger, ct), ct);
                else
                    _ = e.Notifications.PublishUpdateAsync(resource, s => s with
                    {
                        State = new ResourceStateSnapshot("api.powerbi.com", KnownResourceStateStyles.Info),
                    });
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// Under <c>aspire start</c>, runs the Fabric emulator (<c>{name}-emulator</c>): the Power BI and Fabric REST
    /// APIs, DAX over the models' data, a portal, and MCP at <c>/mcp</c>. Under publish/deploy this does nothing.
    /// </summary>
    public static IResourceBuilder<FabricResource> RunAsEmulator(this IResourceBuilder<FabricResource> fabric,
        Action<FabricEmulatorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(fabric);
        var app = fabric.ApplicationBuilder;
        if (!app.ExecutionContext.IsRunMode) return fabric;
        if (fabric.Resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{fabric.Resource.Name}'.");

        var options = new FabricEmulatorOptions();
        configure?.Invoke(options);
        var name = $"{fabric.Resource.Name}-emulator";
        var dataDir = Path.GetFullPath(options.DataDir is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "fabric", fabric.Resource.Name));
        Directory.CreateDirectory(dataDir);

        FabricEmulator? emulator = null;
        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(options.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(options.SourceProject)
                ? options.SourceProject : Path.Combine(app.AppHostDirectory, options.SourceProject));
            runner = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: options.HostPort, targetPort: options.HostPort, name: FabricResource.HttpEndpointName, isProxied: false)
                .WithHttpHealthCheck("/healthz", endpointName: FabricResource.HttpEndpointName)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false")
                .WithEnvironment(ctx => ConfigureEmulator(fabric.Resource, emulator!, ctx))
                .WithUrlForEndpoint(FabricResource.HttpEndpointName, u => u.DisplayText = "Fabric emulator")
                .ExcludeFromManifest();
            emulator = new FabricEmulator(runner, options, dataDir, container: false);
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(options.DockerfileContext)
                ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(options.DockerfileContext)
                    ? options.DockerfileContext : Path.Combine(app.AppHostDirectory, options.DockerfileContext)), options.DockerfilePath)
                : app.AddContainer(name, options.Image, options.Tag ?? PackageVersion);
            container
                .WithHttpEndpoint(port: options.HostPort, targetPort: ContainerPort, name: FabricResource.HttpEndpointName, isProxied: options.HostPort is null)
                .WithHttpHealthCheck("/healthz", endpointName: FabricResource.HttpEndpointName)
                .WithBindMount(dataDir, ContainerData)
                .WithEnvironment(ctx => ConfigureEmulator(fabric.Resource, emulator!, ctx))
                .WithUrlForEndpoint(FabricResource.HttpEndpointName, u => u.DisplayText = "Fabric emulator")
                .ExcludeFromManifest();
            runner = container;
            emulator = new FabricEmulator(runner, options, dataDir, container: true);
        }

        runner.WithParentRelationship(fabric.Resource);
        fabric.Resource.Emulator = emulator;
        fabric.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
        // The real ids are deploy-time parameters; under aspire start they would only show "value missing".
        foreach (var p in fabric.Resource.GeneratedParameters) app.Resources.Remove(p);
        // Models added before RunAsEmulator still need their files in the container.
        foreach (var model in fabric.Resource.Workspaces.SelectMany(w => w.Models)) MountModel(emulator, model);
        return fabric;
    }

    /// <summary>
    /// Signs people into the emulator's portal through the tenant emulator, and makes every API call need a
    /// token from it with the Power BI audience. Registers the Power BI and Fabric APIs in the tenant (with
    /// their real application ID URIs as audience) and a confidential app for the portal. Emulator only.
    /// </summary>
    public static IResourceBuilder<FabricResource> WithTenant(this IResourceBuilder<FabricResource> fabric,
        IResourceBuilder<MicrosoftTenantResource> tenant)
    {
        ArgumentNullException.ThrowIfNull(fabric);
        ArgumentNullException.ThrowIfNull(tenant);
        if (fabric.Resource.Emulator is not { } emulator) return fabric;
        if (emulator.Tenant is not null)
            throw new InvalidOperationException($"'{fabric.Resource.Name}' already signs in through '{emulator.Tenant.Resource.Name}'.");
        emulator.Tenant = tenant;

        var apis = tenant.Resource.Apis;
        if (!apis.Any(a => string.Equals(a.ClientId, PowerBiAppId, StringComparison.OrdinalIgnoreCase)))
            tenant.AddApiRegistration("Power BI Service", PowerBiAppId, PowerBiAppIdUri, PowerBiPermissions,
                assignmentRequired: false, appIdUriAudience: true);
        // Entra serves the Fabric audience from the Power BI app; the tenant emulator wants one id per URI.
        var fabricApiId = StableGuid("fabric-api:" + tenant.Resource.TenantId).ToString();
        if (!apis.Any(a => string.Equals(a.AppIdUri, FabricAppIdUri, StringComparison.OrdinalIgnoreCase)))
            tenant.AddApiRegistration("Microsoft Fabric", fabricApiId, FabricAppIdUri, ["Workspace.Read.All", "Item.Read.All", "Item.ReadWrite.All"],
                assignmentRequired: false, appIdUriAudience: true);

        emulator.SignInClientId = StableGuid($"fabric-emulator-signin:{fabric.Resource.Name}:{tenant.Resource.TenantId}").ToString();
        // Not a secret: a local emulator talking to a local emulator.
        emulator.SignInClientSecret = "fabric-emulator-local-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(emulator.SignInClientId)))[..16].ToLowerInvariant();
        tenant.AddAppRegistration($"Fabric emulator ({fabric.Resource.Name})", emulator.SignInClientId, emulator.SignInClientSecret);
        emulator.Runner.WithReferenceRelationship(tenant.Resource);
        if (emulator.Runner is IResourceBuilder<IResourceWithWaitSupport> waits) waits.WaitFor(tenant);
        return fabric;
    }

    /// <summary>
    /// Adds a workspace. <paramref name="displayName"/> is what Power BI shows; the resource is named
    /// <c>{fabric}-{slug}</c> unless <paramref name="name"/> is given. Published, its id is the parameter <c>{name}-id</c>.
    /// </summary>
    public static IResourceBuilder<FabricWorkspaceResource> AddWorkspace(this IResourceBuilder<FabricResource> fabric,
        string displayName, [ResourceName] string? name = null)
    {
        ArgumentNullException.ThrowIfNull(fabric);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        name ??= $"{fabric.Resource.Name}-{Slug(displayName)}";
        var workspace = new FabricWorkspaceResource(name, displayName, fabric.Resource);
        fabric.Resource.Workspaces.Add(workspace);
        var builder = fabric.ApplicationBuilder.AddResource(workspace)
            .ExcludeFromManifest()
            .WithParentRelationship(fabric.Resource)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Fabric workspace",
                State = new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success),
                Properties = [new("fabric.workspace", displayName)],
            });
        if (!fabric.Resource.IsEmulated)
            workspace.IdParameter = Generated(fabric, $"{name}-id");
        return builder;
    }

    /// <summary>Gives a person a role in the workspace. They sign in with this email through the tenant.</summary>
    public static IResourceBuilder<FabricWorkspaceResource> WithMember(this IResourceBuilder<FabricWorkspaceResource> workspace,
        string email, string role = FabricRoles.Viewer, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        workspace.Resource.Members.Add(new FabricMember(email, MicrosoftTenant.Emulator.MicrosoftTenantState.ObjectIdFor(email),
            NormalizeRole(role), "User", displayName));
        return workspace;
    }

    /// <summary>Gives a managed identity a role in the workspace (as a service principal), so an app using it can query.</summary>
    public static IResourceBuilder<FabricWorkspaceResource> WithMember(this IResourceBuilder<FabricWorkspaceResource> workspace,
        MicrosoftTenantManagedIdentity identity, string role = FabricRoles.Viewer)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(identity);
        workspace.Resource.Members.Add(new FabricMember(identity.ClientId, identity.ObjectId, NormalizeRole(role), "App", identity.Name));
        return workspace;
    }

    /// <summary>Gives an app registration (client credentials) a role in the workspace.</summary>
    public static IResourceBuilder<FabricWorkspaceResource> WithAppMember(this IResourceBuilder<FabricWorkspaceResource> workspace,
        string clientId, string role = FabricRoles.Viewer, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (!Guid.TryParse(clientId, out _)) throw new ArgumentException("A client id must be a GUID.", nameof(clientId));
        workspace.Resource.Members.Add(new FabricMember(clientId, MicrosoftTenant.Emulator.MicrosoftTenantState.ObjectIdFor("app:" + clientId),
            NormalizeRole(role), "App", displayName));
        return workspace;
    }

    /// <summary>Sets the workspace's description.</summary>
    public static IResourceBuilder<FabricWorkspaceResource> WithDescription(this IResourceBuilder<FabricWorkspaceResource> workspace, string description)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        workspace.Resource.Description = description ?? "";
        return workspace;
    }

    /// <summary>
    /// Adds a semantic model. <paramref name="source"/> (relative to the AppHost) is a <c>.pbip</c>, a
    /// <c>*.SemanticModel</c> folder, a <c>.pbit</c> or a <c>model.bim</c>; without one the model starts empty
    /// and is filled by the push-rows API. Published, its id is the parameter <c>{name}-dataset-id</c>.
    /// </summary>
    public static IResourceBuilder<FabricSemanticModelResource> AddSemanticModel(this IResourceBuilder<FabricWorkspaceResource> workspace,
        [ResourceName] string name, string? source = null, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var app = workspace.ApplicationBuilder;
        string? path = null;
        if (source is not null)
        {
            if (source.EndsWith(".pbix", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A .pbix keeps its model compressed in a format the emulator does not read. " +
                    "In Power BI Desktop, save it as a Power BI project (.pbip) or export a template (.pbit) and point at that.", nameof(source));
            path = Path.GetFullPath(Path.IsPathRooted(source) ? source : Path.Combine(app.AppHostDirectory, source));
            if (app.ExecutionContext.IsRunMode && !File.Exists(path) && !Directory.Exists(path))
                throw new FileNotFoundException($"Semantic model '{name}': no model at '{path}'.", path);
        }
        var model = new FabricSemanticModelResource(name, displayName ?? name, path, workspace.Resource);
        workspace.Resource.Models.Add(model);
        var fabric = workspace.Resource.Parent;
        var builder = app.AddResource(model)
            .ExcludeFromManifest()
            .WithParentRelationship(workspace.Resource)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "Semantic model",
                State = new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success),
                Properties = [new("fabric.model", model.DisplayName), new("fabric.source", source ?? "(push dataset)")],
            });
        if (fabric.Emulator is { } emulator) MountModel(emulator, model);
        else model.IdParameter = Generated(app.CreateResourceBuilder(fabric), $"{name}-dataset-id");
        return builder;
    }

    /// <summary>A folder of CSV files (relative to the AppHost), one per table and named after it, loaded into the emulator's model.</summary>
    public static IResourceBuilder<FabricSemanticModelResource> WithSeedData(this IResourceBuilder<FabricSemanticModelResource> model, string folder)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var app = model.ApplicationBuilder;
        var path = Path.GetFullPath(Path.IsPathRooted(folder) ? folder : Path.Combine(app.AppHostDirectory, folder));
        if (app.ExecutionContext.IsRunMode && !Directory.Exists(path))
            throw new DirectoryNotFoundException($"Semantic model '{model.Resource.Name}': no seed data folder at '{path}'.");
        model.Resource.SeedData = path;
        if (model.Resource.Parent.Parent.Emulator is { } emulator) MountModel(emulator, model.Resource);
        return model;
    }

    /// <summary>
    /// Fills the tables the CSVs leave empty with deterministic, fictional data: <paramref name="factRows"/>
    /// rows in each fact table, dimensions sized to match. The same <paramref name="seed"/> gives the same rows.
    /// </summary>
    public static IResourceBuilder<FabricSemanticModelResource> WithGeneratedRows(this IResourceBuilder<FabricSemanticModelResource> model,
        int factRows, int seed = 42)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNegative(factRows);
        model.Resource.GeneratedRows = factRows;
        model.Resource.Seed = seed;
        return model;
    }

    /// <summary>
    /// Gives an app the model: <c>{PREFIX}_API_URL</c> (the Power BI REST base, <c>…/v1.0/myorg</c>),
    /// <c>{PREFIX}_WORKSPACE_ID</c>, <c>{PREFIX}_DATASET_ID</c>, <c>{PREFIX}_SCOPE</c> (the token scope) and
    /// <c>FABRIC_API_URL</c>. Under the emulator these point at it; published, at the real service with the
    /// ids from parameters. With a tenant attached, the app needs a token: give it a managed identity that is a
    /// workspace member.
    /// </summary>
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, IResourceBuilder<FabricSemanticModelResource> model,
        string envPrefix = "POWERBI")
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        var m = model.Resource;
        var workspace = m.Parent;
        var fabric = workspace.Parent;
        builder.WithReferenceRelationship(m);
        if (fabric.Emulator is { } emulator && builder is IResourceBuilder<IResourceWithWaitSupport> waits && !ReferenceEquals(builder.Resource, emulator.Runner.Resource))
            waits.WaitFor(emulator.Runner);
        builder.WithEnvironment(ctx =>
        {
            var env = ctx.EnvironmentVariables;
            env[$"{envPrefix}_SCOPE"] = FabricResource.PowerBiScope;
            if (fabric.Emulator is { } e)
            {
                env[$"{envPrefix}_API_URL"] = ReferenceExpression.Create($"{e.Url}/v1.0/myorg");
                env["FABRIC_API_URL"] = ReferenceExpression.Create($"{e.Url}/v1");
                env[$"{envPrefix}_WORKSPACE_ID"] = workspace.EmulatedId;
                env[$"{envPrefix}_DATASET_ID"] = m.EmulatedId;
                env[$"{envPrefix}_EMULATOR"] = "true";
            }
            else
            {
                env[$"{envPrefix}_API_URL"] = FabricResource.PowerBiApiUrl;
                env["FABRIC_API_URL"] = FabricResource.FabricApiUrl;
                env[$"{envPrefix}_WORKSPACE_ID"] = workspace.IdParameter!;
                env[$"{envPrefix}_DATASET_ID"] = m.IdParameter!;
            }
        });
        return builder;
    }

    // ------------------------------------------------------------------

    private static ParameterResource Generated(IResourceBuilder<FabricResource> fabric, string name)
    {
        var parameter = fabric.ApplicationBuilder.AddParameter(name).Resource;
        fabric.Resource.GeneratedParameters.Add(parameter);
        return parameter;
    }

    /// <summary>A container sees a model's files through bind mounts under <c>/models/{name}</c>; a project reads them where they are.</summary>
    private static void MountModel(FabricEmulator emulator, FabricSemanticModelResource model)
    {
        if (!emulator.IsContainer || emulator.Runner is not IResourceBuilder<ContainerResource> container) return;
        var mounts = container.Resource.Annotations.OfType<ContainerMountAnnotation>().ToList();
        void Mount(string source, string target)
        {
            if (mounts.Any(x => x.Target == target)) return;
            container.WithBindMount(source, target, isReadOnly: true);
        }
        if (model.Source is { } source) Mount(SourceRoot(source), $"{ContainerModels}/{model.Name}/src");
        if (model.SeedData is { } data) Mount(data, $"{ContainerModels}/{model.Name}/data");
    }

    /// <summary>What to mount for a model: the folder beside a <c>.pbip</c> (it names a sibling folder), else the file's folder or the folder itself.</summary>
    private static string SourceRoot(string source) =>
        Directory.Exists(source) ? source : Path.GetDirectoryName(source)!;

    private static string ContainerPath(FabricEmulator emulator, FabricSemanticModelResource model, string hostPath, bool data)
    {
        if (!emulator.IsContainer) return hostPath;
        var root = data ? hostPath : SourceRoot(hostPath);
        var relative = Path.GetRelativePath(root, hostPath).Replace('\\', '/');
        var target = $"{ContainerModels}/{model.Name}/{(data ? "data" : "src")}";
        return relative == "." ? target : $"{target}/{relative}";
    }

    private static Task ConfigureEmulator(FabricResource fabric, FabricEmulator emulator, EnvironmentCallbackContext ctx)
    {
        var env = ctx.EnvironmentVariables;
        env["FABRIC_EMULATOR_JSON"] = BuildConfig(fabric, emulator).ToJsonString();
        env["FABRIC_EMULATOR_DATA_DIR"] = emulator.IsContainer ? ContainerData : emulator.DataDir;
        env["FABRIC_EMULATOR_PUBLIC_URL"] = emulator.Url;
        if (emulator.Tenant is { } tenant)
        {
            var t = tenant.Resource;
            env["FABRIC_EMULATOR_TENANT_ID"] = t.TenantId;
            env["FABRIC_EMULATOR_TENANT_AUTHORITY"] = t.PublicUrl is { } pu
                ? $"{pu.TrimEnd('/')}/{t.TenantId}"
                : ReferenceExpression.Create($"{tenant.GetEndpoint(MicrosoftTenantResource.HttpEndpointName)}/{t.TenantId}");
            // The browser follows FABRIC_EMULATOR_TENANT_AUTHORITY; the container fetches keys and redeems codes
            // over the network Aspire gives it, where the tenant is not localhost.
            if (emulator.IsContainer)
                env["FABRIC_EMULATOR_TENANT_BACKCHANNEL"] =
                    ReferenceExpression.Create($"{tenant.GetEndpoint(MicrosoftTenantResource.HttpEndpointName)}/{t.TenantId}");
            env["FABRIC_EMULATOR_CLIENT_ID"] = emulator.SignInClientId!;
            env["FABRIC_EMULATOR_CLIENT_SECRET"] = emulator.SignInClientSecret!;
        }
        return Task.CompletedTask;
    }

    /// <summary>The emulator's configuration: workspaces, members and models, with paths as the emulator sees them.</summary>
    internal static JsonObject BuildConfig(FabricResource fabric, FabricEmulator emulator)
    {
        var workspaces = new JsonArray();
        foreach (var w in fabric.Workspaces)
        {
            var members = new JsonArray();
            foreach (var m in w.Members)
                members.Add(new JsonObject
                {
                    ["principal"] = m.Principal,
                    ["objectId"] = m.ObjectId,
                    ["role"] = m.Role,
                    ["kind"] = m.Kind,
                    ["displayName"] = m.DisplayName,
                });
            var models = new JsonArray();
            foreach (var m in w.Models)
                models.Add(new JsonObject
                {
                    ["id"] = m.EmulatedId,
                    ["name"] = m.DisplayName,
                    ["source"] = m.Source is { } s ? ContainerPath(emulator, m, s, data: false) : null,
                    ["seedData"] = m.SeedData is { } d ? ContainerPath(emulator, m, d, data: true) : null,
                    ["generatedRows"] = m.GeneratedRows,
                    ["seed"] = m.Seed,
                });
            workspaces.Add(new JsonObject
            {
                ["id"] = w.EmulatedId,
                ["name"] = w.DisplayName,
                ["description"] = w.Description,
                ["members"] = members,
                ["models"] = models,
            });
        }
        return new JsonObject
        {
            ["name"] = fabric.Name,
            ["tenantId"] = emulator.Tenant?.Resource.TenantId,
            ["workspaces"] = workspaces,
        };
    }

    private static async Task MirrorEmulatorStateAsync(FabricResource fabric, FabricEmulator emulator,
        ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
    {
        var runner = emulator.Runner.Resource;
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(fabric, s => s with
            {
                ResourceType = "Fabric (emulated)",
                State = new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info),
            }).ConfigureAwait(false);
            await foreach (var evt in notifications.WatchAsync(ct).ConfigureAwait(false))
            {
                if (!ReferenceEquals(evt.Resource, runner)) continue;
                var state = evt.Snapshot.State?.Text;
                ResourceStateSnapshot mirrored = state == KnownResourceStates.Running && evt.Snapshot.HealthStatus == HealthStatus.Healthy
                    ? new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success)
                    : state is { } s && KnownResourceStates.TerminalStates.Contains(s)
                        ? new ResourceStateSnapshot(s, KnownResourceStateStyles.Error)
                        : new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info);
                if (mirrored.Text == last) continue;
                last = mirrored.Text;
                var urls = ImmutableArray<UrlSnapshot>.Empty;
                if (mirrored.Text == KnownResourceStates.Running)
                {
                    var url = await emulator.Url.GetValueAsync(ct).ConfigureAwait(false);
                    urls = [new UrlSnapshot("Portal", $"{url}/", IsInternal: false)];
                }
                await notifications.PublishUpdateAsync(fabric, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "fabric.emulator"), new("fabric.emulator", runner.Name)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Mirroring the Fabric emulator state onto '{Fabric}' failed.", fabric.Name);
        }
    }

    private static string NormalizeRole(string role) => role.ToLowerInvariant() switch
    {
        "admin" => FabricRoles.Admin,
        "member" => FabricRoles.Member,
        "contributor" => FabricRoles.Contributor,
        "viewer" => FabricRoles.Viewer,
        _ => throw new ArgumentException($"'{role}' is not a workspace role: use Admin, Member, Contributor or Viewer.", nameof(role)),
    };

    private static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        return sb.ToString().Trim('-') is { Length: > 0 } s ? s : "workspace";
    }

    internal static Guid StableGuid(string label)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(label));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x40);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    internal static string PackageVersion { get; } =
        (typeof(FabricExtensions).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}
