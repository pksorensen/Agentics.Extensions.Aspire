using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Native keys at OpenAI through its organisation Admin API (mode B). NOT RUN LIVE: written against the public
/// reference as fetched on 2026-12-13 and tested against <c>tests/AIPlatform.FakeOpenAI</c> only.
/// https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/projects.md
/// https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/usage.md
/// <para>
/// <b>Mapping.</b> One OpenAI <i>project</i> per platform registration (project/app/stage), one <i>service
/// account</i> with one key per platform credential. Per registration and not per app, because at OpenAI the model
/// allowlist and the rate limits belong to the project, and in the protocol the grant, the limits and the kill
/// switch belong to the registration (spec §8.7, §9.7, §8.10): a project per app would give <c>dev</c> the models
/// and limits of <c>prod</c>. The price is that projects can be archived but never deleted or un-archived, so
/// every registration that ever held a key leaves a project behind. This provider therefore never archives.
/// </para>
/// <para>
/// <b>Key value.</b> OpenAI chooses it and shows it once, so it is kept in the platform's state, and
/// <c>keys: caller</c> (zero-rewrite) is impossible. <b>Models</b> (§8.7): the project's allowlist is the grant's
/// upstream models. <b>Limits</b> (§9.7): the project's per-model tokens-per-minute is set to the registration's;
/// OpenAI counts per model where the protocol counts per registration, and has no monthly token limit.
/// <b>Suspend</b> (§8.10): OpenAI has no way to disable a key, so a blocked credential's key is deleted and the
/// service account kept; resuming mints a new key on the same account. The caller never sees either value.
/// <b>Revoke</b> (§8.8.3): the key and then the service account are deleted. <b>Usage</b> (§14): the completions
/// and embeddings usage endpoints, filtered by project and key, grouped by model; cost is outside the protocol.
/// </para>
/// <para>
/// Config: <c>"native": { "kind": "openai", "adminKeyVariable": "…", "settings": { … } }</c>. The admin API sits
/// under the upstream's base URL (<c>…/v1/organization</c>) unless <c>adminUrl</c> says otherwise. Settings:
/// <c>projectPrefix</c> (default <c>aip</c>; the project is named <c>{prefix}:{project}/{app}/{stage}</c>),
/// <c>residency</c> (sent when a project is created, e.g. <c>EU_STORAGE_PROCESSING</c>),
/// <c>usageIntervalSeconds</c> (default 60: how often usage is read per credential).
/// </para>
/// </summary>
public sealed partial class OpenAIProvider(IHttpClientFactory http, EmulatorConfig config, ILogger<OpenAIProvider> log) : INativeKeyProvider
{
    public const string ProviderKind = "openai";

    /// <summary>The longest lifetime the key API accepts (<c>expires_in_seconds</c>, maximum 31536000).</summary>
    private const long MaxKeySeconds = 31_536_000;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _usageRead = new(StringComparer.Ordinal);

    public string Kind => ProviderKind;

    // No Suspend: the platform then calls EnsureAsync with Blocked, which is where the key is deleted and re-minted.
    // The built-in list already keeps `openai-*` (organisation, project) from the caller.
    public NativeCapabilities Capabilities { get; } = new(
        PerCredentialKeys: true, CallerChosenKey: false, ModelScope: true, Limits: true, Suspend: false, Usage: true,
        UpstreamOnlyHeaderPrefixes: ["openai-", "x-openai-", "cf-"]);

    /// <summary>The native id: the project, the service account, the key in force (empty while blocked) and the
    /// keys that came before it, whose usage still counts.</summary>
    internal sealed record NativeId(string Project, string ServiceAccount, string Key, IReadOnlyList<string> Retired)
    {
        public static NativeId? Parse(string? value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            var parts = value.Split('/');
            if (parts.Length != 3 || parts[0].Length == 0) return null;
            var keys = parts[2].Split(',');
            return new NativeId(parts[0], parts[1], keys[0], keys.Skip(1).Where(k => k.Length > 0).ToList());
        }

        public override string ToString() => $"{Project}/{ServiceAccount}/{string.Join(',', Retired.Prepend(Key))}";

        public NativeId Retire() => Key.Length == 0 ? this : this with { Key = "", Retired = [Key, .. Retired] };
        public IEnumerable<string> AllKeys => Retired.Prepend(Key).Where(k => k.Length > 0);
    }

