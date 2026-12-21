using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>L2 errors: <c>application/problem+json</c> with <c>code</c> (spec §5.5, §19.3).</summary>
internal static class Problem
{
    public const string TypeBase = "https://aip.example/ns/problem/";

    private static readonly Dictionary<string, string> Titles = new()
    {
        ["invalid_credential"] = "Sign-in required",
        ["scope_required"] = "Scope required",
        ["registration_pending"] = "Registration pending approval",
        ["registration_suspended"] = "Registration suspended",
        ["model_not_allowed"] = "Model not allowed",
        ["stage_mismatch"] = "Stage mismatch",
        ["not_a_member"] = "Not a project member",
        ["app_owned_elsewhere"] = "App owned elsewhere",
        ["recording_not_allowed"] = "Recording not allowed",
        ["not_found"] = "Not found",
        ["unknown_stage"] = "Unknown stage",
        ["conflict"] = "Conflict",
        ["invalid_request"] = "Invalid request",
        ["holder_mismatch"] = "Holder mismatch",
        ["deployer_subject_not_exact"] = "Deployer subject not exact",
        ["nothing_to_approve"] = "Nothing to approve",
        ["commit_not_on_demo"] = "Commit is not on DEMO",
        ["commit_not_approved"] = "Commit not approved",
        ["git_unavailable"] = "Git host unavailable",
        ["forbidden"] = "Forbidden",
        ["upstream_unavailable"] = "Upstream unavailable",
        ["upstream_capacity_exhausted"] = "Upstream capacity exhausted",
        ["credential_not_ready"] = "Credential not ready",
        ["too_many_credentials"] = "Too many credentials",
        ["unknown_user"] = "Unknown user",
        ["owner_cannot_be_removed"] = "Owner cannot be removed",
        ["access_required"] = "Access required",
    };

    public static IResult Of(HttpContext context, int status, string code, string? detail = null,
        Action<JsonObject>? extend = null)
    {
        var body = new JsonObject
        {
            ["type"] = TypeBase + code,
            ["title"] = Titles.GetValueOrDefault(code, code),
            ["status"] = status,
            ["detail"] = detail,
            ["instance"] = context.Request.Path.Value,
            ["code"] = code,
        };
        if (status == 401)
        {
            var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
            body["login"] = config.LoginHint;
            // RFC 6750 §3 (spec §5.6): a 401 carries a Bearer challenge; error only when a token was sent.
            var sent = context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
            context.Response.Headers.WWWAuthenticate = sent
                ? $"Bearer realm=\"{config.PublicUrl}\", error=\"invalid_token\""
                : $"Bearer realm=\"{config.PublicUrl}\"";
        }
        else if (status == 403 && code == "scope_required")
        {
            var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
            context.Response.Headers.WWWAuthenticate = $"Bearer realm=\"{config.PublicUrl}\", error=\"insufficient_scope\"";
        }
        extend?.Invoke(body);
        return Results.Content(body.ToJsonString(Wire.Options), "application/problem+json", statusCode: status);
    }

    public static IResult Unauthorized(HttpContext c, string detail) => Of(c, 401, "invalid_credential", detail);
    public static IResult NotFound(HttpContext c, string detail) => Of(c, 404, "not_found", detail);
    public static IResult Invalid(HttpContext c, string detail) => Of(c, 422, "invalid_request", detail);
    public static IResult Scope(HttpContext c, string needed) => Of(c, 403, "scope_required", $"This call needs the '{needed}' scope.");
    public static IResult NotMember(HttpContext c, string project) => Of(c, 403, "not_a_member", $"You are not a member of project '{project}'.");
}
