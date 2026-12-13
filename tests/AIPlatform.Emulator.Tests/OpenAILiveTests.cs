using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The OpenAI provider against the real OpenAI, run only with <c>AIP_OPENAI_LIVE=1</c> and <c>OPENAI_ADMIN_KEY</c> (an
/// organisation admin key) in the environment. There is no inference key: the platform mints every key it uses.
/// It works in one project of its own, <c>aipp-test-{run}</c>, with service accounts inside it whose keys carry a
/// one-cent monthly spend limit; in <c>finally</c>, whatever happened, it deletes every key and service account in
/// that project, archives it, and deletes the platform's data directory (which holds the minted keys). Nothing
/// outside a project of this run's name is ever touched.
/// </summary>
public sealed class OpenAILiveTests
{
    private const string AdminVariable = "OPENAI_ADMIN_KEY";

    private static bool Live => Environment.GetEnvironmentVariable("AIP_OPENAI_LIVE") == "1"
        && Environment.GetEnvironmentVariable(AdminVariable) is { Length: > 0 };

    private static void Say(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static string Seed(string mode, string run) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true, "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": { "experiment": { "tokensPerMinute": 200000, "tokensPerMonth": 1000000 } },
          "upstreams": [
            { "id": "openai", "kind": "openai-compatible", "baseUrl": "https://api.openai.com/v1",
              "native": { "kind": "openai", "adminKeyVariable": "{{AdminVariable}}",
                "settings": { "upstreamKeys": "{{mode}}", "poolSize": "1", "spendLimitUsd": "0.01", "usdPerMillionTokens": "0.01",
                              "graceSeconds": "0", "instance": "{{run}}", "projectName": "{{run}}" } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "gpt-6.1-terra", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-6.1-terra" },
            { "id": "embed", "family": "text-embedding-3-small", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["global"], "upstream": "openai", "deployment": "text-embedding-3-small" },
            { "id": "chat-gone", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-5-mini" }
          ],
          "tierDefaults": { "chat": "chat-fast" },
          "projectPolicy": { "dataBoundary": ["global"] }
        }
        """;

    private static readonly object Roles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "chat-gone" }, new { name = "embed", kind = "embedding", protocols = new[] { "openai.embeddings" } } },
        dataBoundary = new[] { "global" },
    };

    private static HttpClient Admin()
    {
        var client = new HttpClient { BaseAddress = new Uri("https://api.openai.com/v1/organization/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Environment.GetEnvironmentVariable(AdminVariable));
        return client;
    }

    /// <summary>Active projects whose name starts with this run's (unique) name; <paramref name="run"/> "" lists all.</summary>
    private static async Task<List<string>> ProjectsAsync(HttpClient admin, string run)
    {
        var found = new List<string>();
        string? after = null;
        for (var page = 0; page < 50; page++)
        {
            var list = JsonNode.Parse(await admin.GetStringAsync($"projects?limit=100{(after is null ? "" : "&after=" + after)}", Ct))!;
            found.AddRange(list["data"]!.AsArray().Where(p => p!["name"]!.GetValue<string>().StartsWith(run, StringComparison.Ordinal)).Select(p => p!["id"]!.GetValue<string>()));
            after = list["has_more"]?.GetValue<bool>() == true ? list["last_id"]?.GetValue<string>() : null;
            if (after is null) break;
        }
        return found;
    }

    private static async Task<List<JsonNode>> AccountsAsync(HttpClient admin, string project) =>
        JsonNode.Parse(await admin.GetStringAsync($"projects/{project}/service_accounts?limit=100", Ct))!["data"]!.AsArray().Select(a => a!).ToList();

    /// <summary>Waits up to 30 s for a list OpenAI may still be catching up on.</summary>
    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        var value = await read();
        for (var i = 0; i < 10 && !done(value); i++) { await Task.Delay(TimeSpan.FromSeconds(3), Ct); value = await read(); }
        return value;
    }

    /// <summary>The projects the platform recorded as its own. OpenAI's project list lags seconds behind a create, so
    /// the record, not the list, is what cleanup trusts.</summary>
    private static IEnumerable<string> RecordedProjects(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<PlatformStore>();
        lock (store.Gate)
            return (store.Doc.NativeObjects?.GetValueOrDefault("openai") ?? []).Where(o => o.Kind == "project").Select(o => o.Id).ToList();
    }

    private static async Task<JsonNode?> ProjectAsync(HttpClient admin, string id)
    {
        using var response = await admin.GetAsync($"projects/{id}", Ct);
        return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct)) : null;
    }

    /// <summary>Every step is tried for every project of this run (recorded or listed, and only if its name is this
    /// run's), whatever failed before it; the asserts come last.</summary>
    private static async Task CleanUpAsync(HttpClient admin, string run, HashSet<string> recorded)
    {
        var errors = new List<string>();
        async Task Try(string what, Func<Task> step)
        {
            try { await step(); } catch (Exception e) { errors.Add($"{what}: {e.GetType().Name} {e.Message}"); }
        }
        var projects = new HashSet<string>(recorded);
        await Try("list projects", async () => projects.UnionWith(await ProjectsAsync(admin, run)));
        foreach (var project in projects)
        {
            var found = await ProjectAsync(admin, project);
            if (found?["name"]?.GetValue<string>() is not { } name || !name.StartsWith(run, StringComparison.Ordinal))
            {
                errors.Add($"{project}: not this run's project, left alone");
                continue;
            }
            if (found["status"]?.GetValue<string>() == "archived") continue;
            await Try("delete keys", async () =>
            {
                var keys = JsonNode.Parse(await admin.GetStringAsync($"projects/{project}/api_keys?limit=100", Ct))!["data"]!.AsArray();
                foreach (var key in keys) await admin.DeleteAsync($"projects/{project}/api_keys/{key!["id"]!.GetValue<string>()}", Ct);
            });
            await Try("delete accounts", async () =>
            {
                foreach (var account in await AccountsAsync(admin, project))
                {
                    using var deleted = await admin.DeleteAsync($"projects/{project}/service_accounts/{account["id"]!.GetValue<string>()}", Ct);
                    Say($"cleanup: delete account {account["id"]} '{account["name"]}' ({account["role"]}): {(int)deleted.StatusCode}");
                }
                var left = await EventuallyAsync(() => AccountsAsync(admin, project), l => l.Count == 0);
                if (left.Count > 0)
                    Say($"cleanup: {left.Count} service accounts still listed in {project} after 30 s: "
                        + string.Join(", ", left.Select(a => $"{a["id"]} '{a["name"]}' {a["role"]}")) + " (OpenAI's list may lag a delete)");
            });
            await Try("archive", async () =>
            {
                using var archived = await admin.PostAsync($"projects/{project}/archive", null, Ct);
                Say($"cleanup: project {project} archived: {(int)archived.StatusCode}");
            });
        }
        await Try("check", async () =>
        {
            foreach (var project in projects)
                if ((await ProjectAsync(admin, project))?["status"]?.GetValue<string>() is { } status && status != "archived")
                    errors.Add($"{project} is still {status}");
        });
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    private static (WebApplicationFactory<Program>, HttpClient) Platform(string seed, string dataDir, List<string> seen)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", dataDir);
            b.ConfigureLogging(l => l.ClearProviders());
        });
        return (factory, factory.CreateDefaultClient(new Capture(seen)));
    }

    private sealed class Capture(List<string> seen) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await response.Content.LoadIntoBufferAsync(ct);
            seen.Add(string.Join("\n", response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"))
                + "\n" + await response.Content.ReadAsStringAsync(ct));
            return response;
        }
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));

    private static object Chat(string model = "chat") => new { model, max_completion_tokens = 256, messages = new[] { new { role = "user", content = "Say hi." } } };

    /// <summary>Asks until OpenAI answers 200 or 90 s have passed: a minted key may need a moment before it works.
    /// Returns the last answer and how long it took. A 429 quota refusal stops at once (billing, not propagation).</summary>
    private static async Task<((HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response) Answer, TimeSpan Took, int Tries)> UntilServedAsync(
        HttpClient c, string key, string path, object body)
    {
        var clock = Stopwatch.StartNew();
        for (var tries = 1; ; tries++)
        {
            var answer = await Post(c, key, path, body);
            if (answer.Status == HttpStatusCode.OK || answer.Status == (HttpStatusCode)429 || clock.Elapsed > TimeSpan.FromSeconds(90)) return (answer, clock.Elapsed, tries);
            await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        }
    }

    private static List<string> MintedKeys(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<PlatformStore>();
        lock (store.Gate)
            return store.Doc.Credentials.Select(c => c.Native?.GetValueOrDefault("openai")?.Secret).OfType<string>()
                .Concat(store.Doc.NativePools?.GetValueOrDefault("openai")?.Select(k => k.Secret) ?? []).Where(k => k.Length > 0).ToList();
    }

    private static void NoKey(List<string> seen, IEnumerable<string> keys)
    {
        foreach (var key in keys.Where(k => k.Length > 12).Distinct())
            Assert.DoesNotContain(seen, s => s.Contains(key, StringComparison.Ordinal) || s.Contains(key[..12], StringComparison.Ordinal) || s.Contains(key[^8..], StringComparison.Ordinal));
        Assert.DoesNotContain(seen, s => s.Contains("sk-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Registration_then_pool_against_openai()
    {
        Assert.SkipUnless(Live, $"Set AIP_OPENAI_LIVE=1 and {AdminVariable} to run against OpenAI.");
        var run = "aipp-test-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmm") + "-" + Guid.NewGuid().ToString("n")[..6];
        using var admin = Admin();
        var seen = new List<string>();
        var keys = new List<string> { Environment.GetEnvironmentVariable(AdminVariable)! };
        var dataDir = NewDataDir();
        var recorded = new HashSet<string>();
        Say($"run {run}");
        // Read only: the organisation's other active projects must be exactly the same afterwards.
        var before = (await ProjectsAsync(admin, "")).ToHashSet();
        try
        {
            // ---- registration (1:1) ----
            var (factory, c) = Platform(Seed("registration", run), dataDir, seen);
            string key, id;
            using (factory)
            {
                try
                {
                    var token = await TokenAsync(c, Mikkel);
                    (_, key, id) = await RegisterAsync(c, token, "oa", "app", Roles);
                    keys.AddRange(MintedKeys(factory));
                    recorded.UnionWith(RecordedProjects(factory));
                    var project = Assert.Single(recorded);
                    Assert.StartsWith(run, (await ProjectAsync(admin, project))!["name"]!.GetValue<string>());
                    var permissions = await admin.GetAsync($"projects/{project}/model_permissions", Ct);
                    Say($"model_permissions after create: {(int)permissions.StatusCode} {await permissions.Content.ReadAsStringAsync(Ct)}");
                    var accounts = await EventuallyAsync(() => AccountsAsync(admin, project), l => l.Count >= 1);
                Say($"accounts after register: {string.Join(", ", accounts.Select(a => $"{a["id"]} '{a["name"]}' {a["role"]}"))}");
                var account = Assert.Single(accounts);
                    Assert.StartsWith($"aipp-{run}-openai-reg-", account["name"]!.GetValue<string>());
                    var listed = (await EventuallyAsync(async () => JsonNode.Parse(await admin.GetStringAsync($"projects/{project}/api_keys?limit=100", Ct))!["data"]!.AsArray().Select(k => k!).ToList(), l => l.Count >= 1)).Single();
                    Say($"key: status {listed["status"]}, spend_limit {listed["spend_limit"]?.ToJsonString()}, owner.type {listed["owner"]?["type"]}");
                    // 1,000,000 tokens a month × 0.01 USD per million = 0.01 USD = 1 cent.
                    Assert.Equal(1, listed["spend_limit"]!["threshold_amount"]!.GetValue<long>());

                    var (chat, took, tries) = await UntilServedAsync(c, key, "/openai/v1/chat/completions", Chat());
                    Say($"mint → first 200 (chat): {took.TotalSeconds:0.0} s in {tries} tries; last {chat.Status}");
                    Assert.True(chat.Status == HttpStatusCode.OK, $"chat: {chat.Status} {chat.Body}");
                    Assert.Equal("chat", chat.Body!["model"]!.GetValue<string>());
                    Say($"usage: {chat.Body["usage"]?.ToJsonString()}");
                    var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat", input = "Say hi.", max_output_tokens = 256 });
                    Assert.True(responses.Status == HttpStatusCode.OK, $"responses: {responses.Status} {responses.Body}");
                    var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "Hej" });
                    Assert.True(embeddings.Status == HttpStatusCode.OK, $"embeddings: {embeddings.Status} {embeddings.Body}");
                    var old = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } });
                    Say($"max_tokens on gpt-6.1-terra: {old.Status} {old.Body?["error"]?["code"]} {old.Body?["error"]?["message"]}");
                    // gpt-5-mini was shut down on 2026-12-11: OpenAI answers 404 model_not_found, the platform a 502.
                    var gone = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-gone", max_completion_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } });
                    Say($"chat-gone (gpt-5-mini, retired): {gone.Status} {gone.Body?["error"]?["message"]}");
                    Assert.Equal(HttpStatusCode.BadGateway, gone.Status);

                    // Suspend: OpenAI cannot disable a key, so the account goes; resume mints a new one.
                    var adminToken = await TokenAsync(c, Anders, "ai.develop ai.admin");
                    Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/oa/apps/app/stages/dev/suspend", adminToken, new { reason = "live test" })).Status);
                    Assert.Empty(await EventuallyAsync(() => AccountsAsync(admin, project), l => l.Count == 0));
                    Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/oa/apps/app/stages/dev/resume", adminToken, new { })).Status);
                    Assert.Single(await EventuallyAsync(() => AccountsAsync(admin, project), l => l.Count == 1));
                    keys.AddRange(MintedKeys(factory));
                    var (again, tookAgain, triesAgain) = await UntilServedAsync(c, key, "/openai/v1/chat/completions", Chat());
                    Say($"resume → first 200: {tookAgain.TotalSeconds:0.0} s in {triesAgain} tries; last {again.Status}");
                    Assert.Equal(HttpStatusCode.OK, again.Status);

                    var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/openai/native-usage", adminToken);
                    Say($"native-usage: {report.Status}; keys {report.Body?["keys"]?.AsArray().Count}");
                    Assert.Equal(HttpStatusCode.OK, report.Status);
                }
                finally { recorded.UnionWith(RecordedProjects(factory)); }
            }

            // ---- the toggle flipped to pool, same data directory: the registration account goes, a pool key comes ----
            var (pooled, c2) = Platform(Seed("pool", run), dataDir, seen);
            using (pooled)
            {
                try
                {
                    var (chat, took, tries) = await UntilServedAsync(c2, key, "/openai/v1/chat/completions", Chat());
                    keys.AddRange(MintedKeys(pooled));
                    recorded.UnionWith(RecordedProjects(pooled));
                    Say($"pool mint → first 200: {took.TotalSeconds:0.0} s in {tries} tries; last {chat.Status}");
                    Assert.Equal(HttpStatusCode.OK, chat.Status);
                    var project = Assert.Single(recorded);   // the same project: the toggle does not make a new one
                    await Task.Delay(TimeSpan.FromSeconds(1), Ct);
                    var adminToken = await TokenAsync(c2, Anders, "ai.develop ai.admin");
                    var rotated = await SendAsync(c2, HttpMethod.Post, "/api/v1/admin/upstreams/openai/rotate", adminToken);
                    Assert.Equal(HttpStatusCode.OK, rotated.Status);
                    keys.AddRange(MintedKeys(pooled));
                    var (afterRotate, tookRotate, triesRotate) = await UntilServedAsync(c2, key, "/openai/v1/chat/completions", Chat());
                    Say($"rotate → first 200: {tookRotate.TotalSeconds:0.0} s in {triesRotate} tries; last {afterRotate.Status}");
                    Assert.Equal(HttpStatusCode.OK, afterRotate.Status);
                    Say($"accounts now: {string.Join(", ", (await AccountsAsync(admin, project)).Select(a => a["name"]!.GetValue<string>()))}");
                }
                finally { recorded.UnionWith(RecordedProjects(pooled)); }
            }
            NoKey(seen, keys);
        }
        catch (Exception e)
        {
            Say($"test failed before cleanup: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
            throw;
        }
        finally
        {
            try { await CleanUpAsync(admin, run, recorded); }
            finally
            {
                // The data directory holds the minted keys: it goes whatever the cleanup did.
                try { Directory.Delete(dataDir, recursive: true); } catch (DirectoryNotFoundException) { }
            }
        }
        var after = await EventuallyAsync(async () => (await ProjectsAsync(admin, "")).ToHashSet(), a => before.SetEquals(a));
        Assert.True(before.SetEquals(after), $"active projects changed: -{string.Join(",", before.Except(after))} +{string.Join(",", after.Except(before))}");
    }
}