    public static string ProjectName(NativeConfig? native, string project, string app, string stage) =>
        $"{(native?.Settings.GetValueOrDefault("projectPrefix") is { Length: > 0 } prefix ? prefix : "aip")}:{project}/{app}/{stage}";

    // ---- the seam ----

    public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var upstream = request.Upstream;
        var name = ProjectName(upstream.Native, request.Project, request.App, request.Stage);
        // Two mints for a new registration must not make two projects: a project can never be deleted.
        var gate = _locks.GetOrAdd(upstream.Id + "\n" + name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var id = NativeId.Parse(request.KeyId);
            // The project of an earlier call, unless it was archived or is gone: then the registration starts over
            // in a new project, and only the old key ids are kept, for the usage they still explain.
            if (id is not null && !await ProjectIsActiveAsync(upstream, id.Project, ct))
                id = new NativeId(await FindOrCreateProjectAsync(upstream, name, ct), "", "", id.AllKeys.ToList());
            id ??= new NativeId(await FindOrCreateProjectAsync(upstream, name, ct), "", "", []);

            if (request.Blocked)
            {
                // Suspended or not yet approved (spec §8.10): no key exists at OpenAI. The service account stays.
                if (id.Key.Length > 0) await DeleteAsync(upstream, $"/projects/{id.Project}/api_keys/{id.Key}", ct);
                return new NativeKey(id.Retire().ToString(), "");
            }

            if (request.UpstreamModels.Count > 0)
            {
                await ScopeModelsAsync(upstream, id.Project, request.UpstreamModels, ct);
                if (request.TokensPerMinute > 0) await LimitAsync(upstream, id.Project, request.UpstreamModels, request.TokensPerMinute, ct);
            }

            // The key in force, when OpenAI still has it: nothing to mint, and its value is the one the platform holds.
            if (id.Key.Length > 0)
            {
                using var existing = await SendAsync(upstream, HttpMethod.Get, $"/projects/{id.Project}/api_keys/{id.Key}", null, ct);
                if (existing.IsSuccessStatusCode) return new NativeKey(id.ToString(), request.Key);
                if (existing.StatusCode != HttpStatusCode.NotFound) await ThrowAsync(existing, "read the key", ct);
                id = id.Retire();
            }

            var lifetime = Math.Clamp((long)(request.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds, 1, MaxKeySeconds);
            if (id.ServiceAccount.Length > 0)
            {
                // Resumed, or the key was lost: a new key on the account the credential already has.
                using var minted = await SendAsync(upstream, HttpMethod.Post, $"/projects/{id.Project}/service_accounts/{id.ServiceAccount}/api_keys",
                    new { name = request.CredentialId, expires_in_seconds = lifetime }, ct);
                if (minted.IsSuccessStatusCode)
                {
                    var key = await ReadAsync(minted, ct);
                    return new NativeKey((id with { Key = (string)key["id"]! }).ToString(), (string)key["value"]!);
                }
                if (minted.StatusCode != HttpStatusCode.NotFound) await ThrowAsync(minted, "mint a key", ct);
                id = id with { ServiceAccount = "" };
            }

            // A service account left by a call that created it and then failed before the platform saved its id:
            // its key value was never read, so it is replaced.
            foreach (var orphan in await ServiceAccountsNamedAsync(upstream, id.Project, request.CredentialId, ct))
                await DeleteAsync(upstream, $"/projects/{id.Project}/service_accounts/{orphan}", ct);

            // The account is created together with its first key: an account made with create_service_account_only
            // has role `none`, and what a key of such an account may call is not stated in the reference.
            using var created = await SendAsync(upstream, HttpMethod.Post, $"/projects/{id.Project}/service_accounts",
                new { name = request.CredentialId, expires_in_seconds = lifetime }, ct);
            if (!created.IsSuccessStatusCode) await ThrowAsync(created, "create the service account", ct);
            var account = await ReadAsync(created, ct);
            var first = account["api_key"] as JsonObject ?? throw new HttpRequestException("OpenAI created a service account without a key.");
            return new NativeKey((id with { ServiceAccount = (string)account["id"]!, Key = (string)first["id"]! }).ToString(), (string)first["value"]!);
        }
        finally { gate.Release(); }
    }

    // Never called (Capabilities.Suspend is false); the same thing is said through EnsureAsync with Blocked.
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => throw new NotSupportedException("OpenAI cannot disable a key; the platform re-scopes with Blocked instead.");
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => throw new NotSupportedException("OpenAI cannot enable a key; the platform re-scopes instead.");

