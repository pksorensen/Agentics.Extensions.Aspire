using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Aspire.Hosting.MicrosoftTenant.Emulator;

/// <summary>
/// The emulator's sign-in page, laid out like Entra's "Pick an account" screen
/// so a demo or a recorded test shows the screen people expect.
///
/// Three things are deliberate:
/// <list type="bullet">
/// <item>No Microsoft logo, mark or wordmark anywhere. The layout is familiar;
/// the brand is the emulator's (Agentics) or the tenant's own.</item>
/// <item>"Emulated sign-in · no password" closes the box in every mode and
/// cannot be configured away — the marker that keeps the page from being
/// mistaken for, or cloned as, a real login page.</item>
/// <item>The markup contract other repositories' e2e suites drive — every
/// <c>data-testid</c>, <c>data-email</c> and <c>data-role</c>, the field
/// names, and forms without an <c>action</c> — is unchanged from the
/// earlier plain page.</item>
/// </list>
///
/// Nothing on the page names Agentics unless
/// <see cref="MicrosoftTenantBrandingSeed.ShowAgenticsBranding"/> is on — not a
/// class name, not a comment — so a tenant that turned it off can check the
/// HTML for the word and find nothing.
/// </summary>
internal static class MicrosoftTenantSignInPage
{
    private const string DefaultAccent = "#0067b8";
    private const string DefaultBackground = "#eef2f7";

    // Fluent's persona colours: dark enough for white initials on all of them.
    private static readonly string[] AvatarColors =
    [
        "#750b1c", "#a4262c", "#d13438", "#ca5010", "#986f0b", "#498205", "#0b6a0b", "#038387",
        "#005b70", "#0078d4", "#004e8c", "#4f6bed", "#5c2e91", "#8764b8", "#881798", "#c239b3",
        "#e3008c", "#8e562e", "#7a7574", "#394146",
    ];

    // The ">|" brand mark from agentics-design-system/logo/brand-mark.svg, inline
    // so the container needs no network and no static files.
    private static string BrandMark(int size, string chevron = "#18181b") =>
        $"<svg width=\"{size}\" height=\"{size}\" viewBox=\"0 0 64 64\" fill=\"none\" role=\"img\" aria-label=\"Agentics\">"
        + $"<path d=\"M17 16 L37 32 L17 48\" stroke=\"{chevron}\" stroke-width=\"9\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>"
        + "<rect x=\"43\" y=\"19\" width=\"9\" height=\"26\" rx=\"2.5\" fill=\"#f87f2e\"/></svg>";

