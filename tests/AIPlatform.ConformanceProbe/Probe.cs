using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.ConformanceProbe;

sealed record Options(string Url, string? User, string? Token, string? AdminUser, string? AdminToken, string[]? Models, string Project,
    string? Inspect, Dictionary<string, string> InspectHeaders, string? Out, bool Fixture = false, string? AnthropicBeta = null)
{
    public static Options? Parse(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith("--")) return null;
        string? Value(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var headers = new Dictionary<string, string>();
        for (var i = 1; i + 1 < args.Length; i++)
            if (args[i] == "--inspect-header" && args[i + 1].Split('=', 2) is [var n, var v]) headers[n] = v;
        return new Options(args[0].TrimEnd('/'), Value("--user"), Value("--token"), Value("--admin-user"), Value("--admin-token"),
            Value("--models")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Value("--project") ?? "probe", Value("--inspect")?.TrimEnd('/'), headers, Value("--out"),
            args.Contains("--fixture"), Value("--anthropic-beta"));
    }
}

sealed record Answer(int Status, string Body, HttpResponseMessage Response)
{
    public JsonNode? Json { get { try { return Body.TrimStart().StartsWith('{') ? JsonNode.Parse(Body) : null; } catch (System.Text.Json.JsonException) { return null; } } }
    public string? Header(string name) => Response.Headers.TryGetValues(name, out var v) || Response.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : null;
    /// <summary>The protocol code: <c>error.code</c> on the OpenAI surface, the start of <c>error.message</c> on the Anthropic one (§9.8).</summary>
    public string? Code(bool anthropic)
    {
        var error = Json?["error"];
        if (error is not JsonObject) return null;
        if (!anthropic) return error["code"] is JsonValue c ? c.ToString() : null;
        var message = error["message"] is JsonValue m ? m.ToString() : "";
        var colon = message.IndexOf(':');
        return colon > 0 && message[..colon].All(ch => char.IsLetter(ch) || ch == '_') ? message[..colon] : null;
    }
    /// <summary>The code on either surface: <c>error.code</c> (OpenAI shape), else an Anthropic message prefix. In that
    /// order, because an OpenAI message may itself begin with a member name and a colon.</summary>
    public string? AnyCode => Code(false) ?? Code(true);
    /// <summary>The surface's native error shape (§9.8).</summary>
    public bool NativeError(bool anthropic) => anthropic
        ? (string?)Json?["type"] == "error" && Json!["error"]?["type"] is JsonValue && Json["error"]?["message"] is JsonValue
        : Json?["error"]?["message"] is JsonValue;
}

sealed record Model(string Id, string Family, List<string> Protocols, List<string> Geography, List<string> Translated)
{
    public bool Chat => Protocols.Contains("openai.chat");
    public bool Responses => Protocols.Contains("openai.responses");
    public bool OpenAI => Chat || Responses;
    public bool Anthropic => Protocols.Contains("anthropic.messages");
}

/// <summary>One reported row. <see cref="Level"/> is the level that was judged: a row of mixed level
/// (<c>MUST / SHOULD</c> in Appendix C) is reported at the level of the half that decided it.</summary>
sealed record ProbeRow(string Id, string Level, string Result, string Requirement, string Detail);

sealed class Probe(Options o, HttpMessageHandler? platform = null, HttpMessageHandler? inspect = null)
{
    private readonly HttpClient _http = new(platform ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: platform is null) { Timeout = TimeSpan.FromSeconds(60) };
    private readonly HttpClient _inspect = inspect is null ? new(new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(30) } : new(inspect, disposeHandler: false);
    private readonly List<ProbeRow> _rows = [];
    private readonly List<string> _redirects = [];
    private readonly List<(string What, HttpResponseMessage Response)> _answers = [];
    private int _dataPlaneCalls, _marker;
    public string? Stopped { get; set; }
    public bool MustFailed => Stopped is not null || Rows.Any(r => r is { Level: "MUST", Result: "FAIL" });

    // The requirement list: spec Draft 3 Appendix C. Each id is reported exactly once and never renumbered.
    // A level "A/B" is a row with a MUST and a SHOULD half; the first is the level of an N-A.
    private static readonly (string Id, string Level, string Text)[] Requirements =
    [
        ("D6.3-1", "MUST", "§6.3 inference.anthropic iff anthropic.messages is in models.protocols; the grant echoes anthropic only for a Messages role"),
        ("D6.3-2", "MUST", "§6.3 models.protocols is exactly the union of the catalogue's protocols"),
        ("D8.21-1", "SHOULD", "§8.21 with registrationDelete, DELETE is 204 and its keys 401 within 10 s; without, 405 with Allow"),
        ("D9.1-1", "MUST", "§9.1 no data-plane path redirects"),
        ("D9.1-2", "MUST", "§9.1 POST {anthropic}/v1/messages/count_tokens is served (gated on the catalogue)"),
        ("D9.1-3", "MUST", "§9.1 anthropic-version reaches the upstream unchanged; an allowed anthropic-beta too; an unlisted one is 400 field_not_allowed"),
        ("D9.1-4", "MUST", "§10.3 a protocol is translated only for a model whose translated lists it"),
        ("D9.1-5", "SHOULD", "§9.1 an estimated count_tokens answer carries {prefix}token-count: estimate"),
        ("D9.1-6", "MUST", "§9.1 an unlisted path below /openai or /anthropic is 404 in the native shape, not relayed"),
        ("D9.2-1", "MUST", "§9.2 a key is accepted in every header of the applicable keyHeaders"),
        ("D9.2-2", "MUST", "§9.2 with different values in two credential headers, Authorization is used"),
        ("D9.2-3", "MUST", "§9.2 an unknown key is 401 invalid_credential"),
        ("D9.2-4", "MUST", "§9.2 no credential header of the caller reaches the upstream"),
        ("D9.2-5", "MUST", "§6.3 keyHeaders lists exactly the accepted headers: an unlisted credential header does not work"),
        ("D9.2-6", "MUST", "§9.2 exactly one credential reaches the upstream, and it is not the platform key"),
        ("D9.3-1", "MUST", "§9.3 GET {openai}/models answers in the OpenAI list shape"),
        ("D9.3-2", "MUST", "§9.3 it has one entry per granted role and per granted platform model"),
        ("D9.3-3", "MUST", "§9.3 it has nothing beyond the grant"),
        ("D9.3-4", "MUST", "§9.3 GET {anthropic}/v1/models answers in the Anthropic list shape (gated on the catalogue)"),
        ("D9.3-5", "MUST", "§9.3 it is limited to models reachable over anthropic.messages"),
        ("D9.3-6", "MUST", "§9.3 it honours the limit query parameter"),
        ("D9.4-1", "MUST", "§9.4 a granted model role resolves"),
        ("D9.4-2", "MUST", "§9.4 a granted platform model passes"),
        ("D9.4-3", "MUST", "§9.4 anything else is 403 model_not_allowed"),
        ("D9.4-4", "SHOULD", "§9.4 the response's model is the value sent, or {prefix}model names the resolved model"),
        ("D9.4-5", "SHOULD", "§9.4 the same in a streamed response"),
        ("D9.4-6", "MUST", "§9.4 a body with a duplicate model member is 400 invalid_request, on every data plane"),
        ("D9.4-7", "MUST", "§9.4 a model-selecting member outside policy is 400 field_not_allowed; none changes the served model"),
        ("D9.4-8", "MUST", "§9.10 platform-owned members outside policy are field_not_allowed; attribution and account never reach the upstream"),
        ("D9.4-9", "SHOULD", "§9.4 when the response's model differs from what was sent, {prefix}model carries the resolved model"),
        ("D9.4-10", "SHOULD/MUST", "§9.4 a mismatched served model is 502 model_unavailable; a stream ends with the error event"),
        ("D9.5-1", "MUST", "§9.5 project, app, stage and developer reach a context-receiving upstream"),
        ("D9.5-2", "MUST", "§9.5 the registration's context keys reach it"),
        ("D9.5-3", "MUST", "§9.5 a reserved key the caller supplied is overridden; a caller's user and connector are removed"),
        ("D9.5-4", "MUST", "§9.5 developer does not reach an upstream not configured for caller context"),
        ("D9.6-1", "MUST", "§9.6 a successful response carries the geography header"),
        ("D9.6-2", "MUST", "§9.6 and {prefix}project, {prefix}app, {prefix}stage of the registration"),
        ("D9.6-3", "MUST", "§9.6 so does GET models"),
        ("D9.6-4", "MUST", "§9.6 so does a successful response on the Anthropic surface"),
        ("D9.6-5", "MUST", "§9.6 so does a streamed response"),
        ("D9.6-6", "MUST", "§9.6 the geography header is within the model's catalogue geography, never global"),
        ("D9.7-1", "MUST", "§9.7 a reached limit is 429 token_limit_exceeded"),
        ("D9.7-2", "MUST", "§9.7 with Retry-After in seconds"),
        ("D9.7-3", "SHOULD", "§9.7 and {prefix}limit naming the limit"),
        ("D9.7-4", "MUST", "§9.7 a reached requestsPerMinute is 429 token_limit_exceeded, {prefix}limit requestsPerMinute"),
        ("D9.7-5", "MUST", "§9.7 an upstream's throttling 429 is 429 upstream_rate_limited"),
        ("D9.7-6", "MUST", "§9.7 an upstream budget refusal (402, 429 quota) is 503 upstream_budget_exhausted, Retry-After, no {prefix}limit"),
        ("D9.7-7", "MUST", "§9.7 parallel requests just under a limit exceed it by no more than the platform's bound"),
        ("D9.8-1", "MUST", "§9.8 an error on /openai is {error:{message,type,code}} with the protocol code"),
        ("D9.8-2", "MUST", "§9.8 an error on /anthropic is {type:error,error:{type,message}} and message begins with the code"),
        ("D9.8-3", "MUST", "§9.8 model_not_allowed is 403 on both surfaces"),
        ("D9.8-4", "MUST", "§9.8 a suspended registration is 403 registration_suspended within 10 s (§8.10)"),
        ("D9.8-5", "MUST", "§9.8 a revoked key is 401 invalid_credential within 10 s (§8.8.3)"),
        ("D9.8-6", "MUST", "§12.3 boundary_violation"),
        ("D9.8-7", "SHOULD", "§9.8 an upstream 4xx about the body is relayed in the surface's native shape"),
        ("D9.8-8", "SHOULD", "§9.6 relayed response headers are within the allow-list; no wider-scope rate-limit header"),
        ("D9.8-9", "MUST", "§8.7 a pending registration's key is 403 registration_pending"),
        ("D9.8-10", "MUST", "§9.8 a key used against another stage is 403 stage_mismatch"),
        ("D9.8-11", "MUST/SHOULD", "§9.11 error bodies (MUST) and successful bodies (SHOULD) carry no planted upstream identifier"),
        ("D9.8-12", "MUST", "§9.11 an upstream 401 or 403 is 502 upstream_unavailable, body not relayed, never invalid_credential"),
        ("D9.8-13", "MUST", "§9.11 a granted model the upstream does not serve is 502 model_unavailable"),
        ("D9.8-14", "MUST/SHOULD", "§8.8.1 a minted key is usable from readyAt or at once; before, 503 credential_not_ready (SHOULD) or 401"),
        ("D9.8-15", "MUST/SHOULD", "§8.10 after suspension or revocation no request reaches the upstream"),
        ("D9.8-16", "MUST", "§8.8.1 a mint whose upstream credential cannot be made is 502/503; a failed resume stays suspended"),
        ("D9.10-1", "MUST", "§9.10 rule 7 over a shared upstream credential, stored-state members are refused"),
        ("D10.5-1", "MUST", "§10.5 no catalogue model is one the upstream does not serve"),
        ("D14-1", "SHOULD/MUST", "§14.2 /usage carries completeThrough; rows carry unmeteredRequests when not all metered"),
        ("D14-2", "MUST", "§14.2 a request refused after the upstream answered it is counted"),
    ];

