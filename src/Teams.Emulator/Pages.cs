using System.Net;

namespace Teams.Emulator;

/// <summary>The two pages rendered on the server: local sign-in (no tenant attached) and an error.</summary>
internal static class Pages
{
    private const string Style = """
        <style>
          body{margin:0;font-family:system-ui,-apple-system,"Segoe UI",sans-serif;background:#f3f2f7;color:#242424;display:grid;place-items:center;min-height:100vh}
          .card{background:#fff;border-radius:10px;box-shadow:0 2px 12px rgba(0,0,0,.08);padding:32px 36px;width:340px}
          h1{font-size:20px;margin:0 0 4px} p{color:#616161;font-size:14px;margin:0 0 20px}
          label{display:block;font-size:13px;margin:12px 0 4px} input{width:100%;box-sizing:border-box;padding:8px 10px;border:1px solid #d1d1d1;border-radius:4px;font-size:14px}
          button{margin-top:20px;width:100%;padding:9px;border:0;border-radius:4px;background:#4f52b2;color:#fff;font-size:14px;cursor:pointer}
          .tag{display:inline-block;font-size:11px;letter-spacing:.04em;text-transform:uppercase;color:#4f52b2;background:#e8e8f7;border-radius:3px;padding:2px 6px;margin-bottom:12px}
        </style>
        """;

    public static string LocalSignIn(EmulatorConfig config, string returnTo) => $"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Sign in · Teams emulator</title>{Style}</head>
        <body><form class="card" method="post" action="/signin">
          <span class="tag">Teams emulator</span>
          <h1>Sign in</h1>
          <p>No tenant is attached to this emulator, so anyone can be anyone. Attach one with <code>WithTenant</code>.</p>
          <label for="name">Name</label><input id="name" name="name" required autofocus>
          <label for="email">Email (optional)</label><input id="email" name="email" type="email">
          <input type="hidden" name="returnTo" value="{WebUtility.HtmlEncode(returnTo)}">
          <button type="submit">Sign in</button>
        </form></body></html>
        """;

    public static string Error(string message) => $"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Teams emulator</title>{Style}</head>
        <body><div class="card"><span class="tag">Teams emulator</span><h1>Sign-in failed</h1><p>{WebUtility.HtmlEncode(message)}</p>
        <a href="/signin">Try again</a></div></body></html>
        """;
}
