using System.Text.RegularExpressions;

namespace Aspire.Hosting.MicrosoftTenant;

/// <summary>
/// The tenant's own look on the emulated sign-in page — the counterpart of
/// Entra's "company branding". Set it with
/// <see cref="MicrosoftTenantHostingExtensions.WithCompanyBranding"/>.
///
/// Files are read when the AppHost model is built and travel to the container
/// inlined as data URIs, so the emulator never needs the AppHost's file system
/// or the network. Keep them small: the whole branding document rides in one
/// environment variable.
/// </summary>
public sealed class MicrosoftTenantCompanyBranding
{
    /// <summary>
    /// Path to an <c>.svg</c>, <c>.png</c>, <c>.jpg</c>, <c>.gif</c> or
    /// <c>.webp</c> file, relative to the AppHost directory (or absolute). It
    /// replaces the brand mark at the top of the sign-in box. Shown at most
    /// 36px tall, as Entra shows a banner logo.
    /// </summary>
    public string? Logo { get; set; }

    /// <summary>
    /// The accent colour for the primary button, links and the avatar ring — a
    /// CSS colour such as <c>#081632</c>, <c>rgb(8 22 50)</c> or <c>navy</c>.
    /// </summary>
    public string? AccentColor { get; set; }

    /// <summary>The page background behind the sign-in box, as a CSS colour.</summary>
    public string? BackgroundColor { get; set; }

    /// <summary>
    /// Optional path to a background image (same formats and resolution as
    /// <see cref="Logo"/>), drawn to cover the page behind the box.
    /// </summary>
    public string? BackgroundImage { get; set; }

    /// <summary>An optional line of text under the heading, such as a welcome or a
    /// "use your work account" hint. Plain text; it is HTML-encoded.</summary>
    public string? SignInText { get; set; }
}

/// <summary>
/// What the emulator container receives about branding, as
/// <c>MICROSOFT_TENANT_BRANDING_JSON</c>. Images are already data URIs.
/// </summary>
public sealed record MicrosoftTenantBrandingSeed(
    bool ShowAgenticsBranding = true,
    string? LogoDataUri = null,
    string? AccentColor = null,
    string? BackgroundColor = null,
    string? BackgroundImageDataUri = null,
    string? SignInText = null)
{
    /// <summary>The look of a tenant that configured nothing.</summary>
    public static MicrosoftTenantBrandingSeed Default { get; } = new();

    // A colour lands inside a <style> block, so it is limited to the characters
    // a hex value, a name or an rgb()/hsl()/oklch() call can contain — enough to
    // rule out a closing brace, a semicolon or a tag.
    private static readonly Regex SafeColor = new(@"^(#[0-9a-fA-F]{3,8}|[a-zA-Z]+|[a-zA-Z]+\([0-9a-zA-Z.,%/\s+-]*\))$",
        RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="value"/> is a colour this page will write into its CSS.</summary>
    public static bool IsSafeColor(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && SafeColor.IsMatch(value.Trim());

    /// <summary>Only data URIs for raster or SVG images are ever written into the page.</summary>
    public static bool IsSafeImageDataUri(string? value) =>
        value is not null
        && Regex.IsMatch(value, @"^data:image/(svg\+xml|png|jpeg|gif|webp);base64,[A-Za-z0-9+/=]+$", RegexOptions.CultureInvariant);
}
