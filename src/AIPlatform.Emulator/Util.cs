using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator;

internal static partial class Ids
{
    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*(@[0-9]{4}-[0-9]{2})?$")]
    private static partial Regex ModelPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]*$")]
    private static partial Regex ContextKeyPattern();

    /// <summary>Project, app and stage ids (spec §5.4).</summary>
    public static bool IsId(string? value) => value is not null && IdPattern().IsMatch(value);

    /// <summary>Model roles and platform-model names (spec §5.4).</summary>
    public static bool IsModelName(string? value) => value is not null && ModelPattern().IsMatch(value);

    /// <summary>Caller-context keys (spec §9.5).</summary>
    public static bool IsContextKey(string? value) => value is not null && ContextKeyPattern().IsMatch(value);

    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    public static string Random(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>The deterministic subject of a fictional person: the first 16 bytes of
    /// SHA-256(lower-case username), hex in byte order, grouped like a GUID (contracts C§3.5).</summary>
    public static string SubjectOf(string username)
    {
        var hex = Sha256Hex(username.ToLowerInvariant())[..32];
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }

    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>A 26-character ULID: 48-bit millisecond time, 80 random bits.</summary>
    public static string Ulid()
    {
        Span<byte> bytes = stackalloc byte[16];
        var ms = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 0; i < 6; i++) bytes[i] = (byte)(ms >> (8 * (5 - i)));
        RandomNumberGenerator.Fill(bytes[6..]);
        var value = new System.Numerics.BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        var chars = new char[26];
        for (var i = 25; i >= 0; i--)
        {
            chars[i] = Crockford[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }

    private const string UserCodeAlphabet = "BCDFGHJKLMNPQRSTVWXZ";

    /// <summary><c>XXXX-XXXX</c> from a vowel-free alphabet (RFC 8628 §6.1).</summary>
    public static string UserCode()
    {
        var chars = new char[8];
        for (var i = 0; i < 8; i++) chars[i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        return new string(chars, 0, 4) + "-" + new string(chars, 4, 4);
    }

    /// <summary>Normalises what a person typed: upper case, separators dropped, re-hyphenated.</summary>
    public static string NormaliseUserCode(string? value)
    {
        var s = new string((value ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        return s.Length == 8 ? s[..4] + "-" + s[4..] : s;
    }

    /// <summary>The display-name slug rule, contracts C§4.2.</summary>
    public static string? Slug(string? displayName)
    {
        if (displayName is null) return null;
        var s = displayName.Trim().ToLowerInvariant()
            .Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa").Replace("ß", "ss");
        s = new string(s.Normalize(NormalizationForm.FormKD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        var sb = new StringBuilder();
        var dash = false;
        foreach (var c in s)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(c); dash = false; }
            else if (!dash) { sb.Append('-'); dash = true; }
        }
        var result = sb.ToString().Trim('-');
        if (result.Length > 63) result = result[..63].Trim('-');
        return result.Length == 0 ? null : result;
    }
}

internal static class Time
{
    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string? Iso(DateTimeOffset? t) => t is null ? null : Iso(t.Value);

    public static DateTimeOffset MonthStart(DateTimeOffset now) => new(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A date (<c>2026-12-01</c>) or a timestamp; dates are UTC midnight.</summary>
    public static bool TryParse(string? value, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            result = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            return true;
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);
    }
}

internal static class Wire
{
    /// <summary>camelCase, explicit nulls (the spec's shapes carry them), readable æøå.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}

/// <summary>Geography tokens and zones (spec §12.1, contracts C§3.6).</summary>
internal static class Geo
{
    private static readonly HashSet<string> Eu = new(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", "HU", "IE", "IT", "LV",
        "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE",
    };

    private static readonly HashSet<string> EeaExtra = new(StringComparer.OrdinalIgnoreCase) { "IS", "LI", "NO" };

    public const string Unknown = "unknown";

    /// <summary>A model's or a served geography as Draft 3 publishes it (spec §12.1 [D9.6-6]): <c>global</c>, which
    /// Draft 2 also used as a model's geography, is <c>unknown</c>; tokens are de-duplicated case-insensitively.</summary>
    public static List<string> Normalise(IEnumerable<string> geography) =>
        geography.Select(g => string.Equals(g, "global", StringComparison.OrdinalIgnoreCase) ? Unknown : g)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A recorded served geography (comma-joined) as Draft 3 publishes it: a row written before Draft 3
    /// may hold <c>global</c>, which reads as <c>unknown</c>.</summary>
    public static string Served(string geography) =>
        string.IsNullOrEmpty(geography) ? geography : string.Join(",", Normalise(geography.Split(',')));

    /// <summary>Whether one geography token lies within one boundary token. <c>unknown</c> (and a Draft 2
    /// <c>global</c> geography) is within no geography but <c>global</c>, as is <c>local</c> apart from itself.</summary>
    public static bool TokenWithin(string geo, string boundary)
    {
        if (string.Equals(boundary, "global", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(geo, "global", StringComparison.OrdinalIgnoreCase) || string.Equals(geo, Unknown, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(geo, boundary, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(geo, "local", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(boundary, "EU", StringComparison.OrdinalIgnoreCase)) return Eu.Contains(geo);
        if (string.Equals(boundary, "EEA", StringComparison.OrdinalIgnoreCase))
            return Eu.Contains(geo) || EeaExtra.Contains(geo) || string.Equals(geo, "EU", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    /// <summary>A set A is within B if every member of A is a member of B or of a zone in B.</summary>
    public static bool Within(IEnumerable<string> geography, IReadOnlyCollection<string> boundary) =>
        geography.All(g => boundary.Any(b => TokenWithin(g, b)));

    private static readonly string[] AttestationOrder = ["local", "declared", "discovered", "contractual"];

    public static bool MeetsFloor(string attestation, string floor)
    {
        var a = Array.IndexOf(AttestationOrder, attestation);
        var f = Array.IndexOf(AttestationOrder, floor);
        return f < 0 || a >= f;
    }
}
