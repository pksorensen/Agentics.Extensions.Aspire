using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Fabric.Emulator.Api;

/// <summary>
/// The portal's pages and sign-in. With a tenant attached, people sign in through it (OpenID Connect code
/// flow, confidential client) and the portal acts with their workspace roles; without one it is open.
/// </summary>
public static class Portal
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/signin", SignInStart);
        app.MapGet("/signin/callback", SignInCallback);
        app.MapGet("/signout", (HttpContext http, Sessions sessions) => { sessions.SignOut(http); return Results.Redirect("/signin"); });

        // The single-page portal: its routes are the service's own paths, so a dataset's webUrl opens it.
        foreach (var route in new[] { "/", "/home", "/groups/{**rest}" })
            app.MapGet(route, Index);
    }

    private static IResult Index(HttpContext http, EmulatorConfig config, Sessions sessions, IWebHostEnvironment env)
    {
        if (config.SignIn is not null && sessions.Current(http) is null)
            return Results.Redirect("/signin?returnTo=" + Uri.EscapeDataString(http.Request.Path + http.Request.QueryString));
        return Results.File(env.WebRootFileProvider.GetFileInfo("index.html").CreateReadStream(), "text/html; charset=utf-8");
    }

    private static string PublicUrl(HttpContext http, EmulatorConfig config) => config.PublicUrl ?? $"{http.Request.Scheme}://{http.Request.Host}";

    private static string RedirectUri(HttpContext http, EmulatorConfig config) => $"{PublicUrl(http, config)}/signin/callback";

    private static string SafeReturn(string? returnTo) =>
        !string.IsNullOrEmpty(returnTo) && returnTo.StartsWith('/') && !returnTo.StartsWith("//") ? returnTo : "/";

    private static IResult SignInStart(HttpContext http, EmulatorConfig config, Sessions sessions, string? returnTo)
    {
        returnTo = SafeReturn(returnTo);
        if (config.SignIn is not { } signIn)
            return Results.Content(Page(config, "Open emulator", "No tenant is attached, so the portal is open and everyone is an admin. Attach one with <code>WithTenant</code> to sign in as the tenant's people.", $"<a class=\"btn\" href=\"{WebUtility.HtmlEncode(returnTo)}\">Continue</a>"), "text/html; charset=utf-8");

        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        sessions.Pending[state] = (nonce, returnTo, DateTimeOffset.UtcNow.AddMinutes(10));
        var url = $"{signIn.Authority}/oauth2/v2.0/authorize?client_id={Uri.EscapeDataString(signIn.ClientId)}"
            + $"&response_type=code&response_mode=query&scope={Uri.EscapeDataString("openid profile email")}"
            + $"&redirect_uri={Uri.EscapeDataString(RedirectUri(http, config))}&state={state}&nonce={nonce}&prompt=select_account";
        return Results.Redirect(url);
    }

    private static async Task<IResult> SignInCallback(HttpContext http, EmulatorConfig config, Sessions sessions,
        IHttpClientFactory clients, ILoggerFactory logs, string? code, string? state, string? error, string? error_description)
    {
        if (config.SignIn is not { } signIn) return Results.Redirect("/");
        if (error is not null)
            return Results.Content(Page(config, "Sign-in failed", $"The tenant refused the sign-in: {WebUtility.HtmlEncode(error_description ?? error)}", "<a class=\"btn\" href=\"/signin\">Try again</a>"), "text/html; charset=utf-8", statusCode: 400);
        if (state is null || !sessions.Pending.TryRemove(state, out var pending) || pending.Expires < DateTimeOffset.UtcNow || code is null)
            return Results.Redirect("/signin");

        // Redeemed server-side over the backchannel, so the id_token is taken as issued.
        using var response = await clients.CreateClient(TokenValidator.ClientName).PostAsync($"{config.BackchannelAuthority}/oauth2/v2.0/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri(http, config),
                ["client_id"] = signIn.ClientId,
                ["client_secret"] = signIn.ClientSecret,
                ["scope"] = "openid profile email",
            }));
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        if (!response.IsSuccessStatusCode || (string?)body?["id_token"] is not { } idToken)
        {
            logs.CreateLogger("Fabric.Emulator.SignIn").LogWarning("Token exchange failed: {Status} {Body}", (int)response.StatusCode, body?.ToJsonString());
            return Results.Content(Page(config, "Sign-in failed", "The tenant did not issue a token. See the emulator's log.", "<a class=\"btn\" href=\"/signin\">Try again</a>"), "text/html; charset=utf-8", statusCode: 502);
        }
        var claims = JsonNode.Parse(TokenValidator.B64Decode(idToken.Split('.')[1]))!.AsObject();
        if ((string?)claims["nonce"] is { } nonce && nonce != pending.Nonce) return Results.Redirect("/signin");
        var oid = (string?)claims["oid"] ?? (string?)claims["sub"] ?? "";
        var upn = (string?)claims["preferred_username"] ?? (string?)claims["email"];
        sessions.SignIn(http, new Caller(oid, upn, null, (string?)claims["name"] ?? upn ?? oid));
        return Results.Redirect(pending.ReturnTo);
    }

    private static string Page(EmulatorConfig config, string title, string message, string action) => $$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><title>{{title}} · Fabric emulator</title>
        <style>
          body{margin:0;font-family:"Segoe UI",system-ui,sans-serif;background:#f5f5f5;color:#242424;display:grid;place-items:center;min-height:100vh}
          .card{background:#fff;border-radius:8px;box-shadow:0 2px 10px rgba(0,0,0,.08);padding:32px 36px;width:380px}
          h1{font-size:20px;margin:0 0 8px} p{color:#616161;font-size:14px;line-height:1.5;margin:0 0 20px}
          .btn{display:inline-block;padding:8px 16px;border-radius:4px;background:#117865;color:#fff;text-decoration:none;font-size:14px}
          .tag{display:inline-block;font-size:11px;letter-spacing:.04em;text-transform:uppercase;color:#117865;background:#e0f2ef;border-radius:3px;padding:2px 6px;margin-bottom:12px}
        </style></head>
        <body><div class="card"><span class="tag">{{WebUtility.HtmlEncode(config.Banner ?? "Fabric emulator")}}</span><h1>{{title}}</h1><p>{{message}}</p>{{action}}</div></body></html>
        """;
}
