using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Aspire.Hosting.MicrosoftTenant.Emulator;

/// <summary>
/// CORS on the endpoints a single-page app calls from the browser, as Entra serves them: the OpenID
/// metadata, the key set and the token endpoint. An SPA registration (a public client) redeems its
/// code with PKCE straight from the page, which only works when the token endpoint answers
/// cross-origin. Any origin is echoed and credentials are never allowed; the sign-in page itself is
/// a navigation, not a fetch, and gets no CORS headers.
/// </summary>
public static class MicrosoftTenantBrowserAccess
{
    private static bool Covered(PathString path)
    {
        var p = path.Value ?? "";
        return p.EndsWith("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/.well-known/openid-configuration", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/discovery/v2.0/keys", StringComparison.OrdinalIgnoreCase);
    }

    public static IApplicationBuilder UseMicrosoftTenantBrowserAccess(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length == 0 || !Covered(context.Request.Path))
            {
                await next(context);
                return;
            }
            context.Response.Headers.Vary = "Origin";
            context.Response.Headers.AccessControlAllowOrigin = origin;
            if (HttpMethods.IsOptions(context.Request.Method) && context.Request.Headers.ContainsKey("Access-Control-Request-Method"))
            {
                context.Response.Headers.AccessControlAllowMethods = "GET, POST";
                context.Response.Headers.AccessControlAllowHeaders = "content-type, accept";
                context.Response.Headers.AccessControlMaxAge = "600";
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            await next(context);
        });
}
