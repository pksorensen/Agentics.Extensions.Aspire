using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;
using Aspire.Hosting.TeamsBot;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.TeamsBot
{
    /// <summary>How a Teams bot runs locally under <c>RunAsEmulator</c>.</summary>
    public sealed class TeamsBotEmulatorOptions
    {
        /// <summary>The emulator resource. Bots that name the same emulator share one Teams client,
        /// and the first bot's options decide how it runs. Default <c>teams</c>.</summary>
        public string Name { get; set; } = "teams";

        /// <summary>A fixed host port, published without the Aspire proxy. The browser opens it, the
        /// tenant redirects back to it, and bots call it, so pin it.</summary>
        public int? HostPort { get; set; }

        /// <summary>The address the browser and the bots use, if not <c>http://localhost:{HostPort}</c>.</summary>
        public string? PublicUrl { get; set; }

        /// <summary>Run <c>Teams.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
        public string? SourceProject { get; set; }

        /// <summary>Where conversations are kept between runs. Default <c>.local/teams-emulator/{name}</c>
        /// beside the AppHost.</summary>
        public string? DataDir { get; set; }

        /// <summary>Build the image from a checkout of this repository instead of pulling it.</summary>
        public string? DockerfileContext { get; set; }
        public string DockerfilePath { get; set; } = "src/Teams.Emulator/Dockerfile";
        public string Image { get; set; } = "ghcr.io/pksorensen/teams-emulator";
        public string? Tag { get; set; }

        /// <summary>The bot's app id in the emulator. Default: derived from the bot name, stable across runs.</summary>
        public string? BotAppId { get; set; }

        /// <summary>The tenant id the emulator reports when no tenant emulator is attached.</summary>
        public string TenantId { get; set; } = "00000000-0000-4000-8000-0000000000aa";
    }

    /// <summary>One emulator process and the bots installed in it.</summary>
    internal sealed class TeamsEmulatorHost
    {
        public required string Name { get; init; }
        public required TeamsBotEmulatorOptions Options { get; init; }
        public required IResourceBuilder<IResourceWithEndpoints> Runner { get; init; }
        public required string DataDir { get; init; }
        public List<TeamsBotResource> Bots { get; } = [];
        public IResourceBuilder<MicrosoftTenantResource>? Tenant { get; set; }
        public string? SignInClientId { get; set; }
        public string? SignInClientSecret { get; set; }

        public EndpointReference Endpoint => Runner.GetEndpoint(TeamsBotEmulatorExtensions.HttpEndpointName);

        /// <summary>The emulator's own address: the pinned public URL, or its endpoint.</summary>
        public ReferenceExpression Url =>
            Options.PublicUrl is { } u ? ReferenceExpression.Create($"{u.TrimEnd('/')}")
            : Options.HostPort is { } p ? ReferenceExpression.Create($"http://localhost:{p.ToString(System.Globalization.CultureInfo.InvariantCulture)}")
            : ReferenceExpression.Create($"{Endpoint}");
    }
}

namespace Aspire.Hosting
{
    /// <summary>
    /// Runs a Teams bot against a local Teams emulator instead of an Azure Bot: a web client in
    /// the familiar chat layout, people signed in through the tenant emulator, and a Bot Connector
    /// the bot's own code talks to exactly as it would to Teams.
    /// </summary>
    public static class TeamsBotEmulatorExtensions
    {
        public const string HttpEndpointName = "http";
        private const string DefaultImage = "ghcr.io/pksorensen/teams-emulator";

        private static readonly ConditionalWeakTable<IDistributedApplicationBuilder, Dictionary<string, TeamsEmulatorHost>> Hosts = new();

