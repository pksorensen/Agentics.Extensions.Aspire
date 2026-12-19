using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.Scaleway;

namespace Scaleway.Emulator.Tests;

/// <summary>The emulator's IAM surface: what the platform's registration mode calls, with the behaviour measured
/// against api.scaleway.com on 2026-12-14 (error shapes, 64-rune names, membership before the key, deletion
/// cascades, and the revocation tail a test can shorten).</summary>
public sealed class IamSurfaceTests
{
    private static async Task<JsonObject> Ok(Emulator e, HttpRequestMessage request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var (response, body) = await e.Send(request);
        Assert.True(response.StatusCode == expected, $"{request.Method} {request.RequestUri} → {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? [] : JsonNode.Parse(body)!.AsObject();
    }

    /// <summary>The measured design: an application in a group whose policy grants Generative APIs on the Project,
    /// then the key. Returns (application id, access key, secret key).</summary>
    private static async Task<(string App, string Access, string Secret)> MintAsync(Emulator e, string name, string? groupId = null)
    {
        var app = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name, organization_id = Emulator.Organization }));
        var appId = app["id"]!.GetValue<string>();
        if (groupId is null)
        {
            var group = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/groups", new { name = name + "-group", organization_id = Emulator.Organization }));
            groupId = group["id"]!.GetValue<string>();
            await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/policies", new
            {
                name = name + "-policy", organization_id = Emulator.Organization, group_id = groupId,
                rules = new[] { new { permission_set_names = new[] { "GenerativeApisModelAccess" }, project_ids = new[] { Emulator.Project } } },
            }));
        }
        await Ok(e, Emulator.Iam(HttpMethod.Post, $"/iam/v1alpha1/groups/{groupId}/add-member", new { application_id = appId }));
        var key = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/api-keys", new { application_id = appId, default_project_id = Emulator.Project, description = name }));
        return (appId, key["access_key"]!.GetValue<string>(), key["secret_key"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_admin_key_is_the_X_Auth_Token_and_answers_as_measured()
    {
        await using var e = await Emulator.StartAsync();
        var (none, noneBody) = await e.Send(Emulator.Iam(HttpMethod.Get, "/iam/v1alpha1/applications", token: null));
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("denied_authentication", JsonNode.Parse(noneBody)!["type"]!.GetValue<string>());
        // A Generative APIs key exists but holds no IAM permission: 403 permissions_denied.
        var (data, dataBody) = await e.Send(Emulator.Iam(HttpMethod.Get, "/iam/v1alpha1/applications", token: Emulator.Key));
        Assert.Equal(HttpStatusCode.Forbidden, data.StatusCode);
        Assert.Equal("permissions_denied", JsonNode.Parse(dataBody)!["type"]!.GetValue<string>());
        // The admin key cannot call the data plane: it is a different principal.
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: Emulator.AdminKey))).Response.StatusCode);

        var project = await Ok(e, Emulator.Iam(HttpMethod.Get, $"/account/v3/projects/{Emulator.Project}"));
        Assert.Equal(Emulator.Organization, project["organization_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_minted_key_works_at_once_lists_without_its_secret_and_a_deleted_application_keeps_answering_for_the_lag()
    {
        await using var e = await Emulator.StartAsync(new ScalewayBehaviour(RevocationLagSeconds: 60));
        var (app, access, secret) = await MintAsync(e, "aipp-test-iam-a");
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: secret))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post($"/{Emulator.Project}/v1/chat/completions", Emulator.Chat(), bearer: secret))).Response.StatusCode);

        var keys = await Ok(e, Emulator.Iam(HttpMethod.Get, $"/iam/v1alpha1/api-keys?application_id={app}"));
        var listed = Assert.Single(keys["api_keys"]!.AsArray());
        Assert.Equal(access, listed!["access_key"]!.GetValue<string>());
        Assert.Null(listed["secret_key"]);   // only the create answer carries it
        Assert.Equal(1, keys["total_count"]!.GetValue<int>());
        Assert.Equal(2027, DateTimeOffset.Parse(listed["expires_at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).Year);   // the Organization's one-year maximum

        // Deleting the application deletes its key and its membership, not the policy …
        await Ok(e, Emulator.Iam(HttpMethod.Delete, $"/iam/v1alpha1/applications/{app}"), HttpStatusCode.NoContent);
        Assert.Empty(e.State.MintedKeys);
        Assert.Single(e.State.Policies);
        Assert.Empty(Assert.Single(e.State.Groups).ApplicationIds);
        // … and the deleted key keeps answering for the revocation lag (measured: last 200 at 57.8–59.5 s).
        e.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: secret))).Response.StatusCode);
        e.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: secret))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await e.Send(Emulator.Iam(HttpMethod.Get, $"/iam/v1alpha1/applications/{app}"))).Response.StatusCode);
    }

    [Fact]
    public async Task Propagation_expiry_and_permission_are_what_the_key_needs()
    {
        await using var e = await Emulator.StartAsync(new ScalewayBehaviour(PropagationSeconds: 2));
        var (_, _, secret) = await MintAsync(e, "aipp-test-iam-b");
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: secret))).Response.StatusCode);
        e.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: secret))).Response.StatusCode);

        // A key whose application is in no group (no permission) is refused like a bad key.
        var bare = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = "aipp-test-iam-bare" }));
        var bareKey = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/api-keys", new
        {
            application_id = bare["id"]!.GetValue<string>(), expires_at = e.Time.GetUtcNow().AddHours(2).ToString("O"),
        }));
        e.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: bareKey["secret_key"]!.GetValue<string>()))).Response.StatusCode);

        // A key given an expiry stops at it; one past the Organization's maximum is refused at create.
        var groupId = e.State.Groups.Single().Id;
        var timed = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = "aipp-test-iam-timed" }));
        await Ok(e, Emulator.Iam(HttpMethod.Post, $"/iam/v1alpha1/groups/{groupId}/add-member", new { application_id = timed["id"]!.GetValue<string>() }));
        var timedKey = await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/api-keys", new
        {
            application_id = timed["id"]!.GetValue<string>(), expires_at = e.Time.GetUtcNow().AddHours(1).ToString("O"),
        }));
        e.Time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: timedKey["secret_key"]!.GetValue<string>()))).Response.StatusCode);
        e.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Emulator.Post("/v1/chat/completions", Emulator.Chat(), bearer: timedKey["secret_key"]!.GetValue<string>()))).Response.StatusCode);
        var (tooLate, tooLateBody) = await e.Send(Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/api-keys", new
        {
            application_id = timed["id"]!.GetValue<string>(), expires_at = e.Time.GetUtcNow().AddYears(2).ToString("O"),
        }));
        Assert.Equal(HttpStatusCode.BadRequest, tooLate.StatusCode);
        Assert.Contains("too far in the future", tooLateBody);
    }

    [Fact]
    public async Task Names_duplicates_filters_and_quotas_answer_as_Scaleway_does()
    {
        await using var e = await Emulator.StartAsync(new ScalewayBehaviour(ApplicationQuota: 2));
        var (tooLong, tooLongBody) = await e.Send(Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = new string('a', 65) }));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("between 1 and 64 runes", tooLongBody);
        await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = new string('a', 64) }));
        Assert.Equal(HttpStatusCode.Conflict, (await e.Send(Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = new string('a', 64) }))).Response.StatusCode);
        await Ok(e, Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = "aipp-test-x" }));

        // The name filter is exact, not a prefix.
        var exact = await Ok(e, Emulator.Iam(HttpMethod.Get, "/iam/v1alpha1/applications?name=aipp-test-x"));
        Assert.Single(exact["applications"]!.AsArray());
        var prefix = await Ok(e, Emulator.Iam(HttpMethod.Get, "/iam/v1alpha1/applications?name=aipp-test"));
        Assert.Empty(prefix["applications"]!.AsArray());

        var (quota, quotaBody) = await e.Send(Emulator.Iam(HttpMethod.Post, "/iam/v1alpha1/applications", new { name = "aipp-test-y" }));
        Assert.Equal(HttpStatusCode.Forbidden, quota.StatusCode);
        Assert.Equal("quotas_exceeded", JsonNode.Parse(quotaBody)!["type"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await e.Send(Emulator.Iam(HttpMethod.Delete, $"/iam/v1alpha1/applications/{Guid.NewGuid()}"))).Response.StatusCode);
    }
}
