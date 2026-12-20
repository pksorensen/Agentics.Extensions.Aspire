using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

public sealed partial class PlanLaneTests
{
    private static KeyValue Field(string key, object value) => new()
    {
        Key = key, Value = value is int n ? new() { IntValue = n } : new() { StringValue = (string)value },
    };

    private static LogRecord Event(string name, params (string Key, object Value)[] fields) => new()
    {
        Attributes = { Field("event.name", name), fields.Select(f => Field(f.Key, f.Value)) },
    };

    private static ExportLogsServiceRequest Batch(string service, params LogRecord[] events) => new()
    {
        ResourceLogs =
        {
            new ResourceLogs
            {
                Resource = new Resource { Attributes = { Field("service.name", service), Field("host.name", "unlisted-host") } },
                ScopeLogs = { new ScopeLogs { LogRecords = { events } } },
            },
        },
    };

    private static LogRecord Usage(string id, string session, string request) =>
        Event("api_request", ("session.id", session), ("user.email", "pilot@seat.test"), ("user.account_uuid", id),
            ("organization.id", "org-test"), ("vcs.repository.url.full", Repository), ("model", "test-model"),
            ("request_id", request), ("duration_ms", 42), ("input_tokens", 100), ("output_tokens", 10),
            ("cache_read_tokens", 5), ("cache_creation_tokens", 4), ("prompt", "synthetic-prompt"),
            ("tool_parameters", "synthetic-parameters"), ("response_body", "synthetic-response"), ("unknown", "unlisted"));

