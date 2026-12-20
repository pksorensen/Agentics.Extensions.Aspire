using System.Diagnostics;
using System.Text.Json;

namespace Anthropic.Emulator.Tests;

public sealed class ClaudeClientTests
{
    [Fact, Trait("Category", "RealClient")]
    public async Task Claude_code_sends_the_seeded_account_over_oauth_offline()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("RUN_CLAUDE_REAL_CLIENT") == "1", "Set RUN_CLAUDE_REAL_CLIENT=1 to run Claude Code.");
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var executable = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        Assert.SkipUnless(path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, executable))), "claude is not on PATH.");

        using var emu = new Emulator(realPort: true);
        var (response, credentials) = await emu.SendJson(Emulator.Request(HttpMethod.Post, "/_emulator/seats",
            new { email = "pilot@seat.test", displayName = "Test Pilot", seatTier = "premium" }));
        response.EnsureSuccessStatusCode();
        var account = credentials["oauthAccount"]!;
        var home = Path.Combine(AppContext.BaseDirectory, "claude-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            await File.WriteAllTextAsync(Path.Combine(home, ".claude.json"), JsonSerializer.Serialize(new { oauthAccount = account }), ct);
            var start = new ProcessStartInfo(executable)
            {
                ArgumentList = { "-p", "say hi" },
                WorkingDirectory = home,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // Do not inherit credentials, a parent Claude session or alternate provider settings.
            start.Environment.Clear();
            start.Environment["PATH"] = path;
            start.Environment["HOME"] = start.Environment["TMPDIR"] = start.Environment["CLAUDE_CONFIG_DIR"] = home;
            start.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = (string)credentials["accessToken"]!;
            start.Environment["ANTHROPIC_BASE_URL"] = emu.Client.BaseAddress!.GetLeftPart(UriPartial.Authority);
            start.Environment["HTTPS_PROXY"] = start.Environment["HTTP_PROXY"] = "http://127.0.0.1:9";
            start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
            start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            try { await process.WaitForExitAsync(ct); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.True(process.ExitCode == 0, $"claude exited {process.ExitCode}: {await stderr} {await stdout}");
            var id = (string)account["accountUuid"]!;
            Assert.Contains(emu.State.SeatCalls, c => c.Status == 200 && c.OutputTokens > 0 &&
                c.AccountUuid.ToString() == id && c.Metadata?.AccountUuid == id && !c.AccountMismatch);
        }
        finally { Directory.Delete(home, recursive: true); }
    }
}
