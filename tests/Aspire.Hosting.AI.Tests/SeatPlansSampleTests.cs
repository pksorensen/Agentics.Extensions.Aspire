using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

[CollectionDefinition("Seat plans sample", DisableParallelization = true)]
public sealed class SeatPlansCollection : ICollectionFixture<SeatPlansFixture>;

public sealed class SeatPlansFixture : IAsyncLifetime
{
    public string DirectoryPath { get; } = Path.Combine(AppContext.BaseDirectory, ".local", "sample-" + Guid.NewGuid().ToString("N"));
    public DistributedApplication App { get; private set; } = null!;
    public HttpClient Http { get; private set; } = null!;
    public HttpClient Https { get; private set; } = null!;
    public string AdminToken { get; private set; } = "";
    public string PlanDir(string id) => Path.Combine(DirectoryPath, ".local", "clients", id == "claude-team" ? "claude" : "codex");
    public string SeatHome(string id) => Path.Combine(PlanDir(id), "emulated", id == "claude-team" ? "anders.berg@seat.test" : "mikkel.lund@seat.test");
    public const string ClaudeToken = "fictional-claude-ingest-secret-for-sample-test";
    public const string CodexToken = "fictional-codex-ingest-secret-for-sample-test";

    public async ValueTask InitializeAsync()
    {
        if (!new[] { "RUN_ASPIRE_E2E", "RUN_CLAUDE_REAL_CLIENT", "RUN_CODEX_REAL_CLIENT" }.Any(n => Environment.GetEnvironmentVariable(n) == "1")) return;
        var root = FindRoot();
        System.IO.Directory.CreateDirectory(DirectoryPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<SeatPlansAppHost>(
            ["--LiveVendors=false", "--EmulatorSourceRoot=" + Path.Combine(root, "src"),
             "--Parameters:ai-claude-telemetry=" + ClaudeToken, "--Parameters:ai-codex-telemetry=" + CodexToken],
            (options, _) => { options.ProjectDirectory = DirectoryPath; options.DisableDashboard = true; }, ct);
        // Reusable MSBuild worker nodes retain DCP's redirected output handles after
        // "Build succeeded", leaving the shared build resource Running indefinitely.
        // Keep the coordinated source build, but make its workers exit with the build.
        foreach (var project in builder.Resources.OfType<DotnetProjectResource>())
            builder.CreateResourceBuilder(project).WithBuildEnvironment("MSBUILDDISABLENODEREUSE", "1");
        App = await builder.BuildAsync(ct);
        try
        {
            await App.StartAsync(ct);
            await App.ResourceNotifications.WaitForResourceHealthyAsync("ai-emulator", ct);
            // Wait for the resource before invoking its generation command.
            await App.ResourceNotifications.WaitForResourceAsync("ai-emulator", KnownResourceStates.Running, ct);
            Http = App.CreateHttpClient("ai-emulator", "http");
            var caPath = Path.Combine(PlanDir("chatgpt"), "emulated", "ca.pem");
            // Use the dashboard command as an explicit completion barrier and check regeneration too.
            var service = App.Services.GetRequiredService<ResourceCommandService>();
            var result = await service.ExecuteCommandAsync("ai", "generate-client-files", ct);
            Assert.True(result.Success, result.Message);
            using var ca = X509Certificate2.CreateFromPem(File.ReadAllText(caPath));
            var caBytes = ca.RawData;
            Https = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                {
                    if (cert is null || (errors & System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificate(caBytes));
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return chain.Build(cert);
                },
            }) { BaseAddress = App.GetEndpoint("ai-emulator", "https") };
            AdminToken = await SignIn(ct);
        }
        catch (Exception ex)
        {
            var diagnostics = new StringBuilder($"Seat plans startup failed: {ex.GetType().Name}\n");
            var logs = App.Services.GetRequiredService<ResourceLoggerService>();
            foreach (var resource in App.Services.GetRequiredService<DistributedApplicationModel>().Resources)
            {
                var state = App.ResourceNotifications.TryGetCurrentState(resource.Name, out var current)
                    ? $"state={current.Snapshot.State?.Text}, health={current.Snapshot.HealthStatus}, exit={current.Snapshot.ExitCode}"
                    : "no state published";
                diagnostics.AppendLine($"Resource {resource.Name}: {state}");
                Console.Error.WriteLine($"Resource {resource.Name}: {state}");
                using var logTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await foreach (var batch in logs.GetAllAsync(resource).WithCancellation(logTimeout.Token))
                        foreach (var line in batch.TakeLast(40))
                            diagnostics.AppendLine($"  {line.Content}");
                }
                catch (OperationCanceledException) { diagnostics.AppendLine("  Log retrieval timed out."); }
            }
            Console.Error.WriteLine(diagnostics);
            throw new InvalidOperationException(diagnostics.ToString(), ex);
        }
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "samples", "seat-plans", "SeatPlans.csproj"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    private async Task<string> SignIn(CancellationToken ct, string scope = "ai.admin")
    {
        static string Base64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var verifier = Base64(RandomNumberGenerator.GetBytes(32));
        var resource = Http.BaseAddress!.GetLeftPart(UriPartial.Authority);
        using var device = await Http.PostAsync("/idp/device/code", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "aip-cli", ["scope"] = scope, ["resource"] = resource,
            ["code_challenge"] = Base64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), ["code_challenge_method"] = "S256",
        }), ct);
        device.EnsureSuccessStatusCode();
        var code = await device.Content.ReadFromJsonAsync<JsonObject>(ct);
        using var approve = await Http.PostAsJsonAsync("/x/agentics/demo/device/approve",
            new { userCode = (string)code!["user_code"]!, username = "anders.berg@seat.test" }, ct);
        approve.EnsureSuccessStatusCode();
        using var token = await Http.PostAsync("/idp/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli",
            ["device_code"] = (string)code["device_code"]!, ["resource"] = resource, ["code_verifier"] = verifier,
        }), ct);
        token.EnsureSuccessStatusCode();
        return (string)(await token.Content.ReadFromJsonAsync<JsonObject>(ct))!["access_token"]!;
    }

    public async Task<string> MintClaudeKey(CancellationToken ct)
    {
        var developer = await SignIn(ct, "ai.develop");
        async Task<JsonNode?> Send(HttpMethod method, string path, object body)
        {
            using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new("Bearer", developer);
            using var response = await Http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonNode>(ct);
        }
        await Send(HttpMethod.Post, "/api/v1/projects", new { id = "key-client", displayName = "Key client" });
        await Send(HttpMethod.Put, "/api/v1/projects/key-client/apps/cli", new { displayName = "CLI" });
        await Send(HttpMethod.Put, "/api/v1/projects/key-client/apps/cli/stages/dev", new
        {
            roles = new[] { new { name = "chat", model = "chat", protocols = new[] { "anthropic.messages" } } },
            dataBoundary = new[] { "global" },
        });
        var credential = await Send(HttpMethod.Post, "/api/v1/projects/key-client/apps/cli/stages/dev/credentials", new { label = "Real Claude" });
        return (string)credential!["key"]!;
    }

    public async Task<JsonNode> Report(string id, string kind, CancellationToken ct)
    {
        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/plans");
        listRequest.Headers.Authorization = new("Bearer", AdminToken);
        using var listResponse = await Http.SendAsync(listRequest, ct);
        listResponse.EnsureSuccessStatusCode();
        var plans = (await listResponse.Content.ReadFromJsonAsync<JsonArray>(ct))!;
        var prefix = id == "claude-team" ? "anthropic:" : "chatgpt:";
        var matching = plans.Where(p => ((string?)p!["id"])?.StartsWith(prefix, StringComparison.Ordinal) == true).ToArray();
        if (kind == "calls")
        {
            // Earlier tests may have created plans for other organisations; count the vendor's calls across all of them.
            var all = new JsonArray();
            foreach (var plan in matching)
            {
                using var callsRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/plans/{Uri.EscapeDataString((string)plan!["id"]!)}/calls");
                callsRequest.Headers.Authorization = new("Bearer", AdminToken);
                using var callsResponse = await Http.SendAsync(callsRequest, ct);
                callsResponse.EnsureSuccessStatusCode();
                foreach (var call in (await callsResponse.Content.ReadFromJsonAsync<JsonNode>(ct))!["calls"]!.AsArray()) all.Add(call!.DeepClone());
            }
            return new JsonObject { ["calls"] = all };
        }
        var observed = matching.FirstOrDefault();
        Assert.NotNull(observed);
        var derivedId = (string)observed["id"]!;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/plans/{Uri.EscapeDataString(derivedId)}/{kind}");
        request.Headers.Authorization = new("Bearer", AdminToken);
        using var response = await Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>(ct))!;
    }

    public async ValueTask DisposeAsync()
    {
        Http?.Dispose(); Https?.Dispose();
        if (App is not null) await App.DisposeAsync();
        if (System.IO.Directory.Exists(DirectoryPath)) System.IO.Directory.Delete(DirectoryPath, true);
    }
}

