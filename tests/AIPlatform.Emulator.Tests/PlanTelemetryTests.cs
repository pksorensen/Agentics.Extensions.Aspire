using System.Net;
using System.Net.Http.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

public sealed partial class PlanLaneTests
{
    private PlanTelemetryConfig Settings(string profile) => new([new("test-ingest", [profile], Ids.Sha256Hex(_sourceToken))], Required: true, GraceSeconds: 0,
        Repositories: new() { [Repository + ".git"] = "repository-project" });

    private async Task Export(HttpClient platform, string correlation, bool json = false, bool gzip = false)
    {
        static KeyValue Field(string key, string value) => new() { Key = key, Value = new() { StringValue = value } };
        var batch = new ExportLogsServiceRequest
        {
            ResourceLogs = { new ResourceLogs
            {
                Resource = new Resource { Attributes = { Field("service.name", "claude-code") } },
                ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { Attributes =
                {
                    Field("event.name", "api_request"), Field("user.account_uuid", "pilot"), Field("organization.id", _organization),
                    Field("session.id", "session-one"), Field("request_id", correlation), Field("vcs.repository.url.full", Repository + ".git"),
                    Field("model", "claude-sonnet-5-5"), Field("input_tokens", "10"), Field("output_tokens", "4"), Field("prompt", "fictional telemetry prompt")
                } } } } }
            } }
        };
        var bytes = json ? System.Text.Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(batch)) : batch.ToByteArray();
        if (gzip)
        {
            using var compressed = new MemoryStream();
            using (var stream = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionMode.Compress, leaveOpen: true)) stream.Write(bytes);
            bytes = compressed.ToArray();
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/otlp/v1/logs") { Content = new ByteArrayContent(bytes) };
        if (gzip) request.Content.Headers.ContentEncoding.Add("gzip");
        request.Content.Headers.ContentType = new(json ? "application/json" : "application/x-protobuf"); request.Headers.Authorization = new("Bearer", _sourceToken);
        using var response = await platform.SendAsync(request, Ct); response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(false, false, false)] [InlineData(true, true, false)]
    [InlineData(false, false, true)] [InlineData(true, true, true)]
    public async Task Platform_telemetry_maps_repository_and_header_wins_in_both_arrival_orders(bool telemetryFirst, bool json, bool gzip)
    {
        using var vendor = await Vendor(); var seat = await Seat(vendor);
        using var platform = Platform(vendor, telemetry: true);
        if (telemetryFirst)
        {
            await Export(platform, "join", json, gzip);
            var pending = Assert.Single((await Inspect(platform, "")).AsArray())!;
            Assert.Equal("anthropic:org-one:unknown", (string?)pending["id"]);
            Assert.Empty(pending["seats"]!.AsArray()); Assert.NotNull(pending["firstSeen"]);
        }
        using var first = await platform.SendAsync(Request(seat, requestId: "join"), Ct); first.EnsureSuccessStatusCode();
        if (!telemetryFirst) await Export(platform, "join", json, gzip);
        using var second = await platform.SendAsync(Request(seat, project: "header-project", requestId: "header"), Ct); second.EnsureSuccessStatusCode();
        await Export(platform, "header", json, gzip);
        var calls = (await Inspect(platform, "/" + Id(true) + "/calls"))["calls"]!.AsArray();
        Assert.Equal(2, calls.Count);
        Assert.Single((await Inspect(platform, "")).AsArray());
        Assert.Contains(calls, c => (string?)c!["correlationId"] == "join" && (string?)c["project"] == "repository-project" && (bool)c["joined"]!);
        Assert.Contains(calls, c => (string?)c!["correlationId"] == "header" && (string?)c["project"] == "header-project" && (string?)c["attributionSource"] == "header");
        Assert.Single((await Inspect(platform, "/" + Id(true) + "/seats")).AsArray());
        using var unauthorized = await platform.PostAsync("/otlp/v1/logs", JsonContent.Create(new { }), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        var discovery = await platform.GetFromJsonAsync<System.Text.Json.Nodes.JsonNode>("/.well-known/ai-platform", Ct);
        Assert.Equal(PlatformUrl + "/otlp", (string?)discovery!["extensions"]!["agentics"]!["telemetry"]!["endpoint"]);
        Assert.DoesNotContain("fictional telemetry prompt", File.ReadAllText(Path.Combine(_dir, "plans.jsonl")));
    }
}
