using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace AIPlatform.Emulator;

internal static class PlanRelay
{
    private static HashSet<string> Excluded(IEnumerable<string> connection)
    {
        // Accept-Encoding and Content-Length are end-to-end here. Only the observer decodes content.
        var excluded = new HashSet<string>(DataPlane.HopByHop, StringComparer.OrdinalIgnoreCase);
        excluded.Remove("Accept-Encoding");
        excluded.Remove("Content-Length");
        excluded.UnionWith(connection);
        return excluded;
    }

    public static async Task Send(HttpContext context, string id, PlanProfile profile, PlanLedger ledger, HttpClient client)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.Headers.GetCommaSeparatedValues("Upgrade").Contains("websocket", StringComparer.OrdinalIgnoreCase)
            || context.WebSockets.IsWebSocketRequest)
        {
            response.StatusCode = 404;
            return;
        }

        var at = DateTimeOffset.UtcNow;
        var start = Stopwatch.GetTimestamp();
        var ct = context.RequestAborted;
        var usage = new PlanUsage(profile);
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var suffix = raw?.StartsWith('/') == true ? raw : request.Path.ToUriComponent() + request.QueryString;
        foreach (var mapping in profile.PathMappings ?? [])
            if (suffix.StartsWith(mapping.Key, StringComparison.Ordinal))
            { suffix = mapping.Value + suffix[mapping.Key.Length..]; break; }
        var target = new Uri(profile.Origin + (suffix.StartsWith('/') ? "" : "/") + suffix,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var outgoing = new HttpRequestMessage(new HttpMethod(request.Method), target);
        var headers = request.Headers;
        var excluded = Excluded(headers.GetCommaSeparatedValues("Connection"));
        excluded.Add("x-aip-project");
        excluded.UnionWith(profile.StripHeaders);
        JsonElement metadata = default;
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            request.EnableBuffering();
            metadata = await usage.InspectRequest(request.Body, headers.ContentEncoding.ToString(), ct);
            // Decoding may stop early on malformed or trailing bytes. StreamContent needs the full length.
            await request.Body.DrainAsync(ct);
            request.Body.Position = 0;
            outgoing.Content = new StreamContent(request.Body);
        }
        foreach (var (name, values) in headers)
        {
            if (excluded.Contains(name)) continue;
            if (!outgoing.Headers.TryAddWithoutValidation(name, values.ToArray()))
            {
                outgoing.Content ??= new ByteArrayContent([]);
                outgoing.Content.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
        }

        var identity = PlanPrincipal.Identify(profile.Identity, metadata, headers.Authorization.ToString(), client, ct);
        var session = First(headers, profile.SessionHeaders) ?? metadata.Text(profile.Identity.Session);
        var project = First(headers, ["x-aip-project"]);
        int? status = null;
        try
        {
            using var upstream = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, ct);
            status = response.StatusCode = (int)upstream.StatusCode;
            var skip = Excluded(upstream.Headers.Connection);
            foreach (var (name, values) in upstream.Headers.Concat(upstream.Content.Headers))
                if (!skip.Contains(name)) response.Headers[name] = values.ToArray();
            await usage.Relay(upstream.Content, response, ct);
        }
        catch (HttpRequestException) when (!response.HasStarted)
        {
            response.Clear();
            response.StatusCode = 502;
        }
        finally
        {
            var latency = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var principal = await identity;
            var correlation = profile.CorrelationHeaders.Select(name =>
                First(response.Headers, [name]) ?? First(headers, [name])).FirstOrDefault(v => v is not null);
            var quota = profile.Quota.Select(q => q.Read(response.Headers)).OfType<PlanQuota>().ToArray();
            var planId = ledger.Derive(id, principal.Workspace, principal.PlanType);
            ledger.Append(new PlanCall(at, planId, principal.PrincipalId, principal.Email, principal.Confidence,
                principal.Workspace, principal.PlanType, session, correlation, project ?? "unattributed",
                project is null ? "unattributed" : "header", usage.Model, usage.Tokens,
                usage.Tokens?.Weighted(profile.ForModel(usage.Model)) ?? 0, quota, status ?? (ct.IsCancellationRequested ? 499 : 502), latency,
                Tier: principal.Tier, UnlistedOrganization: ledger.Unlisted(id, principal.Workspace)));
        }
    }

    private static string? First(IHeaderDictionary headers, string[] names) =>
        names.Select(name => headers[name].FirstOrDefault()?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
}
