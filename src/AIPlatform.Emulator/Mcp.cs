using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

namespace AIPlatform.Emulator;

/// <summary>
/// <c>POST /x/agentics/mcp</c> (port contract P§4.4): the portal's MCP server, which lives in the Foundry
/// emulator, behind the platform's own key. A key-swapping reverse proxy: the caller's <c>aip_</c> key
/// is checked like an inference call (live, registration not suspended or pending) but nothing is
/// metered, every credential header is stripped, and the upstream gets the credential's mirrored key
/// plus the caller context, so the server knows whose projects to show. Bodies pass unchanged, except
/// <c>resources/read</c> of a <c>ui://home/</c> card when a card theme is configured.
/// </summary>
internal static partial class McpProxy
{
    public const string Path = "/mcp";
    public const string ServerName = "home";
    public static readonly string[] Tools = ["choose_project", "show_pipeline"];
    private const string CardPrefix = "ui://home/";

    public static void Map(RouteGroupBuilder x)
    {
        x.MapPost(Path, Forward);
        x.MapGet(Path, (EmulatorConfig c) => c.McpUpstream is null ? Results.NotFound() : Results.StatusCode(StatusCodes.Status405MethodNotAllowed));
    }

    /// <summary>The discovery member <c>extensions.agentics.mcp</c>, or null when MCP is not served.</summary>
    public static JsonObject? Describe(EmulatorConfig config) => config.McpUpstream is null
        ? null
        : new JsonObject
        {
            ["url"] = config.PublicUrl + "/x/agentics" + Path,
            ["serverName"] = ServerName,
            ["transport"] = "streamable-http",
            ["auth"] = "key",
            ["tools"] = new JsonArray(Tools.Select(t => (JsonNode)t).ToArray()),
            ["apps"] = true,
        };

    // A refusal without a challenge: an MCP client that sees WWW-Authenticate starts its own OAuth discovery.
    private static IResult Refuse(HttpContext context, int status, string code, string detail)
    {
        var result = Problem.Of(context, status, code, detail);
        context.Response.Headers.Remove("WWW-Authenticate");
        return result;
    }

    private static async Task Forward(HttpContext context)
    {
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        if (config.McpUpstream is not { } upstream) { await Results.NotFound().ExecuteAsync(context); return; }
        var mirror = services.GetRequiredService<UpstreamMirror>();
        var http = services.GetRequiredService<IHttpClientFactory>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.Mcp");

        // L3 of any registration; no model, boundary or limit check: the tools are read-only and spend no tokens.
        var holder = DataPlane.Authenticate(context);
        if (holder is null)
        {
            await Refuse(context, 401, "invalid_credential", "Missing, unknown, expired or revoked key.").ExecuteAsync(context);
            return;
        }
        var reg = holder.Registration;
        if (reg.Suspended)
        {
            await Refuse(context, 403, "registration_suspended", $"The registration {DataPlane.Name(holder)} is suspended.").ExecuteAsync(context);
            return;
        }
        if (reg.Status == "pending")
        {
            await Refuse(context, 403, "registration_pending", $"The registration {DataPlane.Name(holder)} is waiting for approval.").ExecuteAsync(context);
            return;
        }

        byte[] body;
        using (var ms = new MemoryStream())
        {
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);
            body = ms.ToArray();
        }
        var (method, target) = Describe(body);
        log.LogInformation("MCP {Method} {Target} for {Registration} by {Developer}", method ?? "?", target ?? "", reg.Key, holder.Credential.Developer ?? "-");
        var theme = config.Mcp.CardTheme is { } t && method == "resources/read" && target?.StartsWith(CardPrefix, StringComparison.Ordinal) == true ? t : null;

