using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenAIOrganization.Emulator.Tests;

public sealed class CodexClientTests
{
    [Fact, Trait("Category", "RealClient")]
    public async Task Codex_exec_uses_the_seat_over_https_offline() => Assert.Equal(1, await Run("enterprise"));

    [Theory, Trait("Category", "RealClient")]
    [InlineData("business", 1)]
    [InlineData("team", 0)]
    public async Task Codex_fetches_the_managed_bundle_by_plan(string plan, int expected) =>
        Assert.Equal(expected, await Run(plan));

    private static async Task<int> Run(string plan)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("RUN_CODEX_REAL_CLIENT") == "1", "Set RUN_CODEX_REAL_CLIENT=1 to run Codex.");
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var executable = OperatingSystem.IsWindows() ? "codex.exe" : "codex";
        Assert.SkipUnless(path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, executable))), "codex is not on PATH.");

        using var ca = CreateCa();
        using var leaf = CreateLeaf(ca);
        using var emu = new Emulator(seatPlan: new(plan), leaf: leaf);
        var (response, auth) = await emu.SendJson(Emulator.Post("/_emulator/seats",
            new { email = "pilot@seat.test", name = "Test Pilot", userId = "user-pilot" }));
        response.EnsureSuccessStatusCode();
        var home = Path.Combine(AppContext.BaseDirectory, "codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var caPath = Path.Combine(home, "ca.pem");
            await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem(), ct);
            await File.WriteAllTextAsync(Path.Combine(home, "auth.json"), auth.ToJsonString(), ct);
            await File.WriteAllTextAsync(Path.Combine(home, "config.toml"), "model = \"gpt-emu\"\n", ct);
            var backend = new Uri(emu.Client.BaseAddress!, "/backend-api/");
            var start = new ProcessStartInfo(executable)
            {
                ArgumentList =
                {
                    "exec", "--skip-git-repo-check", "-c", $"chatgpt_base_url=\"{backend}\"",
                    "-c", $"openai_base_url=\"{backend}codex\"", "-c", "model_providers.openai.supports_websockets=false", "say hi",
                },
                WorkingDirectory = home,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // Isolate both credentials and traffic from the developer's Codex session.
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
            Assert.Contains(emu.State.SeatCalls, c => c.UserId == "user-pilot" && c.Model == "gpt-emu" &&
                c.Status == 200 && c.OutputTokens > 0 && !string.IsNullOrEmpty(c.ClientRequestId) &&
                !string.IsNullOrEmpty(c.SessionId ?? c.ConversationId ?? c.ThreadId));
            return emu.State.BundleFetches;
        }
        finally { Directory.Delete(home, recursive: true); }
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
