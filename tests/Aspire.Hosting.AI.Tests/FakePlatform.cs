using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Aspire.Hosting.AI.Tests;

/// <summary>
/// An in-process stand-in for the platform, shaped after contracts C§3.10's worked examples. Only
/// what the registration needs: discovery, issuer metadata, refresh, project, app, stage,
/// credentials and <c>/openai/v1/models</c> for the key check.
/// </summary>
internal sealed class FakePlatform : IAsyncDisposable
{
    public const string Origin = "http://localhost:7300";

    private readonly WebApplication _app;

    public HashSet<string> Projects { get; } = [];
    public string GrantStatus { get; set; } = "active";
    public string? PlatformIdOverride { get; set; }
    /// <summary>When set, discovery answers 302 to this location (spec §6.1).</summary>
    public string? DiscoveryRedirect { get; set; }
    /// <summary>A pendingRevision on an active grant (spec §8.7); answered with 202.</summary>
    public JsonObject? PendingRevision { get; set; }
    public string? AuthResourceOverride { get; set; }
    public string ContractOverride { get; set; } = "ai-platform/1";
    public HashSet<string> ValidAccessTokens { get; } = ["at-valid"];
    public HashSet<string> RevokedKeys { get; } = [];
    public string RefreshToken { get; set; } = "aipr_ok";
    public int Mints;
    public int Refreshes;
    public JsonObject? LastStageRequest;
    public JsonObject? LastAppRequest;
    public List<string> Calls { get; } = [];

    public HttpClient Client { get; private set; } = null!;

    private FakePlatform(WebApplication app) => _app = app;

    public static async Task<FakePlatform> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        var fake = new FakePlatform(app);
        fake.Map(app);
        await app.StartAsync();
        fake.Client = app.GetTestClient();
        return fake;
    }

    private bool Authorized(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) && ValidAccessTokens.Contains(header[7..]);
    }

    private static IResult Problem(int status, string code, string detail) =>
        Results.Json(new { type = $"https://aip.example/ns/problem/{code}", title = code, status, detail, code,
            login = $"pks ai login {Origin}" }, statusCode: status, contentType: "application/problem+json");

    private void Map(WebApplication app)
    {
        app.Use(async (ctx, next) => { Calls.Add($"{ctx.Request.Method} {ctx.Request.Path}"); await next(); });

        app.MapGet("/.well-known/ai-platform", () => DiscoveryRedirect is { } to ? Results.Redirect(to) : Results.Json(new
        {
            contract = ContractOverride,
            conformance = "platform",
            platform = new { id = PlatformIdOverride ?? Origin, name = "Tangkraft AI", @operator = "Tangkraft IT", instance = "twin", portal = "http://localhost:7373" },
            auth = new { issuer = $"{Origin}/idp", brokered = false, clientId = "aip-cli", audience = Origin, resource = AuthResourceOverride ?? Origin },
            controlPlane = new { url = $"{Origin}/api/v1", auth = "bearer", selfServiceProjects = true },
            inference = new { openai = new { baseUrl = $"{Origin}/openai/v1" }, anthropic = new { baseUrl = $"{Origin}/anthropic" } },
        }));

        app.MapGet("/idp/.well-known/openid-configuration", () => Results.Json(new
        {
            issuer = $"{Origin}/idp",
            token_endpoint = $"{Origin}/idp/token",
            device_authorization_endpoint = $"{Origin}/idp/device/code",
        }));

        app.MapPost("/idp/token", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            if (form["grant_type"] != "refresh_token" || form["refresh_token"] != RefreshToken || form["resource"] != Origin)
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            Refreshes++;
            var token = $"at-refreshed-{Refreshes}";
            ValidAccessTokens.Add(token);
            return Results.Json(new { access_token = token, token_type = "Bearer", expires_in = 3600, refresh_token = RefreshToken });
        });

        app.MapGet("/api/v1/projects/{p}", (HttpContext ctx, string p) =>
        {
            if (!Authorized(ctx)) return Problem(401, "invalid_credential", "No bearer token.");
            if (!Projects.Contains(p)) return Problem(404, "not_found", $"No project '{p}'.");
            return Results.Json(new { id = p, displayName = p == "home" ? "Home" : p, tier = "experiment" });
        });

        app.MapPut("/api/v1/projects/{p}/apps/{a}", async (HttpContext ctx, string p, string a) =>
        {
            if (!Authorized(ctx)) return Problem(401, "invalid_credential", "No bearer token.");
            LastAppRequest = (await JsonNode.ParseAsync(ctx.Request.Body))!.AsObject();
            return Results.Json(new { id = a, displayName = LastAppRequest["displayName"]?.GetValue<string>() }, statusCode: 201);
        });

        app.MapPut("/api/v1/projects/{p}/apps/{a}/stages/{s}", async (HttpContext ctx, string p, string a, string s) =>
        {
            if (!Authorized(ctx)) return Problem(401, "invalid_credential", "No bearer token.");
            if (s != "dev") return Problem(404, "unknown_stage", $"Stage '{s}' is not served.");
            LastStageRequest = (await JsonNode.ParseAsync(ctx.Request.Body))!.AsObject();
            var roles = new JsonObject();
            foreach (var role in LastStageRequest["roles"]!.AsArray())
            {
                var name = role!["name"]!.GetValue<string>();
                roles[name] = new JsonObject
                {
                    ["model"] = $"{name}-eu",
                    ["geography"] = new JsonArray("SE"),
                    ["attestation"] = "declared",
                    ["protocols"] = new JsonArray("openai.chat", "openai.responses"),
                };
            }
            var grant = new JsonObject
            {
                ["project"] = p, ["app"] = a, ["stage"] = s, ["status"] = GrantStatus,
                ["approvalUrl"] = GrantStatus == "pending" ? $"{Origin}/approve/1" : null,
                ["reasons"] = GrantStatus == "denied"
                    ? new JsonArray(new JsonObject { ["code"] = "boundary.unmeetable", ["message"] = "role 'chat-global': chat-global is served in global, outside EU" })
                    : new JsonArray(),
                ["roles"] = GrantStatus == "denied" ? new JsonObject() : roles,
                ["suspended"] = false,
            };
            if (PendingRevision is not null && GrantStatus == "active") grant["pendingRevision"] = PendingRevision.DeepClone();
            // §8.7: a pending grant, or an active one with a pendingRevision, is 202 Accepted.
            var accepted = GrantStatus == "pending" || grant["pendingRevision"] is not null;
            return Results.Content(grant.ToJsonString(), "application/json", statusCode: accepted ? 202 : 200);
        });

        app.MapPost("/api/v1/projects/{p}/apps/{a}/stages/{s}/credentials", (HttpContext ctx, string p, string a, string s) =>
        {
            if (!Authorized(ctx)) return Problem(401, "invalid_credential", "No bearer token.");
            Mints++;
            var now = DateTimeOffset.UtcNow;
            return Results.Json(new
            {
                id = $"cred_{Mints:D26}", key = $"aip_fake_key_{p}_{a}_{Mints}", holder = "developer",
                developer = "mikkel.lund@tangkraft.test", state = "live",
                createdAt = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), expiresAt = now.AddHours(12).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            }, statusCode: 201);
        });

        app.MapGet("/openai/v1/models", (HttpContext ctx) =>
        {
            var key = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "");
            if (!key.StartsWith("aip_") || RevokedKeys.Contains(key))
                return Results.Json(new { error = new { code = "invalid_credential", message = "Unknown key." } }, statusCode: 401);
            return Results.Json(new { @object = "list", data = Array.Empty<object>() });
        });
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
