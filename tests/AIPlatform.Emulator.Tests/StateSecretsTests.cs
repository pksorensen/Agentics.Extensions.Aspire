using Microsoft.Extensions.Logging.Abstractions;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// Upstream credentials an upstream chose itself are kept in state.json sealed (spec §8.8.1: derived or stored
/// encrypted, audit): never in the file in plain, the same values after a restart, a state from before re-sealed at
/// start, and a key that does not fit stops the platform without touching the file.
/// </summary>
public sealed class StateSecretsTests
{
    private const string Upstream = "hz-upstream-chosen-key-0123456789";
    private const string Pooled = "hz-pool-member-key-9876543210";

    private static PlatformStore Store(string dir, string? key = null, bool seal = true) =>
        new(new EmulatorConfig { DataDir = dir, StateKey = key, SealState = seal }, NullLogger<PlatformStore>.Instance);

    private static void Fill(PlatformStore store)
    {
        lock (store.Gate)
        {
            store.Doc.Credentials.Add(new CredentialRecord
            {
                Id = "cred_1", Project = "p", App = "a", Stage = "dev", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                Native = new(StringComparer.Ordinal) { ["hz"] = new NativeKeyState { KeyId = "42", Secret = Upstream } },
            });
            (store.Doc.NativePools ??= new(StringComparer.Ordinal))["hz"] = [new PooledKeyRecord { Id = "7", Name = "pool-1", Secret = Pooled }];
            store.Save();
        }
    }

    private static string Raw(string dir) => File.ReadAllText(Path.Combine(dir, "state.json"));

    private static (string? Native, string Pool) Read(PlatformStore store)
    {
        lock (store.Gate)
            return (store.Doc.Credentials.Single().Native!["hz"].Secret, store.Doc.NativePools!["hz"].Single().Secret);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("an operator's state key")]
    public void Secrets_are_sealed_in_the_file_and_open_again_after_a_restart(string? key)
    {
        var dir = NewDataDir();
        Fill(Store(dir, key));
        var raw = Raw(dir);
        Assert.DoesNotContain(Upstream, raw);
        Assert.DoesNotContain(Pooled, raw);
        Assert.Contains("enc:v1:", raw);
        Assert.Contains("\"keyId\": \"42\"", raw);   // only the secret members are sealed

        Assert.Equal((Upstream, Pooled), Read(Store(dir, key)));
    }

    [Fact]
    public void Seal_off_writes_a_sealed_state_back_in_plain_for_a_rollback()
    {
        // 0.5.1 reads a sealed value as the credential itself: AIP_STATE_SEAL=off is the way back to it.
        var dir = NewDataDir();
        Fill(Store(dir, "an operator's state key"));
        Assert.DoesNotContain(Upstream, Raw(dir));
        var plain = Store(dir, "an operator's state key", seal: false);
        Assert.Equal((Upstream, Pooled), Read(plain));
        var raw = Raw(dir);
        Assert.Contains(Upstream, raw);
        Assert.Contains(Pooled, raw);
        Assert.DoesNotContain("enc:v1:", raw);
        lock (plain.Gate) plain.Save();
        Assert.DoesNotContain("enc:v1:", Raw(dir));
        // And sealed again on the next ordinary start.
        Assert.Equal((Upstream, Pooled), Read(Store(dir)));
        Assert.DoesNotContain(Upstream, Raw(dir));
    }

    [Fact]
    public void An_operators_state_key_is_stretched_and_its_key_id_reveals_no_fast_check()
    {
        // A password-like AIP_STATE_KEY: neither the key id written into every sealed value nor the AES key may be
        // one SHA-256 of it, or a copy of state.json could be brute-forced offline at hash speed.
        const string key = "sommer2026";
        var dir = NewDataDir();
        Fill(Store(dir, key));
        var raw = Raw(dir);
        var once = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        Assert.DoesNotContain("enc:v1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(once))[..8] + ":", raw);
        var kid = System.Text.RegularExpressions.Regex.Match(raw, "enc:v1:([0-9a-f]{8}):").Groups[1].Value;
        Assert.Equal(8, kid.Length);
        Assert.Equal((Upstream, Pooled), Read(Store(dir, key)));
        Assert.Throws<StateKeyException>(() => Store(dir, "sommer2025"));
    }

    [Fact]
    public void A_state_written_in_plain_is_read_and_rewritten_sealed_at_start()
    {
        var dir = NewDataDir();
        var store = Store(dir);
        Fill(store);
        // What a kit before this wrote: the same document with the values in plain.
        string plain;
        lock (store.Gate) plain = System.Text.Json.JsonSerializer.Serialize(store.Doc, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true });
        File.WriteAllText(Path.Combine(dir, "state.json"), plain);
        Assert.Contains(Upstream, Raw(dir));
        Assert.Contains(Pooled, Raw(dir));

        Assert.Equal((Upstream, Pooled), Read(Store(dir)));
        Assert.DoesNotContain(Upstream, Raw(dir));
        Assert.DoesNotContain(Pooled, Raw(dir));
        Assert.Equal((Upstream, Pooled), Read(Store(dir)));
    }

    [Fact]
    public void Setting_a_key_later_re_seals_the_state_under_it()
    {
        var dir = NewDataDir();
        Fill(Store(dir));
        var before = Raw(dir);
        Assert.Equal((Upstream, Pooled), Read(Store(dir, "configured later")));
        Assert.NotEqual(before, Raw(dir));
        // Sealed under the configured key now: the data directory alone no longer opens it.
        var dataDirOnly = Assert.Throws<StateKeyException>(() => Store(dir, "another key"));
        Assert.Contains("AIP_STATE_KEY", dataDirOnly.Message);
        Assert.Equal((Upstream, Pooled), Read(Store(dir, "configured later")));
    }

    [Fact]
    public void A_key_that_does_not_fit_stops_the_platform_and_leaves_the_file_as_it_is()
    {
        var dir = NewDataDir();
        Fill(Store(dir, "the right key"));
        var before = Raw(dir);
        var failure = Assert.Throws<StateKeyException>(() => Store(dir, "the wrong key"));
        Assert.Contains("AIP_STATE_KEY", failure.Message);
        Assert.DoesNotContain("the right key", failure.Message);
        Assert.Equal(before, Raw(dir));
        Assert.Empty(Directory.GetFiles(dir, "state.json.broken-*"));
        Assert.Equal((Upstream, Pooled), Read(Store(dir, "the right key")));
    }

    [Fact]
    public void A_sealed_value_that_was_changed_does_not_open()
    {
        var dir = NewDataDir();
        Fill(Store(dir, "k"));
        var raw = Raw(dir);
        var at = raw.IndexOf("enc:v1:", StringComparison.Ordinal) + "enc:v1:".Length + 9 + 4;
        File.WriteAllText(Path.Combine(dir, "state.json"), raw[..at] + (raw[at] == 'A' ? 'B' : 'A') + raw[(at + 1)..]);
        Assert.Throws<StateKeyException>(() => Store(dir, "k"));
    }
}
