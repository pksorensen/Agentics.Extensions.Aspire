using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AIPlatform.ApimExpressions;
using AIPlatform.Emulator.Native;
using Newtonsoft.Json.Linq;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The API Management side of <see cref="RequestFields"/>: the fragment <c>aip-request-fields</c>
/// (<c>samples/ai-platform/apim/policies</c>) embeds the platform's baseline rules as JSON and an interpreter written as
/// a C# 7.3 policy expression (<c>expressions/RequestFieldsExpression.cs</c>, compiled here as API Management would
/// compile it). These tests keep the embedded copies in step with the C# they come from, and run the interpreter
/// next to the emulator's own check over the same requests: the same refusal (code and member path), or the same
/// bytes sent on.
/// NOT RUN on a live API Management instance.
/// </summary>
public sealed class ApimRequestFieldsTests
{
    private const string Reason = "test rule";

    private static string Dir => AzureApimProviderTests.Samples();

    // ---- the fragment holds what the C# holds ----

    [Fact]
    public void The_baseline_the_fragment_embeds_is_the_platforms()
    {
        var path = Path.Combine(Dir, "request-fields.baseline.json");
        var expected = AzureApimPolicy.BaselineJson();
        if (Environment.GetEnvironmentVariable("AIP_WRITE_SAMPLES") is not null) File.WriteAllText(path, expected + "\n");
        Assert.True(File.ReadAllText(path).Trim() == expected,
            "samples/ai-platform/apim/policies/request-fields.baseline.json is stale. Run the tests once with AIP_WRITE_SAMPLES=1, then python3 generate.py . in that directory.");
        var literal = "\"" + expected.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        Assert.True(Expression().Contains("var baseline = " + Fold(literal) + ";", StringComparison.Ordinal),
            "fragment-aip-request-fields.xml embeds an old baseline. Run python3 generate.py . in samples/ai-platform/apim/policies.");
        // Nothing in it reads as policy syntax.
        Assert.DoesNotContain("{{", expected);
        Assert.DoesNotContain("}}", expected);
        Assert.DoesNotContain("@", expected);
        // Every condition is on a plain member path: the interpreter follows it by name.
        foreach (var protocol in RequestFields.Protocols)
            foreach (var condition in RequestFields.Baseline(protocol).SelectMany(r => r.Conditions))
                Assert.True(FieldPath.Parse(condition.Member).IsSimple, condition.Member);
    }

    [Fact]
    public void The_fragment_runs_the_interpreter_that_is_compiled_here()
    {
        var source = File.ReadAllText(Path.Combine(Dir, "expressions", "RequestFieldsExpression.cs"));
        var begin = source.IndexOf("// BEGIN EXPRESSION", StringComparison.Ordinal) + "// BEGIN EXPRESSION".Length;
        var code = string.Join('\n', source[begin..source.IndexOf("// END EXPRESSION", StringComparison.Ordinal)].Split('\n').Where(l => !l.Trim().StartsWith("//", StringComparison.Ordinal)));
        Assert.True(Expression().Contains(Fold(code), StringComparison.Ordinal),
            "fragment-aip-request-fields.xml is stale. Run python3 generate.py . in samples/ai-platform/apim/policies.");
        Assert.StartsWith("@{", Expression());
        Assert.DoesNotContain("{{", Expression());
        Assert.DoesNotContain("}}", Expression());
    }

    [Fact]
    public void The_product_policy_includes_the_fragment_after_the_gate()
    {
        var product = XElement.Parse(AzureApimPolicy.Product(AzureApimProviderTests.SampleRegistration, "ai-platform-"));
        Assert.Equal([AzureApimPolicy.GateFragment, AzureApimPolicy.FieldsFragment],
            product.Element("inbound")!.Elements("include-fragment").Select(e => (string)e.Attribute("fragment-id")!));
        var fragment = XDocument.Load(Path.Combine(Dir, "fragment-aip-request-fields.xml")).Root!;
        Assert.Equal("fragment", fragment.Name.LocalName);
        var never = fragment.Elements("set-header").Where(h => (string)h.Attribute("exists-action")! == "delete").Select(h => (string)h.Attribute("name")!);
        Assert.Equal(["openai-organization", "openai-project", "anthropic-workspace-id", "anthropic-user-profile-id"], never);
        // The gate no longer rewrites the body: the fragment does, on the text, after judging it.
        Assert.DoesNotContain("set-body", XDocument.Load(Path.Combine(Dir, "fragment-aip-registration-gate.xml")).Root!
            .Elements().Where(e => e.Name.LocalName == "choose").Last().ToString());
    }

    private static string Expression() =>
        (string)XDocument.Load(Path.Combine(Dir, "fragment-aip-request-fields.xml")).Root!.Elements("set-variable")
            .Single(e => (string)e.Attribute("name")! == "aip-fields").Attribute("value")!;

