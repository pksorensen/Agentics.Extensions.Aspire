using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.FakeVendors;

/// <summary>What a data-plane request looked like when it arrived, for tests and the probe.</summary>
public sealed record FakeVendorSeen(string Path, Dictionary<string, string> Headers, byte[] Body);

/// <summary>One fake service: the single key it accepts (the platform's key, architecture A) and what it received.</summary>
public sealed class FakeVendorState
{
    /// <summary>The one API key the service knows. There is no key API: keys are made by a person in a console.</summary>
    public string ApiKey { get; set; } = "fake-vendor-key";
    /// <summary>Guards <c>GET /_fake/requests/last</c>, which is the test's window and no part of either service.</summary>
    public string AdminKey { get; set; } = "fake-vendor-admin";
    public ConcurrentQueue<FakeVendorSeen> Seen { get; } = new();
    public FakeVendorSeen? Last => Seen.LastOrDefault();
}

/// <summary>
/// What both fakes share. A request provokes one of the service's own errors by carrying <c>[[fake:NAME]]</c>
/// anywhere in its body, e.g. <c>[[fake:429]]</c>: the trigger is in the body because a thin platform forwards
/// the body untouched, so the same request works in every data-plane mode.
/// </summary>
internal static class FakeVendor
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static void MapInspect(WebApplication app, FakeVendorState state) =>
        app.MapGet("/_fake/requests/last", (HttpContext http) =>
            http.Request.Headers["x-admin-key"].ToString() != state.AdminKey ? Results.StatusCode(401)
            : state.Last is { } last ? Results.Json(new { path = last.Path, headers = last.Headers, body = Encoding.UTF8.GetString(last.Body) }, Web)
            : Results.NotFound());

    public static async Task<(byte[] Raw, JsonObject? Body)> ReadAsync(HttpContext http, FakeVendorState state)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer);
        var raw = buffer.ToArray();
        state.Seen.Enqueue(new FakeVendorSeen(http.Request.Path, http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), raw));
        while (state.Seen.Count > 200) state.Seen.TryDequeue(out _);
        try { return (raw, JsonNode.Parse(raw) as JsonObject); } catch (JsonException) { return (raw, null); }
    }

    /// <summary>The name in <c>[[fake:NAME]]</c>, or null.</summary>
    public static string? Trigger(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var at = text.IndexOf("[[fake:", StringComparison.Ordinal);
        if (at < 0) return null;
        var end = text.IndexOf("]]", at, StringComparison.Ordinal);
        return end < 0 ? null : text[(at + 7)..end];
    }

    public static long Words(string text) => Math.Max(1, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

    public static bool Streams(JsonObject body) => body["stream"] is JsonValue s && s.GetValueKind() == JsonValueKind.True;

    public static string Id(string prefix) => prefix + Guid.NewGuid().ToString("n")[..24];
}
