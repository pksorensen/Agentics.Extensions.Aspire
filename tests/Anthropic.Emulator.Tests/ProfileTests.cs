namespace Anthropic.Emulator.Tests;

/// <summary>User profiles and attribution, as measured on the live API 2026-12-13.</summary>
public sealed class ProfileTests
{
    private static Dictionary<string, string> As(string profile) => new() { ["anthropic-user-profile-id"] = profile };

    [Fact]
    public async Task Creating_a_profile_is_not_idempotent()
    {
        using var emu = new Emulator();
        var first = await emu.CreateProfile("anders.berg@tangkraft.test");
        var second = await emu.CreateProfile("anders.berg@tangkraft.test");
        Assert.StartsWith("uprof_01", first);
        Assert.NotEqual(first, second);
        var (_, list) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/v1/user_profiles?limit=100", key: emu.Key));
        Assert.Equal(2, list["data"]!.AsArray().Count);
        Assert.Null(list["next_page"]);
    }

    [Fact]
    public async Task Profiles_are_made_with_an_inference_key_not_the_admin_key()
    {
        using var emu = new Emulator();
        var (admin, adminJson) = await emu.SendJson(Emulator.Request(HttpMethod.Post, "/v1/user_profiles",
            new { access_type = "application" }, emu.AdminKey));
        Emulator.AssertError(admin, adminJson, 401, "authentication_error", "Authentication failed");
        var (user, userJson) = await emu.SendJson(Emulator.Request(HttpMethod.Post, "/v1/user_profiles",
            new { access_type = "application" }, emu.UserKey));
        Emulator.AssertError(user, userJson, 403, "permission_error");
    }

    [Fact]
    public async Task Profiles_can_be_read_paged_and_deleted()
    {
        using var emu = new Emulator();
        var ids = new List<string>();
        for (var i = 0; i < 3; i++) ids.Add(await emu.CreateProfile($"user-{i}@tangkraft.test"));
        var (_, page) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/v1/user_profiles?limit=2", key: emu.Key));
        Assert.Equal(2, page["data"]!.AsArray().Count);
        var (_, rest) = await emu.SendJson(Emulator.Request(HttpMethod.Get, $"/v1/user_profiles?limit=2&page={page["next_page"]}", key: emu.Key));
        Assert.Single(rest["data"]!.AsArray());

        var (one, json) = await emu.SendJson(Emulator.Request(HttpMethod.Get, $"/v1/user_profiles/{ids[0]}", key: emu.Key));
        Assert.Equal(200, (int)one.StatusCode);
        Assert.Equal("user-0@tangkraft.test", (string?)json["external_user_details"]!["reference_id"]);
        var (deleted, _) = await emu.Send(Emulator.Request(HttpMethod.Delete, $"/v1/user_profiles/{ids[0]}", key: emu.Key));
        Assert.Equal(200, (int)deleted.StatusCode);
        var (gone, _) = await emu.Send(Emulator.Request(HttpMethod.Get, $"/v1/user_profiles/{ids[0]}", key: emu.Key));
        Assert.Equal(404, (int)gone.StatusCode);
    }

    [Fact]
    public async Task The_profile_header_attributes_the_request_on_the_ledger()
    {
        using var emu = new Emulator();
        var profile = await emu.CreateProfile("anders.berg@tangkraft.test");
        var (response, _) = await emu.Send(emu.Messages(Emulator.Message("hi"), headers: As(profile)));
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(profile, Assert.Single(emu.State.Ledger).UserProfileId);
    }

    [Fact]
    public async Task A_malformed_or_foreign_profile_id_is_400_and_a_deleted_one_is_still_accepted()
    {
        using var emu = new Emulator();
        var (malformed, malformedJson) = await emu.SendJson(emu.Messages(Emulator.Message("hi"), headers: As("anders")));
        Emulator.AssertError(malformed, malformedJson, 400, "invalid_request_error", "uprof_");
        var (foreign, foreignJson) = await emu.SendJson(emu.Messages(Emulator.Message("hi"), headers: As("uprof_01NotThisOrganisation0000")));
        Emulator.AssertError(foreign, foreignJson, 400, "invalid_request_error", "does not belong");

        var profile = await emu.CreateProfile("mikkel.lund@tangkraft.test");
        await emu.Send(Emulator.Request(HttpMethod.Delete, $"/v1/user_profiles/{profile}", key: emu.Key));
        var (deleted, _) = await emu.Send(emu.Messages(Emulator.Message("hi"), headers: As(profile)));
        Assert.Equal(200, (int)deleted.StatusCode);
    }

    [Fact]
    public async Task Seeded_profiles_exist_once_however_often_the_emulator_starts()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var emu = new Emulator(dataDir: dir, profiles: [new Aspire.Hosting.AnthropicOrganization.AnthropicProfileSeed("seeded@tangkraft.test")]))
                Assert.Single(emu.State.Profiles);
            using (var emu = new Emulator(dataDir: dir, profiles: [new Aspire.Hosting.AnthropicOrganization.AnthropicProfileSeed("seeded@tangkraft.test")]))
                Assert.Single(emu.State.Profiles);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
