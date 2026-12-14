using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The member paths below the top two levels (<see cref="FieldPath"/>): array wildcards, deeper nesting, an object's
/// every member, and typed arrays (<c>tools[*]{type}</c>), with the same raw-bytes, fail-closed and named-twice
/// semantics as the top-level rules.
/// </summary>
public sealed class RequestFieldsPathTests
{
    private static byte[] B(string json) => Encoding.UTF8.GetBytes(json);

    private static RequestFields.Verdict Check(string json, IReadOnlyList<FieldRule> rules, bool passthrough = false) =>
        RequestFields.Check(B(json), rules, passthrough, countOnly: false);

    // ---- the grammar ----

    [Theory]
    [InlineData("store", 1, false, null, null)]
    [InlineData("prompt_cache_options.ttl", 2, false, null, null)]
    [InlineData("diagnostics.previous_message_id", 2, false, null, null)]
    [InlineData("include[*]", 1, true, null, null)]
    [InlineData("messages[*].content[*].cache_control.ttl", 4, true, null, null)]
    [InlineData("providerOptions.*", 2, false, null, null)]
    [InlineData("tools[*]{type}", 1, true, "type", null)]
    [InlineData("tools[*]{type=web_search_*}", 1, true, "type", "web_search_*")]
    [InlineData("messages[*].content[*]{type=container_upload}", 2, true, "type", "container_upload")]
    public void A_path_of_the_grammar_parses(string path, int steps, bool each, string? predicate, string? pattern)
    {
        var parsed = FieldPath.Parse(path);
        Assert.Equal(steps, parsed.Steps.Count);
        Assert.Equal(each, parsed.Steps.Any(s => s.Each));
        Assert.Equal(predicate, parsed.Predicate);
        Assert.Equal(pattern, parsed.Pattern);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("..ttl")]                  // no recursive descent
    [InlineData("*")]                      // the first step names a member
    [InlineData("a[0]")]                   // no index
    [InlineData("a[*]b")]
    [InlineData("tools{type}")]            // a predicate follows an array step
    [InlineData("tools[*]{type")]
    [InlineData("tools[*]{type=a*b}")]     // '*' ends a pattern
    [InlineData("tools[*]{}")]
    [InlineData("a.b c")]
    public void A_path_outside_the_grammar_is_refused(string path) => Assert.Throws<FormatException>(() => FieldPath.Parse(path));

    [Theory]
    [InlineData("store", true)]
    [InlineData("metadata.user_id", true)]
    [InlineData("a.b.c", false)]
    [InlineData("include[*]", false)]
    [InlineData("providerOptions.*", false)]
    public void Only_the_top_two_levels_without_wildcards_are_simple(string path, bool simple) => Assert.Equal(simple, FieldPath.Parse(path).IsSimple);

    [Theory]
    [InlineData("bash_*", "bash_20250124", true, true)]
    [InlineData("tool_search_tool_*", "tool_search_tool_regex_20251119", true, true)]
    [InlineData("computer_*", "computer_20251124", true, true)]
    [InlineData("bash_*", "bash_code_execution_20250825", true, false)]   // starts like it, is something else
    [InlineData("bash_*", "bash_latest", true, false)]
    [InlineData("web_search_*", "web_search_2025_08_26", true, true)]
    [InlineData("web_search*", "web_search_preview", false, true)]
    [InlineData("web_search_*", "web_search_anything", false, true)]
    [InlineData("custom", "custom", true, true)]
    [InlineData("custom", "customer", true, false)]
    public void A_type_pattern_matches_a_dated_name_in_a_list_and_a_prefix_in_a_family(string pattern, string type, bool list, bool matches) =>
        Assert.Equal(matches, FieldPath.Matches(pattern, type, list));

    // ---- nested and wildcard members ----

