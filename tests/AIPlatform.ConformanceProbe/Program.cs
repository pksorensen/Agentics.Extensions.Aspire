// ai-platform/1 data-plane conformance probe. Plain HTTP against any platform URL.
//
//   dotnet run -- <platform-url> [options]
//
//   --user <username>          who signs in (emulator demo approval); default: the first demo user
//   --token <access token>     a develop-scoped token, instead of signing in with the device flow
//   --admin-user <username>    an admin, for the kill-switch check (emulator demo approval)
//   --admin-token <token>      an admin-scoped token, instead of --admin-user
//   --models a,b               probe only these platform models (default: the whole catalogue)
//   --project <id>             the project to register in (default: probe)
//   --inspect <url>            GET returns the last request the upstream received as
//                              {"path","headers":{name:value},"body"}; enables the checks about what goes upstream
//   --inspect-header n=v       a header for that GET (e.g. an admin key)
//   --out <file>               also write the table to a file
//
// It signs in (§7), registers three apps in one project (§8), mints keys, and then checks §9.1 to §9.8.
// A requirement it cannot provoke on this platform is N-A, never FAIL. Exit code 1 when a MUST fails.
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

var options = Options.Parse(args);
if (options is null)
{
    Console.Error.WriteLine("usage: <platform-url> [--user u] [--token t] [--admin-user u] [--admin-token t] [--models a,b] [--project p] [--inspect url] [--inspect-header n=v] [--out file]");
    return 2;
}
var probe = new Probe(options);
try { await probe.RunAsync(); }
catch (Exception e) { probe.Stopped = e.Message; }
var table = probe.Table();
Console.WriteLine(table);
if (options.Out is not null) File.WriteAllText(options.Out, table + Environment.NewLine);
return probe.MustFailed ? 1 : 0;

sealed record Options(string Url, string? User, string? Token, string? AdminUser, string? AdminToken, string[]? Models, string Project,
    string? Inspect, Dictionary<string, string> InspectHeaders, string? Out)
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
            Value("--project") ?? "probe", Value("--inspect")?.TrimEnd('/'), headers, Value("--out"));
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
}

sealed record Model(string Id, string Family, List<string> Protocols)
{
    public bool Chat => Protocols.Contains("openai.chat");
    public bool Responses => Protocols.Contains("openai.responses");
    public bool OpenAI => Chat || Responses;
    public bool Anthropic => Protocols.Contains("anthropic.messages");
}

