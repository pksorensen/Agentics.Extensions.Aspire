using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aspire.Hosting.Scaleway.Emulator;

/// <summary>The part of the IAM API a platform needs to mint a key per registration: applications, groups and their
/// members, policies with Generative APIs rules, and API keys. In memory only: after a restart the minted keys are
/// gone, as a platform must expect of a key someone deleted in the console.</summary>
internal sealed partial class ScalewayState
{
    private readonly List<ScalewayKeySeed> _admins = [];
    private readonly List<IamApplication> _applications = [];
    private readonly List<IamGroup> _groups = [];
    private readonly List<IamPolicy> _policies = [];
    private readonly List<IamKey> _minted = [];

    public string? OrganizationId { get; }

    internal sealed class IamApplication
    {
        public string Id { get; init; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = [];
        /// <summary>Settable so a test can age an application past the platform's reconcile grace.</summary>
        public DateTimeOffset CreatedAt { get; set; }
    }

    internal sealed class IamGroup
    {
        public string Id { get; init; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = [];
        public List<string> ApplicationIds { get; } = [];
        public DateTimeOffset CreatedAt { get; init; }
    }

    internal sealed record IamRule(IReadOnlyList<string> PermissionSets, IReadOnlyList<string>? ProjectIds, string? OrganizationId);

    internal sealed class IamPolicy
    {
        public string Id { get; init; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = [];
        public string? ApplicationId { get; init; }
        public string? GroupId { get; init; }
        public List<IamRule> Rules { get; init; } = [];
        public DateTimeOffset CreatedAt { get; init; }
    }

    internal sealed class IamKey
    {
        public ScalewayKey Key { get; init; } = new();
        public string ApplicationId { get; init; } = "";
        public string Description { get; init; } = "";
        public string? DefaultProjectId { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset ExpiresAt { get; init; }
        /// <summary>When the key (or its application) was deleted; it keeps working for the revocation lag.</summary>
        public DateTimeOffset? DeletedAt { get; set; }
        /// <summary>Whether it could reach Generative APIs when it was deleted: what the service's caches still hold.</summary>
        public bool PermittedAtDelete { get; set; }
    }

    public IReadOnlyList<IamApplication> Applications { get { lock (_gate) return [.. _applications]; } }
    public IReadOnlyList<IamGroup> Groups { get { lock (_gate) return [.. _groups]; } }
    public IReadOnlyList<IamPolicy> Policies { get { lock (_gate) return [.. _policies]; } }

    /// <summary>The minted keys that still exist (not deleted), for tests and the control plane.</summary>
    public IReadOnlyList<IamKey> MintedKeys { get { lock (_gate) return _minted.Where(k => k.DeletedAt is null).ToList(); } }

    // ---- authentication ----

    public enum AdminAuth { Unknown, NoPermission, Admin }

    /// <summary>The <c>X-Auth-Token</c> of an IAM call (measured): a key that does not exist is 401
    /// <c>denied_authentication</c>; a key that exists but holds no IAM permission is 403 <c>permissions_denied</c>.</summary>
    public AdminAuth AuthenticateAdmin(string? token)
    {
        if (string.IsNullOrEmpty(token)) return AdminAuth.Unknown;
        static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        lock (_gate)
        {
            if (_admins.Any(a => Same(a.SecretKey, token))) return AdminAuth.Admin;
            var now = _time.GetUtcNow();
            if (_keys.Any(k => !k.Revoked && Same(k.SecretKey, token))
                || _minted.Any(m => m.DeletedAt is null && m.ExpiresAt > now && Same(m.Key.SecretKey, token)))
                return AdminAuth.NoPermission;
            return AdminAuth.Unknown;
        }
    }

    /// <summary>A minted key on the Generative APIs surface: unknown until it has propagated, then allowed while its
    /// application holds a Generative APIs permission on the Project (its own policy, or a group's), until it expires;
    /// a deleted key keeps working for the revocation lag when it was allowed then. Called under the gate.</summary>
    private ScalewayKey? AuthenticateMinted(string presented)
    {
        var now = _time.GetUtcNow();
        var key = _minted.FirstOrDefault(m => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(m.Key.SecretKey), Encoding.UTF8.GetBytes(presented)));
        if (key is null || key.ExpiresAt <= now) return null;
        if (key.DeletedAt is { } deleted)
            return key.PermittedAtDelete && now - deleted < TimeSpan.FromSeconds(Behaviour.RevocationLagSeconds) ? key.Key : null;
        if (now - key.CreatedAt < TimeSpan.FromSeconds(Behaviour.PropagationSeconds)) return null;
        return Permitted(key.ApplicationId) ? key.Key : null;
    }

