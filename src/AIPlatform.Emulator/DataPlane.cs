using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace AIPlatform.Emulator;

/// <summary>
/// L3 at the origin root (spec §9): <c>/openai/v1</c> proxied to the upstream (the Foundry emulator) with
/// role → platform model → deployment resolution, the kill switch, limits, caller context and the usage
/// tee (contracts C§3.7). <c>/anthropic</c> is not offered in slice 1 (gap G-05) and answers native 404s.
/// </summary>
internal static class DataPlane
{
    public const string ContextPrefix = "ai-platform-";
    public const string GeographyHeader = "ai-platform-geography";
    private static readonly string[] Reserved = ["project", "app", "stage", "developer"];
    private static readonly string[] KeyHeaders = ["authorization", "x-api-key", "api-key"];

    internal static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer",
        "Proxy-Authenticate", "Proxy-Authorization", "Host", "Content-Length", "Accept-Encoding",
    };

    /// <summary>Credential headers of every convention, so none reaches the upstream.</summary>
    internal static readonly HashSet<string> CredentialHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        // Every header of the §9.2 table, accepted or not (gap G-21): an APIM-configured SDK may
        // still send its real key in Ocp-Apim-Subscription-Key, and that must never reach the upstream.
        "Authorization", "x-api-key", "api-key", "Ocp-Apim-Subscription-Key", "anthropic-api-key", "Cookie",
    };

    internal static bool UpstreamOnly(string name) =>
        name.StartsWith("x-foundry-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("x-gateway-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("x-ms-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("x-envoy-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("azureml-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("apim-", StringComparison.OrdinalIgnoreCase) // §9.8: upstream identifiers stay upstream
        || name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
        || name.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase);

    public static void Map(WebApplication app)
    {
        app.MapPost("/openai/v1/chat/completions", (HttpContext c) => Inference(c, "chat/completions", "openai.chat"));
        app.MapPost("/openai/v1/responses", (HttpContext c) => Inference(c, "responses", "openai.responses"));
        app.MapGet("/openai/v1/models", Models);
        app.Map("/openai/{**rest}", (HttpContext c) =>
            OpenAIError(c, 404, null, $"Unknown path {c.Request.Path}. This platform serves {string.Join(", ", ServedOpenAI)}.", "invalid_request_error", null));
        app.Map("/anthropic/{**rest}", (HttpContext c) => Results.Json(new JsonObject
        {
            ["type"] = "error",
            ["error"] = new JsonObject { ["type"] = "not_found_error", ["message"] = "not_found: anthropic.messages is not offered by this platform." },
        }, Wire.Options, statusCode: 404));
        app.Map("/mcp/{**rest}", (HttpContext c) => Results.NotFound());
    }

    private static readonly string[] ServedOpenAI = ["GET /models", "POST /chat/completions", "POST /responses"];

    // ---- errors (spec §9.8) ----

    // `code` is a §19.3 protocol code, or null for native OpenAI errors the registry does not cover
    // (malformed body, unknown path, upstream failure), as the OpenAI API itself answers them.
    private static IResult OpenAIError(HttpContext context, int status, string? code, string message, string type, string? param, int? retryAfter = null, string? limit = null)
    {
        if (retryAfter is not null) context.Response.Headers.RetryAfter = retryAfter.Value.ToString();
        if (limit is not null) context.Response.Headers[ContextPrefix + "limit"] = limit;
        return Results.Json(new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = param, ["code"] = code },
        }, Wire.Options, statusCode: status);
    }

    private static IResult Invalid(HttpContext c) =>
        OpenAIError(c, 401, "invalid_credential", "Missing, unknown, expired or revoked key.", "invalid_request_error", null);

    private static IResult Forbidden(HttpContext c, string code, string message, string? param = null) =>
        OpenAIError(c, 403, code, message, "invalid_request_error", param);

    // ---- credential (spec §9.2) ----

    internal sealed record Holder(CredentialRecord Credential, RegistrationRecord Registration, ProjectRecord Project);

    internal static Holder? Authenticate(HttpContext context)
    {
        string? presented = null;
        var auth = context.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth[7..].Trim() is { Length: > 0 } bearer) presented = bearer;
        // Authorization wins when headers disagree; otherwise the first non-empty of the others.
        presented ??= KeyHeaders.Skip(1).Select(h => context.Request.Headers[h].ToString()).FirstOrDefault(v => v.Length > 0);
        if (presented is null || !presented.StartsWith("aip_", StringComparison.Ordinal)) return null;

        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var now = DateTimeOffset.UtcNow;
        var hash = Ids.Sha256Hex(presented);
        lock (store.Gate)
        {
            var credential = store.CredentialByHash(hash);
            if (credential is null || !credential.IsLive(now)) return null;
            var registration = store.Registration(credential.RegistrationKey);
            var project = store.Project(credential.Project);
            if (registration is null || project is null) return null;
            credential.LastUsedAt = now;
            return new Holder(credential, registration, project);
        }
    }

    internal static string Name(Holder h) => $"{h.Credential.Project}/{h.Credential.App} ({h.Credential.Stage})";

    // ---- GET /openai/v1/models (spec §9.3) ----

    private static IResult Models(HttpContext context)
    {
        var holder = Authenticate(context);
        if (holder is null) return Invalid(context);
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        // §8.10: a suspended registration is not served, and the models list is no exception — a
        // client probing access with this "standard call" (§9.3) must see the same answer as inference.
        if (holder.Registration.Suspended) return Forbidden(context, "registration_suspended", $"The registration {Name(holder)} is suspended.");
        if (holder.Registration.Status == "pending") return Forbidden(context, "registration_pending", $"The registration {Name(holder)} is waiting for approval.");
        var reg = holder.Registration;
        // §9.6: every successful L3 response carries the caller context and the served geography;
        // for the list that is the union of the granted models' geographies.
        var geographies = reg.Status == "active"
            ? reg.Roles.Values.Select(r => config.FindModel(r.Model)).Where(m => m is not null).SelectMany(m => m!.Geography).Distinct().Order(StringComparer.Ordinal).ToArray()
            : [];
        context.Response.Headers[GeographyHeader] = string.Join(",", geographies);
        context.Response.Headers[ContextPrefix + "project"] = reg.Project;
        context.Response.Headers[ContextPrefix + "app"] = reg.App;
        context.Response.Headers[ContextPrefix + "stage"] = reg.Stage;
        var created = holder.Registration.CreatedAt.ToUnixTimeSeconds();
        var ids = holder.Registration.Status == "active"
            ? holder.Registration.Roles.Keys.Order(StringComparer.Ordinal)
                .Concat(holder.Registration.Roles.Values.Select(r => r.Model).Distinct().Order(StringComparer.Ordinal))
                .Distinct()
            : [];
        return Results.Json(new JsonObject
        {
            ["object"] = "list",
            ["data"] = new JsonArray(ids.Select(id => (JsonNode)new JsonObject
            {
                ["id"] = id, ["object"] = "model", ["created"] = created, ["owned_by"] = config.PublicUrl,
            }).ToArray()),
        }, Wire.Options);
    }

    // ---- inference ----

    private static async Task Inference(HttpContext context, string path, string protocol)
    {
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        var store = services.GetRequiredService<PlatformStore>();
        var windows = services.GetRequiredService<LimitWindows>();
        var mirror = services.GetRequiredService<UpstreamMirror>();
        var http = services.GetRequiredService<IHttpClientFactory>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.DataPlane");

        // 1. Credential.
        var holder = Authenticate(context);
        if (holder is null) { await Invalid(context).ExecuteAsync(context); return; }
        var reg = holder.Registration;

        // 2. Registration state, read from memory on every request (the kill switch, spec §8.10).
        if (reg.Suspended)
        {
            await Forbidden(context, "registration_suspended", $"The registration {Name(holder)} is suspended.").ExecuteAsync(context);
            return;
        }
        if (reg.Status == "pending")
        {
            await Forbidden(context, "registration_pending", $"The registration {Name(holder)} is waiting for approval.").ExecuteAsync(context);
            return;
        }

        // 3. Model.
        byte[] raw;
        using (var ms = new MemoryStream())
        {
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);
            raw = ms.ToArray();
        }
        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { body = null; }
        if (body is null)
        {
            await OpenAIError(context, 400, null, "The request body must be a JSON object.", "invalid_request_error", null).ExecuteAsync(context);
            return;
        }
        var callerModel = Grants.Str(body["model"]);
        var model = reg.Status == "active" ? Grants.ResolveForCall(config, reg, callerModel) : null;
        if (model is null)
        {
            var why = reg.Status == "denied" ? $" The registration's grant is denied." : "";
            await Forbidden(context, "model_not_allowed", $"Model '{callerModel}' is not granted to {Name(holder)}.{why}", "model").ExecuteAsync(context);
            return;
        }
        if (!Geo.Within(model.Geography, reg.Boundary) || !Geo.Within(model.Geography, config.ProjectPolicy.DataBoundary))
        {
            await Forbidden(context, "boundary_violation", $"Model '{callerModel}' is served in {string.Join(", ", model.Geography)}, outside the boundary of {Name(holder)}.", "model").ExecuteAsync(context);
            return;
        }
        if (!model.Protocols.Contains(protocol))
        {
            await Forbidden(context, "model_not_allowed", $"Model '{callerModel}' is not reachable over {protocol} for {Name(holder)}.", "model").ExecuteAsync(context);
            return;
        }

        // 4. Limits.
        var now = DateTimeOffset.UtcNow;
        if (windows.Exceeded(reg.Key, reg.Limits, now) is { } hit)
        {
            await OpenAIError(context, 429, "token_limit_exceeded", $"Token limit reached for {Name(holder)}: {hit.Limit}.", "rate_limit_error", null,
                hit.RetryAfter, hit.Limit).ExecuteAsync(context);
            return;
        }

        var upstream = config.FindUpstream(model.Upstream);
        if (upstream is null || string.IsNullOrEmpty(upstream.BaseUrl))
        {
            await OpenAIError(context, 502, null, "No upstream is configured for this model.", "api_error", null).ExecuteAsync(context);
            return;
        }

        // 5. Forward: deployment in `model`, usage requested for streamed chat (gap G-16).
        body["model"] = model.Deployment;
        var stream = body["stream"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.True;
        var dropUsageChunk = false;
        if (protocol == "openai.chat" && stream)
        {
            var options = body["stream_options"] as JsonObject;
            var asked = options?["include_usage"] is JsonValue iu && iu.GetValueKind() == JsonValueKind.True;
            if (!asked)
            {
                options ??= [];
                options["include_usage"] = true;
                body["stream_options"] = options;
                dropUsageChunk = true;
            }
        }
        var forwardBody = Encoding.UTF8.GetBytes(body.ToJsonString(Wire.Options));
        var target = $"{upstream.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(upstream.Account)}/openai/v1/{path}";

        HttpRequestMessage Build()
        {
            var message = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(forwardBody) };
            message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            foreach (var (name, values) in context.Request.Headers)
            {
                if (HopByHop.Contains(name) || CredentialHeaders.Contains(name) || UpstreamOnly(name)) continue;
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.StartsWith(ContextPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var key = name[ContextPrefix.Length..];
                    // Reserved keys and the registration's own keys are the platform's to set.
                    if (Reserved.Contains(key, StringComparer.OrdinalIgnoreCase) || reg.Context.Keys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;
                }
                message.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
            foreach (var (key, value) in reg.Context) message.Headers.TryAddWithoutValidation(ContextPrefix + key, value);
            message.Headers.TryAddWithoutValidation(ContextPrefix + "project", reg.Project);
            message.Headers.TryAddWithoutValidation(ContextPrefix + "app", reg.App);
            message.Headers.TryAddWithoutValidation(ContextPrefix + "stage", reg.Stage);
            if (holder.Credential.Developer is { } dev) message.Headers.TryAddWithoutValidation(ContextPrefix + "developer", dev);
            message.Headers.TryAddWithoutValidation("api-key", mirror.UpstreamKey(holder.Credential.Id));
            return message;
        }

        var client = http.CreateClient(UpstreamMirror.ClientName);
        HttpResponseMessage response;
        try
        {
            using var first = Build();
            response = await client.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                // The upstream forgot the key (it restarted): mirror it now and try once more.
                response.Dispose();
                await mirror.PushAsync(holder.Credential, context.RequestAborted);
                using var second = Build();
                response = await client.SendAsync(second, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            }
        }
        catch (HttpRequestException e)
        {
            log.LogWarning("Upstream unreachable for {Registration}: {Message}", reg.Key, e.Message);
            await OpenAIError(context, 502, null, "The model service is not reachable.", "api_error", null).ExecuteAsync(context);
            return;
        }

        // 6. Response.
        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (HopByHop.Contains(name) || UpstreamOnly(name) || name.StartsWith(ContextPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                context.Response.Headers[name] = values.ToArray();
            }
            context.Response.Headers[GeographyHeader] = string.Join(",", model.Geography);
            context.Response.Headers[ContextPrefix + "project"] = reg.Project;
            context.Response.Headers[ContextPrefix + "app"] = reg.App;
            context.Response.Headers[ContextPrefix + "stage"] = reg.Stage;

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            TokenCount? usage = null;
            if (mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                await context.Response.StartAsync(context.RequestAborted);
                await using var upstreamStream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
                usage = await RelayEvents(upstreamStream, context, callerModel!, dropUsageChunk);
            }
            else
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
                if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) && response.IsSuccessStatusCode)
                {
                    try
                    {
                        if (JsonNode.Parse(bytes) is JsonObject json)
                        {
                            usage = TokenCount.From(json["usage"] as JsonObject);
                            if (json["model"] is JsonValue) json["model"] = callerModel;
                            bytes = Encoding.UTF8.GetBytes(json.ToJsonString(Wire.Options));
                        }
                    }
                    catch (JsonException) { /* pass through untouched */ }
                }
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            }

            // 7. Usage tee.
            if (response.IsSuccessStatusCode)
            {
                var record = new UsageRecord
                {
                    Ts = now, Project = reg.Project, App = reg.App, Stage = reg.Stage, Developer = holder.Credential.Developer,
                    CredentialId = holder.Credential.Id, PlatformModel = model.Id, Geography = string.Join(",", model.Geography),
                    Requests = 1, InputTokens = usage?.Input ?? 0, OutputTokens = usage?.Output ?? 0, CachedInputTokens = usage?.Cached ?? 0,
                    UsageMissing = usage is null,
                };
                windows.Add(reg.Key, record.InputTokens + record.OutputTokens, now);
                store.AppendUsage(record);
            }
        }
    }

    /// <summary>Relays SSE one event at a time: rewrites <c>model</c> back to the caller's value
    /// (gap G-15), finds the last usage, and drops the usage-only chat chunk the caller did not ask for.</summary>
    private static async Task<TokenCount?> RelayEvents(Stream upstream, HttpContext context, string callerModel, bool dropUsageChunk)
    {
        TokenCount? usage = null;
        var ct = context.RequestAborted;
        using var reader = new StreamReader(upstream, Encoding.UTF8);
        var lines = new List<string>();

        async Task Emit()
        {
            if (lines.Count == 0) return;
            var output = new StringBuilder();
            var skip = false;
            foreach (var line in lines)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) { output.Append(line).Append('\n'); continue; }
                var payload = line[5..].TrimStart();
                JsonObject? json = null;
                if (payload != "[DONE]")
                {
                    try { json = JsonNode.Parse(payload) as JsonObject; }
                    catch (JsonException) { }
                }
                if (json is null) { output.Append(line).Append('\n'); continue; }

                if (json["usage"] is JsonObject chatUsage) usage = TokenCount.From(chatUsage) ?? usage;
                if (json["response"] is JsonObject r)
                {
                    if (r["usage"] is JsonObject responsesUsage) usage = TokenCount.From(responsesUsage) ?? usage;
                    if (r["model"] is JsonValue) r["model"] = callerModel;
                }
                if (json["model"] is JsonValue) json["model"] = callerModel;
                if (dropUsageChunk && json["choices"] is JsonArray { Count: 0 } && json["usage"] is JsonObject) { skip = true; break; }
                output.Append("data: ").Append(json.ToJsonString(Wire.Options)).Append('\n');
            }
            lines.Clear();
            if (skip) return;
            output.Append('\n');
            await context.Response.WriteAsync(output.ToString(), ct);
            await context.Response.Body.FlushAsync(ct);
        }

        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) await Emit();
            else lines.Add(line);
        }
        await Emit();
        return usage;
    }
}

/// <summary>Tokens from either API's usage object.</summary>
internal sealed record TokenCount(long Input, long Output, long Cached)
{
    public static TokenCount? From(JsonObject? usage)
    {
        if (usage is null) return null;
        static long N(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
        if (usage.ContainsKey("prompt_tokens") || usage.ContainsKey("completion_tokens"))
            return new(N(usage["prompt_tokens"]), N(usage["completion_tokens"]), N(usage["prompt_tokens_details"]?["cached_tokens"]));
        if (usage.ContainsKey("input_tokens") || usage.ContainsKey("output_tokens"))
            return new(N(usage["input_tokens"]), N(usage["output_tokens"]), N(usage["input_tokens_details"]?["cached_tokens"]));
        return null;
    }
}