sealed class Probe(Options o)
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
    private readonly List<(string Id, string Level, string Result, string Requirement, string Detail)> _rows = [];
    private readonly List<string> _redirects = [];
    private int _dataPlaneCalls;
    public string? Stopped { get; set; }
    public bool MustFailed => Stopped is not null || _rows.Any(r => r is { Level: "MUST", Result: "FAIL" });

    // The requirement list. Each id is reported exactly once.
    private static readonly (string Id, string Level, string Text)[] Requirements =
    [
        ("D9.1-1", "MUST", "§9.1 no data-plane path redirects"),
        ("D9.1-2", "MUST", "§9.1 POST {anthropic}/v1/messages/count_tokens is served"),
        ("D9.1-3", "MUST", "§9.1 anthropic-version reaches the upstream unchanged; an anthropic-beta value off the allow-list is 400 field_not_allowed"),
        ("D9.2-1", "MUST", "§9.2 a key is accepted in every header of credentials.keyHeaders"),
        ("D9.2-2", "MUST", "§9.2 with different values in two credential headers, Authorization is used"),
        ("D9.2-3", "MUST", "§9.2 an unknown key is 401 invalid_credential"),
        ("D9.2-4", "MUST", "§9.2 no credential header of the caller reaches the upstream"),
        ("D9.3-1", "MUST", "§9.3 GET {openai}/models answers in the OpenAI list shape"),
        ("D9.3-2", "MUST", "§9.3 it has one entry per granted role and per granted platform model"),
        ("D9.3-3", "MUST", "§9.3 it has nothing beyond the grant"),
        ("D9.3-4", "MUST", "§9.3 GET {anthropic}/v1/models answers in the Anthropic list shape"),
        ("D9.3-5", "MUST", "§9.3 it is limited to models reachable over anthropic.messages"),
        ("D9.3-6", "MUST", "§9.3 it honours the limit query parameter"),
        ("D9.4-1", "MUST", "§9.4 a granted model role resolves"),
        ("D9.4-2", "MUST", "§9.4 a granted platform model passes"),
        ("D9.4-3", "MUST", "§9.4 anything else is 403 model_not_allowed"),
        ("D9.4-4", "SHOULD", "§9.4 the response's model is the value the caller sent"),
        ("D9.4-5", "SHOULD", "§9.4 the same in a streamed response"),
        ("D9.5-1", "MUST", "§9.5 project, app, stage and developer are sent upstream"),
        ("D9.5-2", "MUST", "§9.5 the registration's context keys are sent upstream"),
        ("D9.5-3", "MUST", "§9.5 a reserved key the application supplied is overridden"),
        ("D9.6-1", "MUST", "§9.6 a successful response carries the geography header"),
        ("D9.6-2", "MUST", "§9.6 and {prefix}project, {prefix}app, {prefix}stage of the registration"),
        ("D9.6-3", "MUST", "§9.6 so does GET models"),
        ("D9.6-4", "MUST", "§9.6 so does a successful response on the Anthropic surface"),
        ("D9.6-5", "MUST", "§9.6 so does a streamed response"),
        ("D9.7-1", "MUST", "§9.7 a reached limit is 429 token_limit_exceeded"),
        ("D9.7-2", "MUST", "§9.7 with Retry-After in seconds"),
        ("D9.7-3", "SHOULD", "§9.7 and {prefix}limit naming the limit"),
        ("D9.8-1", "MUST", "§9.8 an error on /openai is {error:{message,type,code}} with the protocol code"),
        ("D9.8-2", "MUST", "§9.8 an error on /anthropic is {type:error,error:{type,message}} and message begins with the code"),
        ("D9.8-3", "MUST", "§9.8 model_not_allowed is 403 on both surfaces"),
        ("D9.8-4", "MUST", "§9.8 a suspended registration is 403 registration_suspended (§8.10)"),
        ("D9.8-5", "MUST", "§9.8 a revoked key is 401 invalid_credential within 10 s (§8.8.3)"),
        ("D9.8-6", "MUST", "§9.8 boundary_violation, registration_pending, stage_mismatch"),
        ("D9.8-7", "SHOULD", "§9.8 an upstream 4xx is passed through in the surface's native shape"),
        ("D9.8-8", "SHOULD", "§9.8 no response header identifies the upstream"),
    ];

    // Response headers that name a provider, a gateway product, a deployment or a provider-side account.
    private static readonly string[] UpstreamHeaderPrefixes =
    [
        "x-litellm-", "llm_provider-", "openai-organization", "openai-project", "anthropic-organization-id", "x-fakegw-",
        "apim-request-id", "x-ms-region", "x-ms-deployment-name", "azureml-model-session",
        "x-vercel-", "x-matched-path", "x-generation-id", "x-ai-gateway-", "ai-gateway-",
    ];

    private void Row(string id, bool? ok, string detail)
    {
        var (_, level, text) = Requirements.Single(r => r.Id == id);
        if (_rows.Any(r => r.Id == id)) throw new InvalidOperationException($"{id} reported twice");
        _rows.Add((id, level, ok switch { true => "PASS", false => "FAIL", null => "N-A" }, text, detail));
    }

    public string Table()
    {
        var rows = Requirements.Select(r => _rows.FirstOrDefault(x => x.Id == r.Id) is { Id: not null } done ? done
            : (Id: r.Id, Level: r.Level, Result: "N-A", Requirement: r.Text, Detail: Stopped is null ? "not reached" : "not reached: the probe stopped")).ToList();
        var text = new StringBuilder();
        text.AppendLine($"ai-platform/1 data-plane probe against {o.Url}{(o.Models is null ? "" : $" (models: {string.Join(", ", o.Models)})")}");
        if (_notes.Count > 0) foreach (var note in _notes) text.AppendLine($"  {note}");
        text.AppendLine();
        var width = rows.Max(r => r.Requirement.Length);
        foreach (var (id, level, result, requirement, detail) in rows)
            text.AppendLine($"  {id,-7} {level,-6} {result,-4}  {requirement.PadRight(width)}  {detail}");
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
        if (url.StartsWith(_openai) || (_anthropic.Length > 0 && url.StartsWith(_anthropic)))
        {
            _dataPlaneCalls++;
            if ((int)response.StatusCode is >= 300 and < 400) _redirects.Add($"{method} {new Uri(url).AbsolutePath} → {(int)response.StatusCode}");
        }
        return new Answer((int)response.StatusCode, text, response);
    }

    /// <summary>A chat body. The OpenAI surface gets no output limit: reasoning models (gpt-5*, o*) reject
    /// <c>max_tokens</c> and count their reasoning against <c>max_completion_tokens</c>, so a small cap there
    /// can end the answer before any text. The Messages API requires <c>max_tokens</c>, so it keeps one.</summary>
    private static JsonObject ChatBody(string model, bool stream = false, bool messagesApi = false)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Say hello." }),
            ["stream"] = stream,
        };
        if (messagesApi) body["max_tokens"] = 40;
        return body;
    }

    /// <summary>No <c>max_output_tokens</c>, for the same reason as <see cref="ChatBody"/>.</summary>
    private static JsonObject ResponsesBody(string model) => new() { ["model"] = model, ["input"] = "Say hello." };

    /// <summary>One inference call on the OpenAI surface: chat when the model speaks it, else responses.</summary>
    private Task<Answer> OpenAI(Model model, string sent, string key, bool stream = false, Action<HttpRequestMessage>? tweak = null) =>
        model.Chat ? Send(HttpMethod.Post, $"{_openai}/chat/completions", ChatBody(sent, stream), key, tweak)
            : Send(HttpMethod.Post, $"{_openai}/responses", ResponsesBody(sent), key, tweak);

    /// <summary>On <c>count_tokens</c> the body is the request without <c>max_tokens</c> and <c>stream</c>: Anthropic's own
    /// endpoint refuses them (400 "Extra inputs are not permitted", measured 2026-12-13).</summary>
    private Task<Answer> Messages(string sent, string key, bool stream = false, Action<HttpRequestMessage>? tweak = null, string path = "/v1/messages") =>
        Send(HttpMethod.Post, _anthropic + path, path.EndsWith("/count_tokens", StringComparison.Ordinal)
            ? new JsonObject { ["model"] = sent, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Say hello." }) }
            : ChatBody(sent, stream, messagesApi: true), null, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            tweak?.Invoke(r);
        });

    private async Task<JsonNode?> Upstream()
    {
        if (o.Inspect is null) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, o.Inspect);
        foreach (var (name, value) in o.InspectHeaders) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await _http.SendAsync(request);
        return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync()) : null;
    }

    private static string? UpstreamHeader(JsonNode? seen, string name) =>
        seen?["headers"] is JsonObject headers ? headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.ToString() : null;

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
    /// its propagation. Unset, it does not wait: §8.8 says nothing about how soon a key works.</summary>
    private async Task Settle(string key)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AIP_PROBE_SETTLE"), out var seconds) || seconds <= 0) return;
        var started = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(seconds))
        {
            var answer = await Send(HttpMethod.Get, $"{_openai}/models", bearer: key);
            if (answer.Status != 401) { Console.WriteLine($"  key usable after {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0}s"); return; }
            await Task.Delay(1000);
        }
        Console.WriteLine($"  key still 401 after {seconds}s");
    }

    /// <summary>§8.8.1: a mint may say <c>readyAt</c>, the moment the key works (at most 30 s on); before it the
    /// platform answers 503 <c>credential_not_ready</c>. The probe waits until then, so the rows test the key and not
    /// its activation.</summary>
    private static async Task WaitReady(JsonNode? minted)
    {
        if ((string?)minted?["readyAt"] is not { } text || !DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var ready)) return;
        var wait = ready - DateTimeOffset.UtcNow;
        if (wait <= TimeSpan.Zero) return;
        if (wait > TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
        Console.WriteLine($"  readyAt in {wait.TotalSeconds:0.0}s");
        await Task.Delay(wait + TimeSpan.FromMilliseconds(100));
    }

    private async Task<(JsonNode Grant, string Key, string CredentialId)> Register(string token, string app, JsonObject request)
    {
        var put = await Send(HttpMethod.Put, $"{_api}/projects/{o.Project}/apps/{app}", new JsonObject { ["displayName"] = app }, token);
        if (put.Status is not (200 or 201)) throw new Exception($"put app {app}: {put.Status} {put.Body}");
        var grant = await Send(HttpMethod.Put, $"{_api}/projects/{o.Project}/apps/{app}/stages/dev", request, token);
        if (grant.Status != 200 || (string?)grant.Json?["status"] != "active") throw new Exception($"registration {app}: {grant.Status} {grant.Body}");
        var minted = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/{app}/stages/dev/credentials", new JsonObject { ["label"] = "probe" }, token);
        if (minted.Status != 201) throw new Exception($"mint key for {app}: {minted.Status} {minted.Body}");
        await WaitReady(minted.Json);
        await Settle((string)minted.Json!["key"]!);
        return (grant.Json!, (string)minted.Json!["key"]!, (string)minted.Json["id"]!);
    }

    // ---- the run ----

    public async Task RunAsync()
    {
        _discovery = (await Send(HttpMethod.Get, $"{o.Url}/.well-known/ai-platform")).Json ?? throw new Exception("no discovery document at /.well-known/ai-platform");
        _api = (string)_discovery["controlPlane"]!["url"]!;
        _openai = (string?)_discovery["inference"]?["openai"]?["baseUrl"] ?? $"{o.Url}/openai/v1";
        _anthropic = (string?)_discovery["inference"]?["anthropic"]?["baseUrl"] ?? "";
        // Discovery always echoes the path (§8.1); the surface exists only when anthropic.messages is listed (§9.1).
        if (_discovery["models"]?["protocols"] is JsonArray offered && !offered.Any(p => (string?)p == "anthropic.messages")) _anthropic = "";
        _prefix = (string?)_discovery["callerContext"]?["headerPrefix"] ?? _prefix;
        _geography = (string?)_discovery["dataBoundary"]?["servedGeographyHeader"] ?? _geography;
        var keyHeaders = _discovery["credentials"]?["keyHeaders"]?.AsArray().Select(h => (string)h!).ToList() ?? ["authorization"];
        var keyPrefix = (string?)_discovery["credentials"]?["keyPrefix"];

        var token = o.Token ?? await SignIn(o.User, (string)_discovery["auth"]!["scopes"]!["develop"]!) ?? throw new Exception("sign-in failed");
        var catalogue = (await Send(HttpMethod.Get, $"{_api}/models", bearer: token)).Json!["models"]!.AsArray()
            .Select(m => new Model((string)m!["id"]!, (string?)m["family"] ?? "", m["protocols"]!.AsArray().Select(p => (string)p!).ToList())).ToList();
        var models = o.Models is null ? catalogue : catalogue.Where(m => o.Models.Contains(m.Id)).ToList();
        if (models.Count == 0) throw new Exception("none of the models to probe is in the platform's catalogue");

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
        // An alias is usable for a model when the platform resolved it to that model.
        string? AliasOf(Model m) => granted.FirstOrDefault(g => g.Key.StartsWith("probe-role-") && g.Value == m.Id).Key;
        var openaiModels = models.Where(m => m.OpenAI).ToList();
        var anthropicModels = _anthropic.Length == 0 ? [] : models.Where(m => m.Anthropic).ToList();
        _notes.Add($"key prefix {(keyPrefix is null ? "(none)" : keyPrefix)}; key headers {string.Join(", ", keyHeaders)}; probing {string.Join(", ", models.Select(m => m.Id))}");
        _notes.Add($"upstream inspection: {(o.Inspect is null ? "off (--inspect not given)" : o.Inspect)}");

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

        if (_anthropic.Length == 0)
        {
            foreach (var id in new[] { "D9.1-2", "D9.3-4", "D9.3-5", "D9.3-6", "D9.6-4", "D9.8-2" }) Row(id, null, "the platform does not list anthropic.messages");
        }
        else
        {
            Task<Answer> AnthropicList(string query = "") => Send(HttpMethod.Get, $"{_anthropic}/v1/models{query}", null, null, r =>
            {
                r.Headers.TryAddWithoutValidation("x-api-key", key);
                r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            });
            var alist = await AnthropicList();
            var adata = alist.Json?["data"] as JsonArray;
            Row("D9.3-4", alist.Status == 200 && adata is not null && adata.All(m => (string?)m?["type"] == "model" && m["id"] is not null && m["display_name"] is not null && m["created_at"] is not null)
                && alist.Json!["has_more"] is not null && alist.Json.AsObject().ContainsKey("first_id") && alist.Json.AsObject().ContainsKey("last_id"),
                alist.Status == 200 ? $"{adata?.Count} entries" : $"{alist.Status} {Short(alist.Body)}");
            var aids = adata?.Select(m => (string)m!["id"]!).ToList() ?? [];
            var byId = catalogue.ToDictionary(m => m.Id);
            var wrong = aids.Where(id => !(byId.TryGetValue(granted.GetValueOrDefault(id, id), out var m) && m.Anthropic)).ToList();
            var absent = granted.Where(g => byId.TryGetValue(g.Value, out var m) && m.Anthropic).Select(g => g.Key).Except(aids).ToList();
            Row("D9.3-5", wrong.Count == 0 && absent.Count == 0, wrong.Count + absent.Count == 0 ? string.Join(", ", aids)
                : $"{(wrong.Count > 0 ? $"not anthropic.messages: {string.Join(", ", wrong)}; " : "")}{(absent.Count > 0 ? $"missing: {string.Join(", ", absent)}" : "")}");
            if (aids.Count < 2) Row("D9.3-6", null, "fewer than two models to limit");
            else
            {
                var limited = await AnthropicList("?limit=1");
                var count = (limited.Json?["data"] as JsonArray)?.Count;
                Row("D9.3-6", count == 1 && (bool?)limited.Json?["has_more"] == true, $"limit=1 → {count} entries, has_more {limited.Json?["has_more"]}");
            }
        }

        // ---- §9.2 ----
        var accepted = new List<string>();
        foreach (var header in keyHeaders)
        {
            var r = await Send(HttpMethod.Get, $"{_openai}/models", null, null, m =>
                m.Headers.TryAddWithoutValidation(header, header.Equals("authorization", StringComparison.OrdinalIgnoreCase) ? "Bearer " + key : key));
            accepted.Add($"{header} {r.Status}");
        }
        Row("D9.2-1", accepted.All(a => a.EndsWith(" 200")), string.Join(", ", accepted));
        var other = keyHeaders.FirstOrDefault(h => !h.Equals("authorization", StringComparison.OrdinalIgnoreCase));
        var bogus = (keyPrefix ?? "") + "probe-not-a-key-0000000000000000";
        if (other is null) Row("D9.2-2", null, "authorization is the only key header");
        else
        {
            var good = await Send(HttpMethod.Get, $"{_openai}/models", null, key, m => m.Headers.TryAddWithoutValidation(other, bogus));
            var bad = await Send(HttpMethod.Get, $"{_openai}/models", null, bogus, m => m.Headers.TryAddWithoutValidation(other, key));
            Row("D9.2-2", good.Status == 200 && bad.Status == 401, $"Authorization valid + {other} unknown → {good.Status}; Authorization unknown + {other} valid → {bad.Status}");
        }
        var unknown = await Send(HttpMethod.Get, $"{_openai}/models", bearer: bogus);
        Row("D9.2-3", unknown.Status == 401 && unknown.Code(false) == "invalid_credential", $"{unknown.Status} {unknown.Code(false) ?? Short(unknown.Body)}");

        // ---- §9.4, §9.6: per model, by platform model name and by alias role ----
        var resolved = new List<string>(); var passed = new List<string>(); var echo = new List<string>(); var streamEcho = new List<string>();
        var geo = new List<string>(); var stamp = new List<string>(); var streamStamp = new List<string>(); var identifying = new List<string>();
        bool aliasTried = false, streamTried = false;
        void Identifying(Answer a, string what)
        {
            foreach (var name in a.Response.Headers.Select(h => h.Key).Where(n => UpstreamHeaderPrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
                identifying.Add($"{what}: {name}");
        }
        foreach (var m in openaiModels)
        {
            foreach (var sent in new[] { m.Id, AliasOf(m) })
            {
                if (sent is null) continue;
                var isAlias = sent != m.Id;
                aliasTried |= isAlias;
                var r = await OpenAI(m, sent, key);
                if (r.Status != 200) (isAlias ? resolved : passed).Add($"{sent} → {r.Status} {Short(r.Body)}");
                if (r.Status != 200) continue;
                if ((string?)r.Json?["model"] != sent) echo.Add($"sent {sent}, got {r.Json?["model"]}");
                if (string.IsNullOrEmpty(r.Header(_geography))) geo.Add(sent);
                if (!Stamped(r, "probe-main", out var n)) stamp.Add($"{sent}: {n}");
                Identifying(r, sent);
                if (!m.Chat) continue;
                streamTried = true;
                var s = await OpenAI(m, sent, key, stream: true);
                var chunkModels = s.Body.Split('\n').Where(l => l.StartsWith("data: {")).Select(l => { try { return (string?)JsonNode.Parse(l[6..])?["model"]; } catch { return null; } })
                    .Where(x => x is not null).Distinct().ToList();
                if (s.Status != 200 || s.Header("Content-Type")?.StartsWith("text/event-stream") != true) streamStamp.Add($"{sent}: {s.Status} {s.Header("Content-Type")}");
                else
                {
                    if (chunkModels.Any(c => c != sent)) streamEcho.Add($"sent {sent}, got {string.Join("/", chunkModels)}");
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
            Row("D9.4-4", echo.Count == 0, echo.Count == 0 ? "model echoed" : string.Join("; ", echo));
            Row("D9.4-5", streamTried ? streamEcho.Count == 0 : null, !streamTried ? "no probed model speaks openai.chat" : streamEcho.Count == 0 ? "model echoed in every chunk" : string.Join("; ", streamEcho));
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

        // ---- Anthropic surface: §9.1 count_tokens, §9.6 ----
        if (_anthropic.Length > 0)
        {
            if (anthropicModels.Count == 0) { Row("D9.1-2", null, "no probed model speaks anthropic.messages"); Row("D9.6-4", null, "no probed model speaks anthropic.messages"); }
            else
            {
                var failures = new List<string>(); var counts = new List<string>();
                foreach (var m in anthropicModels)
                {
                    var r = await Messages(m.Id, key);
                    if (r.Status != 200 || string.IsNullOrEmpty(r.Header(_geography)) || !Stamped(r, "probe-main", out _)) failures.Add($"{m.Id}: {r.Status}{(r.Status == 200 ? " headers missing" : " " + Short(r.Body))}");
                    else if ((string?)r.Json?["model"] != m.Id) echo.Add($"sent {m.Id}, got {r.Json?["model"]} (messages)");
                    Identifying(r, m.Id + " (messages)");
                    var c = await Messages(m.Id, key, path: "/v1/messages/count_tokens");
                    if (c.Status != 200 || c.Json?["input_tokens"] is null) counts.Add($"{m.Id}: {c.Status} {Short(c.Body)}");
                }
                Row("D9.6-4", failures.Count == 0, failures.Count == 0 ? "present" : string.Join("; ", failures));
                Row("D9.1-2", counts.Count == 0, counts.Count == 0 ? "200 with input_tokens" : string.Join("; ", counts));
            }
        }

        // ---- what goes upstream: §9.1 headers, §9.2 strip, §9.5 ----
        var inspectable = first ?? anthropicModels.FirstOrDefault();
        if (o.Inspect is null || inspectable is null)
            foreach (var id in new[] { "D9.1-3", "D9.2-4", "D9.5-1", "D9.5-2", "D9.5-3" }) Row(id, null, o.Inspect is null ? "needs --inspect (what the upstream received)" : "no model to call");
        else
        {
            const string marker = "probe-marker-91f3";
            void Spoof(HttpRequestMessage r) { r.Headers.TryAddWithoutValidation(_prefix + "project", "spoofed-project"); r.Headers.TryAddWithoutValidation("x-probe-marker", marker); }
            var call = first is not null ? await OpenAI(first, first.Id, key, tweak: Spoof) : await Messages(inspectable.Id, key, tweak: Spoof);
            var seen = await Upstream();
            // Only trust the inspection when it shows this very request: another upstream may have served the model.
            if (call.Status != 200 || UpstreamHeader(seen, "x-probe-marker") != marker)
                foreach (var id in new[] { "D9.1-3", "D9.2-4", "D9.5-1", "D9.5-2", "D9.5-3" }) Row(id, null, call.Status != 200 ? $"the call answered {call.Status}" : $"the inspected upstream did not receive the call for {inspectable.Id}");
            else
            {
                var leaked = seen!["headers"]!.AsObject().Where(h => h.Value!.ToString().Contains(key)).Select(h => h.Key).ToList();
                Row("D9.2-4", leaked.Count == 0, leaked.Count == 0 ? "the caller's key is in no upstream header" : $"the caller's key reached the upstream in: {string.Join(", ", leaked)}");
                var reserved = new[] { "project", "app", "stage", "developer" }.ToDictionary(k => k, k => UpstreamHeader(seen, _prefix + k));
                Row("D9.5-1", reserved.Values.All(v => !string.IsNullOrEmpty(v)), string.Join(", ", reserved.Select(r => $"{r.Key}={r.Value ?? "(absent)"}")));
                var cost = UpstreamHeader(seen, _prefix + "costCenter");
                Row("D9.5-2", cost == "probe-4711", $"{_prefix}costCenter={cost ?? "(absent)"}");
                var project = UpstreamHeader(seen, _prefix + "project");
                Row("D9.5-3", project is null ? null : project == o.Project, project is null ? "the platform sends no caller context to this upstream" : $"{_prefix}project={project}");
                var am = anthropicModels.FirstOrDefault();
                if (am is null) Row("D9.1-3", null, "no probed model speaks anthropic.messages");
                else
                {
                    // Draft 3: anthropic-beta is an allow-list. A value no platform allows is refused before the upstream;
                    // which values are allowed is the platform's choice, so the unchanged relay of an allowed list is not probed.
                    var b = await Messages(am.Id, key, tweak: r => { r.Headers.TryAddWithoutValidation("anthropic-beta", "probe-unlisted-beta-2026-01-01"); r.Headers.TryAddWithoutValidation("x-probe-marker", marker + "-b"); });
                    var bseen = await Upstream();
                    var bRefused = b.Status == 400 && b.Body.Contains("field_not_allowed", StringComparison.Ordinal)
                        && UpstreamHeader(bseen, "x-probe-marker") != marker + "-b";
                    var a = await Messages(am.Id, key, tweak: r => r.Headers.TryAddWithoutValidation("x-probe-marker", marker + "-a"));
                    var aseen = await Upstream();
                    if (a.Status != 200 || UpstreamHeader(aseen, "x-probe-marker") != marker + "-a") Row("D9.1-3", null, $"the inspected upstream did not receive the Messages call ({a.Status})");
                    else Row("D9.1-3", UpstreamHeader(aseen, "anthropic-version") == "2023-06-01" && bRefused,
                        $"anthropic-version={UpstreamHeader(aseen, "anthropic-version") ?? "(absent)"}, unlisted anthropic-beta answered {b.Status}{(bRefused ? " field_not_allowed, not relayed" : "")}");
                }
            }
        }

        // ---- §9.8 upstream errors ----
        var chatModel = openaiModels.FirstOrDefault(m => m.Chat);
        if (chatModel is null) Row("D9.8-7", null, "no probed model speaks openai.chat");
        else
        {
            // Valid for the platform (a granted model), malformed for the provider (no messages).
            var malformed = await Send(HttpMethod.Post, $"{_openai}/chat/completions", new JsonObject { ["model"] = chatModel.Id }, key);
            Identifying(malformed, chatModel.Id + " (error)");
            if (malformed.Status is 200) Row("D9.8-7", null, "the upstream accepted a chat request without messages");
            else Row("D9.8-7", malformed.Status is >= 400 and < 500 && malformed.Json?["error"]?["message"] is JsonValue, $"{malformed.Status} {Short(malformed.Body)}");
        }
        Row("D9.8-8", identifying.Count == 0, identifying.Count == 0 ? "none of the known upstream headers" : string.Join("; ", identifying.Distinct().Take(6)));

        // ---- §9.8 revoked key (§8.8.3: within 10 s) ----
        var callable = first ?? anthropicModels.FirstOrDefault();
        Task<Answer> Call(string k) => first is not null ? OpenAI(first, first.Id, k) : Messages(callable!.Id, k);
        if (callable is null) Row("D9.8-5", null, "no model to call");
        else
        {
            var second = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/probe-main/stages/dev/credentials", new JsonObject { ["label"] = "probe-revoke" }, token);
            var (secondKey, secondId) = ((string)second.Json!["key"]!, (string)second.Json["id"]!);
            await WaitReady(second.Json);
            await Settle(secondKey);
            var before = await Call(secondKey);
            var revoke = await Send(HttpMethod.Delete, $"{_api}/projects/{o.Project}/apps/probe-main/stages/dev/credentials/{secondId}", bearer: token);
            var started = DateTimeOffset.UtcNow; Answer after;
            do { after = await Call(secondKey); if (after.Status == 401) break; await Task.Delay(500); } while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
            Row("D9.8-5", before.Status == 200 && revoke.Status is 200 or 204 && after.Status == 401 && after.Code(first is null) == "invalid_credential",
                $"before {before.Status}, revoke {revoke.Status}, after {after.Status} {after.Code(first is null)} in {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0}s");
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
                    var r = await Call(limitKey);
                    statuses.Add(r.Status);
                    if (r.Status == 429) hit = r; else await Task.Delay(300);
                }
                if (hit is null)
                {
                    Row("D9.7-1", false, $"tokensPerMinute 1, {statuses.Count} calls answered {string.Join(", ", statuses)}: the limit never bit");
                    Row("D9.7-2", null, "no 429 to read"); Row("D9.7-3", null, "no 429 to read");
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

        // ---- §9.8 suspended (§8.10) ----
        var adminToken = o.AdminToken ?? (o.AdminUser is null ? null
            : await SignIn(o.AdminUser, $"{_discovery["auth"]!["scopes"]!["develop"]} {_discovery["auth"]!["scopes"]!["admin"]}"));
        if (adminToken is null || callable is null) Row("D9.8-4", null, callable is null ? "no model to call" : "needs --admin-user or --admin-token");
        else
        {
            var (_, suspendKey, _) = await Register(token, "probe-suspend", new JsonObject { ["roles"] = Roles(false) });
            var before = await Call(suspendKey);
            var suspend = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/probe-suspend/stages/dev/suspend", new JsonObject { ["reason"] = "conformance probe" }, adminToken);
            var started = DateTimeOffset.UtcNow; Answer during;
            do { during = await Call(suspendKey); if (during.Status == 403) break; await Task.Delay(500); } while (DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
            var resume = await Send(HttpMethod.Post, $"{_api}/projects/{o.Project}/apps/probe-suspend/stages/dev/resume", new JsonObject(), adminToken);
            var afterwards = await Call(suspendKey);
            Row("D9.8-4", before.Status == 200 && suspend.Status == 200 && during.Status == 403 && during.Code(first is null) == "registration_suspended" && afterwards.Status == 200,
                $"before {before.Status}, suspend {suspend.Status}, during {during.Status} {during.Code(first is null)}, resume {resume.Status}, after {afterwards.Status}");
        }
        Row("D9.8-6", null, "not provoked: needs a boundary the catalogue cannot serve, an approval policy, and a second stage");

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