    private bool Permitted(string applicationId)
    {
        var groups = _groups.Where(g => g.ApplicationIds.Contains(applicationId)).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        return _policies.Where(p => p.ApplicationId == applicationId || p.GroupId is not null && groups.Contains(p.GroupId))
            .SelectMany(p => p.Rules)
            .Any(r => r.PermissionSets.Any(s => s.StartsWith("GenerativeApis", StringComparison.Ordinal))
                && (r.OrganizationId is not null && r.OrganizationId == OrganizationId
                    || r.ProjectIds is { } projects && ProjectId is not null && projects.Contains(ProjectId, StringComparer.OrdinalIgnoreCase)));
    }

    // ---- the IAM objects ----

    /// <summary>An IAM failure: status, the body's <c>type</c>, and the body.</summary>
    internal sealed class IamException(int status, JsonObject body) : Exception((string?)body["message"])
    {
        public int Status { get; } = status;
        public JsonObject Body { get; } = body;
    }

    private static IamException NotFound(string resource, string id) =>
        new(404, new JsonObject { ["message"] = "resource is not found", ["resource"] = resource, ["resource_id"] = id, ["type"] = "not_found" });

    private static IamException Quota(string resource, int quota, int current) => new(403, new JsonObject
    {
        ["details"] = new JsonArray(new JsonObject { ["resource"] = resource, ["quota"] = quota, ["current"] = current }),
        ["message"] = "quota(s) exceeded for this resource", ["type"] = "quotas_exceeded",
    });

    /// <summary>Measured byte for byte (an application name of 145 characters).</summary>
    private static void CheckName(string? name)
    {
        if (name is null || name.EnumerateRunes().Count() is 0 or > 64)
            throw new IamException(400, new JsonObject
            {
                ["details"] = new JsonArray(new JsonObject { ["argument_name"] = "name", ["help_message"] = "value length must be between 1 and 64 runes, inclusive", ["reason"] = "constraint" }),
                ["message"] = "invalid argument(s)", ["type"] = "invalid_arguments",
            });
    }

    private static string NewId() => Guid.NewGuid().ToString();

    public IamApplication CreateApplication(string? name, string? description, IReadOnlyList<string>? tags)
    {
        CheckName(name);
        lock (_gate)
        {
            // Measured: a second application with the same name is 409 (its body was not kept; this one is assumed).
            if (_applications.Any(a => a.Name == name))
                throw new IamException(409, new JsonObject { ["message"] = "resource already exists", ["resource"] = "application", ["type"] = "conflict" });
            if (_applications.Count >= Behaviour.ApplicationQuota) throw Quota("applications", Behaviour.ApplicationQuota, _applications.Count);
            var app = new IamApplication { Id = NewId(), Name = name!, Description = description ?? "", Tags = [.. tags ?? []], CreatedAt = _time.GetUtcNow() };
            _applications.Add(app);
            return app;
        }
    }

    public IamApplication Application(string id)
    {
        lock (_gate) return _applications.FirstOrDefault(a => a.Id == id) ?? throw NotFound("application", id);
    }

    /// <summary>Measured: deleting an application deletes its keys (they keep working for the revocation lag) and its
    /// group memberships, but not a policy attached to it.</summary>
    public void DeleteApplication(string id)
    {
        lock (_gate)
        {
            var app = _applications.FirstOrDefault(a => a.Id == id) ?? throw NotFound("application", id);
            foreach (var key in _minted.Where(k => k.ApplicationId == id && k.DeletedAt is null)) Delete(key);
            foreach (var group in _groups) group.ApplicationIds.Remove(id);
            _applications.Remove(app);
        }
    }

    private void Delete(IamKey key)
    {
        key.PermittedAtDelete = Permitted(key.ApplicationId) && _time.GetUtcNow() - key.CreatedAt >= TimeSpan.FromSeconds(Behaviour.PropagationSeconds);
        key.DeletedAt = _time.GetUtcNow();
    }

    public IamGroup CreateGroup(string? name, string? description, IReadOnlyList<string>? tags)
    {
        CheckName(name);
        lock (_gate)
        {
            if (_groups.Count >= Behaviour.GroupQuota) throw Quota("groups", Behaviour.GroupQuota, _groups.Count);
            var group = new IamGroup { Id = NewId(), Name = name!, Description = description ?? "", Tags = [.. tags ?? []], CreatedAt = _time.GetUtcNow() };
            _groups.Add(group);
            return group;
        }
    }

