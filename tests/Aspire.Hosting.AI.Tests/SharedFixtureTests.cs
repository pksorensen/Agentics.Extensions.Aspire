using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;

namespace Aspire.Hosting.AI.Tests;

/// <summary>The kit's shared fixtures (contracts C§1): the same files the pks tests parse.</summary>
public sealed class SharedFixtureTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, ".local", "cache-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name));

    [Fact]
    public void Cache_keys_match_the_vectors()
    {
        var vectors = JsonNode.Parse(Fixture("cache-keys.json"))!.AsArray();
        Assert.NotEmpty(vectors);
        foreach (var v in vectors)
        {
            var fetched = v!["fetched"]!.GetValue<string>();
            Assert.Equal(v["canonical"]!.GetValue<string>(), AIPlatformTokenCache.Canonicalize(fetched));
            Assert.Equal(v["key"]!.GetValue<string>(), AIPlatformTokenCache.KeyFor(fetched));
        }
    }

    [Fact]
    public void Cleartext_is_refused_off_loopback_per_the_shared_vectors()
    {
        foreach (var v in JsonNode.Parse(Fixture("client-origins.json"))!.AsArray())
        {
            var url = v!["url"]!.GetValue<string>();
            if (v["allowed"]!.GetValue<bool>()) AIPlatformTokenCache.RequireSecureOrLoopback(url);
            else Assert.Throws<ArgumentException>(() => AIPlatformTokenCache.RequireSecureOrLoopback(url));
        }
    }

    [Fact]
    public void Slugs_match_the_vectors()
    {
        var vectors = JsonNode.Parse(Fixture("slug-vectors.json"))!.AsArray();
        foreach (var v in vectors)
        {
            var pair = v!.AsArray();
            Assert.Equal(pair[1]?.GetValue<string>(), AIPlatformIds.Slug(pair[0]!.GetValue<string>()));
        }
    }

    [Fact]
    public void Token_cache_sample_parses()
    {
        var doc = JsonNode.Parse(Fixture("token-cache.sample.json")) as JsonObject;
        var login = AIPlatformTokenCache.GetLogin(doc);
        Assert.NotNull(login);
        Assert.Equal("mikkel.lund@tangkraft.test", login.Username);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero), login.AccessTokenExpiresAt);
        Assert.StartsWith("aipr_", login.RefreshToken);

        var pinned = AIPlatformTokenCache.GetPinned(doc)!;
        Assert.Equal("http://localhost:7300/idp", pinned.Issuer);
        Assert.Equal("aip-cli", pinned.ClientId);

        var key = AIPlatformTokenCache.GetKey(doc, "home/home/dev")!;
        Assert.Equal("cred_01JF0Q9A1B2C3D4E5F6G7H8J9K", key.CredentialId);
        Assert.StartsWith("aip_", key.Key);
        // 12 h key: reusable until 4 h are left (spec §8.8.1).
        Assert.True(AIPlatformTokenCache.IsReusable(key, new DateTimeOffset(2026, 12, 8, 17, 0, 0, TimeSpan.Zero)));
        Assert.False(AIPlatformTokenCache.IsReusable(key, new DateTimeOffset(2026, 12, 8, 18, 30, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task Rewrite_keeps_unknown_members_and_mode_0600()
    {
        var cache = new AIPlatformTokenCache(_root);
        cache.EnsureDirectory();
        var path = cache.PathFor("http://localhost:7300");
        File.WriteAllText(path, Fixture("token-cache.sample.json"));

        await cache.UpdateAsync("http://localhost:7300", d =>
            AIPlatformTokenCache.SetKey(d, "home/portal2/dev", "cred_X", "aip_new", "developer",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(12)), TestContext.Current.CancellationToken);

        var doc = cache.Read("http://localhost:7300")!;
        Assert.True(doc["x-unknown-member-must-survive-rewrite"]!["keep"]!.GetValue<bool>());
        Assert.NotNull(AIPlatformTokenCache.GetKey(doc, "home/codex/dev"));
        Assert.Equal("aip_new", AIPlatformTokenCache.GetKey(doc, "home/portal2/dev")!.Key);
        Assert.Equal("mikkel.lund@tangkraft.test", doc["login"]!["username"]!.GetValue<string>());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(cache.Root));
        }
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Cache_root_honours_PKS_AI_HOME()
    {
        var previous = Environment.GetEnvironmentVariable("PKS_AI_HOME");
        try
        {
            Environment.SetEnvironmentVariable("PKS_AI_HOME", _root);
            Assert.Equal(_root, new AIPlatformTokenCache().Root);
            Assert.Equal(Path.Combine(_root, "platforms", "323a5a8f4ecbffc2.json"), new AIPlatformTokenCache().PathFor("http://localhost:7300/"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PKS_AI_HOME", previous);
        }
    }
}