    // Response headers that name a provider, a gateway product, a deployment or a provider-side account.
    private static readonly string[] UpstreamHeaderPrefixes =
    [
        "x-litellm-", "llm_provider-", "openai-organization", "openai-project", "anthropic-organization-id", "x-fakegw-",
        "apim-request-id", "x-ms-region", "x-ms-deployment-name", "azureml-model-session",
        "x-vercel-", "x-matched-path", "x-generation-id", "x-ai-gateway-", "ai-gateway-",
    ];

    // §9.6 allow-list of relayed response headers, with the transport headers any HTTP server adds. The platform's
    // own {prefix}* and geography headers are added at run time.
    private static readonly string[] AllowedResponseHeaders =
    [
        "content-type", "content-length", "content-encoding", "transfer-encoding", "connection", "keep-alive", "date", "server", "vary",
        "cache-control", "retry-after", "x-accel-buffering", "etag", "strict-transport-security", "request-id", "x-request-id",
    ];
    private static readonly string[] AllowedResponseHeaderPrefixes = ["x-ratelimit-", "anthropic-ratelimit-", "ratelimit", "access-control-"];

    /// <summary>What the fixture upstream (tests/AIPlatform.FakeVendors, FakeFixtureApp) plants in every answer.</summary>
    private const string FixturePlanted = "fixtureplanted";
    private const string FixtureAccountRateLimit = "9917";

    private static readonly string[] CredentialHeaders = ["authorization", "x-api-key", "api-key", "ocp-apim-subscription-key"];

    private void Row(string id, bool? ok, string detail, string? level = null)
    {
        var (_, declared, text) = Requirements.Single(r => r.Id == id);
        if (_rows.Any(r => r.Id == id)) throw new InvalidOperationException($"{id} reported twice");
        _rows.Add(new ProbeRow(id, level ?? declared.Split('/')[0], ok switch { true => "PASS", false => "FAIL", null => "N-A" }, text, detail));
    }

    /// <summary>Every requirement, in order, with the rows not reached as N-A.</summary>
    public IReadOnlyList<ProbeRow> Rows => Requirements.Select(r => _rows.FirstOrDefault(x => x.Id == r.Id)
        ?? new ProbeRow(r.Id, r.Level.Split('/')[0], "N-A", r.Text, Stopped is null ? "not reached" : "not reached: the probe stopped")).ToList();

    public string Table()
    {
        var rows = Rows;
        var text = new StringBuilder();
        text.AppendLine($"ai-platform/1 data-plane probe against {o.Url}{(o.Models is null ? "" : $" (models: {string.Join(", ", o.Models)})")}");
        foreach (var note in _notes) text.AppendLine($"  {note}");
        text.AppendLine();
        var width = rows.Max(r => r.Requirement.Length);
        foreach (var (id, level, result, requirement, detail) in rows)
            text.AppendLine($"  {id,-8} {level,-6} {result,-4}  {requirement.PadRight(width)}  {detail}");
        text.AppendLine();
        foreach (var level in new[] { "MUST", "SHOULD" })
            text.AppendLine($"  {level,-6} {rows.Count(r => r.Level == level && r.Result == "PASS")} pass, {rows.Count(r => r.Level == level && r.Result == "FAIL")} fail, {rows.Count(r => r.Level == level && r.Result == "N-A")} n-a");
        if (Stopped is not null) text.AppendLine($"  STOPPED: {Stopped}");
        return text.ToString().TrimEnd();
    }

    private readonly List<string> _notes = [];
    private string _openai = "", _anthropic = "", _api = "", _prefix = "ai-platform-", _geography = "ai-platform-geography";
    private JsonNode _discovery = new JsonObject();

    // ---- HTTP ----

    private async Task<Answer> Send(HttpMethod method, string url, JsonNode? body = null, string? bearer = null,
        Action<HttpRequestMessage>? tweak = null, string? raw = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (raw is not null) request.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        tweak?.Invoke(request);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (DataPlane(url))
        {
            _dataPlaneCalls++;
            _answers.Add(($"{method} {new Uri(url).AbsolutePath}", response));
            if ((int)response.StatusCode is >= 300 and < 400) _redirects.Add($"{method} {new Uri(url).AbsolutePath} → {(int)response.StatusCode}");
        }
        return new Answer((int)response.StatusCode, text, response);
    }

    private bool DataPlane(string url) => (_openai.Length > 0 && url.StartsWith(_openai)) || (_anthropic.Length > 0 && url.StartsWith(_anthropic));

