using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// <c>upstreamKeys: "project"</c>: one OpenAI project per registration, one service account with one key per
/// credential. The project's model allowlist is the grant (spec §8.7), its per-model tokens-per-minute the
/// registration's (§9.7), and usage is read per credential key. The strongest isolation OpenAI offers, at the price of
/// a project per registration that can only ever be archived, never deleted.
/// <para>
/// Ownership: a registration's project is the one the platform created and recorded for it, or (for state from before
/// the record existed) the one a credential of the registration already refers to, read back and still carrying the
/// expected name. A project found by name alone is never adopted: that is how a platform would overwrite another
/// team's model permissions.
/// </para>
/// </summary>
public sealed partial class OpenAIProvider
{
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

    /// <summary>The project name of one registration: <c>{projectName}:{project}/{app}/{stage}</c>.</summary>
    internal string ProjectNameFor(UpstreamConfig upstream, string project, string app, string stage) => $"{S(upstream).ProjectName}:{project}/{app}/{stage}";

    private async Task<NativeKey> EnsureProjectAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var upstream = request.Upstream;
        var registration = $"{request.Project}/{request.App}/{request.Stage}";
        var name = ProjectNameFor(upstream, request.Project, request.App, request.Stage);
        // Two mints for a new registration must not make two projects: a project can never be deleted.
        var gate = _locks.GetOrAdd(upstream.Id + "\n" + name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var id = NativeId.Parse(request.KeyId);
            if (id is not null && !await RegistrationProjectIsOursAsync(upstream, id.Project, name, registration, ct))
                id = new NativeId(await RegistrationProjectAsync(upstream, name, registration, ct), "", "", []);
            id ??= new NativeId(await RegistrationProjectAsync(upstream, name, registration, ct), "", "", []);

            if (request.Blocked)
            {
                // Suspended or not yet approved (spec §8.10): no key exists at OpenAI. The service account stays.
                if (id.Key.Length > 0) await DeleteAsync(upstream, $"/projects/{id.Project}/api_keys/{id.Key}", ct);
                return new NativeKey(id.Retire().ToString(), "");
            }

            if (request.UpstreamModels.Count > 0)
            {
                await AssertOwnedProjectAsync(upstream, id.Project, ct);
                await SetAllowListAsync(upstream, id.Project, request.UpstreamModels, ct);
                if (request.TokensPerMinute > 0) await LimitAsync(upstream, id.Project, request.UpstreamModels, request.TokensPerMinute, ct);
            }
            var s = S(upstream);
            // A limit only when one follows from what was given: price × the registration's monthly tokens, else an
            // explicit spendLimitUsd. No fallback cap of its own (registration mode's 10.00 default is not this mode's).
            long? cents = s.UsdPerMillionTokens is { } rate && request.TokensPerMonth > 0 ? Cents(request.TokensPerMonth / 1_000_000m * rate) : s.PoolSpendCents;

            // The key in force, when OpenAI still has it active: nothing to mint, and its value is the one the platform holds.
            if (id.Key.Length > 0)
            {
                var existing = await GetKeyAsync(upstream, id.Project, id.Key, ct);
                if (existing is not null && (string?)existing["status"] is null or "active")
                {
                    if (cents is { } c && SpendOf(existing) != c) await UpdateProjectSpendAsync(upstream, id.Project, id.Key, c, ct);
                    return new NativeKey(id.ToString(), request.Key);
                }
                if (existing is not null) await DeleteAsync(upstream, $"/projects/{id.Project}/api_keys/{id.Key}", ct);
                id = id.Retire();
            }

            var lifetime = Math.Clamp((long)(request.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds, 1, MaxKeySeconds);
            var accountName = s.Prefix(upstream) + "cred-" + Safe(request.CredentialId);
            if (id.ServiceAccount.Length > 0)
            {
                // Resumed, or the key was lost: a new key on the account the credential already has.
                var body = new JsonObject { ["name"] = accountName, ["expires_in_seconds"] = lifetime };
                if (cents is { } c) body["spend_limit"] = SpendLimit(c);
                using var minted = await SendAsync(upstream, HttpMethod.Post, $"/projects/{id.Project}/service_accounts/{id.ServiceAccount}/api_keys", body, ct);
                if (minted.IsSuccessStatusCode)
                {
                    var key = await ReadAsync(minted, ct);
                    return new NativeKey((id with { Key = (string)key["id"]! }).ToString(), (string)key["value"]!);
                }
                if (minted.StatusCode != HttpStatusCode.NotFound) await ThrowAsync(minted, "mint a key", ct);
                id = id with { ServiceAccount = "" };
            }

            // A service account left by a call that created it and then failed before the platform saved its id: its
            // key value was never read, so it is replaced. Only in this registration's own project, only by own name.
            foreach (var orphan in await ListAsync(upstream, $"/projects/{id.Project}/service_accounts", ct))
                if ((string?)orphan["name"] == accountName && (string?)orphan["id"] is { } orphanId)
                {
                    Record(upstream, new NativeObjectRecord { Kind = "service_account", Id = orphanId, Name = accountName, Parent = id.Project, Mode = "project", Registration = registration });
                    await DeleteAccountAsync(upstream, orphanId, null, ct);
                }

            var createBody = new JsonObject { ["name"] = accountName, ["expires_in_seconds"] = lifetime };
            if (cents is { } limit) createBody["spend_limit"] = SpendLimit(limit);
            using var created = await SendAsync(upstream, HttpMethod.Post, $"/projects/{id.Project}/service_accounts", createBody, ct);
            if (!created.IsSuccessStatusCode) await ThrowAsync(created, "create the service account", ct);
            var account = await ReadAsync(created, ct);
            var accountId = (string?)account["id"] ?? throw new HttpRequestException("OpenAI: a created service account without an id.");
            Record(upstream, new NativeObjectRecord
            {
                Kind = "service_account", Id = accountId, Name = accountName, Parent = id.Project, Mode = "project", Registration = registration, CreatedAt = DateTimeOffset.UtcNow,
            });
            var first = account["api_key"] as JsonObject ?? throw new HttpRequestException("OpenAI created a service account without a key.");
            return new NativeKey((id with { ServiceAccount = accountId, Key = (string)first["id"]! }).ToString(), (string)first["value"]!);
        }
        finally { gate.Release(); }
    }

