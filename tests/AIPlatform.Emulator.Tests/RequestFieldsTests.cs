using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The platform's check of compliance-affecting request members (<see cref="RequestFields"/>), on its own: the
/// judgement on raw bytes, and what each plane does with it. Provider rules are tested with their providers.
/// </summary>
public sealed class RequestFieldsTests
{
    private static byte[] B(string json) => Encoding.UTF8.GetBytes(json);

    private static RequestFields.Verdict Check(string json, IReadOnlyList<FieldRule> rules, bool passthrough = false, bool countOnly = false) =>
        RequestFields.Check(B(json), rules, passthrough, countOnly);

    private static readonly FieldRule[] Rules =
    [
        FieldRule.Pin("store", false, "kept at the service"),
        FieldRule.Refuse("previous_response_id", "stored state"),
        FieldRule.Strip("user", "reporting label"),
        FieldRule.Allow("service_tier", "price", "auto", "default"),
        FieldRule.Refuse("providerOptions.gateway", "routing"),
    ];

    [Theory]
    [InlineData("""{"model":"m","previous_response_id":"resp_1"}""", "previous_response_id")]
    [InlineData("""{"model":"m","previous_response_id":"resp_1"}""", "previous_response_id")]    // escaped: the same member
    [InlineData("""{"model":"m","store":true}""", "store")]
    [InlineData("""{"model":"m","store":"false"}""", "store")]                                          // a string is not false
    [InlineData("""{"model":"m","service_tier":"priority"}""", "service_tier")]
    [InlineData("""{"model":"m","providerOptions":{"gateway":{"order":["x"]}}}""", "providerOptions.gateway")]
    [InlineData("""{"model":"m","store":false,"store":true}""", "store")]                               // judged once, used twice: no
    [InlineData("""{"model":"m","providerOptions":{"gateway":null,"gateway":{"order":["x"]}}}""", "providerOptions.gateway")]
    public void A_ruled_member_the_platform_does_not_allow_is_refused_by_name(string json, string field)
    {
        var verdict = Check(json, Rules);
        Assert.True(verdict.Refused);
        Assert.Equal(field, verdict.Field);
        Assert.StartsWith(field + ":", verdict.Message);
    }

    [Theory]
    [InlineData("""{"model":"m","store":false,"service_tier":"auto","previous_response_id":null}""")]
    [InlineData("""{"model":"m","providerOptions":{"openai":{"reasoningEffort":"low"}},"metadata":{"store":true}}""")]   // nested look-alikes are not the member
    [InlineData("""{"model":"m","providerOptions":{"gateway":null}}""")]
    public void Allowed_values_null_and_look_alikes_pass(string json)
    {
        var verdict = Check(json, Rules);
        Assert.False(verdict.Refused);
        Assert.Empty(verdict.Strip);
    }

    [Fact]
    public void The_full_plane_strips_and_inserts_and_the_caller_keeps_everything_else()
    {
        var json = """{"model":"m","user":"anders.berg@tangkraft.test","temperature":0.2}""";
        var verdict = Check(json, Rules);
        Assert.False(verdict.Refused);
        var body = (JsonObject)JsonNode.Parse(json)!;
        RequestFields.Apply(body, verdict);
        Assert.Null(body["user"]);
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.Equal(0.2, body["temperature"]!.GetValue<double>());
    }

    [Fact]
    public void The_passthrough_plane_refuses_what_it_cannot_remove()
    {
        var verdict = Check("""{"model":"m","user":"x"}""", Rules, passthrough: true);
        Assert.True(verdict.Refused);
        Assert.Equal("user", verdict.Field);
        Assert.Contains("leave it out", verdict.Message);
    }

    [Theory]
    [InlineData("""{"model":"m","input":"Hej"}""")]
    [InlineData("""{}""")]
    [InlineData(""" { "model" : "m" , "store" : null } """)]
    public void The_passthrough_plane_inserts_as_bytes_and_leaves_the_rest_as_it_came(string json)
    {
        var rules = new[] { FieldRule.Pin("store", false, "kept"), FieldRule.Pin("prompt_cache_retention", "in_memory", "kept") };
        var verdict = Check(json, rules, passthrough: true);
        Assert.False(verdict.Refused);
        var sent = Encoding.UTF8.GetString(RequestFields.Apply(B(json), verdict));
        // Each pinned member exactly once, with the pinned value, and the result is JSON.
        var parsed = JsonNode.Parse(sent)!.AsObject();
        Assert.False(parsed["store"]!.GetValue<bool>());
        Assert.Equal("in_memory", parsed["prompt_cache_retention"]!.GetValue<string>());
        Assert.Equal(1, CountOf(sent, "\"store\""));
        if (json.Contains("\"model\"")) Assert.Contains(json.Contains("null") ? "\"model\" : \"m\"" : "\"model\":\"m\"", sent);   // as it came
    }

    [Fact]
    public void A_null_member_is_replaced_in_place_on_the_passthrough_plane()
    {
        var json = """{"model":"m","store":null,"input":"Hej"}""";
        var verdict = Check(json, [FieldRule.Pin("store", false, "kept")], passthrough: true);
        Assert.Equal("""{"model":"m","store":false,"input":"Hej"}""", Encoding.UTF8.GetString(RequestFields.Apply(B(json), verdict)));
    }

    [Fact]
    public void Count_tokens_is_judged_but_gets_no_insert()
    {
        var rules = new[] { FieldRule.Pin("inference_geo", "us", "declared US") };
        Assert.Empty(Check("""{"model":"m"}""", rules, countOnly: true).Inserts);
        Assert.True(Check("""{"model":"m","inference_geo":"global"}""", rules, countOnly: true).Refused);
    }

    [Fact]
    public void The_operator_replaces_a_rule_but_never_a_locked_one()
    {
        var baseline = new[] { FieldRule.Allow("speed", "premium", "standard"), FieldRule.Refuse("user_profile_id", RequestFields.OwnedReason, locked: true) };
        var merged = RequestFields.Merge(baseline, [],
            [FieldRule.Allow("speed", "operator", "standard", "fast"), FieldRule.Allow("user_profile_id", "operator", "x")]);
        Assert.False(Check("""{"speed":"fast"}""", merged).Refused);
        Assert.True(Check("""{"user_profile_id":"x"}""", merged).Refused);
        var forwarded = RequestFields.Merge(baseline, [], [], new HashSet<string> { "speed", "user_profile_id" });
        Assert.False(Check("""{"speed":"anything"}""", forwarded).Refused);
        Assert.True(Check("""{"user_profile_id":"x"}""", forwarded).Refused);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"model":"m","x":NaN,"store":true}""")]
    [InlineData("""{"model":"m",/* c */"store":true}""")]
    [InlineData("""{"model":"m","store":true,}""")]
    [InlineData("""{"model":"m","\uD800store":true}""")]
    public void A_body_the_reader_cannot_walk_is_refused_not_passed(string json)
    {
        var verdict = Check(json, Rules, passthrough: true);
        Assert.True(verdict.Refused);
        Assert.Equal("body", verdict.Field);
    }

    [Fact]
    public void Nesting_beyond_the_readers_depth_is_refused_not_passed()
    {
        var deep = new string('[', 70) + new string(']', 70);
        Assert.True(Check($$"""{"model":"m","x":{{deep}},"store":true}""", Rules, passthrough: true).Refused);
    }

    private static int CountOf(string text, string what)
    {
        var n = 0;
        for (var i = text.IndexOf(what, StringComparison.Ordinal); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