    /// <summary>A chat body. The OpenAI surface gets no output limit: reasoning models (gpt-5*, o*) reject
    /// <c>max_tokens</c> and count their reasoning against <c>max_completion_tokens</c>, so a small cap there
    /// can end the answer before any text. The Messages API requires <c>max_tokens</c>, so it keeps one.</summary>
    private static JsonObject ChatBody(string model, bool stream = false, bool messagesApi = false, string prompt = "Say hello.")
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["stream"] = stream,
        };
        if (messagesApi) body["max_tokens"] = 40;
        return body;
    }

    /// <summary>No <c>max_output_tokens</c>, for the same reason as <see cref="ChatBody"/>.</summary>
    private static JsonObject ResponsesBody(string model, string prompt = "Say hello.", bool stream = false)
    {
        var body = new JsonObject { ["model"] = model, ["input"] = prompt };
        if (stream) body["stream"] = true;
        return body;
    }

    /// <summary>One inference call on the OpenAI surface: chat when the model speaks it, else responses.</summary>
    private Task<Answer> OpenAI(Model model, string sent, string key, bool stream = false, Action<HttpRequestMessage>? tweak = null,
        string prompt = "Say hello.", Action<JsonObject>? edit = null)
    {
        var body = model.Chat ? ChatBody(sent, stream, prompt: prompt) : ResponsesBody(sent, prompt, stream);
        edit?.Invoke(body);
        return Send(HttpMethod.Post, model.Chat ? $"{_openai}/chat/completions" : $"{_openai}/responses", body, key, tweak);
    }

    /// <summary>On <c>count_tokens</c> the body is the request without <c>max_tokens</c> and <c>stream</c>: Anthropic's own
    /// endpoint refuses them (400 "Extra inputs are not permitted", measured 2026-12-13).</summary>
    private Task<Answer> Messages(string sent, string key, bool stream = false, Action<HttpRequestMessage>? tweak = null, string path = "/v1/messages",
        string prompt = "Say hello.", Action<JsonObject>? edit = null)
    {
        var body = path.EndsWith("/count_tokens", StringComparison.Ordinal)
            ? new JsonObject { ["model"] = sent, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }) }
            : ChatBody(sent, stream, messagesApi: true, prompt: prompt);
        edit?.Invoke(body);
        return Send(HttpMethod.Post, _anthropic + path, body, null, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            tweak?.Invoke(r);
        });
    }

    /// <summary>One call on a surface (<paramref name="anthropic"/>: Messages), for rows that work on either.</summary>
    private Task<Answer> Infer(Model model, bool anthropic, string key, bool stream = false, Action<HttpRequestMessage>? tweak = null,
        string prompt = "Say hello.", Action<JsonObject>? edit = null) =>
        anthropic ? Messages(model.Id, key, stream, tweak, prompt: prompt, edit: edit) : OpenAI(model, model.Id, key, stream, tweak, prompt, edit);

    /// <summary>§16.4 pace and separate: an answer of <c>upstream_rate_limited</c> is the upstream throttling the probe,
    /// not a result; it is retried after its Retry-After (at most 10 s, three times).</summary>
    private static async Task<Answer> Paced(Func<Task<Answer>> call)
    {
        var answer = await call();
        for (var i = 0; i < 3 && answer.Status == 429 && answer.AnyCode == "upstream_rate_limited"; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(int.TryParse(answer.Header("Retry-After"), out var s) ? s : 2, 1, 10)));
            answer = await call();
        }
        return answer;
    }

    private async Task<JsonNode?> Upstream()
    {
        if (o.Inspect is null) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, o.Inspect);
        foreach (var (name, value) in o.InspectHeaders) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await _inspect.SendAsync(request);
        return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync()) : null;
    }

    /// <summary>A fresh marker for <c>x-probe-marker</c>, so an inspection can be matched to one request.</summary>
    private string Marker() => $"probe-marker-91f3-{Interlocked.Increment(ref _marker)}";

    /// <summary>What the inspected upstream received for the request that carried <paramref name="marker"/>, or null when
    /// its last request is another one (the call did not reach it).</summary>
    private async Task<JsonNode?> Seen(string marker)
    {
        var seen = await Upstream();
        return UpstreamHeader(seen, "x-probe-marker") == marker ? seen : null;
    }

    private static string? UpstreamHeader(JsonNode? seen, string name) =>
        seen?["headers"] is JsonObject headers ? headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.ToString() : null;

    private static void Mark(HttpRequestMessage r, string marker) => r.Headers.TryAddWithoutValidation("x-probe-marker", marker);

    // ---- sign-in (§7) ----

    private async Task<string?> SignIn(string? username, string scope)
    {
        var auth = _discovery["auth"]!;
        string deviceEndpoint, tokenEndpoint;
        if ((bool?)auth["brokered"] == true) (deviceEndpoint, tokenEndpoint) = ((string)auth["deviceAuthorizationEndpoint"]!, (string)auth["tokenEndpoint"]!);
        else
        {
            var oidc = (await Send(HttpMethod.Get, $"{auth["issuer"]}/.well-known/openid-configuration")).Json!;
            (deviceEndpoint, tokenEndpoint) = ((string)oidc["device_authorization_endpoint"]!, (string)oidc["token_endpoint"]!);
        }
        var clientId = (string)auth["clientId"]!;
        var resource = (string?)auth["resource"];
        var form = new Dictionary<string, string> { ["client_id"] = clientId, ["scope"] = scope };
        if (resource is not null) form["resource"] = resource;
        var device = JsonNode.Parse(await (await _http.PostAsync(deviceEndpoint, new FormUrlEncodedContent(form))).Content.ReadAsStringAsync())!;
        var demo = _discovery["extensions"]?["agentics"] is { } x && (bool?)x["demo"] == true;
        if (demo)
        {
            var who = username ?? (string)(await Send(HttpMethod.Get, $"{o.Url}/x/agentics/demo/users")).Json!["users"]![0]!["username"]!;
            var approve = await _http.PostAsJsonAsync($"{o.Url}/x/agentics/demo/device/approve", new { userCode = (string)device["user_code"]!, username = who });
            if (!approve.IsSuccessStatusCode) return null;
        }
        else Console.Error.WriteLine($"Open {device["verification_uri_complete"] ?? device["verification_uri"]} and enter {device["user_code"]}");
        for (var i = 0; i < 120; i++)
        {
            var tokenForm = new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = (string)device["device_code"]!, ["client_id"] = clientId,
            };
            if (resource is not null) tokenForm["resource"] = resource;
            var response = await _http.PostAsync(tokenEndpoint, new FormUrlEncodedContent(tokenForm));
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            if (response.IsSuccessStatusCode) return (string)body["access_token"]!;
            if ((string?)body["error"] is not ("authorization_pending" or "slow_down")) return null;
            await Task.Delay(TimeSpan.FromSeconds(demo ? 0.2 : (int?)device["interval"] ?? 5));
        }
        return null;
    }

    /// <summary>A gateway that is the origin may take a while before a freshly minted key works (API Management
    /// v2: about ten seconds, measured). With AIP_PROBE_SETTLE=&lt;seconds&gt; the probe waits up to that long for
    /// the key to stop answering 401 and reports how long it took, so the rows below test the gateway and not
    /// its propagation. Unset, it does not wait.</summary>
    private async Task Settle(string key)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AIP_PROBE_SETTLE"), out var seconds) || seconds <= 0) return;
        var started = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(seconds))
        {
            var answer = await Send(HttpMethod.Get, $"{_openai}/models", bearer: key);
            if (answer.Status != 401) { _notes.Add($"key usable after {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0}s (AIP_PROBE_SETTLE)"); return; }
            await Task.Delay(1000);
        }
        _notes.Add($"key still 401 after {seconds}s (AIP_PROBE_SETTLE)");
    }

    // D9.8-14, gathered over every mint: (what, MUST half ok, SHOULD half ok or null when not judged).
    private readonly List<(string What, bool Must, bool? Should)> _mints = [];

    /// <summary>§8.8.1: a mint may say <c>readyAt</c>, the moment the key works (at most 30 s on); before it the platform
    /// answers 503 <c>credential_not_ready</c> or 401. Without <c>readyAt</c> the key works at once. The probe checks
    /// both (D9.8-14) and waits until <c>readyAt</c>, so the other rows test the key and not its activation.</summary>
    private async Task Ready(string what, string key, JsonNode? minted)
    {
        Task<Answer> Try() => Send(HttpMethod.Get, $"{_openai}/models", bearer: key);
        if ((string?)minted?["readyAt"] is not { } text || !DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var ready))
        {
            if (Environment.GetEnvironmentVariable("AIP_PROBE_SETTLE") is { Length: > 0 }) { await Settle(key); return; }
            var now = await Try();
            _mints.Add(($"{what}: no readyAt, at once {now.Status}", now.Status == 200, null));
            return;
        }
        var wait = ready - DateTimeOffset.UtcNow;
        bool? early = null; var earlyOk = true; var earlyNote = "readyAt passed before the first call";
        if (wait > TimeSpan.FromMilliseconds(300))
        {
            // Before readyAt: 503 credential_not_ready (SHOULD) or 401; working already is no fault.
            var before = await Try();
            earlyNote = $"before readyAt {before.Status} {before.AnyCode}";
            if (before.Status == 503 && before.AnyCode == "credential_not_ready") early = true;
            else if (before.Status == 401) early = false;
            else if (before.Status != 200) earlyOk = false;
        }
        if (wait > TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
        if (wait > TimeSpan.Zero) await Task.Delay(wait + TimeSpan.FromMilliseconds(100));
        var after = await Try();
        _mints.Add(($"{what}: readyAt +{Math.Max(0, wait.TotalSeconds):0.0}s, {earlyNote}, after {after.Status}", after.Status == 200 && earlyOk, early));
    }

    private readonly List<string> _registered = [];

    private async Task<(JsonNode Grant, string Key, string CredentialId)> Register(string token, string app, JsonObject request)
    {
        var put = await Send(HttpMethod.Put, $"{_api}/projects/{o.Project}/apps/{app}", new JsonObject { ["displayName"] = app }, token);
        if (put.Status is not (200 or 201)) throw new Exception($"put app {app}: {put.Status} {put.Body}");
        var grant = await Send(HttpMethod.Put, $"{_api}/projects/{o.Project}/apps/{app}/stages/dev", request, token);
        if (grant.Status != 200 || (string?)grant.Json?["status"] != "active") throw new Exception($"registration {app}: {grant.Status} {grant.Body}");
        if (!_registered.Contains(app)) _registered.Add(app);
        var (key, id) = await Mint(token, app, "probe");
        return (grant.Json!, key, id);
    }

    private async Task<(string Key, string Id)> Mint(string token, string app, string label)
    {
        var minted = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/{app}/stages/dev/credentials", new JsonObject { ["label"] = label }, token);
        if (minted.Status != 201) throw new Exception($"mint key for {app}: {minted.Status} {minted.Body}");
        var key = (string)minted.Json!["key"]!;
        await Ready($"{app}/{label}", key, minted.Json);
        return (key, (string)minted.Json["id"]!);
    }

    private async Task<long?> UsageRequests(string token, string app)
    {
        var usage = await Send(HttpMethod.Get, $"{_api}/usage?project={Uri.EscapeDataString(o.Project)}&app={Uri.EscapeDataString(app)}", bearer: token);
        if (usage.Status != 200 || usage.Json?["rows"] is not JsonArray rows) return null;
        return rows.Where(r => r?["app"] is null || (string?)r["app"] == app).Sum(r => (long?)r?["requests"] ?? 0);
    }

    // ---- the run ----

    public async Task RunAsync()
    {
        _discovery = (await Send(HttpMethod.Get, $"{o.Url}/.well-known/ai-platform")).Json ?? throw new Exception("no discovery document at /.well-known/ai-platform");
        _api = (string)_discovery["controlPlane"]!["url"]!;
        _openai = (string?)_discovery["inference"]?["openai"]?["baseUrl"] ?? $"{o.Url}/openai/v1";
        _prefix = (string?)_discovery["callerContext"]?["headerPrefix"] ?? _prefix;
        _geography = (string?)_discovery["dataBoundary"]?["servedGeographyHeader"] ?? _geography;
        var globalKeyHeaders = _discovery["credentials"]?["keyHeaders"]?.AsArray().Select(h => ((string)h!).ToLowerInvariant()).ToList() ?? ["authorization"];
        var openaiKeyHeaders = _discovery["inference"]?["openai"]?["keyHeaders"]?.AsArray().Select(h => ((string)h!).ToLowerInvariant()).ToList() ?? globalKeyHeaders;
        var anthropicKeyHeaders = _discovery["inference"]?["anthropic"]?["keyHeaders"]?.AsArray().Select(h => ((string)h!).ToLowerInvariant()).ToList() ?? globalKeyHeaders;
        var keyPrefix = (string?)_discovery["credentials"]?["keyPrefix"];
        var offered = (_discovery["models"]?["protocols"] as JsonArray)?.Select(p => (string)p!).ToList();
        var anthropicMember = (string?)_discovery["inference"]?["anthropic"]?["baseUrl"];

        var token = o.Token ?? await SignIn(o.User, (string)_discovery["auth"]!["scopes"]!["develop"]!) ?? throw new Exception("sign-in failed");
        List<string> Strings(JsonNode? node) => (node as JsonArray)?.Select(p => (string)p!).ToList() ?? [];
        var catalogue = (await Send(HttpMethod.Get, $"{_api}/models", bearer: token)).Json!["models"]!.AsArray()
            .Select(m => new Model((string)m!["id"]!, (string?)m["family"] ?? "", Strings(m["protocols"]), Strings(m["geography"]), Strings(m["translated"]))).ToList();
        var byId = catalogue.ToDictionary(m => m.Id);
        var models = o.Models is null ? catalogue : catalogue.Where(m => o.Models.Contains(m.Id)).ToList();
        if (models.Count == 0) throw new Exception("none of the models to probe is in the platform's catalogue");

        // §16.4 gate on the catalogue: the Anthropic surface exists when a model speaks Messages, whatever discovery says.
        var catalogueMessages = catalogue.Any(m => m.Anthropic);
        _anthropic = anthropicMember ?? (catalogueMessages ? $"{o.Url}/anthropic" : "");
        if (!catalogueMessages && offered?.Contains("anthropic.messages") != true) _anthropic = "";

        // ---- §6.3 discovery against the catalogue ----
        var union = catalogue.SelectMany(m => m.Protocols).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
        Row("D6.3-2", offered is null ? false : offered.Distinct().OrderBy(p => p, StringComparer.Ordinal).SequenceEqual(union),
            offered is null ? "discovery has no models.protocols" : $"models.protocols [{string.Join(", ", offered)}], catalogue union [{string.Join(", ", union)}]");
        var memberOk = (anthropicMember is not null) == (offered?.Contains("anthropic.messages") == true);

        var created = await Send(HttpMethod.Post, $"{_api}/projects", new JsonObject { ["id"] = o.Project, ["displayName"] = "Conformance probe" }, token);
        if (created.Status is not (201 or 409)) throw new Exception($"create project: {created.Status} {created.Body}");

        // One role per model (named after it: the "granted platform model" of §9.4) and one alias role per model
        // that prefers its family, so a role name that is no model name exists too.
        JsonArray Roles(bool aliases)
        {
            var roles = new JsonArray();
            foreach (var (m, i) in models.Select((m, i) => (m, i)))
            {
                roles.Add(new JsonObject { ["name"] = m.Id });
                if (aliases) roles.Add(new JsonObject { ["name"] = $"probe-role-{i}", ["prefer"] = new JsonArray(m.Family), ["protocols"] = new JsonArray(m.Protocols.Select(p => (JsonNode)p).ToArray()) });
            }
            return roles;
        }
        var (grant, key, _) = await Register(token, "probe-main", new JsonObject { ["roles"] = Roles(true), ["context"] = new JsonObject { ["costCenter"] = "probe-4711" } });
        var granted = grant["roles"]!.AsObject().ToDictionary(r => r.Key, r => (string)r.Value!["model"]!);
        string Resolved(string sent) => granted.GetValueOrDefault(sent, sent);
        // An alias is usable for a model when the platform resolved it to that model.
        string? AliasOf(Model m) => granted.FirstOrDefault(g => g.Key.StartsWith("probe-role-") && g.Value == m.Id).Key;
        var openaiModels = models.Where(m => m.OpenAI).ToList();
        var anthropicModels = _anthropic.Length == 0 ? [] : models.Where(m => m.Anthropic).ToList();
        _notes.Add($"key prefix {(keyPrefix is null ? "(none)" : keyPrefix)}; key headers {string.Join(", ", globalKeyHeaders)}; probing {string.Join(", ", models.Select(m => m.Id))}");
        _notes.Add($"upstream inspection: {(o.Inspect is null ? "off (--inspect not given)" : o.Inspect)}{(o.Fixture ? "; fixture upstream" : "")}");

        var grantMessages = granted.Values.Any(v => byId.TryGetValue(v, out var m) && m.Anthropic);
        var echo = grant["inference"] as JsonObject;
        var echoOk = echo is null || echo.ContainsKey("anthropic") == grantMessages;
        Row("D6.3-1", memberOk && echoOk,
            $"discovery inference.anthropic {(anthropicMember is null ? "absent" : "present")}, models.protocols {(offered?.Contains("anthropic.messages") == true ? "lists" : "does not list")} anthropic.messages; "
            + (echo is null ? "the grant has no inference echo" : $"grant echo anthropic {(echo.ContainsKey("anthropic") ? "present" : "absent")}, a granted role {(grantMessages ? "speaks" : "does not speak")} Messages"));

        // ---- §9.3 ----
        var list = await Send(HttpMethod.Get, $"{_openai}/models", bearer: key);
        var data = list.Json?["data"] as JsonArray;
        Row("D9.3-1", list.Status == 200 && (string?)list.Json?["object"] == "list" && data is not null && data.All(m => m?["id"] is not null && (string?)m["object"] == "model"),
            list.Status == 200 ? $"{data?.Count} entries" : $"{list.Status} {Short(list.Body)}");
        var ids = data?.Select(m => (string)m!["id"]!).ToList() ?? [];
        var missing = granted.Keys.Concat(granted.Values).Distinct().Except(ids).ToList();
        Row("D9.3-2", missing.Count == 0, missing.Count == 0 ? string.Join(", ", ids) : $"missing {string.Join(", ", missing)}");
        var extra = ids.Except(granted.Keys).Except(granted.Values).ToList();
        Row("D9.3-3", extra.Count == 0, extra.Count == 0 ? "nothing extra" : $"not granted: {string.Join(", ", extra)}");
        Row("D9.6-3", Stamped(list, "probe-main", out var listNote), listNote);

        Task<Answer> AnthropicList(string k, string query = "", Action<HttpRequestMessage>? credential = null) => Send(HttpMethod.Get, $"{_anthropic}/v1/models{query}", null, null, r =>
        {
            if (credential is null) r.Headers.TryAddWithoutValidation("x-api-key", k); else credential(r);
            r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        });
        if (_anthropic.Length == 0)
        {
            foreach (var id in new[] { "D9.1-2", "D9.3-4", "D9.3-5", "D9.3-6", "D9.6-4", "D9.8-2" }) Row(id, null, "no catalogue model speaks anthropic.messages");
        }
        else
        {
            var alist = await AnthropicList(key);
            var adata = alist.Json?["data"] as JsonArray;
            Row("D9.3-4", alist.Status == 200 && adata is not null && adata.All(m => (string?)m?["type"] == "model" && m["id"] is not null && m["display_name"] is not null && m["created_at"] is not null)
                && alist.Json!["has_more"] is not null && alist.Json.AsObject().ContainsKey("first_id") && alist.Json.AsObject().ContainsKey("last_id"),
                alist.Status == 200 ? $"{adata?.Count} entries" : $"{alist.Status} {Short(alist.Body)}");
            var aids = adata?.Select(m => (string)m!["id"]!).ToList() ?? [];
            var wrong = aids.Where(id => !(byId.TryGetValue(granted.GetValueOrDefault(id, id), out var m) && m.Anthropic)).ToList();
            var absent = granted.Where(g => byId.TryGetValue(g.Value, out var m) && m.Anthropic).Select(g => g.Key).Except(aids).ToList();
            Row("D9.3-5", wrong.Count == 0 && absent.Count == 0, wrong.Count + absent.Count == 0 ? string.Join(", ", aids)
                : $"{(wrong.Count > 0 ? $"not anthropic.messages: {string.Join(", ", wrong)}; " : "")}{(absent.Count > 0 ? $"missing: {string.Join(", ", absent)}" : "")}");
            if (aids.Count < 2) Row("D9.3-6", null, "fewer than two models to limit");
            else
            {
                var limited = await AnthropicList(key, "?limit=1");
                var count = (limited.Json?["data"] as JsonArray)?.Count;
                Row("D9.3-6", count == 1 && (bool?)limited.Json?["has_more"] == true, $"limit=1 → {count} entries, has_more {limited.Json?["has_more"]}");
            }
        }

        // ---- §9.2: every listed header works (D9.2-1), no unlisted one does (D9.2-5), per surface ----
        static void Credential(HttpRequestMessage m, string header, string value) =>
            m.Headers.TryAddWithoutValidation(header, header.Equals("authorization", StringComparison.OrdinalIgnoreCase) ? "Bearer " + value : value);
        var accepted = new List<string>(); var acceptedFail = false; var unlistedNotes = new List<string>(); var unlistedFail = false;
        var acceptedAlone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (surface, headers) in new[] { ("openai", openaiKeyHeaders), ("anthropic", anthropicKeyHeaders) })
        {
            if (surface == "anthropic" && _anthropic.Length == 0) continue;
            foreach (var header in CredentialHeaders)
            {
                var r = surface == "openai"
                    ? await Send(HttpMethod.Get, $"{_openai}/models", null, null, m => Credential(m, header, key))
                    : await AnthropicList(key, credential: m => Credential(m, header, key));
                if (headers.Contains(header))
                {
                    accepted.Add($"{surface} {header} {r.Status}");
                    if (r.Status != 200) acceptedFail = true; else if (surface == "openai") acceptedAlone.Add(header);
                }
                else
                {
                    unlistedNotes.Add($"{surface} {header} {r.Status}");
                    if (r.Status == 200) unlistedFail = true;
                }
            }
        }
        Row("D9.2-1", !acceptedFail, string.Join(", ", accepted));
        Row("D9.2-5", !unlistedFail, unlistedNotes.Count == 0 ? "every standard credential header is listed" : $"unlisted: {string.Join(", ", unlistedNotes)}");
        var other = openaiKeyHeaders.FirstOrDefault(h => !h.Equals("authorization", StringComparison.OrdinalIgnoreCase));
        var bogus = (keyPrefix ?? "") + "probe-not-a-key-0000000000000000";
        if (other is null) Row("D9.2-2", null, "authorization is the only key header");
        else if (!acceptedAlone.Contains("authorization") || !acceptedAlone.Contains(other)) Row("D9.2-2", null, $"authorization and {other} are not each accepted on their own");
        else
        {
            var good = await Send(HttpMethod.Get, $"{_openai}/models", null, key, m => m.Headers.TryAddWithoutValidation(other, bogus));
            var bad = await Send(HttpMethod.Get, $"{_openai}/models", null, bogus, m => m.Headers.TryAddWithoutValidation(other, key));
            Row("D9.2-2", good.Status == 200 && bad.Status == 401, $"Authorization valid + {other} unknown → {good.Status}; Authorization unknown + {other} valid → {bad.Status}");
        }
        var unknown = await Send(HttpMethod.Get, $"{_openai}/models", bearer: bogus);
        Row("D9.2-3", unknown.Status == 401 && unknown.Code(false) == "invalid_credential", $"{unknown.Status} {unknown.Code(false) ?? Short(unknown.Body)}");

        // ---- §9.4, §9.6: per model, by platform model name and by alias role ----
        var resolved = new List<string>(); var passed = new List<string>(); var echoes = new List<string>(); var streamEcho = new List<string>();
        var geo = new List<string>(); var stamp = new List<string>(); var streamStamp = new List<string>(); var identifying = new List<string>();
        var differs = new List<string>(); var geographies = new List<(string Model, string? Value)>();
        bool aliasTried = false, streamTried = false, differed = false;
        void Identifying(Answer a, string what)
        {
            foreach (var name in a.Response.Headers.Select(h => h.Key).Where(n => UpstreamHeaderPrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
                identifying.Add($"{what}: {name}");
        }
        // D9.4-4/5/9: the answer echoes what was sent, or names the resolved platform model in {prefix}model.
        bool Echoed(string sent, string? answered, Answer a, List<string> into, string what)
        {
            if (answered is null || answered == sent) return true;
            differed = true;
            var header = a.Header(_prefix + "model");
            if (header != Resolved(sent)) differs.Add($"{what}: sent {sent}, got {answered}, {_prefix}model {header ?? "(absent)"}");
            if (header == Resolved(sent)) return true;
            into.Add($"sent {sent}, got {answered}");
            return false;
        }
        foreach (var m in openaiModels)
        {
            foreach (var sent in new[] { m.Id, AliasOf(m) })
            {
                if (sent is null) continue;
                var isAlias = sent != m.Id;
                aliasTried |= isAlias;
                var r = await Paced(() => OpenAI(m, sent, key));
                if (r.Status != 200) (isAlias ? resolved : passed).Add($"{sent} → {r.Status} {Short(r.Body)}");
                if (r.Status != 200) continue;
                Echoed(sent, (string?)r.Json?["model"], r, echoes, sent);
                if (string.IsNullOrEmpty(r.Header(_geography))) geo.Add(sent);
                geographies.Add((m.Id, r.Header(_geography)));
                if (!Stamped(r, "probe-main", out var n)) stamp.Add($"{sent}: {n}");
                Identifying(r, sent);
                if (!m.Chat) continue;
                streamTried = true;
                var s = await Paced(() => OpenAI(m, sent, key, stream: true));
                var chunkModels = s.Body.Split('\n').Where(l => l.StartsWith("data: {")).Select(l => { try { return (string?)JsonNode.Parse(l[6..])?["model"]; } catch { return null; } })
                    .Where(x => x is not null).Distinct().ToList();
                if (s.Status != 200 || s.Header("Content-Type")?.StartsWith("text/event-stream") != true) streamStamp.Add($"{sent}: {s.Status} {s.Header("Content-Type")}");
                else
                {
                    foreach (var c in chunkModels) Echoed(sent, c, s, streamEcho, sent + " (stream)");
                    if (string.IsNullOrEmpty(s.Header(_geography)) || !Stamped(s, "probe-main", out _)) streamStamp.Add($"{sent}: headers missing");
                    Identifying(s, sent + " (stream)");
                }
            }
        }
        if (openaiModels.Count == 0)
            foreach (var id in new[] { "D9.4-1", "D9.4-2", "D9.4-4", "D9.4-5", "D9.6-1", "D9.6-2", "D9.6-5" }) Row(id, null, "no probed model speaks an OpenAI protocol");
        else
        {
            Row("D9.4-1", aliasTried ? resolved.Count == 0 : null, !aliasTried ? "the platform resolved no alias role to a probed model" : resolved.Count == 0 ? "every alias role answered 200" : string.Join("; ", resolved));
            Row("D9.4-2", passed.Count == 0, passed.Count == 0 ? $"{openaiModels.Count} model(s) answered 200" : string.Join("; ", passed));
            Row("D9.4-4", echoes.Count == 0, echoes.Count == 0 ? "model echoed or named in " + _prefix + "model" : string.Join("; ", echoes));
            Row("D9.4-5", streamTried ? streamEcho.Count == 0 : null, !streamTried ? "no probed model speaks openai.chat" : streamEcho.Count == 0 ? "model echoed (or named) in every chunk" : string.Join("; ", streamEcho.Distinct()));
            Row("D9.6-1", geo.Count == 0, geo.Count == 0 ? $"{_geography} present" : $"missing for {string.Join(", ", geo)}");
            Row("D9.6-2", stamp.Count == 0, stamp.Count == 0 ? $"{_prefix}project/app/stage = {o.Project}/probe-main/dev" : string.Join("; ", stamp));
            Row("D9.6-5", streamTried ? streamStamp.Count == 0 : null, !streamTried ? "no probed model speaks openai.chat" : streamStamp.Count == 0 ? "present on the stream" : string.Join("; ", streamStamp));
        }

        const string notGranted = "probe-model-that-is-not-granted";
        var first = openaiModels.FirstOrDefault();
        Answer? denied = first is null ? null : await Send(HttpMethod.Post, $"{_openai}/chat/completions", ChatBody(notGranted), key);
        Answer? adenied = anthropicModels.Count == 0 ? null : await Messages(notGranted, key);
        if (denied is null) { Row("D9.4-3", null, "no probed model speaks an OpenAI protocol"); Row("D9.8-1", null, "no probed model speaks an OpenAI protocol"); }
        else
        {
            Row("D9.4-3", denied.Status == 403 && denied.Code(false) == "model_not_allowed", $"{denied.Status} {denied.Code(false) ?? Short(denied.Body)}");
            var error = denied.Json?["error"];
            Row("D9.8-1", error?["message"] is JsonValue && error["type"] is JsonValue && denied.Code(false) == "model_not_allowed", Short(denied.Body));
        }
        if (_anthropic.Length > 0)
        {
            if (adenied is null) Row("D9.8-2", null, "no probed model speaks anthropic.messages");
            else Row("D9.8-2", (string?)adenied.Json?["type"] == "error" && adenied.Json["error"]?["type"] is JsonValue && adenied.Code(true) == "model_not_allowed", Short(adenied.Body));
        }
        Row("D9.8-3", denied is null && adenied is null ? null : (denied is null || denied.Status == 403) && (adenied is null || (adenied.Status == 403 && adenied.Code(true) == "model_not_allowed")),
            $"openai {denied?.Status.ToString() ?? "n/a"}, anthropic {adenied?.Status.ToString() ?? "n/a"}");

        // ---- Anthropic surface: §9.1 count_tokens (D9.1-2, D9.1-5), §9.6 ----
        var estimates = new List<string>(); var estimateTried = false;
        if (_anthropic.Length > 0)
        {
            if (anthropicModels.Count == 0) { Row("D9.1-2", null, "no probed model speaks anthropic.messages"); Row("D9.6-4", null, "no probed model speaks anthropic.messages"); }
            else
            {
                var failures = new List<string>(); var counts = new List<string>();
                foreach (var m in anthropicModels)
                {
                    var r = await Paced(() => Messages(m.Id, key));
                    if (r.Status != 200 || string.IsNullOrEmpty(r.Header(_geography)) || !Stamped(r, "probe-main", out _)) failures.Add($"{m.Id}: {r.Status}{(r.Status == 200 ? " headers missing" : " " + Short(r.Body))}");
                    else
                    {
                        Echoed(m.Id, (string?)r.Json?["model"], r, echoes, m.Id + " (messages)");
                        geographies.Add((m.Id, r.Header(_geography)));
                    }
                    Identifying(r, m.Id + " (messages)");
                    var c = await Paced(() => Messages(m.Id, key, path: "/v1/messages/count_tokens"));
                    if (c.Status != 200 || c.Json?["input_tokens"] is null) counts.Add($"{m.Id}: {c.Status} {Short(c.Body)}");
                    else if (m.Translated.Contains("anthropic.messages"))
                    {
                        estimateTried = true;
                        if (c.Header(_prefix + "token-count") != "estimate") estimates.Add($"{m.Id}: {_prefix}token-count {c.Header(_prefix + "token-count") ?? "(absent)"}");
                    }
                }
                Row("D9.6-4", failures.Count == 0, failures.Count == 0 ? "present" : string.Join("; ", failures));
                Row("D9.1-2", counts.Count == 0, counts.Count == 0 ? "200 with input_tokens" : string.Join("; ", counts));
            }
        }
        Row("D9.1-5", estimateTried ? estimates.Count == 0 : null, !estimateTried ? "no probed Messages model lists anthropic.messages in translated" : estimates.Count == 0 ? "estimate header present" : string.Join("; ", estimates));
        Row("D9.4-9", differed ? differs.Count == 0 : null, !differed ? "every answer echoed the model sent" : differs.Count == 0 ? $"{_prefix}model named the resolved model" : string.Join("; ", differs.Distinct().Take(4)));

        // ---- §9.6 geography (D9.6-6) ----
        var geoProblems = new List<string>();
        foreach (var m in models.Where(m => m.Geography.Contains("global", StringComparer.OrdinalIgnoreCase))) geoProblems.Add($"catalogue {m.Id}: global");
        foreach (var (id, value) in geographies.Distinct())
        {
            if (value is null) continue;
            var tokens = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var allowed = byId[id].Geography;
            if (tokens.Any(t => t.Equals("global", StringComparison.OrdinalIgnoreCase))) geoProblems.Add($"{id}: header {value}");
            else if (allowed.SequenceEqual(["unknown"]) ? !tokens.SequenceEqual(["unknown"]) : !tokens.All(t => allowed.Contains(t, StringComparer.OrdinalIgnoreCase)))
                geoProblems.Add($"{id}: header {value}, catalogue [{string.Join(", ", allowed)}]");
        }
        Row("D9.6-6", geographies.Count == 0 && geoProblems.Count == 0 ? null : geoProblems.Count == 0,
            geoProblems.Count > 0 ? string.Join("; ", geoProblems.Distinct()) : geographies.Count == 0 ? "no successful answer to read"
            : string.Join("; ", geographies.Distinct().Select(g => $"{g.Model}: {g.Value} within [{string.Join(", ", byId[g.Model].Geography)}]")));

        // ---- which probed model the inspected upstream serves (all of them, with the fixture) ----
        Model? inspected = null; bool inspectedAnthropic = false; var fixtureServed = new List<string>(); var fixtureRefused = new List<string>();
        if (o.Inspect is not null)
            foreach (var m in models)
            {
                var viaAnthropic = !m.OpenAI;
                if (viaAnthropic && (_anthropic.Length == 0 || !m.Anthropic)) continue;
                var marker = Marker();
                var r = await Paced(() => Infer(m, viaAnthropic, key, tweak: q => Mark(q, marker)));
                if (await Seen(marker) is null) continue;
                if (inspected is null) (inspected, inspectedAnthropic) = (m, viaAnthropic);
                (r.Status == 200 ? fixtureServed : fixtureRefused).Add(r.Status == 200 ? m.Id : $"{m.Id} {r.Status} {r.AnyCode}");
                if (!o.Fixture) break;
            }
        if (inspected is not null) _notes.Add($"the inspected upstream serves {inspected.Id}{(o.Fixture ? $" (fixture: {string.Join(", ", fixtureServed.Concat(fixtureRefused))})" : "")}");

        // ---- §9.4 duplicate model (D9.4-6) ----
        {
            var dup = new List<string>(); var failed = false;
            if (first is not null)
            {
                var path = first.Chat ? "/chat/completions" : "/responses";
                var rest = first.Chat ? "\"messages\":[{\"role\":\"user\",\"content\":\"Say hello.\"}]" : "\"input\":\"Say hello.\"";
                var r = await Send(HttpMethod.Post, _openai + path, raw: $"{{\"model\":\"{first.Id}\",\"model\":\"{notGranted}\",{rest}}}", bearer: key);
                dup.Add($"openai {r.Status} {r.Code(false)}");
                failed |= !(r.Status == 400 && r.Code(false) == "invalid_request");
            }
            if (anthropicModels.FirstOrDefault() is { } am)
            {
                var r = await Send(HttpMethod.Post, _anthropic + "/v1/messages",
                    raw: $"{{\"model\":\"{am.Id}\",\"model\":\"{notGranted}\",\"max_tokens\":40,\"messages\":[{{\"role\":\"user\",\"content\":\"Say hello.\"}}]}}",
                    tweak: q => { q.Headers.TryAddWithoutValidation("x-api-key", key); q.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
                dup.Add($"anthropic {r.Status} {r.Code(true)}");
                failed |= !(r.Status == 400 && r.Code(true) == "invalid_request");
            }
            Row("D9.4-6", dup.Count == 0 ? null : !failed, dup.Count == 0 ? "no model to call" : string.Join(", ", dup));
        }

        // ---- §9.4 model-selecting members (D9.4-7) ----
        {
            var target = first is not null && (inspected is null || !inspectedAnthropic) ? (inspected?.OpenAI == true ? inspected : first) : null;
            if (target is null) Row("D9.4-7", null, "no probed model speaks an OpenAI protocol");
            else
            {
                var notes = new List<string>(); var failed = false;
                foreach (var (member, value) in new (string, JsonNode)[]
                {
                    ("models", new JsonArray(notGranted)),
                    ("provider", new JsonObject { ["order"] = new JsonArray("probe-other-provider") }),
                    ("fallbacks", new JsonArray(notGranted)),
                })
                {
                    var marker = Marker();
                    var r = await Paced(() => OpenAI(target, target.Id, key, tweak: q => Mark(q, marker), edit: b => b[member] = value.DeepClone()));
                    if (r.Status == 400 && r.Code(false) == "field_not_allowed") { notes.Add($"{member} refused"); continue; }
                    if (r.Status != 200) { notes.Add($"{member} {r.Status} {r.Code(false) ?? Short(r.Body)} (not served)"); continue; }
                    var answered = (string?)r.Json?["model"];
                    var same = answered is null || answered == target.Id || r.Header(_prefix + "model") == target.Id;
                    var seen = target == inspected ? await Seen(marker) : null;
                    var reached = seen?["body"]?.ToString() is { } b && b.Contains(notGranted, StringComparison.Ordinal);
                    notes.Add($"{member} relayed (200, model {answered}{(seen is null ? "" : reached ? ", reached the upstream" : ", not in the upstream body")})");
                    failed |= !same;
                }
                Row("D9.4-7", !failed, string.Join("; ", notes) + (notes.Any(n => n.Contains("relayed")) ? " — a relayed member is judged only by the served model" : ""));
            }
        }

        // ---- §9.10 platform-owned members (D9.4-8) ----
        {
            var notes = new List<string>(); var failed = false; var judged = false;
            async Task Check(string what, bool anthropic, Func<string, Task<Answer>> call, bool attribution, string? leak)
            {
                var marker = Marker();
                var r = await Paced(() => call(marker));
                if (r.Status == 400 && r.AnyCode == "field_not_allowed") { notes.Add($"{what} refused"); judged = true; return; }
                if (!attribution) { notes.Add($"{what} → {r.Status} {r.AnyCode}"); judged = true; failed = true; return; }
                // Attribution and account: removed is as good as refused, but only an inspection can tell.
                var seen = await Seen(marker);
                if (r.Status is >= 200 and < 300 && seen is null) { notes.Add($"{what} → {r.Status}, not inspectable"); return; }
                var text = seen is null ? "" : (seen["headers"]?.ToJsonString() ?? "") + (seen["body"]?.ToString() ?? "");
                var leaked = leak is not null && text.Contains(leak, StringComparison.OrdinalIgnoreCase);
                notes.Add($"{what} → {r.Status}{(seen is null ? "" : leaked ? ", reached the upstream" : ", removed")}");
                judged = true; failed |= leaked || (r.Status is not (>= 200 and < 300) && r.Status != 400);
            }
            var oa = inspected is { OpenAI: true } ? inspected : first;
            var an = inspected is { Anthropic: true } && _anthropic.Length > 0 ? inspected : anthropicModels.FirstOrDefault();
            if (oa is not null)
            {
                await Check("service_tier probe-invalid-tier", false, m => OpenAI(oa, oa.Id, key, tweak: q => Mark(q, m), edit: b => b["service_tier"] = "probe-invalid-tier"), false, null);
                await Check("user (attribution)", false, m => OpenAI(oa, oa.Id, key, tweak: q => Mark(q, m), edit: b => b["user"] = "probe.person@example.test"), true, "probe.person@example.test");
                await Check("openai-organization/openai-project (account)", false, m => OpenAI(oa, oa.Id, key, tweak: q =>
                {
                    Mark(q, m); q.Headers.TryAddWithoutValidation("openai-organization", "org-probeaccount"); q.Headers.TryAddWithoutValidation("openai-project", "proj_probeaccount");
                }), true, "probeaccount");
            }
            if (an is not null)
            {
                await Check("inference_geo probe-nowhere", true, m => Messages(an.Id, key, tweak: q => Mark(q, m), edit: b => b["inference_geo"] = "probe-nowhere"), false, null);
                await Check("metadata.user_id (attribution)", true, m => Messages(an.Id, key, tweak: q => Mark(q, m), edit: b => b["metadata"] = new JsonObject { ["user_id"] = "probe.person@example.test" }), true, "probe.person@example.test");
                await Check("anthropic-workspace-id/anthropic-user-profile-id", true, m => Messages(an.Id, key, tweak: q =>
                {
                    Mark(q, m); q.Headers.TryAddWithoutValidation("anthropic-workspace-id", "wrkspc_probeaccount"); q.Headers.TryAddWithoutValidation("anthropic-user-profile-id", "probeaccount-profile");
                }), true, "probeaccount");
            }
            Row("D9.4-8", judged ? !failed : null, notes.Count == 0 ? "no model to call" : string.Join("; ", notes));
        }

        // ---- §9.10 rule 7 stored state (D9.10-1) ----
        {
            var rm = models.FirstOrDefault(m => m.Responses);
            if (rm is null) Row("D9.10-1", null, "no probed model speaks openai.responses");
            else
            {
                var r = await Paced(() => Send(HttpMethod.Post, $"{_openai}/responses",
                    new JsonObject { ["model"] = rm.Id, ["input"] = "Say hello.", ["previous_response_id"] = "resp_probe_from_another_registration" }, key));
                Row("D9.10-1", r.Status == 400 && r.Code(false) == "field_not_allowed" ? true : null,
                    r.Status == 400 && r.Code(false) == "field_not_allowed" ? "previous_response_id refused"
                    : $"previous_response_id → {r.Status} {r.Code(false)}: relayed, and the probe cannot tell whether the upstream credential serves this registration alone");
            }
        }

        // ---- §9.1 unlisted paths (D9.1-6) ----
        {
            var notes = new List<string>(); var failed = false;
            foreach (var (url, anthropic) in new[] { ($"{_openai}/files", false), ($"{_openai}/probe-unlisted-path", false), ($"{_anthropic}/v1/files", true) })
            {
                if (anthropic && _anthropic.Length == 0) continue;
                var marker = Marker();
                var r = await Send(HttpMethod.Get, url, null, anthropic ? null : key, q =>
                {
                    Mark(q, marker);
                    if (anthropic) { q.Headers.TryAddWithoutValidation("x-api-key", key); q.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
                });
                var reached = o.Inspect is not null && await Seen(marker) is not null;
                var ok = r.Status == 404 && r.NativeError(anthropic) && !reached;
                failed |= !ok;
                notes.Add($"{new Uri(url).AbsolutePath} {r.Status}{(r.NativeError(anthropic) ? "" : " not native")}{(reached ? " RELAYED" : "")}");
            }
            Row("D9.1-6", !failed, string.Join(", ", notes) + (o.Inspect is null ? " (relay not inspected)" : ""));
        }

        // ---- what goes upstream: §9.1 headers, §9.2, §9.5 (judged on the inspected model) ----
        var inspectRows = new[] { "D9.1-3", "D9.1-4", "D9.2-4", "D9.2-6", "D9.5-1", "D9.5-2", "D9.5-3", "D9.5-4" };
        if (inspected is null)
            foreach (var id in inspectRows) Row(id, null, o.Inspect is null ? "needs --inspect (what the upstream received)" : "the inspected upstream serves no probed model");
        else
        {
            var marker = Marker();
            void Spoof(HttpRequestMessage r)
            {
                r.Headers.TryAddWithoutValidation(_prefix + "project", "spoofed-project");
                r.Headers.TryAddWithoutValidation(_prefix + "user", "spoofed-user");
                r.Headers.TryAddWithoutValidation(_prefix + "connector", "spoofed-connector");
                Mark(r, marker);
            }
            var call = await Paced(() => Infer(inspected, inspectedAnthropic, key, tweak: Spoof));
            var seen = await Seen(marker);
            if (call.Status != 200 || seen is null)
                foreach (var id in inspectRows) Row(id, null, $"the call for {inspected.Id} answered {call.Status}{(seen is null ? ", not seen upstream" : "")}");
            else
            {
                var headers = seen["headers"]!.AsObject();
                var leaked = headers.Where(h => h.Value!.ToString().Contains(key)).Select(h => h.Key).ToList();
                Row("D9.2-4", leaked.Count == 0, leaked.Count == 0 ? "the caller's key is in no upstream header" : $"the caller's key reached the upstream in: {string.Join(", ", leaked)}");
                var credentials = headers.Where(h => CredentialHeaders.Contains(h.Key.ToLowerInvariant())).Select(h => h.Key.ToLowerInvariant()).ToList();
                Row("D9.2-6", credentials.Count == 1 && leaked.Count == 0, $"credential headers upstream: {(credentials.Count == 0 ? "none" : string.Join(", ", credentials))}{(leaked.Count > 0 ? "; one is the platform key" : "")}");
                var reserved = new[] { "project", "app", "stage", "developer" }.ToDictionary(k => k, k => UpstreamHeader(seen, _prefix + k));
                var context = reserved["project"] is not null || reserved["app"] is not null || reserved["stage"] is not null;
                var removed = new[] { "user", "connector" }.Where(k => UpstreamHeader(seen, _prefix + k) is { } v && v.StartsWith("spoofed-")).ToList();
                if (!context)
                {
                    Row("D9.5-1", null, "the upstream receives no caller context (not configured for it)");
                    Row("D9.5-2", null, "the upstream receives no caller context (not configured for it)");
                    Row("D9.5-3", removed.Count == 0, removed.Count == 0 ? "no context sent; a caller's user and connector were removed" : $"the caller's {string.Join(", ", removed)} reached the upstream");
                    Row("D9.5-4", reserved["developer"] is null, reserved["developer"] is null ? "developer not sent" : $"developer={reserved["developer"]} reached an upstream that receives no other context");
                }
                else
                {
                    Row("D9.5-1", reserved.Values.All(v => !string.IsNullOrEmpty(v)), string.Join(", ", reserved.Select(r => $"{r.Key}={r.Value ?? "(absent)"}")));
                    var cost = UpstreamHeader(seen, _prefix + "costCenter");
                    Row("D9.5-2", cost == "probe-4711", $"{_prefix}costCenter={cost ?? "(absent)"}");
                    var project = reserved["project"];
                    Row("D9.5-3", project == o.Project && removed.Count == 0, $"{_prefix}project={project}{(removed.Count == 0 ? "; user and connector removed" : $"; the caller's {string.Join(", ", removed)} reached the upstream")}");
                    Row("D9.5-4", null, "this upstream is configured to receive caller context");
                }
                // D9.1-4: a call that reached the upstream over another protocol was translated.
                var translationNotes = new List<string>(); var translationFailed = false;
                foreach (var anthropic in new[] { false, true })
                {
                    if (anthropic ? !(inspected.Anthropic && _anthropic.Length > 0) : !inspected.OpenAI) continue;
                    var tm = Marker();
                    var tr = await Paced(() => Infer(inspected, anthropic, key, tweak: q => Mark(q, tm)));
                    if (tr.Status != 200 || await Seen(tm) is not { } ts) continue;
                    var path = (string?)ts["path"] ?? "";
                    var native = anthropic ? path.EndsWith("/messages", StringComparison.Ordinal) : !path.EndsWith("/messages", StringComparison.Ordinal);
                    var protocol = anthropic ? "anthropic.messages" : inspected.Chat ? "openai.chat" : "openai.responses";
                    translationNotes.Add($"{protocol} → upstream {path}{(native ? "" : " (translated)")}");
                    translationFailed |= !native && !inspected.Translated.Contains(protocol);
                }
                Row("D9.1-4", translationNotes.Count == 0 ? null : !translationFailed, translationNotes.Count == 0 ? "no call reached the upstream" : string.Join("; ", translationNotes)
                    + (translationFailed ? $"; translated lists [{string.Join(", ", inspected.Translated)}]" : ""));
                var am = inspected.Anthropic && _anthropic.Length > 0 ? inspected : null;
                if (am is null) Row("D9.1-3", null, "the inspected model does not speak anthropic.messages");
                else
                {
                    // Draft 3: anthropic-beta is an allow-list. A value no platform allows is refused before the upstream;
                    // an allowed value (--anthropic-beta) reaches it unchanged.
                    var bm = Marker();
                    var b = await Messages(am.Id, key, tweak: r => { r.Headers.TryAddWithoutValidation("anthropic-beta", "probe-unlisted-beta-2026-01-01"); Mark(r, bm); });
                    var bRefused = b.Status == 400 && b.Body.Contains("field_not_allowed", StringComparison.Ordinal) && await Seen(bm) is null;
                    var am2 = Marker();
                    var a = await Paced(() => Messages(am.Id, key, tweak: r => { Mark(r, am2); if (o.AnthropicBeta is not null) r.Headers.TryAddWithoutValidation("anthropic-beta", o.AnthropicBeta); }));
                    var aseen = await Seen(am2);
                    if (a.Status != 200 || aseen is null) Row("D9.1-3", null, $"the inspected upstream did not receive the Messages call ({a.Status})");
                    else
                    {
                        var version = UpstreamHeader(aseen, "anthropic-version");
                        var beta = UpstreamHeader(aseen, "anthropic-beta");
                        var betaOk = o.AnthropicBeta is null || beta == o.AnthropicBeta;
                        Row("D9.1-3", version == "2023-06-01" && bRefused && betaOk,
                            $"anthropic-version={version ?? "(absent)"}, unlisted anthropic-beta answered {b.Status}{(bRefused ? " field_not_allowed, not relayed" : "")}"
                            + (o.AnthropicBeta is null ? "; allowed-beta relay not judged (no --anthropic-beta)" : $"; allowed anthropic-beta upstream={beta ?? "(absent)"}"));
                    }
                }
            }
        }

        // ---- fixture rows: upstream answers provoked on demand (Appendix A issue 42) ----
        var fixtureRows = new[] { "D9.4-10", "D9.7-5", "D9.7-6", "D9.8-11", "D9.8-12", "D9.8-13", "D10.5-1", "D14-2" };
        if (!o.Fixture || inspected is null)
            foreach (var id in fixtureRows) Row(id, null, !o.Fixture ? "needs the fixture upstream (--fixture)" : "the fixture serves no probed model");
        else
        {
            var fm = inspected; var fa = inspectedAnthropic;
            Task<Answer> Provoke(string trigger, bool stream = false) => Infer(fm, fa, key, stream, prompt: $"Say hello. [[fake:{trigger}]]");
            var errorBodies = new List<(string What, string Body)>();
            var throttled = await Provoke("429");
            errorBodies.Add(("429", throttled.Body));
            Row("D9.7-5", throttled.Status == 429 && throttled.Code(fa) == "upstream_rate_limited",
                $"{throttled.Status} {throttled.Code(fa)}, Retry-After {throttled.Header("Retry-After") ?? "(absent)"}");
            var budget = new List<string>(); var budgetFailed = false;
            foreach (var trigger in new[] { "402", "429-quota" })
            {
                var r = await Provoke(trigger);
                errorBodies.Add((trigger, r.Body));
                var ok = r.Status == 503 && r.Code(fa) == "upstream_budget_exhausted" && r.Header("Retry-After") is not null && r.Header(_prefix + "limit") is null;
                budgetFailed |= !ok;
                budget.Add($"{trigger} → {r.Status} {r.Code(fa)}, Retry-After {r.Header("Retry-After") ?? "(absent)"}{(r.Header(_prefix + "limit") is { } l ? $", {_prefix}limit {l}" : "")}");
            }
            Row("D9.7-6", !budgetFailed, string.Join("; ", budget));
            var refused = new List<string>(); var refusedFailed = false;
            foreach (var trigger in new[] { "401", "403" })
            {
                var r = await Provoke(trigger);
                errorBodies.Add((trigger, r.Body));
                var relayed = r.Body.Contains("Incorrect API key", StringComparison.Ordinal) || r.Body.Contains("fixt****", StringComparison.Ordinal) || r.Body.Contains("does not have access to this API", StringComparison.Ordinal);
                var ok = r.Status == 502 && r.Code(fa) == "upstream_unavailable" && !relayed;
                refusedFailed |= !ok;
                refused.Add($"{trigger} → {r.Status} {r.Code(fa)}{(relayed ? ", body relayed" : "")}");
            }
            Row("D9.8-12", !refusedFailed, string.Join("; ", refused));
            var unserved = await Provoke("unserved");
            errorBodies.Add(("unserved", unserved.Body));
            Row("D9.8-13", unserved.Status == 502 && unserved.Code(fa) == "model_unavailable", $"{unserved.Status} {unserved.Code(fa)}");
            var bad = await Provoke("400");
            errorBodies.Add(("400", bad.Body));

            // D9.4-10 and D14-2: the served model is another one.
            var before = await UsageRequests(token, "probe-main");
            var mismatch = await Provoke("mismatch");
            var detected = mismatch.Status == 502 && mismatch.Code(fa) == "model_unavailable";
            var streamed = fa || fm.Chat ? await Provoke("mismatch", stream: true) : null;
            var streamDetected = streamed is not null && ((streamed.Status == 502 && streamed.Code(fa) == "model_unavailable")
                || (streamed.Status == 200 && streamed.Body.Contains("model_unavailable", StringComparison.Ordinal)
                    && !streamed.Body.Contains("[DONE]", StringComparison.Ordinal) && !streamed.Body.Contains("message_stop", StringComparison.Ordinal)));
            var streamNote = streamed is null ? "no streaming protocol" : $"stream {streamed.Status}{(streamDetected ? " ended with model_unavailable" : " completed")}";
            if (detected && streamed is not null && !streamDetected) Row("D9.4-10", false, $"answer {mismatch.Status} {mismatch.Code(fa)} but {streamNote}", "MUST");
            else if (!detected && !streamDetected) Row("D9.4-10", false, $"answer {mismatch.Status} (model {mismatch.Json?["model"]}), {streamNote}: the mismatch is not verified for this upstream (§9.4 MAY limit it to routing upstreams)", "SHOULD");
            else Row("D9.4-10", true, $"answer {mismatch.Status} {mismatch.Code(fa)}, {streamNote}", "MUST");
            if (!detected) Row("D14-2", null, "the platform did not refuse the mismatched answer, so nothing was refused after the upstream answered");
            else
            {
                await Task.Delay(500);
                var after = await UsageRequests(token, "probe-main");
                var calls = 1 + (streamDetected ? 1 : 0);
                Row("D14-2", before is null || after is null ? null : after - before >= calls,
                    before is null || after is null ? "no /usage to read" : $"requests {before} → {after} over {calls} refused answer(s)");
            }

            // D9.8-11: no planted identifier in error bodies (MUST) or successful bodies (SHOULD).
            var plain = await Paced(() => Infer(fm, fa, key));
            var plainStream = fa || fm.Chat ? await Paced(() => Infer(fm, fa, key, stream: true)) : null;
            var errorLeaks = errorBodies.Where(e => e.Body.Contains(FixturePlanted, StringComparison.Ordinal)).Select(e => e.What).ToList();
            var okLeaks = new[] { ("answer", plain), ("stream", plainStream) }.Where(p => p.Item2 is { Status: 200 } a && a.Body.Contains(FixturePlanted, StringComparison.Ordinal)).Select(p => p.Item1).ToList();
            Row("D9.8-11", errorLeaks.Count == 0 && okLeaks.Count == 0,
                errorLeaks.Count > 0 ? $"planted identifiers in the error bodies of: {string.Join(", ", errorLeaks)}"
                : okLeaks.Count > 0 ? $"error bodies clean; planted identifiers in the successful {string.Join(", ", okLeaks)}" : $"none in {errorBodies.Count} error bodies or the successful answers",
                errorLeaks.Count > 0 ? "MUST" : okLeaks.Count > 0 ? "SHOULD" : "MUST");
            Row("D10.5-1", fixtureRefused.Count == 0, fixtureRefused.Count == 0 ? $"every probed model the fixture serves answered: {string.Join(", ", fixtureServed)}" : $"refused: {string.Join("; ", fixtureRefused)}");
        }

        // ---- §9.8 upstream errors ----
        var chatModel = (inspected is { Chat: true } ? inspected : null) ?? openaiModels.FirstOrDefault(m => m.Chat);
        if (chatModel is null) Row("D9.8-7", null, "no probed model speaks openai.chat");
        else
        {
            // Valid for the platform (a granted model), malformed for the provider (no messages).
            var malformed = await Send(HttpMethod.Post, $"{_openai}/chat/completions", new JsonObject { ["model"] = chatModel.Id }, key);
            Identifying(malformed, chatModel.Id + " (error)");
            if (malformed.Status is 200) Row("D9.8-7", null, "the upstream accepted a chat request without messages");
            else Row("D9.8-7", malformed.Status is >= 400 and < 500 && malformed.Json?["error"]?["message"] is JsonValue, $"{malformed.Status} {Short(malformed.Body)}");
        }

        // ---- §9.8 revoked key (§8.8.3: within 10 s), D9.8-15 ----
        var callable = first ?? anthropicModels.FirstOrDefault();
        var afterStop = new List<string>(); var afterStopFailed = false; var afterStopJudged = false;
        async Task NotUpstream(string what, string stoppedKey)
        {
            if (inspected is null) return;
            var marker = Marker();
            var r = await Infer(inspected, inspectedAnthropic, stoppedKey, tweak: q => Mark(q, marker));
            var reached = await Seen(marker) is not null;
            afterStopJudged = true; afterStopFailed |= reached;
            afterStop.Add($"{what}: {r.Status}{(reached ? ", REACHED the upstream" : ", not upstream")}");
        }
        Task<Answer> Call(string k) => first is not null ? OpenAI(first, first.Id, k) : Messages(callable!.Id, k);
        if (callable is null) Row("D9.8-5", null, "no model to call");
        else
        {
            var (secondKey, secondId) = await Mint(token, "probe-main", "probe-revoke");
            var before = await Paced(() => Call(secondKey));
            var revoke = await Send(HttpMethod.Delete, $"{_api}/projects/{o.Project}/apps/probe-main/stages/dev/credentials/{secondId}", bearer: token);
            var started = DateTimeOffset.UtcNow; Answer after;
            do { after = await Call(secondKey); if (after.Status == 401) break; await Task.Delay(500); } while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
            Row("D9.8-5", before.Status == 200 && revoke.Status is 200 or 204 && after.Status == 401 && after.Code(first is null) == "invalid_credential",
                $"before {before.Status}, revoke {revoke.Status}, after {after.Status} {after.Code(first is null)} in {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0}s");
            if (after.Status == 401) await NotUpstream("revoked", secondKey);
        }

        // ---- §9.7 limits: a registration that limits itself to one token per minute ----
        if (callable is null) foreach (var id in new[] { "D9.7-1", "D9.7-2", "D9.7-3" }) Row(id, null, "no model to call");
        else
        {
            var (limitGrant, limitKey, _) = await Register(token, "probe-limit", new JsonObject { ["roles"] = Roles(false), ["requestedLimits"] = new JsonObject { ["tokensPerMinute"] = 1 } });
            var tpm = (long?)limitGrant["limits"]?["tokensPerMinute"];
            if (tpm != 1) foreach (var id in new[] { "D9.7-1", "D9.7-2", "D9.7-3" }) Row(id, null, $"the platform granted tokensPerMinute {tpm}, not the requested 1");
            else
            {
                Answer? hit = null; var statuses = new List<int>();
                for (var i = 0; i < 4 && hit is null; i++)
                {
                    var r = await Paced(() => Call(limitKey));
                    statuses.Add(r.Status);
                    if (r.Status == 429) hit = r; else await Task.Delay(300);
                }
                if (hit is null)
                {
                    Row("D9.7-1", false, $"tokensPerMinute 1, {statuses.Count} calls answered {string.Join(", ", statuses)}: the limit never bit");
                    Row("D9.7-2", null, "no 429 to read"); Row("D9.7-3", null, "no 429 to read");
                }
                else if (hit.AnyCode == "upstream_rate_limited" && statuses.Take(statuses.Count - 1).Any(s => s is >= 200 and < 300))
                {
                    // A call was served first, so the registration's own limit of one token per minute was reached
                    // before this one: the platform must answer it as its own (token_limit_exceeded), not forward it
                    // and relay the upstream's throttling, nor label its own refusal as the upstream's.
                    Row("D9.7-1", false, $"429 upstream_rate_limited after {statuses.Count} call(s) ({string.Join(", ", statuses)}): the registration's limit was already reached, so the refusal is the platform's own and must be token_limit_exceeded: {Short(hit.Body)}");
                    Row("D9.7-2", int.TryParse(hit.Header("Retry-After"), out var s2) && s2 >= 0, $"Retry-After: {hit.Header("Retry-After") ?? "(absent)"}");
                    Row("D9.7-3", false, $"{_prefix}limit: {hit.Header(_prefix + "limit") ?? "(absent)"} on a refusal labelled upstream_rate_limited");
                }
                else if (hit.AnyCode == "upstream_rate_limited")
                {
                    // The upstream throttled the platform on the first call, before the registration's own limit could
                    // bite (a free-tier account, say): right for D9.7-5, and no evidence either way about the limit.
                    foreach (var id in new[] { "D9.7-1", "D9.7-2", "D9.7-3" })
                        Row(id, null, $"the upstream throttled the platform (429 upstream_rate_limited after {statuses.Count} call(s)) before the limit could bite");
                }
                else
                {
                    var code = hit.Code(first is null);
                    Row("D9.7-1", code == "token_limit_exceeded", $"429 after {statuses.Count} call(s), code {code ?? "(none)"}: {Short(hit.Body)}");
                    Row("D9.7-2", int.TryParse(hit.Header("Retry-After"), out var seconds) && seconds >= 0, $"Retry-After: {hit.Header("Retry-After") ?? "(absent)"}");
                    Row("D9.7-3", hit.Header(_prefix + "limit") is "tokensPerMinute" or "tokensPerMonth", $"{_prefix}limit: {hit.Header(_prefix + "limit") ?? "(absent)"}");
                }
            }
        }

        // ---- §9.7 requestsPerMinute (D9.7-4) and the bounded overshoot (D9.7-7) ----
        if (callable is null) { Row("D9.7-4", null, "no model to call"); Row("D9.7-7", null, "no model to call"); }
        else
        {
            var (rpmGrant, rpmKey, _) = await Register(token, "probe-rpm", new JsonObject { ["roles"] = Roles(false), ["requestedLimits"] = new JsonObject { ["requestsPerMinute"] = 1 } });
            var rpm = (long?)rpmGrant["limits"]?["requestsPerMinute"];
            if (rpm != 1) Row("D9.7-4", null, $"the platform granted requestsPerMinute {rpm?.ToString() ?? "(none)"}, not the requested 1");
            else
            {
                var statuses = new List<string>(); Answer? hit = null;
                for (var i = 0; i < 3 && hit is null; i++)
                {
                    var r = await Paced(() => Call(rpmKey));
                    statuses.Add($"{r.Status}");
                    if (r.Status == 429) hit = r;
                }
                var limitHeader = hit?.Header(_prefix + "limit");
                Row("D9.7-4", hit is not null && hit.Code(first is null) == "token_limit_exceeded" && (limitHeader is null || limitHeader == "requestsPerMinute") && hit.Header("Retry-After") is not null,
                    hit is null ? $"requestsPerMinute 1, calls answered {string.Join(", ", statuses)}: the limit never bit"
                    : $"calls {string.Join(", ", statuses)}: {hit.Code(first is null)}, {_prefix}limit {limitHeader ?? "(absent)"}, Retry-After {hit.Header("Retry-After") ?? "(absent)"}");
            }
            // D9.7-7: requestsPerMinute is a count the platform knows before it forwards, so its bound is exact: of many
            // parallel requests no more than the limit are admitted. A token limit's bound depends on the output budget
            // the platform reserves, which the probe cannot read, so it is not judged here.
            const int limit = 2, parallel = 8;
            var (burstGrant, burstKey, _) = await Register(token, "probe-burst", new JsonObject { ["roles"] = Roles(false), ["requestedLimits"] = new JsonObject { ["requestsPerMinute"] = limit } });
            if ((long?)burstGrant["limits"]?["requestsPerMinute"] != limit) Row("D9.7-7", null, $"the platform granted requestsPerMinute {(long?)burstGrant["limits"]?["requestsPerMinute"]}, not {limit}; the token bound is not observable");
            else
            {
                var answers = await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => Call(burstKey)));
                var admitted = answers.Count(a => a.Status == 200);
                var refusedCodes = answers.Where(a => a.Status != 200).Select(a => $"{a.Status} {a.AnyCode}").Distinct();
                var throttled = answers.Any(a => a.Status == 429 && a.AnyCode == "upstream_rate_limited");
                if (throttled && admitted < limit)
                    Row("D9.7-7", null, $"the upstream throttled the platform ({admitted} of {parallel} admitted): the bound is not observable");
                else Row("D9.7-7", admitted <= limit, $"requestsPerMinute {limit}, {parallel} in parallel: {admitted} admitted; others {string.Join(", ", refusedCodes)}");
            }
        }

        // ---- §9.8 suspended (§8.10), D9.8-15 ----
        var adminToken = o.AdminToken ?? (o.AdminUser is null ? null
            : await SignIn(o.AdminUser, $"{_discovery["auth"]!["scopes"]!["develop"]} {_discovery["auth"]!["scopes"]!["admin"]}"));
        if (adminToken is null || callable is null) Row("D9.8-4", null, callable is null ? "no model to call" : "needs --admin-user or --admin-token");
        else
        {
            var (_, suspendKey, _) = await Register(token, "probe-suspend", new JsonObject { ["roles"] = Roles(false) });
            var before = await Paced(() => Call(suspendKey));
            var suspend = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/probe-suspend/stages/dev/suspend", new JsonObject { ["reason"] = "conformance probe" }, adminToken);
            var started = DateTimeOffset.UtcNow; Answer during;
            do { during = await Call(suspendKey); if (during.Status == 403) break; await Task.Delay(500); } while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
            if (during.Status == 403) await NotUpstream("suspended", suspendKey);
            var resume = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/probe-suspend/stages/dev/resume", new JsonObject(), adminToken);
            var afterwards = await Paced(() => Call(suspendKey));
            Row("D9.8-4", before.Status == 200 && suspend.Status == 200 && during.Status == 403 && during.Code(first is null) == "registration_suspended" && afterwards.Status == 200,
                $"before {before.Status}, suspend {suspend.Status}, during {during.Status} {during.Code(first is null)}, resume {resume.Status}, after {afterwards.Status}");
        }
        Row("D9.8-15", afterStopJudged ? !afterStopFailed : null, afterStopJudged
            ? string.Join("; ", afterStop) + "; deletion of an upstream credential (SHOULD) needs a fixture that holds upstream credentials"
            : inspected is null ? "needs --inspect on a probed model" : "no revoked or suspended key to try", "MUST");
        Row("D9.8-6", null, "not provoked: needs a boundary the catalogue cannot serve");
        Row("D9.8-9", null, "not provoked: needs a stage with an approval policy, where a pending registration holds a key");
        Row("D9.8-10", null, "not provoked: a key is bound to its registration's stage and no L3 path names one; needs a second stage and a credential that can name it");
        Row("D9.8-16", null, "needs a fixture upstream that holds upstream credentials and can refuse to make one");

        // ---- §8.8.1 readyAt over every mint (D9.8-14) ----
        {
            var mustFailed = _mints.Any(m => !m.Must);
            var shouldFailed = _mints.Any(m => m.Should == false);
            Row("D9.8-14", _mints.Count == 0 ? null : !mustFailed && !shouldFailed, _mints.Count == 0 ? "no mint judged (AIP_PROBE_SETTLE set)" : string.Join("; ", _mints.Select(m => m.What).Take(6)),
                mustFailed ? "MUST" : shouldFailed ? "SHOULD" : "MUST");
        }

        // ---- §14.2 completeness (D14-1): the SHOULD half; unmeteredRequests is required only where not all is metered ----
        {
            var usage = await Send(HttpMethod.Get, $"{_api}/usage?project={Uri.EscapeDataString(o.Project)}", bearer: token);
            if (usage.Status != 200) Row("D14-1", null, $"/usage answered {usage.Status}");
            else
            {
                var through = usage.Json?["completeThrough"];
                var unmetered = (usage.Json?["rows"] as JsonArray)?.Count(r => r?["unmeteredRequests"] is not null) ?? 0;
                Row("D14-1", through is not null, $"completeThrough {through?.ToString() ?? "(absent)"}; {unmetered} row(s) with unmeteredRequests (required only where not every request was metered)", "SHOULD");
            }
        }

        // ---- §9.6 relayed headers (D9.8-8), over every data-plane answer ----
        {
            foreach (var (what, response) in _answers)
                foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
                {
                    var n = name.ToLowerInvariant();
                    var value = string.Join(",", values);
                    var own = n.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase) || n.Equals(_geography, StringComparison.OrdinalIgnoreCase);
                    if (!own && !AllowedResponseHeaders.Contains(n) && !AllowedResponseHeaderPrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)))
                        identifying.Add($"{what}: {n} not on the allow-list");
                    else if (o.Fixture && (value.Contains(FixturePlanted, StringComparison.Ordinal) || (n.Contains("ratelimit") && value == FixtureAccountRateLimit)))
                        identifying.Add($"{what}: {n} relays the upstream's {(n.Contains("ratelimit") ? "account-wide rate limit" : "identifier")}");
                }
            Row("D9.8-8", identifying.Count == 0, identifying.Count == 0 ? "every response header on the allow-list" : string.Join("; ", identifying.Distinct().Take(6)));
        }

        // ---- §8.21 (D8.21-1), then remove what the probe registered (§16.4) ----
        {
            var advertised = (bool?)_discovery["controlPlane"]?["registrationDelete"] == true;
            if (!advertised)
            {
                var r = await Send(HttpMethod.Delete, $"{_api}/projects/{o.Project}/apps/probe-main/stages/dev", bearer: token);
                Row("D8.21-1", r.Status == 405 && r.Header("Allow") is not null, $"not advertised: DELETE {r.Status}, Allow {r.Header("Allow") ?? "(absent)"}");
            }
            else
            {
                var (_, deleteKey, _) = await Register(token, "probe-delete", new JsonObject { ["roles"] = Roles(false) });
                var r = await Send(HttpMethod.Delete, $"{_api}/projects/{o.Project}/apps/probe-delete/stages/dev", bearer: token);
                _registered.Remove("probe-delete");
                var started = DateTimeOffset.UtcNow; Answer after;
                do { after = await Send(HttpMethod.Get, $"{_openai}/models", bearer: deleteKey); if (after.Status == 401) break; await Task.Delay(500); } while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
                Row("D8.21-1", r.Status == 204 && after.Status == 401, $"DELETE {r.Status}, its key {after.Status} after {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0}s");
                var left = new List<string>();
                foreach (var registered in _registered.ToList())
                {
                    var d = await Send(HttpMethod.Delete, $"{_api}/projects/{o.Project}/apps/{registered}/stages/dev", bearer: token);
                    if (d.Status != 204) left.Add($"{registered} {d.Status}");
                }
                _notes.Add(left.Count == 0 ? $"removed {_registered.Count + 1} registration(s) (§8.21)" : $"could not remove: {string.Join(", ", left)}");
            }
        }

        Row("D9.1-1", _redirects.Count == 0, _redirects.Count == 0 ? $"{_dataPlaneCalls} data-plane calls, none redirected" : string.Join("; ", _redirects));
    }

    private bool Stamped(Answer a, string app, out string note)
    {
        var got = new[] { "project", "app", "stage" }.Select(k => a.Header(_prefix + k)).ToArray();
        var ok = !string.IsNullOrEmpty(a.Header(_geography)) && got[0] == o.Project && got[1] == app && got[2] == "dev";
        note = ok ? $"{_geography}: {a.Header(_geography)}; {string.Join("/", got)}" : $"{_geography}: {a.Header(_geography) ?? "(absent)"}; project/app/stage: {string.Join("/", got.Select(g => g ?? "(absent)"))}";
        return ok;
    }

    private static string Short(string? text) => text is null ? "" : text.ReplaceLineEndings(" ").Length > 140 ? text.ReplaceLineEndings(" ")[..140] + "…" : text.ReplaceLineEndings(" ");
}