        /// <summary>
        /// In run mode, replaces the Azure Bot with the Teams emulator: nothing is provisioned, the
        /// Teams app described by <c>teams-app.json</c> (names, icons, commands) is installed in the
        /// emulator, and <c>WithTeamsBot</c> points the app at the emulator's Bot Connector. In
        /// publish mode this does nothing, so the same AppHost still deploys the real bot.
        /// Call it before <c>WithTeamsBot</c>.
        /// </summary>
        public static IResourceBuilder<TeamsBotResource> RunAsEmulator(
            this IResourceBuilder<TeamsBotResource> bot,
            Action<TeamsBotEmulatorOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(bot);
            var app = bot.ApplicationBuilder;
            if (!app.ExecutionContext.IsRunMode) return bot;
            if (bot.Resource.EmulatorHost is not null)
                throw new InvalidOperationException($"RunAsEmulator was already called on '{bot.Resource.Name}'.");
            if (bot.Resource.HasConsumers)
                throw new InvalidOperationException(
                    $"Call RunAsEmulator on '{bot.Resource.Name}' before WithTeamsBot: the app's environment is chosen when it is wired.");

            var options = new TeamsBotEmulatorOptions();
            configure?.Invoke(options);

            var hosts = Hosts.GetOrCreateValue(app);
            if (!hosts.TryGetValue(options.Name, out var host))
            {
                host = CreateHost(app, options);
                hosts[options.Name] = host;
            }

            host.Bots.Add(bot.Resource);
            bot.Resource.EmulatorHost = host;
            bot.Resource.EmulatedBotAppId = options.BotAppId
                ?? StableGuid("teams-emulator-bot:" + bot.Resource.Names.BotName).ToString();
            bot.Resource.EmulatedTenantId = options.TenantId;

            // The Azure provisioner leaves emulated resources alone; the bot's dashboard state
            // follows the emulator instead.
            bot.WithAnnotation(new EmulatorResourceAnnotation(), ResourceAnnotationMutationBehavior.Replace);
            host.Runner.WithParentRelationship(bot.Resource);
            bot.OnInitializeResource((resource, e, ct) =>
            {
                _ = Task.Run(() => MirrorEmulatorStateAsync(resource, host, e.Notifications, e.Logger, ct), ct);
                return Task.CompletedTask;
            });
            return bot;
        }

        /// <summary>
        /// Where the emulator posts this bot's activities: an endpoint of the app that runs the bot,
        /// plus a path. Used only under <c>RunAsEmulator</c>; a deployed bot still needs
        /// <c>WithMessagingEndpoint(url)</c>. The emulator resolves it lazily and does not wait for
        /// the app, so the app may itself reference the emulator.
        /// </summary>
        public static IResourceBuilder<TeamsBotResource> WithEmulatorMessagingEndpoint(
            this IResourceBuilder<TeamsBotResource> bot,
            EndpointReference endpoint,
            string path = "/api/messages")
        {
            ArgumentNullException.ThrowIfNull(bot);
            ArgumentNullException.ThrowIfNull(endpoint);
            if (!path.StartsWith('/')) path = "/" + path;
            bot.Resource.EmulatorMessagingEndpoint = ReferenceExpression.Create($"{endpoint}{path}");
            return bot;
        }