    /// <summary>A project a credential refers to is the registration's when it is active, carries the expected name,
    /// and is recorded as the platform's. State from before the record existed: the credential's own reference is the
    /// proof, and the project is recorded now as <see cref="NativeObjectRecord.Adopted"/>. The code before the record
    /// found such projects by name, so another platform may use one too: an adopted project gets its keys, account,
    /// allowlist and rate limits managed as before, and is never archived.</summary>
    private async Task<bool> RegistrationProjectIsOursAsync(UpstreamConfig upstream, string project, string name, string registration, CancellationToken ct)
    {
        var found = await GetProjectAsync(upstream, project, ct);
        if (found is null || (string?)found["status"] == "archived" || (found["archived_at"] is JsonValue && N(found["archived_at"]) != 0)) return false;
        if ((string?)found["name"] != name)
        {
            _log.LogWarning("OpenAI {Upstream}: project {Project} no longer carries the name of {Registration}; a new project is made", upstream.Id, project, registration);
            return false;
        }
        if (Owned(upstream, "project", project) is null)
            Record(upstream, new NativeObjectRecord { Kind = "project", Id = project, Name = name, Mode = "project", Registration = registration, CreatedAt = DateTimeOffset.UtcNow, Adopted = true });
        return true;
    }

    /// <summary>The registration's recorded, active project, or a new one. Never one found by name.</summary>
    private async Task<string> RegistrationProjectAsync(UpstreamConfig upstream, string name, string registration, CancellationToken ct)
    {
        List<NativeObjectRecord> recorded;
        lock (_store.Gate) recorded = Objects(upstream).Where(o => o is { Kind: "project", Gone: false } && o.Registration == registration && o.Name == name).ToList();
        foreach (var r in recorded)
        {
            if (await RegistrationProjectIsOursAsync(upstream, r.Id, name, registration, ct)) return r.Id;
            lock (_store.Gate) { r.Gone = true; _store.Save(); }
        }
        return await CreateProjectAsync(upstream, name, registration, "project", ct);
    }

