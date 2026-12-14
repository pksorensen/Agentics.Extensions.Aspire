using System.Net;
using System.Text.Json.Nodes;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary><c>DELETE …/stages/{s}</c> (spec §8.21, D8.21-1), advertised by <c>controlPlane.registrationDelete</c>.</summary>
[Collection(nameof(PlatformCollection))]
public sealed class RegistrationDeleteTests(PlatformFixture fx)
{
    private readonly HttpClient _c = fx.Client;

    [Fact]
    public async Task Discovery_advertises_registration_delete()
    {
        var discovery = await SendAsync(_c, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.True(discovery.Body!["controlPlane"]!["registrationDelete"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Removing_a_registration_revokes_its_keys_keeps_its_usage_and_a_new_put_starts_over()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, first) = await RegisterAsync(_c, token, "rm-one", "app");
        var mint = await MintAsync(_c, token, "rm-one", "app");
        Assert.Equal(HttpStatusCode.Created, mint.Status);
        var second = mint.Body!["key"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "chat")).Status);

        var removed = await SendAsync(_c, HttpMethod.Delete, "/api/v1/projects/rm-one/apps/app/stages/dev", token);
        Assert.Equal(HttpStatusCode.NoContent, removed.Status);

        // Every key of it is refused at once, as a key the platform does not know.
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(_c, key, "chat")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(_c, second, "chat")).Status);
        var gone = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/rm-one/apps/app/stages/dev", token);
        Assert.Equal(HttpStatusCode.NotFound, gone.Status);
        Assert.Equal("not_found", gone.Body!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await MintAsync(_c, token, "rm-one", "app")).Status);

        // A repeated DELETE is 404 not_found; a stage discovery does not list is 404 unknown_stage.
        var again = await SendAsync(_c, HttpMethod.Delete, "/api/v1/projects/rm-one/apps/app/stages/dev", token);
        Assert.Equal(HttpStatusCode.NotFound, again.Status);
        Assert.Equal("not_found", again.Body!["code"]!.GetValue<string>());
        var stage = await SendAsync(_c, HttpMethod.Delete, "/api/v1/projects/rm-one/apps/app/stages/prod", token);
        Assert.Equal(HttpStatusCode.NotFound, stage.Status);
        Assert.Equal("unknown_stage", stage.Body!["code"]!.GetValue<string>());

        // Usage already recorded is kept, still under (project, app, stage); the app record stays.
        var usage = await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?project=rm-one&groupBy=app,stage", token);
        var row = Assert.Single(usage.Body!["rows"]!.AsArray())!;
        Assert.Equal("app", row["app"]!.GetValue<string>());
        Assert.Equal("dev", row["stage"]!.GetValue<string>());
        Assert.Equal(1, row["requests"]!.GetValue<long>());

        // A later PUT makes a new registration; the old keys stay revoked and are not listed under it.
        var (_, fresh, freshId) = await RegisterAsync(_c, token, "rm-one", "app");
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, fresh, "chat")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(_c, key, "chat")).Status);
        var listed = await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/rm-one/apps/app/stages/dev/credentials", token);
        Assert.Equal([freshId], listed.Body!["credentials"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
        Assert.NotEqual(first, freshId);
    }

    [Fact]
    public async Task Limits_are_counted_per_project_app_and_stage_so_a_recreated_registration_does_not_reset_them()
    {
        var token = await TokenAsync(_c, Mikkel);
        var (_, key, _) = await RegisterAsync(_c, token, "rm-tiny", "app", tier: "tiny");
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(_c, key, "chat")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(_c, HttpMethod.Delete, "/api/v1/projects/rm-tiny/apps/app/stages/dev", token)).Status);

        var (_, fresh, _) = await RegisterAsync(_c, token, "rm-tiny", "app", tier: "tiny");
        var (status, body, _) = await ChatAsync(_c, fresh, "chat");
        Assert.Equal((HttpStatusCode)429, status);
        Assert.Equal("token_limit_exceeded", body!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Only_an_owner_or_an_admin_removes_a_registration()
    {
        var mikkel = await TokenAsync(_c, Mikkel);
        await RegisterAsync(_c, mikkel, "rm-owned", "app");

        // Someone who cannot see the project gets 404, as for any project they are not in.
        var anders = await TokenAsync(_c, Anders, "ai.develop");
        var stranger = await SendAsync(_c, HttpMethod.Delete, "/api/v1/projects/rm-owned/apps/app/stages/dev", anders);
        Assert.Equal(HttpStatusCode.NotFound, stranger.Status);
        Assert.NotNull((await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/rm-owned/apps/app/stages/dev", mikkel)).Body!["roles"]);

        // An admin may remove it.
        var admin = await TokenAsync(_c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(_c, HttpMethod.Delete, "/api/v1/projects/rm-owned/apps/app/stages/dev", admin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_c, HttpMethod.Get, "/api/v1/projects/rm-owned/apps/app/stages/dev", mikkel)).Status);
    }
}
