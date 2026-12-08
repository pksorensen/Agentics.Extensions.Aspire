using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aspire.Hosting.AI;

/// <summary>
/// The token cache shared with <c>pks ai</c> (contracts C§7): one file per platform id under
/// <c>${PKS_AI_HOME:-~/.pks-cli/ai}/platforms/&lt;key&gt;.json</c>. Read as a
/// <see cref="JsonObject"/>, never as DTOs, so members this package does not know survive a rewrite.
/// </summary>
internal sealed class AIPlatformTokenCache
{
    public AIPlatformTokenCache(string? root = null) => Root = root ?? DefaultRoot();

    public string Root { get; }

    public string PlatformsDirectory => Path.Combine(Root, "platforms");

    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("PKS_AI_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pks-cli", "ai");
    }

    /// <summary>Lower-case scheme and host, default port dropped, no path and no trailing slash.</summary>
    public static string Canonicalize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"'{url}' is not an absolute http(s) URL.", nameof(url));
        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('[')) host = $"[{host}]";
        return uri.IsDefaultPort
            ? $"{uri.Scheme.ToLowerInvariant()}://{host}"
            : $"{uri.Scheme.ToLowerInvariant()}://{host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// spec §5.1: a client MUST refuse <c>http</c> for any host that is not loopback
    /// (<c>localhost</c>, 127.0.0.0/8, ::1). Tokens and keys would otherwise travel in cleartext.
    /// </summary>
    public static string RequireSecureOrLoopback(string url)
    {
        var canonical = Canonicalize(url);
        var uri = new Uri(canonical);
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(uri.Host))
            throw new ArgumentException($"'{url}': http is only allowed for loopback; use https.", nameof(url));
        return canonical;
    }

    public static bool IsLoopbackHost(string host)
    {
        host = host.Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip);
    }

    /// <summary>Lower-case hex of the first 8 bytes of SHA-256 of the canonical platform id.</summary>
    public static string KeyFor(string platformUrl)
    {
        var canonical = Canonicalize(platformUrl);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    public string PathFor(string platformUrl) => Path.Combine(PlatformsDirectory, KeyFor(platformUrl) + ".json");

    public JsonObject? Read(string platformUrl)
    {
        var path = PathFor(platformUrl);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            }
            catch (Exception error) when ((error is IOException or JsonException) && attempt < 5)
            {
                // A writer renames over the file; a reader can catch the gap. Retry briefly.
                Thread.Sleep(50);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>Read-modify-write under the advisory lock (C§7.2): lock, read, write tmp, move, release.</summary>
    public async Task UpdateAsync(string platformUrl, Action<JsonObject> mutate, CancellationToken cancellationToken = default)
    {
        EnsureDirectory();
        var path = PathFor(platformUrl);
        await using var lockHandle = await AcquireLockAsync(path + ".lock", cancellationToken).ConfigureAwait(false);

        JsonObject document;
        try
        {
            document = File.Exists(path) ? JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) as JsonObject ?? [] : [];
        }
        catch (JsonException)
        {
            document = [];
        }
        document["version"] ??= 1;
        document["platformId"] ??= Canonicalize(platformUrl);
        mutate(document);

        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, document.ToJsonString(WriteOptions), cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }

    public void EnsureDirectory()
    {
        foreach (var dir in new[] { Root, PlatformsDirectory })
        {
            if (Directory.Exists(dir)) continue;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
            else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static async Task<FileStream> AcquireLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // ---- typed views over the document -------------------------------------------------------

    public static string KeyId(string project, string app, string stage) => $"{project}/{app}/{stage}";

    internal sealed record Login(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string? RefreshToken, string? Username, string? Name);

    internal sealed record Pinned(string? Issuer, string? Audience, string? ClientId);

    internal sealed record CachedKey(string CredentialId, string Key, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

    public static Login? GetLogin(JsonObject? document)
    {
        if (document?["login"] is not JsonObject login) return null;
        var token = login["accessToken"]?.GetValue<string>();
        if (string.IsNullOrEmpty(token)) return null;
        return new Login(token, ParseTime(login["accessTokenExpiresAt"]) ?? DateTimeOffset.MinValue,
            login["refreshToken"]?.GetValue<string>(), login["username"]?.GetValue<string>(), login["name"]?.GetValue<string>());
    }

    public static Pinned? GetPinned(JsonObject? document) =>
        document?["pinned"] is JsonObject p
            ? new Pinned(p["issuer"]?.GetValue<string>(), p["audience"]?.GetValue<string>(), p["clientId"]?.GetValue<string>())
            : null;

    public static CachedKey? GetKey(JsonObject? document, string keyId)
    {
        if (document?["keys"] is not JsonObject keys || keys[keyId] is not JsonObject entry) return null;
        var key = entry["key"]?.GetValue<string>();
        var id = entry["credentialId"]?.GetValue<string>();
        var created = ParseTime(entry["createdAt"]);
        var expires = ParseTime(entry["expiresAt"]);
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(id) || created is null || expires is null) return null;
        return new CachedKey(id, key, created.Value, expires.Value);
    }

    /// <summary>Reuse while more than a third of the key's lifetime is left (spec §8.8.1).</summary>
    public static bool IsReusable(CachedKey key, DateTimeOffset now)
    {
        var lifetime = key.ExpiresAt - key.CreatedAt;
        if (lifetime <= TimeSpan.Zero) return false;
        return key.ExpiresAt - now > lifetime / 3;
    }

    public static void SetKey(JsonObject document, string keyId, string credentialId, string key, string holder,
        DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        if (document["keys"] is not JsonObject keys)
        {
            keys = [];
            document["keys"] = keys;
        }
        var entry = keys[keyId] as JsonObject ?? [];
        entry["credentialId"] = credentialId;
        entry["key"] = key;
        entry["holder"] = holder;
        entry["createdAt"] = Format(createdAt);
        entry["expiresAt"] = Format(expiresAt);
        keys[keyId] = entry;
    }

    public static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset? ParseTime(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return parsed;
        if (value.TryGetValue<long>(out var unix)) return DateTimeOffset.FromUnixTimeSeconds(unix);
        return null;
    }
}