        /// <summary>
        /// Signs people into the emulator through the tenant emulator (OpenID Connect code flow),
        /// so the chat shows the seeded people and the bot receives their object ids. Registers a
        /// confidential app for the emulator in the tenant. Under <c>RunAsEmulator</c> only.
        /// </summary>
        public static IResourceBuilder<TeamsBotResource> WithTenant(
            this IResourceBuilder<TeamsBotResource> bot,
            IResourceBuilder<MicrosoftTenantResource> tenant)
        {
            ArgumentNullException.ThrowIfNull(bot);
            ArgumentNullException.ThrowIfNull(tenant);
            if (bot.Resource.EmulatorHost is not { } host) return bot;
            bot.Resource.EmulatedTenantId = tenant.Resource.TenantId;
            if (host.Tenant is not null)
            {
                if (!ReferenceEquals(host.Tenant.Resource, tenant.Resource))
                    throw new InvalidOperationException($"Teams emulator '{host.Name}' already signs in through '{host.Tenant.Resource.Name}'.");
                return bot;
            }

            host.Tenant = tenant;
            host.SignInClientId = StableGuid($"teams-emulator-signin:{host.Name}:{tenant.Resource.TenantId}").ToString();
            // Not a secret: a local emulator talking to a local emulator.
            host.SignInClientSecret = "teams-emulator-local-" + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(host.SignInClientId)))[..16].ToLowerInvariant();
            tenant.AddAppRegistration($"Teams emulator ({host.Name})", host.SignInClientId, host.SignInClientSecret);
            host.Runner.WithReferenceRelationship(tenant.Resource);
            if (host.Runner is IResourceBuilder<IResourceWithWaitSupport> waits) waits.WaitFor(tenant);
            return bot;
        }

        // ------------------------------------------------------------------

        private static TeamsEmulatorHost CreateHost(IDistributedApplicationBuilder app, TeamsBotEmulatorOptions options)
        {
            var name = options.Name;
            var dataDir = Path.GetFullPath(options.DataDir is { } d
                ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
                : Path.Combine(app.AppHostDirectory, ".local", "teams-emulator", name));
            Directory.CreateDirectory(dataDir);

            IResourceBuilder<IResourceWithEndpoints> runner;
            TeamsEmulatorHost? host = null;
            if (!string.IsNullOrWhiteSpace(options.SourceProject))
            {
                var path = Path.GetFullPath(Path.IsPathRooted(options.SourceProject)
                    ? options.SourceProject
                    : Path.Combine(app.AppHostDirectory, options.SourceProject));
                runner = app.AddDotnetProject(name, path, o => o.ExcludeLaunchProfile = true)
                    .WithHttpEndpoint(port: options.HostPort, targetPort: options.HostPort, name: HttpEndpointName, isProxied: false)
                    .WithHttpHealthCheck("/healthz", endpointName: HttpEndpointName)
                    .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false")
                    .WithEnvironment(ctx => ConfigureEnvironment(host!, ctx, container: false))
                    .WithUrlForEndpoint(HttpEndpointName, u => u.DisplayText = "Teams emulator")
                    .ExcludeFromManifest();
            }
            else
            {
                IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(options.DockerfileContext)
                    ? app.AddDockerfile(name, Path.GetFullPath(Path.IsPathRooted(options.DockerfileContext)
                        ? options.DockerfileContext
                        : Path.Combine(app.AppHostDirectory, options.DockerfileContext)), options.DockerfilePath)
                    : app.AddContainer(name, options.Image ?? DefaultImage, options.Tag ?? PackageVersion);
                runner = container
                    .WithHttpEndpoint(port: options.HostPort, targetPort: 8080, name: HttpEndpointName, isProxied: options.HostPort is null)
                    .WithHttpHealthCheck("/healthz", endpointName: HttpEndpointName)
                    .WithBindMount(dataDir, "/data")
                    .WithEnvironment(ctx => ConfigureEnvironment(host!, ctx, container: true))
                    .WithUrlForEndpoint(HttpEndpointName, u => u.DisplayText = "Teams emulator")
                    .ExcludeFromManifest();
            }

            host = new TeamsEmulatorHost { Name = name, Options = options, Runner = runner, DataDir = dataDir };
            return host;
        }

        private static Task ConfigureEnvironment(TeamsEmulatorHost host, EnvironmentCallbackContext ctx, bool container)
        {
            var env = ctx.EnvironmentVariables;
            env["TEAMS_EMULATOR_JSON"] = BuildSeed(host).ToJsonString();
            env["TEAMS_EMULATOR_DATA_DIR"] = container ? "/data" : host.DataDir;
            env["TEAMS_EMULATOR_PUBLIC_URL"] = host.Url;
            for (var i = 0; i < host.Bots.Count; i++)
                if (host.Bots[i].EmulatorMessagingEndpoint is { } endpoint)
                    env[$"TEAMS_EMULATOR_BOT_{i}_ENDPOINT"] = endpoint;

            if (host.Tenant is { } tenant)
            {
                var t = tenant.Resource;
                env["TEAMS_EMULATOR_TENANT_ID"] = t.TenantId;
                env["TEAMS_EMULATOR_TENANT_AUTHORITY"] = t.PublicUrl is { } pu
                    ? $"{pu.TrimEnd('/')}/{t.TenantId}"
                    : ReferenceExpression.Create($"{tenant.GetEndpoint(MicrosoftTenantResource.HttpEndpointName)}/{t.TenantId}");
                env["TEAMS_EMULATOR_CLIENT_ID"] = host.SignInClientId!;
                env["TEAMS_EMULATOR_CLIENT_SECRET"] = host.SignInClientSecret!;
            }
            return Task.CompletedTask;
        }

        /// <summary>The emulator's seed: every installed bot as the manifest Teams would get, plus icons.</summary>
        internal static JsonObject BuildSeed(TeamsEmulatorHost host)
        {
            var bots = new JsonArray();
            foreach (var bot in host.Bots)
            {
                var manifest = bot.App.BuildManifest(bot.EmulatedBotAppId!, bot.Environment, bot.Scopes, bot.ReadsChatHistory, bot.Names);
                bots.Add(new JsonObject
                {
                    ["resource"] = bot.Name,
                    ["botAppId"] = bot.EmulatedBotAppId,
                    ["manifest"] = manifest,
                    ["colorIcon"] = Convert.ToBase64String(bot.App.ColorIcon),
                    ["outlineIcon"] = Convert.ToBase64String(bot.App.OutlineIcon),
                });
            }
            return new JsonObject
            {
                ["name"] = host.Name,
                ["tenantId"] = host.Tenant?.Resource.TenantId ?? host.Options.TenantId,
                ["bots"] = bots,
            };
        }

        /// <summary>The environment an app that runs the bot gets under the emulator.</summary>
        internal static void ApplyBotEnvironment(TeamsBotResource bot, EnvironmentCallbackContext ctx)
        {
            var host = bot.EmulatorHost!;
            var env = ctx.EnvironmentVariables;
            var url = host.Url;
            env["TEAMS_BOT_APP_ID"] = bot.EmulatedBotAppId!;
            env["TEAMS_TENANT_ID"] = bot.EmulatedTenantId!;
            env["TEAMS_EMULATOR"] = "true";
            // Proactive senders have no inbound activity to read serviceUrl from.
            env["TEAMS_SERVICE_URL"] = ReferenceExpression.Create($"{url}/");
            // What a bot needs to validate the emulator's JWT and to fetch a connector token.
            env["TEAMS_BOT_OPENID_METADATA"] = ReferenceExpression.Create($"{url}/botframework/v1/.well-known/openidconfiguration");
            env["TEAMS_BOT_TOKEN_ISSUER"] = ReferenceExpression.Create($"{url}/botframework");
            env["TEAMS_BOT_TOKEN_ENDPOINT"] = ReferenceExpression.Create($"{url}/botframework/oauth2/v2.0/token");
            env["TEAMS_BOT_APP_PASSWORD"] = "teams-emulator-bot-password";
        }

        private static async Task MirrorEmulatorStateAsync(TeamsBotResource bot, TeamsEmulatorHost host,
            ResourceNotificationService notifications, ILogger logger, CancellationToken ct)
        {
            var emulator = host.Runner.Resource;
            string? last = null;
            try
            {
                await notifications.PublishUpdateAsync(bot, s => s with
                {
                    ResourceType = "TeamsBot (emulated)",
                    State = new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info),
                }).ConfigureAwait(false);
                await foreach (var evt in notifications.WatchAsync(ct).ConfigureAwait(false))
                {
                    if (!ReferenceEquals(evt.Resource, emulator)) continue;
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
                        var url = await host.Url.GetValueAsync(ct).ConfigureAwait(false);
                        urls = [new UrlSnapshot($"Chat with {bot.Names.ShortName}", $"{url}/?bot={bot.EmulatedBotAppId}", IsInternal: false)];
                    }
                    await notifications.PublishUpdateAsync(bot, s => s with
                    {
                        State = mirrored,
                        StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                        Properties = [.. s.Properties.Where(p => p.Name is not ("teams.emulator" or "teams.botAppId")),
                            new("teams.emulator", emulator.Name), new("teams.botAppId", bot.EmulatedBotAppId)],
                        Urls = urls,
                    }).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                logger.LogError(error, "Mirroring the Teams emulator state onto '{Bot}' failed.", bot.Name);
            }
        }

        internal static Guid StableGuid(string label)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(label));
            hash[6] = (byte)((hash[6] & 0x0F) | 0x40);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            return new Guid(hash.AsSpan(0, 16), bigEndian: true);
        }

        internal static string PackageVersion { get; } =
            (typeof(TeamsBotEmulatorExtensions).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion ?? "latest")
            .Split('+')[0];
    }
}