    private async Task<HttpStatusCode> Export(HttpClient client, byte[] bytes, bool json = true, bool gzip = false,
        string signal = "logs", string? token = null)
    {
        if (gzip)
        {
            using var buffer = new MemoryStream();
            using (var stream = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true)) stream.Write(bytes);
            bytes = buffer.ToArray();
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/plans/telemetry/v1/" + signal);
        request.Headers.Authorization = new("Bearer", token ?? _sourceToken);
        request.Content = new ByteArrayContent(bytes);
        var media = json ? "application/json" : "application/x-protobuf";
        request.Content.Headers.ContentType = new(media);
        if (gzip) request.Content.Headers.ContentEncoding.Add("gzip");
        using var response = await client.SendAsync(request, Ct);
        if (response.IsSuccessStatusCode)
        {
            Assert.Equal(media, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(json ? "{}" : "", await response.Content.ReadAsStringAsync(Ct));
        }
        return response.StatusCode;
    }

    private async Task SendLogs(HttpClient client, ExportLogsServiceRequest batch, bool json = true, bool gzip = false) =>
        Assert.Equal(HttpStatusCode.OK, await Export(client,
            json ? Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(batch)) : batch.ToByteArray(), json, gzip));

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task Telemetry_encodings_are_equivalent_and_filter_before_storage(string storage)
    {
        using var vendor = await StartVendor();
        using var client = StartPlatform(storage: storage, telemetry: Settings());
        var discovery = await client.GetFromJsonAsync<JsonNode>("/.well-known/ai-platform", Ct);
        var info = discovery!["extensions"]!["agentics"]!["telemetry"]!;
        Assert.Equal(PlatformUrl + "/plans/telemetry", (string?)info["endpoint"]);
        Assert.True((bool)info["required"]!);
        Assert.Equal("claude-code", (string?)Assert.Single(info["profiles"]!.AsArray()));
        Assert.Equal(["http/json", "http/protobuf"], info["protocols"]!.AsArray().Select(p => (string)p!));
        Assert.DoesNotContain(_sourceToken, discovery.ToString());
        Assert.DoesNotContain(Ids.Sha256Hex(_sourceToken), discovery.ToString());

        foreach (var json in new[] { true, false })
        foreach (var gzip in new[] { true, false })
        {
            var usage = Usage("seat-a", "session-a", $"request-{json}-{gzip}");
            usage.TimeUnixNano = 1767225600000000000;
            usage.Body = new AnyValue { StringValue = "synthetic-body" };
            await SendLogs(client, Batch("claude-code", usage), json, gzip);
            // Both export types have a repeated resource message in field 1.
            Assert.Equal(HttpStatusCode.OK, await Export(client,
                json ? """{"resourceSpans":[{}]}"""u8.ToArray() : [10, 0], json, gzip, "traces"));
            Assert.Equal(HttpStatusCode.OK, await Export(client,
                json ? """{"resourceMetrics":[{}]}"""u8.ToArray() : [10, 0], json, gzip, "metrics"));
        }
        var records = (await Inspect(client))["telemetry"]!.AsArray();
        Assert.Equal(4, records.Count);
        foreach (var record in records)
        {
            Assert.True(record!.AsObject().Remove("correlationId"));
            Assert.True(JsonNode.DeepEquals(records[0], record));
        }
        var t = records[0]!;
        Assert.Equal("test-ingest", (string?)t["source"]);
        Assert.Equal("claude-code", (string?)t["profile"]);
        Assert.Equal("session-a", (string?)t["sessionId"]);
        Assert.Equal("seat-a", (string?)t["principal"]!["id"]);
        Assert.Equal("client-asserted", (string?)t["principal"]!["confidence"]);
        Assert.Equal("pilot@seat.test", (string?)t["principal"]!["email"]);
        Assert.Equal("org-test", (string?)t["workspace"]);
        Assert.Equal("test-model", (string?)t["model"]);
        Assert.Equal(42, (int)t["durationMs"]!);
        Assert.Equal(31.1m, (decimal)t["weightedTokens"]!);
        Assert.Equal(4, (int)t["tokens"]!["cacheCreation"]!);
        Assert.Equal("2026-01-01T00:00:00+00:00", (string?)t["at"]);
        await _platform!.DisposeAsync();
        var persisted = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(_dir,
            storage == "file" ? "plans.jsonl" : "plans.db"), Ct));
        Assert.Contains("session-a", persisted);
        Assert.DoesNotContain("synthetic-", persisted);
        Assert.DoesNotContain("unlisted", persisted);
        Assert.DoesNotContain(_sourceToken, persisted);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task Telemetry_errors_source_scope_and_explicit_content_opt_in(string storage)
    {
        using var vendor = await StartVendor();
        using var client = StartPlatform(storage: storage, telemetry: Settings(content: "allow"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Export(client, [], token: "wrong"));
        Assert.Equal(HttpStatusCode.BadRequest, await Export(client, "{"u8.ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, await Export(client, [255], json: false, gzip: true));
        foreach (var gzip in new[] { true, false })
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Export(client, new byte[PlanOtlp.MaxBytes + 1], gzip: gzip));
        await SendLogs(client, Batch("codex_exec", Event("codex.api_request", ("input_token_count", "100"))));
        await SendLogs(client, Batch("claude-code", Usage("seat", "s", "r")));
        var record = Assert.Single((await Inspect(client))["telemetry"]!.AsArray())!;
        Assert.Equal("synthetic-prompt", (string?)record["content"]!["prompt"]);
        Assert.Equal("synthetic-parameters", (string?)record["content"]!["tool_parameters"]);
        Assert.Equal("synthetic-response", (string?)record["content"]!["response_body"]);
        Assert.DoesNotContain("unlisted", record.ToString());
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task Telemetry_joins_reattributes_and_reports_compliance_across_replay(string storage)
    {
        using var vendor = await StartVendor();
        var seat = await Seat(vendor);
        var id = (string)seat["oauthAccount"]!["accountUuid"]!;
        using var client = StartPlatform(storage: storage, telemetry: Settings(), verify: true);
        async Task<string> Call(string? project)
        {
            using var response = await client.SendAsync(Message(seat, project, "s"), Ct);
            return response.EnsureSuccessStatusCode().Headers.GetValues("request-id").Single();
        }
        var first = await Call(null);
        await Call("override");
        await Call(null);
        var before = (await Inspect(client))["calls"]!.AsArray();
        Assert.Equal("unattributed", (string?)before[2]!["project"]);
        var joined = Usage(id, "s", first);
        var bypass = Usage(id, "other", "outside");
        await SendLogs(client, Batch("claude-code", joined, bypass,
            Event("tool_result", ("session.id", "s"), ("request_id", first), ("tool_name", "demo")),
            Event("tool_decision", ("session.id", "s"), ("request_id", first))));
        await SendLogs(client, Batch("claude-code", joined, bypass), json: false);
        var report = await Inspect(client);
        var calls = report["calls"]!.AsArray();
        Assert.Equal(4, calls.Count);
        Assert.Equal(4, report["telemetry"]!.AsArray().Count);
        Assert.True(JsonNode.DeepEquals(before[0]!["tokens"], calls[0]!["tokens"]));
        Assert.Equal("verified", (string?)calls[0]!["confidence"]);
        Assert.Equal(Repository, (string?)calls[0]!["repository"]);
        Assert.Equal(2, (int)calls[0]!["toolCalls"]!);
        Assert.Equal("joined", (string?)report["telemetry"]![0]!["disposition"]);
        Assert.Equal("demo-a", (string?)calls[0]!["project"]);
        Assert.Equal("override", (string?)calls[1]!["project"]);
        Assert.Equal("header", (string?)calls[1]!["attributionSource"]);
        Assert.Equal("repository", (string?)calls[2]!["attributionSource"]);
        Assert.Equal("telemetry", (string?)calls[3]!["source"]);
        var allocation = await Inspect(client, "/team/allocation");
        var laneWeight = before.Sum(c => (decimal)c!["weightedTokens"]!);
        Assert.Equal(laneWeight + 31.1m, (decimal)allocation["seats"]![0]!["weightedTokens"]!);
        var fromTelemetry = Assert.Single(allocation["seats"]![0]!["sources"]!.AsArray(),
            s => (string?)s!["source"] == "telemetry")!;
        Assert.Equal(31.1m, (decimal)fromTelemetry["weightedTokens"]!);
        var compliance = await Inspect(client, "/team/compliance");
        var missing = Assert.Single(compliance["violations"]!.AsArray())!;
        Assert.Equal("missing-telemetry", (string?)missing["reason"]);
        Assert.Equal(2, (int)missing["count"]!);
        Assert.Equal(id, (string?)missing["principalId"]);
        Assert.Equal("s", (string?)missing["sessionId"]);
        Assert.Equal((string?)calls[1]!["at"], (string?)missing["first"]);
        Assert.Equal((string?)calls[2]!["at"], (string?)missing["last"]);
        var outside = Assert.Single(compliance["findings"]!.AsArray(), f => (string?)f!["reason"] == "bypassed-lane")!;
        Assert.Equal("other", (string?)outside["sessionId"]);
        Assert.Equal(1, (int)outside["count"]!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Admin + "/team/compliance", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, Admin + "/team/compliance",
            await TokenAsync(client, Mikkel))).Status);
        Assert.Empty((await Inspect(client, "/team/compliance?from=2020-01-01&to=2020-02-01"))["findings"]!.AsArray());

        await _platform!.DisposeAsync();
        using var again = StartPlatform(storage: storage, telemetry: Settings() with
            { IncludeInAllocation = false, Required = false, GraceSeconds = 600 });
        Assert.True(JsonNode.DeepEquals(report, await Inspect(again)));
        Assert.Equal(laneWeight, (decimal)(await Inspect(again, "/team/allocation"))["seats"]![0]!["weightedTokens"]!);
        var after = await Inspect(again, "/team/compliance");
        Assert.Empty(after["violations"]!.AsArray());
        Assert.Equal("bypassed-lane", (string?)Assert.Single(after["findings"]!.AsArray())!["reason"]);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task Telemetry_conversation_completion_maps_mixed_types_and_excludes_cached_input(string storage)
    {
        using var vendor = await StartVendor(messages: false);
        using var client = StartPlatform(messages: false, storage: storage, telemetry: Settings("codex"),
            seats: [new("seat-pilot", "pilot@seat.test")]);
        await SendLogs(client, Batch("codex_exec",
            Event("codex.sse_event", ("event.kind", "response.delta"), ("input_token_count", "2")),
            Event("codex.api_request", ("duration_ms", "32")),
            Event("codex.sse_event", ("event.kind", "response.completed"), ("user.account_id", "workspace"),
                ("conversation.id", "thread"), ("user.email", "pilot@seat.test"), ("model", "gpt-emu"),
                ("input_token_count", "20"), ("output_token_count", "5"), ("cached_token_count", 7),
                ("cache_write_token_count", 2), ("duration_ms", "320")),
            Event("codex.tool_result", ("conversation.id", "thread"), ("tool_name", "demo"), ("arguments", "unlisted"))));
        var report = await Inspect(client);
        var call = Assert.Single(report["calls"]!.AsArray())!;
        Assert.Equal("seat-pilot", (string?)call["principalId"]);
        Assert.Equal("thread", (string?)call["sessionId"]);
        Assert.Equal("workspace", (string?)call["workspace"]);
        Assert.Equal("pilot@seat.test", (string?)call["email"]);
        Assert.Equal(320, (int)call["latencyMs"]!);
        Assert.Equal(13, (int)call["tokens"]!["input"]!);
        Assert.Equal(5, (int)call["tokens"]!["output"]!);
        Assert.Equal(7, (int)call["tokens"]!["cacheRead"]!);
        Assert.Equal(2, (int)call["tokens"]!["cacheCreation"]!);
        Assert.Equal(1, (int)report["sessions"]![0]!["toolCalls"]!);
        Assert.DoesNotContain("unlisted", report.ToString());
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task Telemetry_before_lane_respects_explicit_mapping_and_time_window(string storage)
    {
        using var vendor = await StartVendor(extra: app => app.MapPost("/late", (HttpContext http) =>
        {
            http.Response.Headers["request-id"] = http.Request.Headers["x-client-request-id"];
            return Results.Json(new { usage = new { input_tokens = 20, output_tokens = 5 } });
        }));
        var seat = await Seat(vendor);
        var id = (string)seat["oauthAccount"]!["accountUuid"]!;
        using var client = StartPlatform(storage: storage, telemetry: Settings());
        var admin = await TokenAsync(client, Anders, "ai.admin");
        var mapped = await SendAsync(client, HttpMethod.Put, Admin + "/sessions/manual", admin, new { project = "manual-project" });
        Assert.Equal(HttpStatusCode.NoContent, mapped.Status);
        var stale = Usage(id, "manual", "stale");
        stale.TimeUnixNano = (ulong)DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds() * 1_000_000;
        await SendLogs(client, Batch("claude-code", Usage(id, "manual", "late"), stale));
        var pending = (await Inspect(client))["calls"]!.AsArray();
        Assert.Equal(2, pending.Count);
        Assert.All(pending, c => Assert.Equal("telemetry", (string?)c!["source"]));
        foreach (var correlation in new[] { "late", "stale" })
        {
            using var request = Message(seat, null, "manual");
            request.RequestUri = new Uri("/plans/team/late", UriKind.Relative);
            request.Headers.Add("x-client-request-id", correlation);
            using var response = await client.SendAsync(request, Ct);
            response.EnsureSuccessStatusCode();
        }
        var report = await Inspect(client);
        var calls = report["calls"]!.AsArray();
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.Equal("manual-project", (string?)c!["project"]));
        Assert.True((bool)calls[0]!["joined"]!);
        Assert.False((bool)calls[1]!["joined"]!);
        Assert.Equal("telemetry", (string?)calls[2]!["source"]);
        Assert.Equal("joined", (string?)report["telemetry"]![0]!["disposition"]);
        Assert.Equal("telemetry-only", (string?)report["telemetry"]![1]!["disposition"]);
        await _platform!.DisposeAsync();
        using var again = StartPlatform(storage: storage, telemetry: Settings());
        Assert.True(JsonNode.DeepEquals(report, await Inspect(again)));
    }
}