        var url = $"{upstream.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(upstream.Account)}/mcp";
        HttpRequestMessage Build()
        {
            var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
            foreach (var (name, values) in context.Request.Headers)
            {
                if (DataPlane.HopByHop.Contains(name) || DataPlane.CredentialHeaders.Contains(name) || DataPlane.UpstreamOnly(name)) continue;
                if (name.StartsWith(DataPlane.ContextPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!message.Headers.TryAddWithoutValidation(name, values.ToArray()))
                    message.Content.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
            foreach (var (key, value) in reg.Context) message.Headers.TryAddWithoutValidation(DataPlane.ContextPrefix + key, value);
            message.Headers.TryAddWithoutValidation(DataPlane.ContextPrefix + "project", reg.Project);
            message.Headers.TryAddWithoutValidation(DataPlane.ContextPrefix + "app", reg.App);
            message.Headers.TryAddWithoutValidation(DataPlane.ContextPrefix + "stage", reg.Stage);
            if (holder.Credential.Developer is { } dev) message.Headers.TryAddWithoutValidation(DataPlane.ContextPrefix + "developer", dev);
            message.Headers.TryAddWithoutValidation("api-key", mirror.UpstreamKey(holder.Credential.Id));
            return message;
        }

        var client = http.CreateClient(UpstreamMirror.ClientName);
        HttpResponseMessage response;
        try
        {
            using var first = Build();
            response = await client.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                // The upstream forgot the key (it restarted): mirror it now and try once more.
                response.Dispose();
                await mirror.PushAsync(holder.Credential, context.RequestAborted);
                using var second = Build();
                response = await client.SendAsync(second, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            }
        }
        catch (HttpRequestException e)
        {
            log.LogWarning("MCP upstream unreachable for {Registration}: {Message}", reg.Key, e.Message);
            await Refuse(context, 502, "upstream_unavailable", "The MCP server is not reachable.").ExecuteAsync(context);
            return;
        }

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (DataPlane.HopByHop.Contains(name) || DataPlane.UpstreamOnly(name) || name.StartsWith(DataPlane.ContextPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                context.Response.Headers[name] = values.ToArray();
            }
            if (theme is not null && response.IsSuccessStatusCode)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
                bytes = ApplyTheme(bytes, theme) ?? bytes;
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                return;
            }
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            if (response.Content.Headers.ContentLength is { } length) context.Response.ContentLength = length;
            await using var stream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
            await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    /// <summary>The JSON-RPC method and its tool name or resource URI, for the log and the theme. A batch or junk gives nulls.</summary>
    private static (string? Method, string? Target) Describe(byte[] body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject message) return (null, null);
            var method = message["method"] is JsonValue m && m.TryGetValue<string>(out var s) ? s : null;
            var p = message["params"] as JsonObject;
            var target = p?["name"] is JsonValue n && n.TryGetValue<string>(out var name) ? name
                : p?["uri"] is JsonValue u && u.TryGetValue<string>(out var uri) ? uri : null;
            return (method, target);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>Applies the card theme to every <c>ui://home/</c> content of a <c>resources/read</c> result:
    /// the word replacements, then the CSS before the first <c>&lt;/style&gt;</c>. Null when nothing changed.</summary>
    internal static byte[]? ApplyTheme(byte[] body, McpCardTheme theme)
    {
        JsonObject? message;
        try { message = JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { return null; }
        if (message?["result"]?["contents"] is not JsonArray contents) return null;
        var css = Css(theme);
        var changed = false;
        foreach (var content in contents.OfType<JsonObject>())
        {
            if (content["uri"] is not JsonValue u || !u.TryGetValue<string>(out var uri) || !uri.StartsWith(CardPrefix, StringComparison.Ordinal)) continue;
            if (content["text"] is not JsonValue tv || !tv.TryGetValue<string>(out var html)) continue;
            var themed = ThemeHtml(html, theme, css);
            if (themed == html) continue;
            content["text"] = themed;
            changed = true;
        }
        return changed ? Encoding.UTF8.GetBytes(message.ToJsonString(Wire.Options)) : null;
    }

    internal static string ThemeHtml(string html, McpCardTheme theme, string? css = null)
    {
        foreach (var (from, to) in theme.Words)
            if (from.Length > 0) html = html.Replace(from, to ?? "", StringComparison.Ordinal);
        css ??= Css(theme);
        if (css.Length == 0) return html;
        var i = html.IndexOf("</style>", StringComparison.Ordinal);
        return i < 0 ? html : html.Insert(i, css);
    }

    /// <summary>The CSS block. A name must be a custom property (<c>--x</c>) and a value may not close a
    /// rule or a tag; anything else is left out rather than let config break the card.</summary>
    internal static string Css(McpCardTheme theme)
    {
        static string Vars(Dictionary<string, string> vars) => string.Concat(vars
            .Where(v => CustomProperty().IsMatch(v.Key) && Safe(v.Value))
            .Select(v => $"{v.Key}: {v.Value.Trim()}; "));
        var b = new StringBuilder();
        var light = Vars(theme.CssVars);
        if (light.Length > 0) b.Append(" :root { ").Append(light).Append('}');
        var dark = Vars(theme.Dark);
        if (dark.Length > 0)
        {
            b.Append(" @media (prefers-color-scheme: dark) { :root:not([data-theme=\"light\"]) { ").Append(dark).Append("} }");
            b.Append(" :root[data-theme=\"dark\"] { ").Append(dark).Append('}');
        }
        if (theme.Mark is { } mark)
        {
            var rules = (Safe(mark.Bg) ? $"background: {mark.Bg!.Trim()}; " : "") + (Safe(mark.Fg) ? $"color: {mark.Fg!.Trim()}; " : "");
            if (rules.Length > 0) b.Append(" .mark { ").Append(rules).Append('}');
        }
        return b.Length == 0 ? "" : b.Append(' ').ToString();
    }

    private static bool Safe(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.IndexOfAny([';', '{', '}', '<', '>']) < 0;

    [GeneratedRegex("^--[A-Za-z0-9_-]+$")]
    private static partial Regex CustomProperty();
}
