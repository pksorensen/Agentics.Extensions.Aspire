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
    // Below the paths the first version ruled: untyped item references, tool-call outputs, tool search outputs,
    // nested cache writes and file sources (see Nested_members_that_reach_stored_state_or_price_are_refused).
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"id":"msg_abc"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"type":null,"id":"msg_abc"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"role":"user","content":"x"},{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"y"}]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"type":"function_call_output","call_id":"c","output":[{"type":"input_file","file_id":"file_1"}]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"type":"computer_call_output","call_id":"c","output":{"type":"computer_screenshot","file_id":"file_1"}}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"type":"function_call_output","call_id":"c","output":"ok"}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":[{"type":"tool_search_output","tools":[{"type":"function","name":"f"},{"type":"mcp","server_url":"https://x.test"}]}]}""")]
    [InlineData("baseline", "openai.responses", """{"model":"m","input":"hi","tools":[{"type":"web_search","external_web_access":false}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"content","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"search_result","source":"https://x.test","title":"t","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"search_result","source":"https://x.test","title":"t","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"5m"}}]}]}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"content","content":[{"type":"image","source":{"type":"file","file_id":"file_1"}}]}}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"web_fetch_tool_result","tool_use_id":"t","content":{"type":"web_fetch_result","url":"https://x.test","content":{"type":"document","source":{"type":"text","media_type":"text/plain","data":"x"},"cache_control":{"type":"ephemeral","ttl":"1h"}}}}]}]}""")]
    [InlineData("baseline", "anthropic.messages", """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":"x"}],"tools":[{"type":"web_search_20250305","name":"web_search","max_uses":8}]}""")]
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
    [InlineData("/openai/v1/chat/completions", "openai.chat", 0, null)]
    [InlineData("/openai/v1/responses", "openai.responses", 0, null)]
    [InlineData("/anthropic/v1/messages", "anthropic.messages", 0, null)]
    [InlineData("/anthropic/v1/messages/count_tokens", "anthropic.messages", 0, null)]
    // Azure OpenAI's classic paths serve the deployment the path names and ignore the body's model: a granted model
    // in the body must not open a deployment outside the grant (a Global one, say).
    [InlineData("/openai/deployments/other-global/chat/completions", "openai.chat", 404, "not_found")]
    [InlineData("/openai/deployments/other-global/responses", "openai.responses", 404, "not_found")]
    [InlineData("/openai/deployments/other-global/embeddings", "openai.chat", 404, "not_found")]
    [InlineData("/openai/v1/deployments/other-global/chat/completions", "openai.chat", 404, "not_found")]
    [InlineData("/openai/chat/completions", "openai.chat", 404, "not_found")]
    [InlineData("/openai/v1/x/responses", "openai.responses", 404, "not_found")]
    [InlineData("/openai/v1/chat/completions//", "openai.chat", 404, "not_found")]
    [InlineData("/OpenAI/v1/chat/completions", "openai.chat", 404, "not_found")]
    [InlineData("/anthropic/messages", "anthropic.messages", 404, "not_found")]
    [InlineData("/anthropic/x/v1/messages", "anthropic.messages", 404, "not_found")]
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

    // ---- nested members: refused by name on both, not merely alike ----

    /// <summary>The emulator's check and the gateway's interpreter on one body: both refuse with field_not_allowed
    /// naming <paramref name="param"/> (null: both let it through unchanged in what they judge).</summary>
    private static void Both(string protocol, IReadOnlyList<FieldRule> rules, string body, string? param)
    {
        var emulator = RequestFields.Check(Encoding.UTF8.GetBytes(body), rules, passthrough: true, countOnly: false);
        var full = RequestFields.Check(Encoding.UTF8.GetBytes(body), rules, passthrough: false, countOnly: false);
        var apim = Apim(protocol, rules, body);
        if (param is null)
        {
            Assert.False(emulator.Refused, emulator.Message);
            Assert.False(full.Refused, full.Message);
            Assert.Null((string?)apim["code"]);
            return;
        }
        Assert.Equal(("field_not_allowed", param), (emulator.Code, emulator.Field));
        Assert.Equal(("field_not_allowed", param), (full.Code, full.Field));
        Assert.Equal("field_not_allowed", (string?)apim["code"]);
        Assert.Equal(param, (string?)apim["param"]);
        Assert.Equal(400, (int)apim["status"]!);
    }

    [Theory]
    // An item reference with its type left out or null (the SDK's ItemReference: type?: 'item_reference' | null).
    [InlineData("""{"model":"m","input":[{"id":"msg_abc"}]}""", "input[0].id")]
    [InlineData("""{"model":"m","input":[{"type":null,"id":"msg_abc"}]}""", "input[0].id")]
    [InlineData("""{"model":"m","input":[{"role":"user","content":"x"},{"role":"user","content":"y","id":"msg_abc"}]}""", "input[1].id")]
    [InlineData("""{"model":"m","input":"hi"}""", null)]
    [InlineData("""{"model":"m","input":[{"role":"user","content":"x"}]}""", null)]
    [InlineData("""{"model":"m","input":[{"role":"user","content":"x","id":null}]}""", null)]
    [InlineData("""{"model":"m","input":[{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"y"}]}]}""", null)]
    [InlineData("""{"model":"m","input":[{"type":"reasoning","id":"rs_1","summary":[],"encrypted_content":"e"}]}""", null)]
    [InlineData("""{"model":"m","input":[{"type":"function_call","id":"fc_1","call_id":"c","name":"f","arguments":"{}"}]}""", null)]
    // Uploaded files through a tool call's output (function_call_output, custom_tool_call_output: a list;
    // computer_call_output: one screenshot).
    [InlineData("""{"model":"m","input":[{"type":"function_call_output","call_id":"c","output":[{"type":"input_file","file_id":"file_1"}]}]}""", "input[0].output[0].file_id")]
    [InlineData("""{"model":"m","input":[{"type":"custom_tool_call_output","call_id":"c","output":[{"type":"input_image","file_id":"file_1"}]}]}""", "input[0].output[0].file_id")]
    [InlineData("""{"model":"m","input":[{"type":"computer_call_output","call_id":"c","output":{"type":"computer_screenshot","file_id":"file_1"}}]}""", "input[0].output.file_id")]
    [InlineData("""{"model":"m","input":[{"type":"function_call_output","call_id":"c","output":[{"type":"input_text","text":"x","prompt_cache_breakpoint":{"ttl":"24h"}}]}]}""", "input[0].output[0].prompt_cache_breakpoint.ttl")]
    [InlineData("""{"model":"m","input":[{"type":"function_call_output","call_id":"c","output":"ok"}]}""", null)]
    [InlineData("""{"model":"m","input":[{"type":"function_call_output","call_id":"c","output":[{"type":"input_text","text":"x"},{"type":"input_image","image_url":"data:image/png;base64,AA=="}]}]}""", null)]
    [InlineData("""{"model":"m","input":[{"type":"computer_call_output","call_id":"c","output":{"type":"computer_screenshot","image_url":"data:image/png;base64,AA=="}}]}""", null)]
    // Tools handed over in a tool search output are tools of the request.
    [InlineData("""{"model":"m","input":[{"type":"tool_search_output","tools":[{"type":"function","name":"f"},{"type":"web_search"}]}]}""", "input[0].tools[1].type")]
    [InlineData("""{"model":"m","input":[{"type":"tool_search_output","tools":[{"type":"mcp","server_label":"s","server_url":"https://x.test"}]}]}""", "input[0].tools[0].type")]
    [InlineData("""{"model":"m","input":[{"type":"tool_search_output","tools":[{"type":"namespace","name":"n","tools":[]},{"type":"function","name":"f"}]}]}""", null)]
    public void Responses_members_that_reach_stored_state_or_price_are_refused(string body, string? param) =>
        Both("openai.responses", Rules("baseline", "openai.responses"), body, param);

    [Theory]
    // (a) a document whose source is content; (b) tool_result → search_result → text; (c) tool_result → document →
    // content source → text; the document a web fetch result holds.
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"content","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}}]}]}""", "messages[0].content[0].source.content[0].cache_control.ttl")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"search_result","source":"https://x.test","title":"t","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}]}]}""", "messages[0].content[0].content[0].content[0].cache_control.ttl")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"document","source":{"type":"content","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}}]}]}]}""", "messages[0].content[0].content[0].source.content[0].cache_control.ttl")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"web_fetch_tool_result","tool_use_id":"t","content":{"type":"web_fetch_result","url":"https://x.test","content":{"type":"document","source":{"type":"text","media_type":"text/plain","data":"x"},"cache_control":{"type":"ephemeral","ttl":"1h"}}}}]}]}""", "messages[0].content[0].content.content.cache_control.ttl")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"web_fetch_tool_result","tool_use_id":"t","content":{"type":"web_fetch_result","url":"https://x.test","content":{"type":"document","source":{"type":"content","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}}}}]}]}""", "messages[0].content[0].content.content.source.content[0].cache_control.ttl")]
    // The control: the place the first version ruled.
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}""", "messages[0].content[0].cache_control.ttl")]
    // A file from the Files API in an image of a content source, at the top, in a tool result and in a web fetch.
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"content","content":[{"type":"image","source":{"type":"file","file_id":"file_1"}}]}}]}]}""", "messages[0].content[0].source.content[0].source.type")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"document","source":{"type":"content","content":[{"type":"image","source":{"type":"file","file_id":"file_1"}}]}}]}]}]}""", "messages[0].content[0].content[0].source.content[0].source.type")]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"web_fetch_tool_result","tool_use_id":"t","content":{"type":"web_fetch_result","url":"https://x.test","content":{"type":"document","source":{"type":"file","file_id":"file_1"}}}}]}]}""", "messages[0].content[0].content.content.source.type")]
    // Five minutes, or no ttl, at every new place; a search result's source is a URL string, not ruled.
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"content","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"5m"}},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"AA=="},"cache_control":{"type":"ephemeral"}}]}}]}]}""", null)]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"search_result","source":"https://x.test","title":"t","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"5m"}}]}]}]}]}""", null)]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"search_result","source":"https://x.test","title":"t","content":[{"type":"text","text":"x"}]}]}]}""", null)]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"user","content":[{"type":"web_fetch_tool_result","tool_use_id":"t","content":{"type":"web_fetch_result","url":"https://x.test","content":{"type":"document","source":{"type":"text","media_type":"text/plain","data":"x"},"cache_control":{"type":"ephemeral","ttl":"5m"}}}}]}]}""", null)]
    [InlineData("""{"model":"m","max_tokens":8,"messages":[{"role":"assistant","content":[{"type":"tool_use","id":"t","name":"Read","input":{"source":{"content":[{"cache_control":{"ttl":"1h"}}]}}}]}]}""", null)]
    public void Messages_cache_writes_and_file_sources_below_a_block_are_refused(string body, string? param) =>
        Both("anthropic.messages", Rules("baseline", "anthropic.messages"), body, param);

    [Fact]
    public void Hosted_web_search_from_the_coding_CLIs_is_refused_unless_the_operator_allows_it()
    {
        // Codex CLI (0.170.0, default config) sends the cached web search on every turn; the CLI's
        // web_search = "disabled" leaves it out. Claude Code's WebSearch tool is Anthropic's server search.
        // Hosted search is billed per call, so it is refused by default (spec §9.10); an operator who pays for it
        // allows the family.
        const string codex = """{"model":"m","input":"hi","tools":[{"type":"function","name":"shell"},{"type":"web_search","external_web_access":false}]}""";
        const string codexDisabled = """{"model":"m","input":"hi","tools":[{"type":"function","name":"shell"}]}""";
        const string claudeCode = """{"model":"m","max_tokens":8,"messages":[{"role":"user","content":"x"}],"tools":[{"type":"web_search_20250305","name":"web_search","max_uses":8}]}""";
        Both("openai.responses", Rules("baseline", "openai.responses"), codex, "tools[1].type");
        Both("openai.responses", Rules("baseline", "openai.responses"), codexDisabled, null);
        Both("anthropic.messages", Rules("baseline", "anthropic.messages"), claudeCode, "tools[0].type");
        var allowSearch = RequestFields.Merge(RequestFields.Baseline("openai.responses"), [],
            [FieldRule.RefuseType("tools[*]", "type", "web_search*", Reason) with { Action = FieldAction.Allow }]);
        Both("openai.responses", allowSearch, codex, null);
        Both("anthropic.messages", Rules("operator", "anthropic.messages"), claudeCode, null);
    }

    [Fact]
    public void An_untyped_rule_names_one_member_of_the_elements_of_an_array_and_reaches_the_gateway()
    {
        Assert.Throws<FormatException>(() => FieldRule.RefuseUntyped("input", "type", "id", Reason));
        Assert.Throws<FormatException>(() => FieldRule.RefuseUntyped("input[*]", "type", "id[*]", Reason));
        var rule = FieldRule.RefuseUntyped("input[*]", "type", "id", Reason);
        Assert.Equal("input[*].id", rule.Path);
        Assert.Equal("type", (string?)AzureApimPolicy.RuleJson(rule)["u"]);
        Assert.Null(AzureApimPolicy.RuleJson(FieldRule.Refuse("input[*].content[*].file_id", Reason))["u"]);
    }
}