    public IamGroup Group(string id)
    {
        lock (_gate) return _groups.FirstOrDefault(g => g.Id == id) ?? throw NotFound("group", id);
    }

    public IamGroup AddMember(string groupId, string? applicationId)
    {
        lock (_gate)
        {
            var group = _groups.FirstOrDefault(g => g.Id == groupId) ?? throw NotFound("group", groupId);
            if (applicationId is null || _applications.All(a => a.Id != applicationId)) throw NotFound("application", applicationId ?? "");
            if (!group.ApplicationIds.Contains(applicationId)) group.ApplicationIds.Add(applicationId);
            return group;
        }
    }

    public void DeleteGroup(string id)
    {
        lock (_gate)
        {
            var group = _groups.FirstOrDefault(g => g.Id == id) ?? throw NotFound("group", id);
            _groups.Remove(group);
        }
    }

    public IamPolicy CreatePolicy(string? name, string? description, IReadOnlyList<string>? tags, string? applicationId, string? groupId, IReadOnlyList<IamRule> rules)
    {
        CheckName(name);
        lock (_gate)
        {
            if (applicationId is not null && _applications.All(a => a.Id != applicationId)) throw NotFound("application", applicationId);
            if (groupId is not null && _groups.All(g => g.Id != groupId)) throw NotFound("group", groupId);
            if (_policies.Count >= Behaviour.PolicyQuota) throw Quota("policies", Behaviour.PolicyQuota, _policies.Count);
            var policy = new IamPolicy
            {
                Id = NewId(), Name = name!, Description = description ?? "", Tags = [.. tags ?? []],
                ApplicationId = applicationId, GroupId = groupId, Rules = [.. rules], CreatedAt = _time.GetUtcNow(),
            };
            _policies.Add(policy);
            return policy;
        }
    }

    public void DeletePolicy(string id)
    {
        lock (_gate)
        {
            var policy = _policies.FirstOrDefault(p => p.Id == id) ?? throw NotFound("policy", id);
            _policies.Remove(policy);
        }
    }

    /// <summary>A new API key for an application. Without <c>expires_at</c> it expires at the Organization's maximum
    /// (measured: one year); a later <c>expires_at</c> is 400 (measured wording).</summary>
    public IamKey CreateKey(string? applicationId, string? description, string? defaultProjectId, DateTimeOffset? expiresAt)
    {
        lock (_gate)
        {
            if (applicationId is null || _applications.All(a => a.Id != applicationId)) throw NotFound("application", applicationId ?? "");
            var now = _time.GetUtcNow();
            var max = now.AddSeconds(Behaviour.MaxKeyLifetimeSeconds);
            if (expiresAt is { } asked && asked > max.AddMinutes(5))
                throw new IamException(400, new JsonObject
                {
                    ["details"] = new JsonArray(new JsonObject
                    {
                        ["argument_name"] = "expires_at",
                        ["help_message"] = $"expiration date {asked.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} is too far in the future, organization security settings limit API key expiration to {max.AddMinutes(5).UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}",
                        ["reason"] = "constraint",
                    }),
                    ["message"] = "invalid argument(s)", ["type"] = "invalid_arguments",
                });
            var live = _keys.Count(k => !k.Revoked) + _admins.Count + _minted.Count(k => k.DeletedAt is null);
            if (live >= Behaviour.ApiKeyQuota) throw Quota("api_keys", Behaviour.ApiKeyQuota, live);
            var access = NewAccessKey();
            var key = new IamKey
            {
                Key = new ScalewayKey { Name = string.IsNullOrEmpty(description) ? access : description, AccessKey = access, SecretKey = Guid.NewGuid().ToString() },
                ApplicationId = applicationId, Description = description ?? "", DefaultProjectId = defaultProjectId,
                CreatedAt = now, ExpiresAt = expiresAt ?? max,
            };
            _minted.Add(key);
            return key;
        }
    }

    public void DeleteKey(string accessKey)
    {
        lock (_gate)
        {
            var key = _minted.FirstOrDefault(k => k.Key.AccessKey == accessKey && k.DeletedAt is null) ?? throw NotFound("api_key", accessKey);
            Delete(key);
        }
    }

    public IReadOnlyList<IamKey> KeysOf(string? applicationId)
    {
        lock (_gate) return _minted.Where(k => k.DeletedAt is null && (applicationId is null || k.ApplicationId == applicationId)).ToList();
    }

    public int KeyCount(string applicationId)
    {
        lock (_gate) return _minted.Count(k => k.DeletedAt is null && k.ApplicationId == applicationId);
    }
}