    private static readonly FieldRule[] Cache =
    [
        FieldRule.Allow("messages[*].content[*].cache_control.ttl", "price", "5m"),
        FieldRule.Allow("tools[*].cache_control.ttl", "price", "5m"),
        FieldRule.Refuse("diagnostics.previous_message_id", "stored state"),
        FieldRule.Allow("include[*]", "outputs", "reasoning.encrypted_content", "message.output_text.logprobs"),
        FieldRule.Refuse("providerOptions.*", "vendor options"),
    ];

    [Theory]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":"a"},{"type":"text","text":"b","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}""",
        "messages[0].content[1].cache_control.ttl")]
    [InlineData("""{"messages":[{"role":"user","content":"a"},{"role":"user","content":[{"type":"text","text":"b","cache_control":{"ttl":"1h"}}]}]}""",
        "messages[1].content[0].cache_control.ttl")]
    [InlineData("""{"tools":[{"name":"t","input_schema":{"type":"object"},"cache_control":{"type":"ephemeral","ttl":"12h"}}]}""", "tools[0].cache_control.ttl")]
    [InlineData("""{"diagnostics":{"previous_message_id":"msg_1"}}""", "diagnostics.previous_message_id")]
    [InlineData("""{"include":["reasoning.encrypted_content","file_search_call.results"]}""", "include[1]")]
    [InlineData("""{"providerOptions":{"anthropic":{"container":"c"}}}""", "providerOptions.anthropic")]
    public void A_nested_member_is_refused_by_its_concrete_path(string json, string field)
    {
        var verdict = Check(json, Cache);
        Assert.True(verdict.Refused);
        Assert.False(verdict.Malformed);
        Assert.Equal(field, verdict.Field);
        Assert.StartsWith(field + ":", verdict.Message);
    }

    [Theory]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":"b","cache_control":{"type":"ephemeral"}}]}]}""")]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":"b","cache_control":{"type":"ephemeral","ttl":"5m"}}]}]}""")]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":"b","cache_control":{"ttl":null}}]}]}""")]   // null is absent
    [InlineData("""{"messages":[{"role":"user","content":[null,{"type":"text","text":"b","cache_control":null}]}]}""")]
    [InlineData("""{"messages":"not an array","tools":{"not":"an array"}}""")]   // nothing to find (the upstream refuses the shape)
    // A tool's schema and a tool call's input are the caller's data, never ruled.
    [InlineData("""{"tools":[{"name":"t","input_schema":{"type":"object","properties":{"cache_control":{"ttl":"1h"}}}}]}""")]
    [InlineData("""{"messages":[{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"t","input":{"cache_control":{"ttl":"1h"},"ttl":"1h"}}]}]}""")]
    [InlineData("""{"include":[],"diagnostics":{"previous_message_id":null},"providerOptions":{}}""")]
    public void Allowed_values_absence_null_and_user_data_pass(string json)
    {
        var verdict = Check(json, Cache);
        Assert.False(verdict.Refused, verdict.Message);
    }

    [Theory]
    [InlineData("""{"messages":[{"content":[{"cache_control":{"ttl":"5m","ttl":"1h"}}]}]}""", "messages[0].content[0].cache_control.ttl")]
    [InlineData("""{"messages":[{"content":[{"cache_control":{"ttl":"5m"},"cache_control":{"ttl":"1h"}}]}]}""", "messages[0].content[0].cache_control")]
    [InlineData("""{"messages":[{"content":[],"content":[{"cache_control":{"ttl":"1h"}}]}]}""", "messages[0].content")]
    [InlineData("""{"diagnostics":{"previous_message_id":null,"previous_message_id":"msg_1"}}""", "diagnostics.previous_message_id")]
    [InlineData("""{"providerOptions":{"a":{},"a":{}}}""", "providerOptions.a")]
    public void A_member_named_twice_on_a_ruled_path_is_malformed_at_any_depth(string json, string field)
    {
        var verdict = Check(json, Cache);
        Assert.True(verdict.Refused);
        Assert.True(verdict.Malformed);
        Assert.Equal("invalid_request", verdict.Code);
        Assert.Equal(field, verdict.Field);
    }

    [Fact]
    public void A_member_named_twice_in_the_callers_own_data_is_not_judged()
    {
        var json = """{"messages":[{"content":[{"type":"tool_use","input":{"ttl":"a","ttl":"b"}}]}]}""";
        Assert.False(Check(json, Cache).Refused);
    }

    [Fact]
    public void A_nested_rule_never_edits_so_the_passthrough_plane_sends_the_bytes_as_they_came()
    {
        var json = """{"model":"m","messages":[{"role":"user","content":[{"type":"text","text":"b","cache_control":{"type":"ephemeral","ttl":"5m"}}]}]}""";
        var verdict = Check(json, [.. Cache, FieldRule.Strip("user", "attribution")], passthrough: true);
        Assert.False(verdict.Refused);
        Assert.False(verdict.Changes);
        Assert.Equal(json, Encoding.UTF8.GetString(RequestFields.Apply(B(json), verdict)));
    }

    [Fact]
    public void A_strip_below_the_top_two_levels_is_refused_never_half_applied()
    {
        var rules = new[] { FieldRule.Strip("a.b.c", "attribution") };
        var verdict = Check("""{"a":{"b":{"c":"x"}}}""", rules);
        Assert.True(verdict.Refused);
        Assert.Equal("a.b.c", verdict.Field);
        Assert.False(Check("""{"a":{"b":{}}}""", rules).Refused);
    }

    // ---- typed arrays ----

    private static readonly FieldRule[] Tools =
    [
        FieldRule.Types("tools[*]", "type", "client tools only", [null, "custom", "bash_*", "text_editor_*", "computer_*", "computer_toolset_*", "tool_search_tool_*"],
            new TypeCondition("web_search_*", "allowed_callers", new JsonArray("direct"), "code execution may call it", FromDate: "20260209")),
        FieldRule.RefuseType("tools[*]", "type", "web_search_*", "billed per call"),
        FieldRule.RefuseType("tools[*]", "type", "code_execution_*", "kept 30 days"),
        FieldRule.RefuseType("tools[*]", "type", "mcp_toolset", "third party", locked: true),
    ];

    [Theory]
    [InlineData("""{"tools":[{"name":"Read","input_schema":{"type":"object"}}]}""")]                                     // Claude Code's tools: no type
    [InlineData("""{"tools":[{"type":"custom","name":"t","input_schema":{"type":"object"}}]}""")]
    [InlineData("""{"tools":[{"type":"bash_20250124","name":"bash"},{"type":"text_editor_20250728","name":"str_replace_based_edit_tool"}]}""")]
    [InlineData("""{"tools":[{"type":"computer_20251124"},{"type":"tool_search_tool_regex_20251119"},{"type":"computer_toolset_20260101"}]}""")]
    [InlineData("""{"tools":[]}""")]
    [InlineData("""{"tools":null}""")]
    [InlineData("""{"tools":[{"type":null,"name":"t"}]}""")]                                                            // null is absent
    public void A_client_tool_passes_the_type_list(string json) => Assert.False(Check(json, Tools).Refused, Check(json, Tools).Message);

    [Theory]
    [InlineData("""{"tools":[{"name":"a"},{"type":"web_search_20250305","name":"web_search"}]}""", "tools[1].type", "billed per call")]
    [InlineData("""{"tools":[{"type":"code_execution_20250825","name":"code_execution"}]}""", "tools[0].type", "kept 30 days")]
    [InlineData("""{"tools":[{"type":"mcp_toolset","mcp_server_name":"x"}]}""", "tools[0].type", "third party")]
    [InlineData("""{"tools":[{"type":"bash_code_execution_20250825"}]}""", "tools[0].type", "client tools only")]   // not a bash tool
    [InlineData("""{"tools":[{"type":"brand_new_tool_20270101"}]}""", "tools[0].type", "client tools only")]          // a type nobody judged
    [InlineData("""{"tools":[{"type":42}]}""", "tools[0].type", "client tools only")]
    [InlineData("""{"tools":["bash"]}""", "tools[0]", "client tools only")]
    [InlineData("""{"tools":{"type":"custom"}}""", "tools", "client tools only")]
    public void A_server_tool_or_an_unknown_type_is_refused_and_the_list_fails_closed(string json, string field, string reason)
    {
        var verdict = Check(json, Tools);
        Assert.True(verdict.Refused);
        Assert.Equal(field, verdict.Field);
        Assert.Contains(reason, verdict.Message);
    }

    [Fact]
    public void A_type_member_named_twice_is_malformed()
    {
        var verdict = Check("""{"tools":[{"type":"custom","type":"web_search_20250305"}]}""", Tools);
        Assert.True(verdict.Malformed);
        Assert.Equal("tools[0].type", verdict.Field);
    }

    [Fact]
    public void An_operator_allows_one_family_and_the_lists_conditions_still_hold()
    {
        var rules = RequestFields.Merge(Tools, [], [new FieldRule("tools[*]{type=web_search_*}", FieldAction.Allow, "operator")]);
        Assert.False(Check("""{"tools":[{"type":"web_search_20250305","name":"web_search"}]}""", rules).Refused);
        // From 20260209 on, the tool may be called from code execution unless allowed_callers says otherwise.
        var dated = Check("""{"tools":[{"type":"web_search_20260209","name":"web_search"}]}""", rules);
        Assert.True(dated.Refused);
        Assert.Equal("tools[0].allowed_callers", dated.Field);
        Assert.False(Check("""{"tools":[{"type":"web_search_20260209","name":"web_search","allowed_callers":["direct"]}]}""", rules).Refused);
        Assert.True(Check("""{"tools":[{"type":"web_search_20260209","allowed_callers":["direct","code_execution_20260120"]}]}""", rules).Refused);
        // Another family stays refused.
        Assert.True(Check("""{"tools":[{"type":"code_execution_20250825"}]}""", rules).Refused);
    }

    [Fact]
    public void A_condition_on_a_listed_type_applies_without_any_family()
    {
        var rules = new[]
        {
            FieldRule.Types("tools[*]", "type", "client tools", ["function", "shell"], new TypeCondition("shell", "environment.type", "local", "a hosted shell is a container")),
        };
        Assert.False(Check("""{"tools":[{"type":"shell","environment":{"type":"local"}}]}""", rules).Refused);
        var hosted = Check("""{"tools":[{"type":"function","name":"f"},{"type":"shell","environment":{"type":"container_auto"}}]}""", rules);
        Assert.Equal("tools[1].environment.type", hosted.Field);
        Assert.Equal("tools[0].environment.type", Check("""{"tools":[{"type":"shell"}]}""", rules).Field);
    }

    [Fact]
    public void Without_a_list_an_unmatched_element_passes_and_a_family_is_refused_where_it_is()
    {
        var rules = new[] { FieldRule.RefuseType("input[*]", "type", "item_reference", "stored state") };
        Assert.False(Check("""{"input":"Hej"}""", rules).Refused);                                     // input may be a string
        Assert.False(Check("""{"input":[{"role":"user","content":"Hej"},"x",{"type":"message"}]}""", rules).Refused);
        Assert.Equal("input[1].type", Check("""{"input":[{"role":"user","content":"Hej"},{"type":"item_reference","id":"msg_1"}]}""", rules).Field);
    }

    [Fact]
    public void A_typed_family_nested_in_messages_is_judged_per_block()
    {
        var rules = new[] { FieldRule.RefuseType("messages[*].content[*]", "type", "container_upload", "stored state") };
        Assert.False(Check("""{"messages":[{"role":"user","content":"Hej"},{"role":"user","content":[{"type":"text","text":"x"}]}]}""", rules).Refused);
        Assert.Equal("messages[1].content[0].type",
            Check("""{"messages":[{"role":"user","content":"Hej"},{"role":"user","content":[{"type":"container_upload","file_id":"f"}]}]}""", rules).Field);
    }

    // ---- the protocol baselines on realistic bodies ----

    [Fact]
    public void A_claude_code_request_passes_the_messages_baseline_with_only_its_user_id_removed()
    {
        var json = """
            {"model":"m","max_tokens":32000,"stream":true,"metadata":{"user_id":"user_abc_account_def_session_ghi"},
             "system":[{"type":"text","text":"You are Claude Code","cache_control":{"type":"ephemeral"}}],
             "messages":[{"role":"user","content":[{"type":"text","text":"hi","cache_control":{"type":"ephemeral"}}]},
                         {"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Read","input":{"file_path":"/a","type":"x"}}]},
                         {"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":[{"type":"text","text":"ok"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"AA=="}}]}]}],
             "tools":[{"name":"Read","description":"r","input_schema":{"type":"object","properties":{"type":{"type":"string"}}}},
                      {"name":"Bash","input_schema":{"type":"object"},"cache_control":{"type":"ephemeral"}}],
             "thinking":{"type":"enabled","budget_tokens":1024},
             "context_management":{"edits":[{"type":"clear_thinking_20251015"}]}}
            """;
        var verdict = Check(json, RequestFields.Baseline(DataPlane.Anthropic));
        Assert.False(verdict.Refused, verdict.Message);
        Assert.Equal(["metadata.user_id"], verdict.Strip);
    }

    [Theory]
    [InlineData("""{"model":"m","messages":[],"cache_control":{"type":"ephemeral","ttl":"1h"}}""", "cache_control.ttl")]
    [InlineData("""{"model":"m","messages":[],"system":[{"type":"text","text":"s","cache_control":{"type":"ephemeral","ttl":"1h"}}]}""", "system[0].cache_control.ttl")]
    [InlineData("""{"model":"m","messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":[{"type":"text","text":"x","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}]}""", "messages[0].content[0].content[0].cache_control.ttl")]
    [InlineData("""{"model":"m","messages":[],"container":"container_1"}""", "container")]
    [InlineData("""{"model":"m","messages":[],"mcp_servers":[{"type":"url","url":"https://x.test"}]}""", "mcp_servers")]
    [InlineData("""{"model":"m","messages":[],"thread":{"id":"th_1"}}""", "thread")]
    [InlineData("""{"model":"m","messages":[],"fallbacks":[{"model":"other"}]}""", "fallbacks")]
    [InlineData("""{"model":"m","messages":[],"billing_policy":{"bill_to":"user_profile"}}""", "billing_policy")]
    [InlineData("""{"model":"m","messages":[],"diagnostics":{"previous_message_id":"msg_1"}}""", "diagnostics.previous_message_id")]
    [InlineData("""{"model":"m","messages":[],"tools":[{"type":"advisor_20260301","name":"advisor","model":"x"}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","messages":[],"tools":[{"name":"t","input_schema":{},"allowed_callers":["code_execution_20250825"]}]}""", "tools[0].allowed_callers")]
    [InlineData("""{"model":"m","messages":[{"role":"user","content":[{"type":"document","source":{"type":"file","file_id":"file_1"}}]}]}""", "messages[0].content[0].source.type")]
    [InlineData("""{"model":"m","messages":[{"role":"user","content":[{"type":"container_upload","file_id":"file_1"}]}]}""", "messages[0].content[0].type")]
    public void The_messages_baseline_refuses_each_new_member_by_name(string json, string field)
    {
        var verdict = Check(json, RequestFields.Baseline(DataPlane.Anthropic));
        Assert.True(verdict.Refused);
        Assert.Equal(field, verdict.Field);
    }

    [Theory]
    [InlineData("""{"model":"m","input":"x","prompt_cache_retention":"24h"}""", "prompt_cache_retention")]
    [InlineData("""{"model":"m","input":"x","prompt_cache_options":{"ttl":"12h"}}""", "prompt_cache_options.ttl")]
    [InlineData("""{"model":"m","input":"x","prompt_cache_options":{"comparison_response_id":"resp_1"}}""", "prompt_cache_options.comparison_response_id")]
    [InlineData("""{"model":"m","input":[{"role":"user","content":[{"type":"input_text","text":"x","prompt_cache_breakpoint":{"ttl":"12h"}}]}]}""", "input[0].content[0].prompt_cache_breakpoint.ttl")]
    [InlineData("""{"model":"m","input":"x","background_options":{"completion_window":"8h"}}""", "background_options")]
    [InlineData("""{"model":"m","input":"x","storage_routing":{"routing_key":"k"}}""", "storage_routing")]
    [InlineData("""{"model":"m","input":"x","access_programs":{"cyber":"daybreak_red"}}""", "access_programs.cyber")]
    [InlineData("""{"model":"m","input":"x","include":["reasoning.encrypted_content","everything"]}""", "include[1]")]
    [InlineData("""{"model":"m","input":"x","context_management":[{"type":"truncate"}]}""", "context_management[0].type")]
    [InlineData("""{"model":"m","input":[{"type":"item_reference","id":"msg_1"}]}""", "input[0].type")]
    [InlineData("""{"model":"m","input":[{"role":"user","content":[{"type":"input_file","file_id":"file_1"}]}]}""", "input[0].content[0].file_id")]
    [InlineData("""{"model":"m","input":"x","tools":[{"type":"file_search","vector_store_ids":["vs_1"]}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","input":"x","tools":[{"type":"mcp","server_url":"https://x.test"}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","input":"x","tools":[{"type":"code_interpreter","container":{"type":"auto"}}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","input":"x","tools":[{"type":"web_search_preview"}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","input":"x","tools":[{"type":"image_generation"}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","input":"x","tools":[{"type":"shell","environment":{"type":"container_auto"}}]}""", "tools[0].environment.type")]
    public void The_responses_baseline_refuses_each_new_member_by_name(string json, string field)
    {
        var verdict = Check(json, RequestFields.Baseline("openai.responses"));
        Assert.True(verdict.Refused);
        Assert.Equal(field, verdict.Field);
    }

    [Fact]
    public void A_stateless_responses_request_with_client_tools_passes()
    {
        var json = """
            {"model":"m","input":[{"role":"user","content":[{"type":"input_text","text":"x"},{"type":"input_image","image_url":"https://x.test/a.png"}]}],
             "include":["reasoning.encrypted_content"],"prompt_cache_retention":"in_memory","prompt_cache_options":{"ttl":"30m","prewarm":true},
             "prompt_cache_key":"k","context_management":[{"type":"compaction"}],"access_programs":{"cyber":"standard"},
             "tools":[{"type":"function","name":"f","parameters":{"type":"object"}},{"type":"shell","environment":{"type":"local"}},{"type":"apply_patch"}]}
            """;
        var verdict = Check(json, RequestFields.Baseline("openai.responses"));
        Assert.False(verdict.Refused, verdict.Message);
    }

    [Theory]
    [InlineData("""{"model":"m","messages":[],"web_search_options":{}}""", "web_search_options")]
    [InlineData("""{"model":"m","messages":[],"audio":{"voice":"alloy","format":"wav"}}""", "audio")]
    [InlineData("""{"model":"m","messages":[],"modalities":["text","audio"]}""", "modalities[1]")]
    [InlineData("""{"model":"m","messages":[{"role":"assistant","audio":{"id":"audio_1"}}]}""", "messages[0].audio.id")]
    [InlineData("""{"model":"m","messages":[{"role":"user","content":[{"type":"file","file":{"file_id":"file_1"}}]}]}""", "messages[0].content[0].file.file_id")]
    [InlineData("""{"model":"m","messages":[],"prompt_cache_options":{"ttl":"12h"}}""", "prompt_cache_options.ttl")]
    [InlineData("""{"model":"m","messages":[],"tools":[{"type":"web_search"}]}""", "tools[0].type")]
    [InlineData("""{"model":"m","messages":[],"tools":[{"function":{"name":"f"}}]}""", "tools[0].type")]   // Chat tools carry a type
    public void The_chat_baseline_refuses_each_new_member_by_name(string json, string field)
    {
        var verdict = Check(json, RequestFields.Baseline("openai.chat"));
        Assert.True(verdict.Refused);
        Assert.Equal(field, verdict.Field);
    }
}