    public async Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
    {
        if (NativeId.Parse(key.KeyId) is not { } id) return;
        if (id.Key.Length > 0) await DeleteAsync(key.Upstream, $"/projects/{id.Project}/api_keys/{id.Key}", ct);
        if (id.ServiceAccount.Length == 0) return;
        using var response = await SendAsync(key.Upstream, HttpMethod.Delete, $"/projects/{id.Project}/service_accounts/{id.ServiceAccount}", null, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return;
        // "…or an error if the project is archived (archived projects have no service accounts)": then it is gone.
        if (!await ProjectIsActiveAsync(key.Upstream, id.Project, ct)) return;
        await ThrowAsync(response, "delete the service account", ct);
    }

    public async Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct)
    {
        if (NativeId.Parse(key.KeyId) is not { } id) return null;
        var keys = id.AllKeys.ToList();
        if (keys.Count == 0) return [];
        // The platform asks on every turn of its loop, for every credential. The usage API answers in buckets and
        // is an organisation-wide, rate-limited API, so each credential is read at most once per interval.
        var interval = int.TryParse(key.Upstream.Native?.Settings.GetValueOrDefault("usageIntervalSeconds"), out var seconds) ? seconds : 60;
        var now = DateTimeOffset.UtcNow;
        var slot = key.Upstream.Id + "\n" + key.CredentialId;
        if (interval > 0 && _usageRead.TryGetValue(slot, out var last) && now - last < TimeSpan.FromSeconds(interval)) return null;

        var known = config.Models.Where(m => config.FindUpstream(m.Upstream) == key.Upstream).Select(m => m.Deployment).Distinct(StringComparer.Ordinal).ToList();
        var totals = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var api in new[] { "completions", "embeddings" })
        {
            var query = $"start_time={since.ToUnixTimeSeconds()}&bucket_width=1d&limit=31&group_by=model&project_ids={Uri.EscapeDataString(id.Project)}"
                + string.Concat(keys.Select(k => "&api_key_ids=" + Uri.EscapeDataString(k)));
            string? page = null;
            for (var pages = 0; pages < 200; pages++)
            {
                using var response = await SendAsync(key.Upstream, HttpMethod.Get, $"/usage/{api}?{query}{(page is null ? "" : "&page=" + Uri.EscapeDataString(page))}", null, ct);
                if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read usage", ct);
                var answer = await ReadAsync(response, ct);
                foreach (var bucket in answer["data"]?.AsArray() ?? [])
                    foreach (var result in bucket?["results"]?.AsArray() ?? [])
                    {
                        if ((string?)result?["model"] is not { Length: > 0 } reported) continue;
                        var row = totals.TryGetValue(Deployment(reported, known), out var found) ? found : totals[Deployment(reported, known)] = new long[4];
                        row[0] += N(result!["num_model_requests"]);
                        // input_tokens includes the cached ones, as prompt_tokens does on the data plane (spec §14.2).
                        row[1] += N(result["input_tokens"]);
                        row[2] += N(result["output_tokens"]);
                        row[3] += N(result["input_cached_tokens"]);
                    }
                page = answer["has_more"] is JsonValue more && more.GetValue<bool>() ? (string?)answer["next_page"] : null;
                if (page is null) break;
            }
        }
        _usageRead[slot] = now;
        return totals.Select(t => new NativeUsage(t.Key, t.Value[0], t.Value[1], t.Value[2], t.Value[3])).ToList();
    }

    // ---- OpenAI ----

    /// <summary>Usage names the dated snapshot an alias resolved to (<c>gpt-5-mini-2025-08-07</c>); the platform's
    /// catalogue names what it asks for (<c>gpt-5-mini</c>). The longest catalogue name that fits wins.</summary>
    internal static string Deployment(string reported, IReadOnlyList<string> known)
    {
        if (known.Contains(reported, StringComparer.Ordinal)) return reported;
        return known.Where(k => reported.StartsWith(k + "-", StringComparison.Ordinal) && Snapshot().IsMatch(reported[(k.Length + 1)..]))
            .OrderByDescending(k => k.Length).FirstOrDefault() ?? reported;
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex Snapshot();

    private static long N(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var n) ? n : 0;

    private async Task<bool> ProjectIsActiveAsync(UpstreamConfig upstream, string project, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Get, $"/projects/{project}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read the project", ct);
        var answer = await ReadAsync(response, ct);
        return (string?)answer["status"] != "archived" && answer["archived_at"] is null;
    }

    private async Task<string> FindOrCreateProjectAsync(UpstreamConfig upstream, string name, CancellationToken ct)
    {
        // By name: the list has no filter, and archived projects are left out of it by default.
        await foreach (var project in ListAsync(upstream, "/projects", ct))
            if ((string?)project["name"] == name) return (string)project["id"]!;
        var residency = upstream.Native?.Settings.GetValueOrDefault("residency");
        using var response = await SendAsync(upstream, HttpMethod.Post, "/projects",
            string.IsNullOrEmpty(residency) ? new { name } : new { name, residency }, ct);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "create the project", ct);
        return (string)(await ReadAsync(response, ct))["id"]!;
    }

    private async Task ScopeModelsAsync(UpstreamConfig upstream, string project, IReadOnlyList<string> models, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/model_permissions",
            new { mode = "allow_list", model_ids = models.Order(StringComparer.Ordinal) }, ct);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "set the model allowlist", ct);
    }

    private async Task LimitAsync(UpstreamConfig upstream, string project, IReadOnlyList<string> models, long tokensPerMinute, CancellationToken ct)
    {
        await foreach (var limit in ListAsync(upstream, $"/projects/{project}/rate_limits", ct))
        {
            if ((string?)limit["model"] is not { } model || !models.Contains(model, StringComparer.Ordinal)) continue;
            if (N(limit["max_tokens_per_1_minute"]) == tokensPerMinute) continue;
            using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/rate_limits/{Uri.EscapeDataString((string)limit["id"]!)}",
                new { max_tokens_per_1_minute = tokensPerMinute }, ct);
            // Refused, most likely because the organisation's own limit is lower. The key must still be minted: the
            // platform keeps its own window (spec §9.7), and what stays in force at OpenAI is what was there before.
            if (!response.IsSuccessStatusCode)
                log.LogWarning("OpenAI project {Project}: tokens per minute for {Model} stays at {Current}, {Wanted} was refused ({Status}).",
                    project, model, N(limit["max_tokens_per_1_minute"]), tokensPerMinute, (int)response.StatusCode);
        }
    }

    private async Task<List<string>> ServiceAccountsNamedAsync(UpstreamConfig upstream, string project, string name, CancellationToken ct)
    {
        var found = new List<string>();
        await foreach (var account in ListAsync(upstream, $"/projects/{project}/service_accounts", ct))
            if ((string?)account["name"] == name) found.Add((string)account["id"]!);
        return found;
    }

    /// <summary>Every item of a cursor-paged list (<c>after</c>, <c>has_more</c>, <c>last_id</c>).</summary>
    private async IAsyncEnumerable<JsonObject> ListAsync(UpstreamConfig upstream, string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? after = null;
        for (var pages = 0; pages < 1000; pages++)
        {
            using var response = await SendAsync(upstream, HttpMethod.Get, $"{path}?limit=100{(after is null ? "" : "&after=" + Uri.EscapeDataString(after))}", null, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "list " + path, ct);
            var answer = await ReadAsync(response, ct);
            foreach (var item in answer["data"]?.AsArray() ?? [])
                if (item is JsonObject o) yield return o;
            after = answer["has_more"] is JsonValue more && more.GetValue<bool>() ? (string?)answer["last_id"] : null;
            if (after is null) yield break;
        }
    }

    private async Task DeleteAsync(UpstreamConfig upstream, string path, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Delete, path, null, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) await ThrowAsync(response, "delete " + path, ct);
    }

    private static string Admin(UpstreamConfig upstream) => (upstream.Native?.AdminUrl ?? upstream.BaseUrl).TrimEnd('/') + "/organization";

    private async Task<HttpResponseMessage> SendAsync(UpstreamConfig upstream, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Admin(upstream) + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (upstream.Native?.AdminKey ?? ""));
        return await http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new HttpRequestException("OpenAI answered without a JSON object.");

    /// <summary>Status and error code only: the message of an admin error can name ids and key fragments.</summary>
    private static async Task ThrowAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        string? code = null;
        try { code = (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]?["code"]; }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException) { }
        throw new HttpRequestException($"OpenAI admin API: could not {what}: {(int)response.StatusCode}{(code is null ? "" : " " + code)}.", null, response.StatusCode);
    }
}
