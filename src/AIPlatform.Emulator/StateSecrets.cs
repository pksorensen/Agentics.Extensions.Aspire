using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AIPlatform.Emulator;

/// <summary>
/// Seals the upstream credentials the platform keeps in <c>state.json</c> (spec §8.8.1: an upstream credential kept
/// per platform key is derived or stored encrypted, <i>audit</i>): <see cref="NativeKeyState.Secret"/> and
/// <see cref="PooledKeyRecord.Secret"/>, the values an upstream chose itself. In memory they stay plain; only the
/// file holds <c>enc:v1:{kid}:{base64(nonce|ciphertext|tag)}</c>, AES-256-GCM.
/// <para>
/// The key is <c>AIP_STATE_KEY</c> when set: any secret string (an Aspire secret parameter, best 32 random bytes),
/// stretched with PBKDF2-HMAC-SHA256 (<see cref="Iterations"/>) so that a copy of <c>state.json</c> cannot be tried
/// against guesses at hash speed; the key id in each sealed value comes from the stretched key, not the string.
/// Without it, a key derived from the data directory's <c>upstream-secret</c> file: that protects a copied or backed-up
/// <c>state.json</c>, not a copied data directory. Values sealed under the other key, and plain values of a state
/// written before this existed, are read and written back sealed under the current key at start. A sealed value no
/// known key opens stops the platform (<see cref="StateKeyException"/>): it is never dropped, and the state file is
/// left as it is.
/// </para>
/// <para>
/// Releases up to 0.5.1 read a sealed value as the credential itself, so a state sealed here is not safe to roll back
/// to them. <c>AIP_STATE_SEAL=off</c> is the way back: the platform still opens sealed values, writes them in plain
/// at start, and keeps them plain; start it once like that, stop it, then roll back.
/// </para>
/// </summary>
public sealed class StateSecrets
{
    public const string KeyVariable = "AIP_STATE_KEY";
    /// <summary><c>off</c>: write the secrets in plain (and unseal a sealed state at start), for a rollback.</summary>
    public const string SealVariable = "AIP_STATE_SEAL";
    private const string Prefix = "enc:v1:";

    /// <summary>PBKDF2-HMAC-SHA256 iterations for <c>AIP_STATE_KEY</c> (OWASP 2023's figure); run once at start.</summary>
    public const int Iterations = 600_000;
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("ai-platform state secrets v1 / AIP_STATE_KEY");

    private readonly (string Kid, byte[] Key) _current;
    private readonly Dictionary<string, byte[]> _known = new(StringComparer.Ordinal);

    private readonly bool _seal;

    public StateSecrets(string? configuredKey, byte[] upstreamSecret, bool seal = true)
    {
        _seal = seal;
        var fallback = HKDF.DeriveKey(HashAlgorithmName.SHA256, upstreamSecret, 32, info: Encoding.UTF8.GetBytes("ai-platform state secrets v1"));
        _known[Kid(fallback)] = fallback;
        if (configuredKey is { Length: > 0 })
        {
            var stretched = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(configuredKey), Salt, Iterations, HashAlgorithmName.SHA256, 64);
            var configured = stretched[..32];
            var kid = Kid(stretched[32..]);
            _known[kid] = configured;
            _current = (kid, configured);
        }
        else _current = (Kid(fallback), fallback);
    }

    /// <summary>The key came from <c>AIP_STATE_KEY</c>, not from the data directory.</summary>
    public bool Configured => _known.Count == 2;

    /// <summary>Something read was not sealed under the current key (plain, or the other key): write the state back.</summary>
    public bool NeedsRewrite { get; private set; }

    private static string Kid(byte[] key) => Convert.ToHexStringLower(SHA256.HashData(key))[..8];

    public string Seal(string plain)
    {
        if (!_seal) return plain;
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var sealedBytes = new byte[12 + data.Length + 16];
        nonce.CopyTo(sealedBytes, 0);
        using var aes = new AesGcm(_current.Key, 16);
        aes.Encrypt(nonce, data, sealedBytes.AsSpan(12, data.Length), sealedBytes.AsSpan(12 + data.Length, 16), Encoding.UTF8.GetBytes(_current.Kid));
        return Prefix + _current.Kid + ":" + Convert.ToBase64String(sealedBytes);
    }

    public string Open(string stored)
    {
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            if (stored.Length > 0 && _seal) NeedsRewrite = true;   // a value from before the state was sealed
            return stored;
        }
        var rest = stored[Prefix.Length..];
        var colon = rest.IndexOf(':');
        if (colon < 0) throw new StateKeyException("A sealed value in state.json is malformed.");
        var kid = rest[..colon];
        if (!_known.TryGetValue(kid, out var key))
            throw new StateKeyException(
                $"state.json holds upstream credentials sealed under a key that is not available (key id {kid}). Set {KeyVariable} to the key the state was written with; the file is left as it is.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(rest[(colon + 1)..]); }
        catch (FormatException) { throw new StateKeyException("A sealed value in state.json is malformed."); }
        if (bytes.Length < 28) throw new StateKeyException("A sealed value in state.json is malformed.");
        var plain = new byte[bytes.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(12, plain.Length), bytes.AsSpan(12 + plain.Length, 16), plain, Encoding.UTF8.GetBytes(kid));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new StateKeyException($"A sealed value in state.json does not open under key id {kid}: the file was changed or the key is wrong. The file is left as it is.");
        }
        if (kid != _current.Kid || !_seal) NeedsRewrite = true;
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>Serializer options for <c>state.json</c> that seal the secret members with this instance.</summary>
    public JsonSerializerOptions Options(JsonSerializerOptions baseOptions)
    {
        var converter = new SealedConverter(this);
        var resolver = (baseOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(info =>
        {
            if (info.Type != typeof(NativeKeyState) && info.Type != typeof(PooledKeyRecord)) return;
            foreach (var property in info.Properties)
                if (property.Name.Equals(nameof(NativeKeyState.Secret), StringComparison.OrdinalIgnoreCase) && property.PropertyType == typeof(string))
                    property.CustomConverter = converter;
        });
        return new JsonSerializerOptions(baseOptions) { TypeInfoResolver = resolver };
    }

    private sealed class SealedConverter(StateSecrets secrets) : JsonConverter<string>
    {
        public override bool HandleNull => false;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? null : secrets.Open(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            // An empty value is no secret (a pool member not yet issued): left as it is.
            writer.WriteStringValue(value.Length == 0 ? value : secrets.Seal(value));
    }
}

/// <summary>The state cannot be read with the keys at hand. Not a <see cref="JsonException"/>: the state file is never
/// moved aside for this.</summary>
public sealed class StateKeyException(string message) : InvalidOperationException(message);