    private static string Fold(string code) => Regex.Replace(code.Trim(), @"\s+", " ");

    // ---- the interpreter judges as the emulator does ----

    private static IReadOnlyList<FieldRule> Rules(string set, string protocol) => set switch
    {
        "baseline" => RequestFields.Baseline(protocol),
        // OpenAI's own: the in-memory cache pinned.
        "openai" => RequestFields.Merge(RequestFields.Baseline(protocol),
            [FieldRule.Pin("prompt_cache_retention", "in_memory", Reason)], null),
        // An operator that pays for web search, and Claude Code's attribution id removed.
        "operator" => RequestFields.Merge(RequestFields.Baseline(protocol),
            [FieldRule.Strip("metadata.user_id", Reason, locked: true)],
            [FieldRule.RefuseType("tools[*]", "type", "web_search_*", Reason) with { Action = FieldAction.Allow }]),
        // A proxy: its own key and cache refused unless turned off, an end-user id removed, every vendor option refused.
        "proxy" => RequestFields.Merge(RequestFields.Baseline(protocol),
            [
                FieldRule.Refuse("api_key", Reason, locked: true), FieldRule.Strip("metadata.trace_user_id", Reason, locked: true),
                FieldRule.Strip("user", Reason), FieldRule.Allow("cache", Reason, new JsonObject { ["no-store"] = true }),
                FieldRule.Refuse("providerOptions.*", Reason),
            ], null),
        _ => throw new ArgumentException(set),
    };

    private static string PathOf(string protocol, bool countOnly) => protocol switch
    {
        "openai.chat" => "/openai/v1/chat/completions",
        "openai.responses" => "/openai/v1/responses",
        _ => countOnly ? "/anthropic/v1/messages/count_tokens" : "/anthropic/v1/messages",
    };

