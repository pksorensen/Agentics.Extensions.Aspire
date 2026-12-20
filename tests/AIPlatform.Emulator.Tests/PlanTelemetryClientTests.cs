using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

public sealed partial class PlanLaneTests
{
    private readonly string _sourceToken = Ids.Random(32);
    private const string Repository = "https://git.example.test/team/demo";

    private PlanTelemetryConfig Settings(string profile = "claude-code", string? content = null) =>
        new([new("test-ingest", [profile], Ids.Sha256Hex(_sourceToken), content)], Required: true, GraceSeconds: 0,
            Repositories: new() { ["https://GIT.example.test/team/demo.git"] = "demo-a" });

    [Theory, Trait("Category", "RealClient")]
    [InlineData("http/protobuf")]
    [InlineData("http/json")]
    public Task Claude_joins_by_request_id_and_attributes_the_repository(string protocol) => RunClaude(protocol);

    private async Task ConfigureClaudeTelemetry(ProcessStartInfo start, HttpClient client, string protocol, CancellationToken ct)
    {
        var repo = Directory.CreateDirectory(Path.Combine(start.WorkingDirectory, "repo"));
        start.WorkingDirectory = repo.FullName;
        foreach (var args in new[] { "init -q", $"remote add origin {Repository}.git" })
        {
            using var git = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = repo.FullName })!;
            await git.WaitForExitAsync(ct);
            Assert.Equal(0, git.ExitCode);
        }
        start.Environment["CLAUDE_CODE_ENABLE_TELEMETRY"] = "1";
        start.Environment["OTEL_LOGS_EXPORTER"] = "otlp";
        start.Environment["OTEL_METRICS_EXPORTER"] = "none";
        start.Environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = protocol;
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = new Uri(client.BaseAddress!, "/plans/telemetry").ToString();
        start.Environment["OTEL_EXPORTER_OTLP_HEADERS"] = $"Authorization=Bearer {_sourceToken}";
        start.Environment["OTEL_LOGS_EXPORT_INTERVAL"] = "1000";
        start.Environment["OTEL_METRICS_INCLUDE_REPOSITORY"] = "true";
        start.Environment["DISABLE_AUTOUPDATER"] = "1";
    }

    [Fact, Trait("Category", "RealClient")]
    public async Task Codex_exports_completion_over_https()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("RUN_CODEX_REAL_CLIENT") == "1", "Set RUN_CODEX_REAL_CLIENT=1 to run Codex.");
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var executable = OperatingSystem.IsWindows() ? "codex.exe" : "codex";
        Assert.SkipUnless(path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, executable))), "codex is not on PATH.");

        using var ca = CreateCa();
        using var leaf = CreateLeaf(ca);
        using var vendor = await StartVendor(messages: false);
        var auth = await Seat(vendor);
        using var platform = StartPlatform(messages: false, verify: true, telemetry: Settings("codex"), certificate: leaf);
        using var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => leaf.Equals(cert),
        }) { BaseAddress = platform.BaseAddress };
        Assert.Equal("https", client.BaseAddress!.Scheme);
        var home = Directory.CreateDirectory(Path.Combine(_dir, "codex")).FullName;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var caPath = Path.Combine(home, "ca.pem");
        await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem(), ct);
        await File.WriteAllTextAsync(Path.Combine(home, "auth.json"), auth.ToJsonString(), ct);
        var backend = new Uri(client.BaseAddress!, "/plans/team/backend-api/");
        var endpoint = new Uri(client.BaseAddress!, "/plans/telemetry/v1/logs");
        await File.WriteAllTextAsync(Path.Combine(home, "config.toml"), $$"""
            model = "gpt-emu"
            [otel]
            metrics_exporter = "none"
            [otel.exporter.otlp-http]
            endpoint = "{{endpoint}}"
            protocol = "binary"
            headers = { Authorization = "Bearer {{_sourceToken}}" }
            tls = { ca-certificate = {{JsonSerializer.Serialize(caPath)}} }
            """, ct);
        var start = new ProcessStartInfo(executable)
        {
            ArgumentList =
            {
                "exec", "--skip-git-repo-check", "-c", $"chatgpt_base_url=\"{backend}\"",
                "-c", $"openai_base_url=\"{backend}codex\"", "-c", "model_providers.openai.supports_websockets=false", "say hi",
            },
            WorkingDirectory = home, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment.Clear();
        start.Environment["PATH"] = path;
        start.Environment["HOME"] = start.Environment["TMPDIR"] = start.Environment["CODEX_HOME"] = home;
        start.Environment["CODEX_CA_CERTIFICATE"] = caPath;
        start.Environment["HTTPS_PROXY"] = start.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
        start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, $"codex exited {process.ExitCode}: {await stderr} {await stdout}");
        Assert.Contains("Emulated gpt-emu", await stdout);
        var report = await Inspect(client);
        var lane = Assert.Single(report["calls"]!.AsArray(), c => (string?)c!["source"] == "lane")!;
        var completed = Assert.Single(report["telemetry"]!.AsArray(), t => t!["tokens"] is not null)!;
        Assert.Equal("codex", (string?)completed["profile"]);
        Assert.Equal("joined", (string?)completed["disposition"]);
        Assert.Single(report["calls"]!.AsArray());
        Assert.Equal((string?)lane["sessionId"], (string?)completed["sessionId"]);
        Assert.Equal("pilot@seat.test", (string?)completed["principal"]!["email"]);
        Assert.True((int)completed["tokens"]!["output"]! > 0);
    }

    private static X509Certificate2 CreateCa()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Codex test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
    }

    private static X509Certificate2 CreateLeaf(X509Certificate2 ca)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var leaf = request.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return leaf.CopyWithPrivateKey(key);
    }
}
