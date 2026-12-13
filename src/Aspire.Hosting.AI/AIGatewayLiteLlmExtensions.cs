using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>How the platform serves the models of a LiteLLM proxy.</summary>
public class AILiteLlmOptions
{
    /// <summary><see cref="AIDataPlane.Full"/> (default) or <see cref="AIDataPlane.Passthrough"/>.</summary>
    public AIDataPlane DataPlane { get; set; } = AIDataPlane.Full;

    /// <summary><see cref="AINativeKeys.Mirrored"/> (default): one virtual key per platform credential, swapped in.
    /// <see cref="AINativeKeys.Caller"/>: the platform key itself is the virtual key; the platform's key prefix
    /// must then be <c>sk-</c>, the only form the proxy takes.</summary>
    public AINativeKeys Keys { get; set; } = AINativeKeys.Mirrored;

    /// <summary>Send the caller-context headers of spec §9.5 to the proxy. It does not pass them on to a provider.</summary>
    public bool? CallerContext { get; set; }
}

/// <summary>What to take from a proxy that already has a <c>model_list</c>.</summary>
public sealed class AILiteLlmImportOptions : AILiteLlmOptions
{
    /// <summary>The geography of a model whose <c>model_info</c> has no <c>aip_geography</c>. Empty (default): such
    /// a model is not imported, because the proxy does not know where a model is served and the platform must (spec §12).</summary>
    public string[] Geography { get; set; } = [];

    /// <summary>List <c>anthropic.messages</c> for every imported model. The proxy serves <c>/v1/messages</c> for any
    /// provider by translating; spec §10.3 forbids silent translation, so this is off unless the organisation says so.
    /// A model whose provider is <c>anthropic/</c> lists it regardless.</summary>
    public bool TranslatedMessages { get; set; }

    /// <summary>Which of the proxy's <c>model_name</c>s to take. Default: all.</summary>
    public Func<string, bool>? Include { get; set; }

    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>The tier default for a model role, as <c>Default(role, model)</c> on the other verbs.</summary>
    public AILiteLlmImportOptions Default(string role, string platformModel)
    {
        Defaults[role] = platformModel;
        return this;
    }
}

/// <summary>The proxy <see cref="AIGatewayLiteLlmExtensions.AsLiteLlm"/> runs.</summary>
public sealed class AILiteLlmContainerOptions : AILiteLlmOptions
{
    /// <summary>The upstream id and the container name.</summary>
    public string Name { get; set; } = "litellm";

    /// <summary>The host port of the proxy. Required: the platform is told a fixed address.</summary>
    public int HostPort { get; set; }

    public string Image { get; set; } = "ghcr.io/berriai/litellm";
    /// <summary>The release this was verified against. Pinned by <see cref="Digest"/>; the tag says which one that is.</summary>
    public string Tag { get; set; } = "v1.113.4";
    public string? Digest { get; set; } = "sha256:81d3e9bd0f7f2009b8da0fcf2c047f8b83b1dabbd040e62db613cb43ea597bed";

    public string PostgresImage { get; set; } = "postgres";
    public string PostgresTag { get; set; } = "18.3";
    public string? PostgresDigest { get; set; } = "sha256:7e32e9833a6fb1c92c32552794cb6ed569d51b445a54907d35fc112ef39684db";

    /// <summary>Where <c>config.yaml</c> and the database live. Default: <c>.local/ai-platform/{gateway}/{name}</c>.</summary>
    public string? DataDir { get; set; }

    /// <summary>Which of the OpenAI-compatible upstreams declared so far go through the proxy. Default: all.</summary>
    public Func<string, bool>? Include { get; set; }

    /// <summary>Keep <c>anthropic.messages</c> on the routed models. The proxy translates Messages to the provider's
    /// OpenAI API (spec §10.3 forbids doing that silently), so by default the protocol is taken off them.</summary>
    public bool TranslatedMessages { get; set; }

    /// <summary>A spent budget answers 429 instead of the proxy's default 422 (spec §9.7).</summary>
    public int BudgetExceededStatusCode { get; set; } = 429;

    /// <summary>One failed call otherwise takes a model with a single deployment away for seconds, answered as 429.</summary>
    public bool DisableCooldowns { get; set; } = true;
}