    /// <summary>
    /// The credential's key and service account go by the credential's own reference: the platform minted both, also
    /// in a project it adopted from older state or never recorded. An archived or deleted project took them with it.
    /// The project is archived when this was its last live credential, only when the platform created it (recorded
    /// and not adopted) and it still carries the platform's name.
    /// </summary>
    private async Task RevokeProjectAsync(NativeKeyRef key, CancellationToken ct)
    {
        if (NativeId.Parse(key.KeyId) is not { } id) return;
        var upstream = key.Upstream;
        if (id.Key.Length > 0) await DeleteAsync(upstream, $"/projects/{id.Project}/api_keys/{id.Key}", ct);
        if (id.ServiceAccount.Length > 0)
        {
            using var response = await SendAsync(upstream, HttpMethod.Delete, $"/projects/{id.Project}/service_accounts/{id.ServiceAccount}", null, ct);
            // "…or an error if the project is archived": then it is gone with it.
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound && !await ArchivedAsync(response, ct)
                && await GetProjectAsync(upstream, id.Project, ct) is { } p && (string?)p["status"] != "archived")
                await ThrowAsync(response, "delete the service account", ct);
            Forget(upstream, id.ServiceAccount);
        }
        if (Owned(upstream, "project", id.Project) is not { } project)
        {
            _log.LogInformation("OpenAI {Upstream}: deleted the key of credential {Credential}; project {Project} is not recorded as this platform's and is not archived",
                upstream.Id, key.CredentialId, id.Project);
            return;
        }
        // The last live credential of the registration: the project is archived (projects cannot be deleted), so it
        // stops counting against the organisation and cannot be used again.
        var now = DateTimeOffset.UtcNow;
        bool others;
        lock (_store.Gate)
            others = _store.Doc.Credentials.Any(c => c.Id != key.CredentialId && c.IsLive(now)
                && c.Native?.GetValueOrDefault(upstream.Id) is { Removed: false } st && NativeId.Parse(st.KeyId)?.Project == id.Project);
        if (others) return;
        if (project.Adopted)
        {
            _log.LogInformation("OpenAI {Upstream}: project {Project} has no live credential left but was adopted from older state, so it is not archived", upstream.Id, id.Project);
            return;
        }
        await AssertOwnedProjectAsync(upstream, id.Project, ct);
        using (var archived = await SendAsync(upstream, HttpMethod.Post, $"/projects/{id.Project}/archive", null, ct))
            if (!archived.IsSuccessStatusCode && archived.StatusCode != HttpStatusCode.NotFound && !await ArchivedAsync(archived, ct))
                await ThrowAsync(archived, "archive the project", ct);
        lock (_store.Gate) { project.Gone = true; _store.Save(); }
        _log.LogInformation("OpenAI {Upstream}: archived project {Project}; its registration has no live credential left", upstream.Id, id.Project);
    }

    private async Task UpdateProjectSpendAsync(UpstreamConfig upstream, string project, string keyId, long cents, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/api_keys/{keyId}", new JsonObject { ["spend_limit"] = SpendLimit(cents) }, ct);
        if (!response.IsSuccessStatusCode)
            _log.LogWarning("OpenAI {Upstream}: spend limit of key {Key} stays; {Cents} cents was refused ({Status})", upstream.Id, keyId, cents, (int)response.StatusCode);
    }

    private async Task<IReadOnlyList<NativeUsage>?> ProjectUsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct)
    {
        if (NativeId.Parse(key.KeyId) is not { } id) return null;
        var keys = id.AllKeys.ToList();
        if (keys.Count == 0) return [];
        // The platform asks on every turn of its loop, for every credential. The usage API answers in buckets and
        // is an organisation-wide, rate-limited API, so each credential is read at most once per interval.
        var interval = S(key.Upstream).UsageInterval;
        var now = DateTimeOffset.UtcNow;
        var slot = key.Upstream.Id + "\n" + key.CredentialId;
        if (interval > 0 && _usageRead.TryGetValue(slot, out var last) && now - last < TimeSpan.FromSeconds(interval)) return null;

        var known = CatalogueModels(key.Upstream);
        var totals = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var api in new[] { "completions", "embeddings" })
        {
            var query = $"/usage/{api}?start_time={since.ToUnixTimeSeconds()}&bucket_width=1d&limit=31&group_by=model&project_ids={Uri.EscapeDataString(id.Project)}"
                + string.Concat(keys.Select(k => "&api_key_ids=" + Uri.EscapeDataString(k)));
            foreach (var result in await BucketsAsync(key.Upstream, query, ct))
            {
                if ((string?)result["model"] is not { Length: > 0 } reported) continue;
                var name = Deployment(reported, known);
                var row = totals.TryGetValue(name, out var found) ? found : totals[name] = new long[4];
                row[0] += N(result["num_model_requests"]);
                // input_tokens includes the cached ones, as prompt_tokens does on the data plane (spec §14.2).
                row[1] += N(result["input_tokens"]);
                row[2] += N(result["output_tokens"]);
                row[3] += N(result["input_cached_tokens"]);
            }
        }
        _usageRead[slot] = now;
        return totals.Select(t => new NativeUsage(t.Key, t.Value[0], t.Value[1], t.Value[2], t.Value[3])).ToList();
    }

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

    private async Task LimitAsync(UpstreamConfig upstream, string project, IReadOnlyList<string> models, long tokensPerMinute, CancellationToken ct)
    {
        foreach (var limit in await ListAsync(upstream, $"/projects/{project}/rate_limits", ct))
        {
            if ((string?)limit["model"] is not { } model || !models.Contains(model, StringComparer.Ordinal)) continue;
            if (N(limit["max_tokens_per_1_minute"]) == tokensPerMinute) continue;
            using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/rate_limits/{Uri.EscapeDataString((string)limit["id"]!)}",
                new JsonObject { ["max_tokens_per_1_minute"] = tokensPerMinute }, ct);
            // Refused, most likely because the organisation's own limit is lower. The key must still be minted: the
            // platform keeps its own window (spec §9.7), and what stays in force at OpenAI is what was there before.
            if (!response.IsSuccessStatusCode)
                _log.LogWarning("OpenAI project {Project}: tokens per minute for {Model} stays at {Current}, {Wanted} was refused ({Status}).",
                    project, model, N(limit["max_tokens_per_1_minute"]), tokensPerMinute, (int)response.StatusCode);
        }
    }
}
