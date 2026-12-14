using System.Net.Http.Headers;

namespace Anthropic.Emulator.Tests;

/// <summary>Credentials, as measured on the live API 2026-12-13.</summary>
public sealed class AuthTests
{
    [Fact]
    public async Task Either_x_api_key_or_authorization_bearer_authenticates()
    {
        using var emu = new Emulator();
        var (header, _) = await emu.Send(emu.Messages(Emulator.Message("hi")));
        Assert.Equal(200, (int)header.StatusCode);

        var bearer = Emulator.Request(HttpMethod.Post, "/v1/messages", Emulator.Message("hi"));
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", emu.Key);
        var (response, _) = await emu.Send(bearer);
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task Two_key_shaped_credentials_are_401_even_when_both_are_valid()
    {
        using var emu = new Emulator();
        var request = emu.Messages(Emulator.Message("hi"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", emu.SecondKey);
        var (response, json) = await emu.SendJson(request);
        Emulator.AssertError(response, json, 401, "authentication_error", "more than one credential");
        Assert.Empty(emu.State.Ledger);
    }

    [Fact]
    public async Task A_bearer_that_is_not_key_shaped_beside_x_api_key_is_ignored()
    {
        using var emu = new Emulator();
        var request = emu.Messages(Emulator.Message("hi"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "gateway-session-token");
        var (response, _) = await emu.Send(request);
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task No_credential_is_401_and_an_unknown_key_is_401_invalid_x_api_key()
    {
        using var emu = new Emulator();
        var (none, noneJson) = await emu.SendJson(Emulator.Request(HttpMethod.Post, "/v1/messages", Emulator.Message("hi")));
        Emulator.AssertError(none, noneJson, 401, "authentication_error", "x-api-key header is required");
        var (unknown, unknownJson) = await emu.SendJson(emu.Messages(Emulator.Message("hi"), Aspire.Hosting.AnthropicOrganization.Emulator.AnthropicState.NewKey()));
        Emulator.AssertError(unknown, unknownJson, 401, "authentication_error", "invalid x-api-key");
    }

    [Fact]
    public async Task A_deactivated_key_is_401_at_once_and_serves_again_when_reactivated()
    {
        using var emu = new Emulator();
        var id = emu.State.Keys.Single(k => k.Name == "tangkraft-dev").Id;
        var (set, setJson) = await emu.SendJson(emu.Admin(HttpMethod.Post, $"/api_keys/{id}", new { status = "inactive" }));
        Assert.Equal(200, (int)set.StatusCode);
        Assert.Equal("inactive", (string?)setJson["status"]);
        var (refused, json) = await emu.SendJson(emu.Messages(Emulator.Message("hi")));
        Emulator.AssertError(refused, json, 401, "authentication_error", "invalid x-api-key");

        await emu.Send(emu.Admin(HttpMethod.Post, $"/api_keys/{id}", new { status = "active" }));
        var (served, _) = await emu.Send(emu.Messages(Emulator.Message("hi")));
        Assert.Equal(200, (int)served.StatusCode);
    }

    [Fact]
    public async Task A_seeded_inactive_key_is_401()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Messages(Emulator.Message("hi"), emu.InactiveKey));
        Emulator.AssertError(response, json, 401, "authentication_error");
    }

    [Fact]
    public async Task The_admin_key_cannot_serve_a_request_and_an_inference_key_cannot_reach_the_admin_api()
    {
        using var emu = new Emulator();
        var (inference, inferenceJson) = await emu.SendJson(emu.Messages(Emulator.Message("hi"), emu.AdminKey));
        Emulator.AssertError(inference, inferenceJson, 401, "authentication_error");
        var (admin, adminJson) = await emu.SendJson(Emulator.Request(HttpMethod.Get, "/v1/organizations/api_keys", key: emu.Key));
        Emulator.AssertError(admin, adminJson, 401, "authentication_error");
    }
}