[Collection("Seat plans sample")]
public sealed class SeatPlansSampleTests(SeatPlansFixture sample)
{
    [Fact, Trait("Category", "E2E")]
    public async Task Generated_logins_relay_both_vendors_and_allocate_usage_and_deliver_https_policy()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("RUN_ASPIRE_E2E") == "1", "Set RUN_ASPIRE_E2E=1 to start the sample.");
        var ct = TestContext.Current.CancellationToken;
        var account = JsonNode.Parse(File.ReadAllText(Path.Combine(sample.SeatHome("claude-team"), ".claude.json")))!["oauthAccount"]!;
        using var claude = new HttpRequestMessage(HttpMethod.Post, "/anthropic/v1/messages")
        {
            Content = JsonContent.Create(new { model = "claude-sonnet-5-5", max_tokens = 32,
                messages = new[] { new { role = "user", content = "say hi" } },
                metadata = new { user_id = JsonSerializer.Serialize(new { account_uuid = (string)account["accountUuid"]!, session_id = "sample-claude" }) } }),
        };
        claude.Headers.Authorization = new("Bearer", File.ReadAllText(Path.Combine(sample.SeatHome("claude-team"), "token")));
        claude.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        claude.Headers.Add("anthropic-version", "2023-06-01");
        claude.Headers.Add("x-aip-project", "demo-a");
        using var cr = await sample.Http.SendAsync(claude, ct);
        cr.EnsureSuccessStatusCode();
        Assert.Contains("usage", await cr.Content.ReadAsStringAsync(ct));
        var auth = JsonNode.Parse(File.ReadAllText(Path.Combine(sample.SeatHome("chatgpt"), "auth.json")))!;
        using var codex = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/responses")
        {
            Content = JsonContent.Create(new { model = "gpt-emu", input = "say hi", stream = true }),
        };
        codex.Headers.Authorization = new("Bearer", (string)auth["tokens"]!["access_token"]!);
        codex.Headers.Add("chatgpt-account-id", (string)auth["tokens"]!["account_id"]!);
        codex.Headers.Add("session-id", "sample-codex");
        codex.Headers.Add("x-aip-project", "demo-a");
        using var xr = await sample.Https.SendAsync(codex, ct);
        xr.EnsureSuccessStatusCode();
        Assert.Contains("response.completed", await xr.Content.ReadAsStringAsync(ct));
        foreach (var id in new[] { "claude-team", "chatgpt" })
        {
            var calls = await sample.Report(id, "calls", ct);
            Assert.Contains(calls["calls"]!.AsArray(), c => (string?)c!["confidence"] == "verified" && (string?)c["project"] == "demo-a");
            var allocation = await sample.Report(id, "allocation", ct);
            Assert.Contains(allocation["projects"]!.AsArray(), p => (string?)p!["project"] == "demo-a" && (decimal)p["amount"]! > 0);
            Assert.True((bool)(await sample.Report(id, "compliance", ct))["required"]!);
        }
        var bundle = await sample.Https.GetFromJsonAsync<JsonNode>("/codex/config/bundle", ct);
        Assert.Contains("model_reasoning_effort = \"medium\"", (string)bundle!["config_toml"]!["enterprise_managed"]![0]!["contents"]!);
        var requirements = (string)bundle["requirements_toml"]!["enterprise_managed"]![0]!["contents"]!;
        Assert.Contains("allowed_sandbox_modes", requirements);
        Assert.Contains("[otel]", requirements);
        Assert.Contains("${AIP_TELEMETRY_TOKEN}", requirements);
        Assert.DoesNotContain(SeatPlansFixture.CodexToken, requirements);
        Assert.Contains(sample.Https.BaseAddress!.GetLeftPart(UriPartial.Authority), requirements);
    }

    [Theory, Trait("Category", "RealClient")]
    [InlineData("claude", "RUN_CLAUDE_REAL_CLIENT", "claude-team", false)]
    [InlineData("claude", "RUN_CLAUDE_REAL_CLIENT", "claude-team", true)]
    [InlineData("codex", "RUN_CODEX_REAL_CLIENT", "chatgpt", false)]
    public async Task Real_cli_uses_generated_home_and_policy(string executable, string gate, string plan, bool platformKey)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(gate) == "1", $"Set {gate}=1 to run {executable}.");
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        Assert.SkipUnless(path.Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, executable))), $"{executable} is not on PATH.");
        var home = platformKey ? Path.Combine(sample.PlanDir(plan), "key-home") : sample.SeatHome(plan);
        Directory.CreateDirectory(home);
        if (platformKey) File.WriteAllText(Path.Combine(home, ".claude.json"), "{\"hasCompletedOnboarding\":true}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var before = (await sample.Report(plan, "calls", ct))["calls"]!.AsArray().Count;
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = home, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment.Clear();
        start.Environment["PATH"] = path;
        start.Environment["HOME"] = start.Environment["TMPDIR"] = home;
        start.Environment["HTTP_PROXY"] = start.Environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
        if (executable == "claude")
        {
            start.ArgumentList.Add("-p"); start.ArgumentList.Add("say hi");
            start.Environment["CLAUDE_CONFIG_DIR"] = home;
            if (platformKey)
            {
                start.Environment["ANTHROPIC_API_KEY"] = await sample.MintClaudeKey(ct);
                start.ArgumentList.Add("--model"); start.ArgumentList.Add("chat");
            }
            else start.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = File.ReadAllText(Path.Combine(home, "token"));
            var env = JsonNode.Parse(File.ReadAllText(Path.Combine(sample.PlanDir(plan), "server-managed-settings.json")))!["env"]!.AsObject();
            foreach (var (key, value) in env) start.Environment[key] = ((string)value!).Replace("${AIP_TELEMETRY_TOKEN}", SeatPlansFixture.ClaudeToken);
            start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            start.Environment["DISABLE_AUTOUPDATER"] = "1";
            start.Environment["OTEL_LOGS_EXPORT_INTERVAL"] = "1000";
        }
        else
        {
            start.Environment["CODEX_HOME"] = home;
            start.Environment["CODEX_CA_CERTIFICATE"] = Path.Combine(sample.PlanDir(plan), "emulated", "ca.pem");
            // Use automatic ChatGPT bundle discovery through the generated backend URL.
            // config_server is a managed requirement, not a supported user config key.
            var configPath = Path.Combine(home, "config.toml");
            File.WriteAllText(configPath, File.ReadAllText(configPath).Replace("${AIP_TELEMETRY_TOKEN}", SeatPlansFixture.CodexToken));
            foreach (var arg in new[] { "exec", "--skip-git-repo-check", "-m", "gpt-5.1-codex", "say hi" }) start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, $"{executable} exited {process.ExitCode}: {await stderr} {await stdout}");
        var report = await sample.Report(plan, "calls", ct);
        if (platformKey) return;
        Assert.True(report["calls"]!.AsArray().Count > before);
        Assert.Contains(report["calls"]!.AsArray(), c => (string?)c!["confidence"] == "verified" && (int)c["tokens"]!["output"]! > 0);
        if (executable == "codex") Assert.True((await stderr).Contains("medium"), $"Expected managed reasoning effort: {await stderr} {await stdout}");
    }
}