    public static string Render(MicrosoftTenantState tenant, string clientId, string? error)
    {
        // No `action` on the forms: a form without one posts to the document's own
        // address, query included. Spelling it out from request.Path breaks as soon
        // as a proxy in front strips a path prefix — the browser then posts to an
        // address the proxy does not route.
        var application = tenant.Applications.FirstOrDefault(a =>
            string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
        var branding = tenant.Branding;
        var users = tenant.Users.OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

        var body = new StringBuilder();
        body.Append("<h1>Pick an account</h1>");
        body.Append($"<p class=\"lede\">Sign in to <strong>{Html(application?.DisplayName ?? clientId)}</strong>");
        body.Append($" — {Html(tenant.PrimaryDomain)}</p>");
        if (branding.SignInText is { } text)
            body.Append($"<p class=\"signin-text\">{Html(text)}</p>");

        if (error is not null)
            body.Append($"<p class=\"error\" role=\"alert\" data-testid=\"signin-error\">{Html(error)}</p>");

        // Past eight people the list scrolls inside the box, with tighter rows, so the box and its
        // "Emulated sign-in" line stay on screen at 1280×720.
        body.Append(users.Count > 8 ? "<ul class=\"people long\">" : "<ul class=\"people\">");
        foreach (var user in users)
        {
            var roles = user.Roles.Count == 0
                ? "No directory roles"
                : "Directory roles: " + string.Join(" · ", user.Roles);

            body.Append("<li><form method=\"post\">");
            body.Append($"<input type=\"hidden\" name=\"subject\" value=\"{Html(user.ObjectId)}\">");
            body.Append($"<button type=\"submit\" class=\"row\" data-testid=\"sign-in-as\" data-email=\"{Html(user.Email)}\" title=\"{Html(roles)}\">");
            body.Append($"<span class=\"avatar\" style=\"background:{AvatarColor(user.Email)}\" aria-hidden=\"true\">{Html(Initials(user))}</span>");
            body.Append("<span class=\"who\">");
            body.Append($"<span class=\"name\">{Html(user.DisplayName)}</span>");
            body.Append($"<span class=\"email\">{Html(user.Email)}</span>");
            if (!string.IsNullOrWhiteSpace(user.JobTitle))
                body.Append($"<span class=\"title\" data-testid=\"sign-in-as-title\">{Html(user.JobTitle)}</span>");
            body.Append("</span>");
            body.Append($"<span class=\"more\" aria-hidden=\"true\">&#8942;</span>");
            body.Append($"<span class=\"sr\">{Html(roles)}</span>");
            body.Append("</button></form></li>");
        }

        if (tenant.AllowUnknownUsers)
            AppendAnotherAccount(body, tenant, keepOpen: error is not null || users.Count == 0);

        body.Append("</ul>");

        return Page(tenant, "Sign in", body.ToString());
    }

    public static string SignedOut(MicrosoftTenantState tenant) =>
        Page(tenant, "Signed out", "<h1>You signed out of your account</h1>"
            + "<p class=\"lede\">It's a good idea to close all browser windows.</p>");

    private static void AppendAnotherAccount(StringBuilder body, MicrosoftTenantState tenant, bool keepOpen)
    {
        // Rendered open, then closed by the script at the bottom of the page —
        // unless a browser is under automation (navigator.webdriver). The e2e
        // suites that sign in as a newcomer fill `other-email` straight away,
        // without opening anything first, and a closed <details> would leave
        // them waiting for an input that is never visible.
        body.Append($"<li><details class=\"another\" open{(keepOpen ? " data-keep-open" : "")}>");
        body.Append("<summary class=\"row\" data-testid=\"use-another-account\">");
        body.Append("<span class=\"avatar plus\" aria-hidden=\"true\">"
                  + "<svg width=\"22\" height=\"22\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.4\">"
                  + "<circle cx=\"12\" cy=\"12\" r=\"9.5\"/><path d=\"M12 7.5v9M7.5 12h9\" stroke-linecap=\"round\"/></svg></span>");
        body.Append("<span class=\"who\"><span class=\"name\">Use another account</span></span>");
        body.Append("</summary>");

        body.Append("<form method=\"post\" class=\"other\" data-testid=\"sign-in-other\">");
        body.Append("<p class=\"hint\">An address that is not in the directory yet signs in as a new person with a stable "
                  + "object id, so returning as the same address returns as the same identity.</p>");
        body.Append("<input type=\"email\" name=\"email\" data-testid=\"other-email\" required aria-label=\"Email\" "
                  + $"placeholder=\"someone@{Html(tenant.PrimaryDomain)}\">");
        body.Append("<input type=\"text\" name=\"displayName\" data-testid=\"other-name\" aria-label=\"Name\" placeholder=\"Name (optional)\">");

        var roles = tenant.KnownRoles;
        if (roles.Count > 0)
        {
            body.Append("<fieldset><legend>Directory roles</legend>");
            foreach (var role in roles)
                body.Append($"<label class=\"role\"><input type=\"checkbox\" name=\"roles\" value=\"{Html(role)}\" "
                          + $"data-testid=\"other-role\" data-role=\"{Html(role)}\"> {Html(role)}</label>");
            body.Append("</fieldset>");
        }

        body.Append("<div class=\"actions\"><button type=\"submit\" class=\"primary\" data-testid=\"sign-in-other-submit\">Sign in</button></div>");
        body.Append("</form></details></li>");
    }

    private static string Page(MicrosoftTenantState tenant, string title, string content)
    {
        var branding = tenant.Branding;
        var accent = MicrosoftTenantBrandingSeed.IsSafeColor(branding.AccentColor) ? branding.AccentColor!.Trim() : DefaultAccent;
        var background = MicrosoftTenantBrandingSeed.IsSafeColor(branding.BackgroundColor) ? branding.BackgroundColor!.Trim() : DefaultBackground;
        var backgroundImage = MicrosoftTenantBrandingSeed.IsSafeImageDataUri(branding.BackgroundImageDataUri)
            ? $" url(\"{branding.BackgroundImageDataUri}\") center / cover no-repeat"
            : "";
        var ringed = branding.AccentColor is not null;
        // Grey footer text reads on the default light background. On a dark
        // background colour (an image is expected to match it) the text turns
        // light; on an image over a light or unknown colour it sits on a pill.
        var footOnDark = IsDark(background);
        var footOnPill = !footOnDark && backgroundImage.Length > 0;

        string header;
        if (MicrosoftTenantBrandingSeed.IsSafeImageDataUri(branding.LogoDataUri))
            header = $"<div class=\"banner\"><img class=\"logo\" src=\"{branding.LogoDataUri}\" alt=\"{Html(tenant.PrimaryDomain)}\"></div>";
        else if (branding.ShowAgenticsBranding)
            header = $"<div class=\"banner\">{BrandMark(28)}<span class=\"product\">Entra ID Emulator</span></div>";
        else
            header = "";

        var footer = branding.ShowAgenticsBranding
            ? $"<footer class=\"foot{(footOnDark ? " on-dark" : footOnPill ? " pill" : "")}\">"
              + $"<span class=\"foot-mark\">{BrandMark(14, footOnDark ? "#ededef" : "#18181b")} Agentics</span>"
              + "<span class=\"dot\">·</span><span>Entra ID Emulator</span>"
              + $"<span class=\"dot\">·</span><span title=\"Tenant {Html(tenant.TenantId)}\">{Html(tenant.PrimaryDomain)}</span>"
              + "<span class=\"dot\">·</span><a href=\"https://agentics.dk\" rel=\"noopener\">agentics.dk</a>"
              + "</footer>"
            : "";

        return $$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="robots" content="noindex,nofollow">
        <title>{{Html(title)}} — Entra ID Emulator</title>
        <style>
          :root { color-scheme: light; --accent: {{accent}}; --ink: #1b1b1b; --muted: #616161; }
          * { box-sizing: border-box; }
          body { margin: 0; min-height: 100vh; color: var(--ink); background: {{background}}{{backgroundImage}};
            font: 15px/1.4 "Segoe UI", "Segoe UI Web (West European)", -apple-system, BlinkMacSystemFont, Roboto, "Helvetica Neue", system-ui, sans-serif;
            display: flex; flex-direction: column; align-items: center; justify-content: center; padding: 28px 16px; }
          a { color: var(--accent); text-decoration: none; }
          a:hover { text-decoration: underline; }
          .box { width: 100%; max-width: 440px; background: #fff; padding: 44px; border-radius: 0;
            box-shadow: 0 2px 6px rgba(0, 0, 0, .2); min-height: 338px; }
          .banner { display: flex; align-items: center; gap: 10px; min-height: 28px; margin-bottom: 16px; }
          .banner .logo { display: block; max-height: 36px; max-width: 100%; }
          .banner .product { font-size: 15px; font-weight: 600; color: #3b3b3b; letter-spacing: .1px; }
          h1 { font-size: 24px; line-height: 28px; font-weight: 600; margin: 0 0 4px; }
          .lede { text-wrap: pretty; margin: 0 0 16px; font-size: 13px; color: var(--muted); }
          .lede strong { font-weight: 600; color: #3b3b3b; }
          .signin-text { margin: -6px 0 16px; font-size: 15px; }
          .error { margin: 0 0 12px; color: #e81123; font-size: 15px; }
          ul.people { list-style: none; margin: 0 -44px; padding: 0; }
          ul.people form { margin: 0; }
          ul.people.long { max-height: max(240px, calc(100vh - 380px)); overflow-y: auto; overscroll-behavior: contain;
            border-top: 1px solid #ececec; border-bottom: 1px solid #ececec; }
          ul.people.long .row { padding-top: 6px; padding-bottom: 6px; }
          ul.people.long .avatar { width: 40px; height: 40px; font-size: 15px; }
          .row { display: flex; align-items: center; gap: 12px; width: 100%; padding: 8px 44px; margin: 0;
            border: 0; background: transparent; color: inherit; font: inherit; text-align: left; cursor: pointer; }
          .row:hover, .row:focus-visible { background: rgba(0, 0, 0, .06); outline: none; }
          .row:focus-visible { box-shadow: inset 0 0 0 1px #000; }
          .avatar { flex: none; width: 48px; height: 48px; border-radius: 50%; display: grid; place-items: center;
            color: #fff; font-size: 17px; font-weight: 600; letter-spacing: .3px;
            box-shadow: {{(ringed ? "0 0 0 2px #fff, 0 0 0 3.5px var(--accent)" : "none")}}; }
          .row:hover .avatar { box-shadow: 0 0 0 2px #fff, 0 0 0 3.5px var(--accent); }
          .avatar.plus { background: transparent; color: var(--ink); box-shadow: none; }
          .row:hover .avatar.plus { box-shadow: none; }
          .who { flex: 1; min-width: 0; display: grid; }
          .who > span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
          .name { font-size: 15px; color: var(--ink); }
          .email { font-size: 13px; color: var(--muted); }
          .title { font-size: 12px; color: #8a8a8a; }
          .more { flex: none; width: 24px; text-align: center; color: #8a8a8a; font-size: 18px; opacity: 0; }
          .row:hover .more { opacity: 1; }
          .sr { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; }
          details.another > summary { list-style: none; }
          details.another > summary::-webkit-details-marker { display: none; }
          .other { padding: 4px 44px 8px; display: grid; gap: 12px; }
          .other .hint { margin: 0; font-size: 13px; color: var(--muted); }
          .other input[type=email], .other input[type=text] { width: 100%; font: inherit; font-size: 15px; padding: 6px 0;
            border: 0; border-bottom: 1px solid rgba(0, 0, 0, .6); border-radius: 0; background: transparent; color: inherit; outline: none; }
          .other input[type=email]:focus, .other input[type=text]:focus { border-bottom: 2px solid var(--accent); padding-bottom: 5px; }
          fieldset { border: 0; margin: 4px 0 0; padding: 0; display: grid; gap: 6px; }
          legend { font-size: 13px; color: var(--muted); padding: 0; margin-bottom: 6px; }
          label.role { display: flex; align-items: center; gap: 8px; font-size: 14px; }
          label.role input { accent-color: var(--accent); width: 16px; height: 16px; margin: 0; }
          .actions { display: flex; justify-content: flex-end; margin-top: 8px; }
          .primary { min-width: 108px; min-height: 32px; padding: 4px 12px; border: 1px solid var(--accent); border-radius: 0;
            background: var(--accent); color: #fff; font: inherit; font-size: 15px; cursor: pointer; }
          .primary:hover { filter: brightness(.9); }
          .safety { margin: 28px 0 0; padding-top: 14px; border-top: 1px solid #e6e6e6; font-size: 12px; color: #6b6b6b;
            display: flex; flex-wrap: wrap; gap: 2px 8px; justify-content: space-between; }
          .safety strong { font-weight: 600; color: #3b3b3b; }
          .foot { margin-top: 20px; display: flex; flex-wrap: wrap; align-items: center; justify-content: center; gap: 4px 8px;
            font-size: 12px; color: #5b6573; }
          .foot.pill { background: rgba(255, 255, 255, .88); padding: 5px 14px; border-radius: 999px; }
          .foot a { color: inherit; }
          .foot-mark { display: inline-flex; align-items: center; gap: 5px; font-weight: 600; color: #3b3b3b; }
          .foot.on-dark { color: rgba(255, 255, 255, .72); }
          .foot.on-dark .foot-mark { color: #fff; }
          .foot .dot { opacity: .6; }
          @media (max-width: 600px) {
            body { padding: 0; justify-content: flex-start; background: #fff; }
            .box { box-shadow: none; padding: 24px; }
            ul.people { margin: 0 -24px; }
            .row, .other { padding-left: 24px; padding-right: 24px; }
            .foot { margin: 8px 0 20px; }
          }
        </style></head>
        <body>
        <main class="box">
        {{header}}
        {{content}}
        <p class="safety" data-testid="emulated-signin"><strong>Emulated sign-in · no password</strong><span>No MFA, no consent — local development only.</span></p>
        </main>
        {{footer}}
        <script>
          (function () {
            var another = document.querySelector('details.another');
            if (!another || navigator.webdriver || another.hasAttribute('data-keep-open')) return;
            another.open = false;
            another.addEventListener('toggle', function () {
              if (another.open) { var email = another.querySelector('input[type=email]'); if (email) email.focus(); }
            });
          })();
        </script>
        </body></html>
        """;
    }

    private static bool IsDark(string color)
    {
        var hex = color.TrimStart('#');
        if (!color.StartsWith('#') || (hex.Length != 3 && hex.Length != 6)) return false;
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}"));
        if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return false;
        var luminance = 0.2126 * ((rgb >> 16) & 255) + 0.7152 * ((rgb >> 8) & 255) + 0.0722 * (rgb & 255);
        return luminance < 128;
    }

    private static string Initials(MicrosoftTenantUser user)
    {
        var words = user.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(w => char.IsLetterOrDigit(w[0]))
            .ToArray();
        var initials = words.Length switch
        {
            0 => user.Email[..1],
            1 => words[0][..1],
            _ => $"{words[0][0]}{words[^1][0]}",
        };
        return initials.ToUpperInvariant();
    }

    // Deterministic per person: the same address gets the same colour on every
    // run and in every tenant, so a recorded demo does not reshuffle.
    private static string AvatarColor(string email) =>
        AvatarColors[SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()))[0] % AvatarColors.Length];

    private static string Html(string value) => WebUtility.HtmlEncode(value);
}