/// <summary>One model of a proxy's <c>model_list</c>, as the platform would route it.</summary>
public sealed record AILiteLlmModel(string ModelName, string Family, IReadOnlyList<string> Geography, IReadOnlyList<string> Protocols);

/// <summary>What <see cref="AILiteLlmCatalog.Read"/> made of <c>GET /model/info</c>.</summary>
public sealed record AILiteLlmImport(IReadOnlyList<AILiteLlmModel> Models, IReadOnlyList<(string ModelName, string Reason)> Skipped);

/// <summary>Reads the catalogue of a LiteLLM proxy that already has one.</summary>
public static class AILiteLlmCatalog
{
    /// <summary>Fetches <c>{url}/model/info</c> with the master key and maps it with <see cref="Read"/>.</summary>
    public static async Task<AILiteLlmImport> FetchAsync(HttpClient http, string url, string masterKey, AILiteLlmImportOptions options, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + "/model/info");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", masterKey);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return Read(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))!, options);
    }

    /// <summary>
    /// Maps the answer of <c>GET /model/info</c>. A <c>model_name</c> becomes a platform model of the same name, routed
    /// to that name. Several deployments under one name are one model. Geography and family come from
    /// <c>model_info.aip_geography</c> / <c>aip_family</c> when the organisation wrote them there; the proxy returns
    /// keys it does not know unchanged. Not imported: wildcard deployments, names that are not a platform model id
    /// (spec §5.4), modes other than chat, and models without a geography.
    /// </summary>
    public static AILiteLlmImport Read(JsonNode modelInfo, AILiteLlmImportOptions options)
    {
        var models = new List<AILiteLlmModel>();
        var skipped = new List<(string, string)>();
        var entries = (modelInfo["data"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        // A wildcard entry ("provider/*") is not listed as such: the proxy answers with one entry for every model of
        // its own price list that matches, all with the id of the one deployment. That is a pattern, not a catalogue.
        var wildcards = entries.Where(e => (string?)e["model_info"]?["id"] is not null)
            .GroupBy(e => (string)e["model_info"]!["id"]!).Where(g => g.Select(e => (string?)e["model_name"]).Distinct().Count() > 1).ToList();
        foreach (var wildcard in wildcards)
        {
            var names = wildcard.Select(e => (string?)e["model_name"] ?? "").ToList();
            var prefix = names.Aggregate((a, b) => a[..a.Zip(b).TakeWhile(p => p.First == p.Second).Count()]);
            skipped.Add((prefix + "*", $"a wildcard deployment ({names.Distinct().Count()} names from the proxy's own price list), not a model"));
            foreach (var entry in wildcard) entries.Remove(entry);
        }
        foreach (var group in entries.GroupBy(e => (string?)e["model_name"] ?? ""))
        {
            var name = group.Key;
            if (options.Include is { } include && !include(name)) continue;
            if (name.Contains('*')) { skipped.Add((name, "a wildcard, not a model")); continue; }
            if (!AIPlatformIds.IsValidRole(name)) { skipped.Add((name, "not a valid platform model id (spec §5.4)")); continue; }
            var infos = group.Select(e => e["model_info"] as JsonObject).ToList();
            var mode = infos.Select(i => (string?)i?["mode"]).FirstOrDefault(m => m is not null);
            if (mode is not (null or "chat" or "responses")) { skipped.Add((name, $"mode '{mode}'")); continue; }
            var geography = infos.SelectMany(i => Strings(i?["aip_geography"])).Distinct(StringComparer.Ordinal).ToList();
            if (geography.Count == 0) geography = options.Geography.ToList();
            if (geography.Count == 0) { skipped.Add((name, "no model_info.aip_geography and no default geography")); continue; }
            var provider = group.Select(e => (string?)e["litellm_params"]?["model"] ?? "").First();
            var family = infos.Select(i => (string?)i?["aip_family"]).FirstOrDefault(f => f is not null)
                ?? (provider.LastIndexOf('/') is >= 0 and var slash ? provider[(slash + 1)..] : provider);
            var messages = options.TranslatedMessages || group.All(e => ((string?)e["litellm_params"]?["model"] ?? "").StartsWith("anthropic/", StringComparison.Ordinal));
            models.Add(new AILiteLlmModel(name, family.Length == 0 ? "unknown" : family, geography, messages ? ["openai.chat", "anthropic.messages"] : ["openai.chat"]));
        }
        return new AILiteLlmImport(models, skipped);

        static IEnumerable<string> Strings(JsonNode? node) => node switch
        {
            JsonArray array => array.Select(v => (string?)v).Where(v => !string.IsNullOrWhiteSpace(v))!,
            JsonValue value when value.TryGetValue<string>(out var s) && s.Length > 0 => [s],
            _ => [],
        };
    }
}

/// <summary>
/// LiteLLM behind the platform, with one virtual key per platform credential (the <c>litellm</c> native-key
/// provider of the emulator). Three ways in: <see cref="WithLiteLlm(IResourceBuilder{AIGatewayResource}, string, string, IResourceBuilder{ParameterResource}, Action{AIModelCatalogBuilder}, Action{AILiteLlmOptions}?)"/>
/// names the models of a proxy that runs elsewhere; <see cref="WithLiteLlmCatalog"/> reads them from the proxy;
/// <see cref="AsLiteLlm"/> runs a proxy and routes the OpenAI-compatible upstreams of the catalog through it.
/// </summary>
public static class AIGatewayLiteLlmExtensions
{
    /// <summary>The value of <see cref="AIUpstreamNativeKeys.Kind"/> the emulator resolves to its LiteLLM provider.</summary>
    public const string NativeKind = "litellm";

    /// <summary>A LiteLLM proxy at <paramref name="url"/> (its root, without <c>/v1</c>). <paramref name="masterKey"/> is
    /// the proxy's master key: the platform makes, scopes, blocks and deletes virtual keys with it. A model's
    /// deployment is the proxy's <c>model_name</c>.</summary>
    public static IResourceBuilder<AIGatewayResource> WithLiteLlm(this IResourceBuilder<AIGatewayResource> gateway, string name, string url,
        IResourceBuilder<ParameterResource> masterKey, Action<AIModelCatalogBuilder> models, Action<AILiteLlmOptions>? configure = null)
    {
        var options = new AILiteLlmOptions();
        configure?.Invoke(options);
        return Declare(gateway, name, url, masterKey, models, options);
    }

    /// <summary>
    /// The migration path for an organisation that already runs LiteLLM: the platform takes the proxy's
    /// <c>model_list</c> as its catalogue (<c>GET /model/info</c>, read when the AppHost starts) and writes nothing to
    /// the proxy's configuration. See <see cref="AILiteLlmCatalog.Read"/> for what is taken and what is not.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithLiteLlmCatalog(this IResourceBuilder<AIGatewayResource> gateway, string name, string url,
        IResourceBuilder<ParameterResource> masterKey, Action<AILiteLlmImportOptions>? configure = null)
    {
        var options = new AILiteLlmImportOptions();
        configure?.Invoke(options);
        Declare(gateway, name, url, masterKey, _ => { }, options);
        var resource = gateway.Resource;
        foreach (var (role, model) in options.Defaults) resource.TierDefaults[role] = model;
        gateway.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>(async (@event, ct) =>
        {
            var log = @event.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Aspire.Hosting.AI.LiteLlm");
            AILiteLlmImport import;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                import = await AILiteLlmCatalog.FetchAsync(http, url, (await masterKey.Resource.GetValueAsync(ct).ConfigureAwait(false))!, options, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                throw new DistributedApplicationException($"Could not read the model list of LiteLLM '{name}' at {url}/model/info: {e.Message}");
            }
            foreach (var (model, reason) in import.Skipped) log.LogWarning("LiteLLM '{Name}': model '{Model}' is not imported: {Reason}.", name, model, reason);
            foreach (var model in import.Models)
            {
                if (resource.Models.Any(m => m.PlatformModel == model.ModelName))
                    throw new DistributedApplicationException($"Platform model '{model.ModelName}' is defined on '{resource.Name}' and is also a model of LiteLLM '{name}'.");
                resource.Models.Add(new AIModelRoute(model.ModelName, name, model.ModelName, model.Family, model.Geography, model.Protocols));
            }
            log.LogInformation("LiteLLM '{Name}': {Count} model(s) imported, {Skipped} skipped.", name, import.Models.Count, import.Skipped.Count);
        });
        return gateway;
    }

    /// <summary>
    /// Runs a LiteLLM proxy (and its Postgres) and puts it between the platform and the OpenAI-compatible upstreams
    /// declared so far: each of their models becomes one <c>model_list</c> entry named after the platform model, and
    /// the catalog then routes those models to the proxy. The proxy holds the upstreams' keys; the platform holds
    /// the master key and one virtual key per credential. Call it after the upstreams it should route and after
    /// <c>RunAsEmulator</c>. <paramref name="masterKey"/> must start with <c>sk-</c>.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> AsLiteLlm(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> masterKey, Action<AILiteLlmContainerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(masterKey);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AILiteLlmContainerOptions();
        configure(options);
        var resource = gateway.Resource;
        var app = gateway.ApplicationBuilder;
        if (resource.Emulator is null) throw new DistributedApplicationException("Call RunAsEmulator before AsLiteLlm.");
        if (options.HostPort <= 0) throw new DistributedApplicationException("AsLiteLlm needs a HostPort: the platform is told a fixed address for the proxy.");
        if (!masterKey.Resource.Secret)
            throw new DistributedApplicationException($"The LiteLLM master key must be a secret parameter: AddParameter(\"{masterKey.Resource.Name}\", secret: true).");

        var routed = resource.Upstreams.Where(u => u.Kind == AIUpstreamKinds.OpenAICompatible && u.Native is null && (options.Include?.Invoke(u.Id) ?? true)).ToList();
        if (routed.Count == 0) throw new DistributedApplicationException("AsLiteLlm found no OpenAI-compatible upstream to route. Declare them first.");

        // ---- the catalog: the routed upstreams become one, and their models are named in the proxy by their platform name ----
        var name = options.Name;
        var keys = routed.Select((u, i) => (Variable: $"AIP_LITELLM_KEY_{i}", Upstream: u)).ToList();
        var config = Config(resource.Models, keys, options);
        var hostUrl = $"http://localhost:{options.HostPort}";
        var url = resource.Emulator.IsContainer() ? AIPlatformBinding.ForContainer(hostUrl) : hostUrl;
        var at = resource.Upstreams.IndexOf(routed[0]);
        resource.Upstreams.RemoveAll(routed.Contains);
        resource.Upstreams.Insert(at, new AIUpstreamDefinition(name, AIUpstreamKinds.OpenAICompatible, url + "/v1", url, masterKey.Resource.Name)
        {
            ApiKey = masterKey.Resource,
            DataPlane = options.DataPlane == AIDataPlane.Passthrough ? AIDataPlaneModes.Passthrough : AIDataPlaneModes.Full,
            Native = new AIUpstreamNativeKeys(NativeKind, options.Keys == AINativeKeys.Caller ? AINativeKeyModes.Caller : AINativeKeyModes.Mirrored,
                null, masterKey.Resource.Name) { AdminKey = masterKey.Resource },
            CallerContext = options.CallerContext,
        });
        for (var i = 0; i < resource.Models.Count; i++)
        {
            var model = resource.Models[i];
            if (!routed.Any(u => u.Id == model.Upstream)) continue;
            resource.Models[i] = model with
            {
                Upstream = name,
                UpstreamModel = model.PlatformModel,
                Protocols = options.TranslatedMessages ? model.Protocols : model.Protocols.Where(p => p != "anthropic.messages").ToList(),
            };
        }

        // ---- the containers ----
        var dataDir = Path.GetFullPath(options.DataDir is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "ai-platform", resource.Name, name));
        var configPath = Path.Combine(dataDir, "config.yaml");
        if (app.ExecutionContext.IsRunMode)
        {
            Directory.CreateDirectory(Path.Combine(dataDir, "pg"));
            File.WriteAllText(configPath, config);
        }

        // The database is reached by its name on the container network only: no host port, so a fixed local password.
        var db = app.AddContainer($"{name}-db", options.PostgresImage, options.PostgresTag)
            .WithEnvironment("POSTGRES_USER", "litellm").WithEnvironment("POSTGRES_PASSWORD", "litellm").WithEnvironment("POSTGRES_DB", "litellm")
            .WithBindMount(Path.Combine(dataDir, "pg"), "/var/lib/postgresql")
            .WithParentRelationship(resource).ExcludeFromManifest();
        if (options.PostgresDigest is { Length: > 0 } pgDigest) db.WithImageSHA256(pgDigest["sha256:".Length..]);

        var proxy = app.AddContainer(name, options.Image, options.Tag)
            .WithHttpEndpoint(port: options.HostPort, targetPort: 4000, name: "http", isProxied: false)
            .WithHttpHealthCheck("/health/readiness", endpointName: "http")
            .WithEnvironment("LITELLM_MASTER_KEY", masterKey)
            .WithEnvironment("DATABASE_URL", $"postgresql://litellm:litellm@{name}-db:5432/litellm")
            .WithEnvironment("STORE_MODEL_IN_DB", "False")
            .WithEnvironment(ctx => { foreach (var (variable, upstream) in keys) ctx.EnvironmentVariables[variable] = upstream.ApiKey!; })
            .WithBindMount(configPath, "/app/config.yaml", isReadOnly: true)
            .WithArgs("--config", "/app/config.yaml", "--port", "4000")
            // An upstream on this machine (localhost in the catalog) is host.docker.internal to the proxy.
            .WithContainerRuntimeArgs("--add-host", "host.docker.internal:host-gateway")
            .WaitFor(db)
            .WithParentRelationship(resource).ExcludeFromManifest();
        if (options.Digest is { Length: > 0 } digest) proxy.WithImageSHA256(digest["sha256:".Length..]);

        resource.Dependencies.Add(proxy.Resource);
        resource.Emulator.Annotations.Add(new WaitAnnotation(proxy.Resource, WaitType.WaitUntilHealthy));
        return gateway;
    }

    /// <summary>The proxy's <c>config.yaml</c>, from the catalog. Keys are named (<c>os.environ/…</c>), never written.</summary>
    internal static string Config(IReadOnlyList<AIModelRoute> models, IReadOnlyList<(string Variable, AIUpstreamDefinition Upstream)> upstreams, AILiteLlmContainerOptions options)
    {
        static string Q(string value) => JsonSerializer.Serialize(value);
        var yaml = new StringBuilder("# Written by AsLiteLlm from the AI gateway's catalog at every start. Do not edit.\nmodel_list:\n");
        foreach (var (variable, upstream) in upstreams)
            foreach (var model in models.Where(m => m.Upstream == upstream.Id))
            {
                yaml.Append($"  - model_name: {Q(model.PlatformModel)}\n    litellm_params:\n");
                yaml.Append($"      model: {Q("openai/" + model.UpstreamModel)}\n");
                yaml.Append($"      api_base: {Q(AIPlatformBinding.ForContainer(upstream.BaseUrl ?? throw new DistributedApplicationException(
                    $"Upstream '{upstream.Id}' has no address before start (an emulator on a dynamic port): pin its port to put it behind LiteLLM.")))}\n");
                yaml.Append($"      api_key: {Q("os.environ/" + variable)}\n");
                yaml.Append($"    model_info:\n      aip_geography: [{string.Join(", ", model.Geography.Select(Q))}]\n");
                yaml.Append($"      aip_family: {Q(model.Family)}\n      aip_upstream: {Q(upstream.Id)}\n");
            }
        yaml.Append($"litellm_settings:\n  budget_exceeded_status_code: {options.BudgetExceededStatusCode}\n");
        // Messages for an OpenAI-compatible provider goes to its chat completions, which every such provider has.
        yaml.Append("  use_chat_completions_url_for_anthropic_messages: true\n");
        if (options.DisableCooldowns) yaml.Append("router_settings:\n  disable_cooldowns: true\n");
        yaml.Append("general_settings:\n  master_key: \"os.environ/LITELLM_MASTER_KEY\"\n");
        return yaml.ToString();
    }

    private static IResourceBuilder<AIGatewayResource> Declare(IResourceBuilder<AIGatewayResource> gateway, string name, string url,
        IResourceBuilder<ParameterResource> masterKey, Action<AIModelCatalogBuilder> models, AILiteLlmOptions options)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException($"'{url}' is not an absolute http(s) URL.", nameof(url));
        var root = url.TrimEnd('/');
        if (root.EndsWith("/v1", StringComparison.Ordinal)) root = root[..^3];
        gateway.WithOpenAICompatible(name, root + "/v1", masterKey, models, o =>
        {
            o.AnthropicBaseUrl = root;
            o.DataPlane = options.DataPlane;
            o.CallerContext = options.CallerContext;
        });
        return gateway.WithNativeKeys(name, NativeKind, masterKey, keys: options.Keys);
    }
}
