using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Aspire.Hosting.AI;

/// <summary>Identifier rules shared with <c>pks ai</c> and the portal (contracts C§4.2, spec §5.4).</summary>
internal static partial class AIPlatformIds
{
    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*(@[0-9]{4}-[0-9]{2})?$")]
    private static partial Regex RolePattern();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlug();

    public static bool IsValidId(string value) => IdPattern().IsMatch(value);

    public static bool IsValidRole(string value) => RolePattern().IsMatch(value);

    /// <summary>displayName → project or app id. Returns null when nothing usable is left.</summary>
    public static string? Slug(string displayName)
    {
        var s = displayName.Trim().ToLowerInvariant();
        s = s.Replace("æ", "ae").Replace("ø", "oe").Replace("å", "aa").Replace("ß", "ss");
        var decomposed = s.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        s = NonSlug().Replace(sb.ToString(), "-").Trim('-');
        if (s.Length > 63) s = s[..63].Trim('-');
        return s.Length == 0 || !IsValidId(s) ? null : s;
    }

    /// <summary><c>{ROLE}</c> of spec §15.1: upper-cased, every non-alphanumeric character → <c>_</c>.</summary>
    public static string EncodeVariablePart(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ToUpperInvariant())
            sb.Append(c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') ? c : '_');
        return sb.ToString();
    }
}