    private static (string Registration, string Route) Registration(string protocol, IReadOnlyList<FieldRule> rules, string deployment = "m", string[]? betas = null)
    {
        var model = new AzureApimModel("m", deployment, "m", "SE", [protocol], new Dictionary<string, IReadOnlyList<FieldRule>> { [protocol] = rules });
        var registration = AzureApimPolicy.RegistrationJson(new AzureApimRegistration("p", "a", "prod", "https://ai.tangkraft.test",
            DateTimeOffset.UnixEpoch, null, 0, 0, [model], new Dictionary<string, string>(), betas), "ai-platform-");
        // As the gate hands it on: the grant's entry, read by Newtonsoft.
        return (registration, JObject.Parse(registration)["models"]!["m"]!.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static JObject Apim(string protocol, IReadOnlyList<FieldRule> rules, string body, bool countOnly = false, string deployment = "m",
        string beta = "", string[]? betas = null, string? path = null)
    {
        var (registration, route) = Registration(protocol, rules, deployment, betas);
        return JObject.Parse(RequestFieldsExpression.Verdict(path ?? PathOf(protocol, countOnly), protocol.StartsWith("anthropic") ? "anthropic" : "openai",
            body, registration, route, "m", beta, AzureApimPolicy.BaselineJson()));
    }

    [Theory]
    // Responses
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej"}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","store":true}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","store":false}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","store":null}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","service_tier":"priority"}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","prompt_cache_retention":"24h"}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","prompt_cache_options":{"ttl":"30m"}}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","prompt_cache_options":{"ttl":"12h"}}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","include":["reasoning.encrypted_content","everything"]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"type":"item_reference","id":"msg_1"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"role":"user","content":[{"type":"input_file","file_id":"file_1"}]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"role":"user","content":[{"type":"input_text","text":"x","prompt_cache_breakpoint":{"ttl":"1h"}}]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":"function","name":"f"},{"type":"file_search","vector_store_ids":["vs_1"]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":"mcp","server_url":"https://x.test"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":"web_search_preview"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":"shell","environment":{"type":"local"}}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":"shell","environment":{"type":"container_auto"}}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":"shell"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"name":"untyped"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":{"type":"function"}}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":["function"]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","tools":[{"type":7}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","storage_routing":{"routing_key":"k"}}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","context_management":[{"type":"compaction"},{"type":"server_side"}]}""")]
    [InlineData("openai", "openai.responses", """{"model":"m","input":"Hej"}""")]
    [InlineData("openai", "openai.responses", """ { "input" : "Hej" ,"model":"m" } """)]
    [InlineData("openai", "openai.responses", """{"model":"m","input":"Hej","prompt_cache_retention":null,"store":null}""")]
    [InlineData("openai", "openai.responses", """{"model":"m","input":"Hej","prompt_cache_retention":"24h"}""")]
    [InlineData("openai", "openai.responses", """{}""")]
    // Chat
    [InlineData("baseline", "openai.chat", """{"model":"m","messages":[{"role":"user","content":"Hej"}]}""")]
    [InlineData("baseline", "openai.chat", """{"model":"m","messages":[{"role":"user","content":"Hej"}],"web_search_options":{}}""")]
    [InlineData("baseline", "openai.chat", """{"model":"m","messages":[{"role":"user","content":"Hej"}],"modalities":["text","audio"]}""")]
    [InlineData("baseline", "openai.chat", """{"model":"m","messages":[{"role":"user","content":[{"type":"file","file":{"file_id":"file_1"}}]}]}""")]
    [InlineData("baseline", "openai.chat", """{"model":"m","messages":[{"role":"assistant","audio":{"id":"audio_1"}}]}""")]
    [InlineData("baseline", "openai.chat", """{"model":"m","messages":[],"tools":[{"type":"function","function":{"name":"f"}},{"type":"custom","custom":{"name":"g"}}]}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"api_key":"sk-x"}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"cache":{"no-store":true}}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"cache":{"ttl":600}}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"metadata":{"trace_user_id":"u","team":"t"}}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"metadata":{"team":"t","trace_user_id":"u"},"user":"u"}""")]
    [InlineData("proxy", "openai.chat", """{"user":"u","metadata":{"trace_user_id":"u"}}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"providerOptions":{"gateway":{"order":["x"]}}}""")]
    [InlineData("proxy", "openai.chat", """{"model":"m","messages":[],"providerOptions":{}}""")]
    // Messages
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[{"role":"user","content":"Hej"}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[{"role":"user","content":[{"type":"text","text":"Hej","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"system":[{"type":"text","text":"s","cache_control":{"type":"ephemeral","ttl":"5m"}}],"messages":[]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"web_search_20250305","name":"web_search"}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"code_execution_20250825","name":"c"}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"bash_20250124","name":"bash"},{"name":"Read","input_schema":{"type":"object"}}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"bash_tool_x","name":"bash"}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"container":"c_1"}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"mcp_servers":[]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"file","file_id":"f"}}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[{"role":"user","content":[{"type":"image","source":{"type":"url","url":"https://x.test/a.png"}}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[{"role":"user","content":[{"type":"container_upload","file_id":"f"}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"diagnostics":{"previous_message_id":"msg_1"}}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[{"role":"assistant","content":[{"type":"tool_use","id":"t","name":"Read","input":{"type":"x","cache_control":{"ttl":"1h"}}}]}]}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"web_search_20250305","name":"web_search"}],"metadata":{"user_id":"u"}}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"web_search_20260209","name":"web_search"}]}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"web_search_20260209","name":"web_search","allowed_callers":["direct"]}]}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","max_tokens":64,"messages":[],"tools":[{"type":"web_fetch_20250910","name":"web_fetch"}]}""")]
    [InlineData("operator", "anthropic.messages", """{"metadata":{"user_id":"u"},"model":"m"}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","metadata":{"user_id":"u"}}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","metadata":{"user_id":null}}""")]
    [InlineData("operator", "anthropic.messages", """{"model":"m","metadata":{"a":1,"user_id":"u","b":2}}""")]
    // What no strict reader takes, and a member named twice on a ruled path.
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","store":false,"store":true}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","prompt_cache_options":{"ttl":"30m","ttl":"24h"}}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","messages":[{"role":"user","content":[{"type":"text","text":"x","cache_control":{"ttl":"5m","ttl":"1h"}}]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m",/* c */"input":"Hej"}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej","temperature":NaN}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"Hej",}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m"} {}""")]
    [InlineData("baseline", "openai.responses", """{'model':'m'}""")]
    public void The_gateway_judges_and_edits_a_body_as_the_platform_does(string set, string protocol, string body)
    {
        var rules = Rules(set, protocol);
        var emulator = RequestFields.Check(Encoding.UTF8.GetBytes(body), rules, passthrough: true, countOnly: false);
        var apim = Apim(protocol, rules, body);
        if (emulator.Refused)
        {
            Assert.Equal(emulator.Code, (string?)apim["code"]);
            Assert.Equal(emulator.Field, (string?)apim["param"]);
            Assert.Equal(400, (int)apim["status"]!);
            Assert.StartsWith(emulator.Field == "body" ? "The request body is not JSON" : emulator.Field + ":", (string)apim["message"]!);
            return;
        }
        Assert.Null(apim["code"]);
        var expected = Encoding.UTF8.GetString(RequestFields.Apply(Encoding.UTF8.GetBytes(body), emulator));
        Assert.Equal(expected, (string?)apim["body"] ?? body);
        Assert.Equal(expected != body, apim["body"] is not null);
    }

    [Fact]
    public void A_count_tokens_request_is_judged_but_gets_nothing_added()
    {
        var rules = Rules("baseline", "anthropic.messages").Append(FieldRule.Pin("speed", "standard", Reason)).ToList();
        Assert.Equal("""{"speed":"standard","model":"m"}""", (string?)Apim("anthropic.messages", rules, """{"model":"m"}""")["body"]);
        Assert.Null(Apim("anthropic.messages", rules, """{"model":"m"}""", countOnly: true)["body"]);
        Assert.Equal("field_not_allowed", (string?)Apim("anthropic.messages", rules, """{"model":"m","container":"c"}""", countOnly: true)["code"]);
    }

    [Fact]
    public void The_deployment_name_replaces_the_callers_and_every_other_character_stays()
    {
        const string body = """{ "input":"Hej" , "model" : "m",  "store":null}""";
        var verdict = Apim("openai.responses", Rules("openai", "openai.responses"), body, deployment: "gpt-5-mini-eu");
        Assert.Equal("""{"prompt_cache_retention":"in_memory", "input":"Hej" , "model" : "gpt-5-mini-eu",  "store":false}""", (string?)verdict["body"]);
    }

    [Fact]
    public void A_member_named_twice_anywhere_is_refused_by_the_gateway_which_is_stricter_than_the_platform()
    {
        // The emulator checks for a second name only on a ruled path; the gateway's scanner checks every object.
        const string body = """{"model":"m","max_tokens":64,"messages":[{"role":"assistant","content":[{"type":"tool_use","id":"t","name":"Read","input":{"path":"a","path":"b"}}]}]}""";
        Assert.False(RequestFields.Check(Encoding.UTF8.GetBytes(body), Rules("baseline", "anthropic.messages"), true, false).Refused);
        var apim = Apim("anthropic.messages", Rules("baseline", "anthropic.messages"), body);
        Assert.Equal("invalid_request", (string?)apim["code"]);
        Assert.Equal("messages[0].content[0].input.path", (string?)apim["param"]);
        // A name written with an escape is the same name.
        Assert.Equal("store", (string?)Apim("openai.responses", Rules("baseline", "openai.responses"), """{"model":"m","store":false,"store":true}""")["param"]);
    }

    [Theory]
    [InlineData("/openai/v1/files", "openai.chat", 404, "not_found")]
    [InlineData("/openai/v1/responses/resp_1/cancel", "openai.chat", 404, "not_found")]
    [InlineData("/openai/v1/responses", "openai.chat", 403, "model_not_allowed")]
    [InlineData("/openai/v1/messages", "openai.chat", 404, "not_found")]
    [InlineData("/openai/v1/chat/completions/", "openai.chat", 0, null)]
    public void The_protocol_is_read_from_the_path_and_must_be_one_the_grant_offers(string path, string protocol, int status, string? code)
    {
        var verdict = Apim(protocol, Rules("baseline", protocol), """{"model":"m","messages":[]}""", path: path);
        Assert.Equal(code, (string?)verdict["code"]);
        if (code is not null) Assert.Equal(status, (int)verdict["status"]!);
    }

    [Fact]
    public void An_anthropic_beta_outside_the_registrations_list_is_refused()
    {
        var rules = Rules("baseline", "anthropic.messages");
        const string body = """{"model":"m","messages":[]}""";
        Assert.Null(Apim("anthropic.messages", rules, body, beta: "context-1m-2025-08-07", betas: null)["code"]);
        Assert.Null(Apim("anthropic.messages", rules, body, beta: "context-1m-2025-08-07, interleaved-thinking-2025-05-14", betas: ["interleaved-thinking-2025-05-14", "context-1m-2025-08-07"])["code"]);
        var refused = Apim("anthropic.messages", rules, body, beta: "context-1m-2025-08-07,files-api-2025-04-14", betas: ["context-1m-2025-08-07"]);
        Assert.Equal("invalid_request", (string?)refused["code"]);
        Assert.Equal("anthropic-beta: 'files-api-2025-04-14' is not offered by this platform.", (string?)refused["message"]);
    }

    [Fact]
    public void The_registration_carries_only_what_differs_from_the_baseline()
    {
        var (unchanged, _) = Registration("openai.chat", Rules("baseline", "openai.chat"));
        Assert.Null(JObject.Parse(unchanged)["models"]!["m"]!["fields"]);
        var (changed, _) = Registration("anthropic.messages", Rules("operator", "anthropic.messages"));
        var delta = JObject.Parse(changed)["models"]!["m"]!["fields"]!["anthropic.messages"]!;
        Assert.Equal(["metadata.user_id", "tools[*]{type=web_search_*}"], delta["set"]!.Select(r => (string)r["p"]!).Order(StringComparer.Ordinal));
        Assert.Null(delta["drop"]);
        Assert.DoesNotContain("{{", changed);
        Assert.DoesNotContain("}}", changed);
    }
}
