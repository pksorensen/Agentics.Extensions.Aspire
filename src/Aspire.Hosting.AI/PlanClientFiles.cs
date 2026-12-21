using System.Net.Http.Json;
using System.Text.Json;
using Agentics.Plans;

namespace Aspire.Hosting;

internal sealed class PlanClientFiles(AIGatewayResource ai, string appHostDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _generation = new(1);

    internal async Task GenerateAsync(CancellationToken ct)
    {
        await _generation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
            foreach (var plan in ai.Plans)
            {
                var origin = plan.IsClaude
                    ? ai.FixedPlatformUrl ?? (await ai.Endpoint.GetValueAsync(ct).ConfigureAwait(false))!
                    : await AIPlanExtensions.HttpsOriginAsync(ai, ct).ConfigureAwait(false);
                var dir = Path.Combine(appHostDirectory, ".local", "clients", plan.Id);
                var vendor = plan.Vendor;
                var ca = !plan.IsClaude && ai.Options?.PublicUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) != true
                    ? Path.Combine(ai.EmulatorDataDir!, "plan-ca.pem") : null;
                WriteTemplates(plan, dir, origin.TrimEnd('/'), ca);
                if (vendor is null) continue;
                var root = await vendor.GetValueAsync(ct).ConfigureAwait(false);
                if (!plan.IsClaude)
                {
                    var policy = plan.PolicyOptions;
                    var defaults = policy.Effort is null ? "" : $"model_reasoning_effort = {JsonSerializer.Serialize(policy.Effort)}\n";
                    var requirements = policy.Modes is null ? "" : $"allowed_sandbox_modes = {JsonSerializer.Serialize(policy.Modes)}\n";
                    if (ai.PlanTelemetry?.IsRequired == true) requirements += CodexTelemetry.Toml(origin);
                    object Layer(string contents) => new { enterprise_managed = new[] { new { id = "platform", name = "Platform", contents } } };
                    using var bundleResponse = await client.PutAsJsonAsync($"{root}/_emulator/config/bundle",
                        new { config_toml = Layer(defaults), requirements_toml = Layer(requirements) }, ct).ConfigureAwait(false);
                    bundleResponse.EnsureSuccessStatusCode();
                }
                var seats = await client.GetFromJsonAsync<JsonElement>($"{root}/_emulator/seats", ct).ConfigureAwait(false);
                foreach (var seat in seats.EnumerateArray())
                {
                    using var response = await client.PostAsync($"{root}/_emulator/seats/{Uri.EscapeDataString(seat.GetProperty(plan.IsClaude ? "accountUuid" : "userId").GetString()!)}/token",
                        null, ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    var login = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                    var home = Path.Combine(dir, "emulated", seat.GetProperty("email").GetString()!);
                    if (plan.IsClaude)
                    {
                        Write(home, ".claude.json", JsonSerializer.Serialize(new { oauthAccount = login.GetProperty("oauthAccount") }, Json));
                        Write(home, "token", login.GetProperty("accessToken").GetString()!);
                    }
                    else
                    {
                        Write(home, "auth.json", login.GetRawText());
                        Write(home, "config.toml", File.ReadAllText(Path.Combine(dir, "config.toml")));
                    }
                }
            }
        }
        finally { _generation.Release(); }
    }

    internal static void WriteTemplates(SeatPlanBuilder plan, string dir, string origin, string? ca)
    {
        var lane = origin + (plan.IsClaude ? "/anthropic" : "/openai/v1");
        var telemetry = $"{origin}/otlp";
        string instructions;
        if (plan.IsClaude)
        {
            var env = new Dictionary<string, string>
            {
                ["ANTHROPIC_BASE_URL"] = lane,
                ["CLAUDE_CODE_ENABLE_TELEMETRY"] = "1",
                ["OTEL_LOGS_EXPORTER"] = "otlp",
                ["OTEL_METRICS_EXPORTER"] = "otlp",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = telemetry,
                ["OTEL_EXPORTER_OTLP_HEADERS"] = "Authorization=Bearer ${AIP_TELEMETRY_TOKEN}",
                ["OTEL_METRICS_INCLUDE_REPOSITORY"] = "true",
            };
            Write(dir, "server-managed-settings.json", JsonSerializer.Serialize(new { env }, Json));
            Write(dir, "managed-settings.json", JsonSerializer.Serialize(new
            {
                allowedProviders = new[] { "customEndpoint" }, forceRemoteSettingsRefresh = true, env,
            }, Json));
            instructions = """
                Upload `server-managed-settings.json` in claude.ai admin › Managed settings.
                Deploy `managed-settings.json` by MDM to the following directory for device enforcement.

                - macOS uses `/Library/Application Support/ClaudeCode/`
                - Linux uses `/etc/claude-code/`
                - Windows uses `C:\Program Files\ClaudeCode\`

                For an emulated seat set CLAUDE_CONFIG_DIR to its emulated/<email> directory,
                set CLAUDE_CODE_OAUTH_TOKEN from its token file and export the server settings env.
                """;
        }
        else
        {
            var backend = "https://chatgpt.com/backend-api";
            if (plan.Vendor is not null) backend = origin + "/openai/backend-api";
            var caPath = ca is null ? null : Path.Combine(dir, plan.Vendor is null ? "" : "emulated", "ca.pem");
            if (caPath is not null) Write(Path.GetDirectoryName(caPath)!, "ca.pem", File.ReadAllText(ca!));
            var otel = CodexTelemetry.Toml(origin, caPath);
            Write(dir, "requirements.toml", $$"""
                model_provider = "seat"

                [model_providers.seat]
                name = "OpenAI"
                base_url = {{JsonSerializer.Serialize(lane)}}
                requires_openai_auth = true
                supports_websockets = false

                [config_server]
                base_url = {{JsonSerializer.Serialize(origin)}}

                {{otel}}
                """);
            Write(dir, "config.toml", $$"""
                chatgpt_base_url = {{JsonSerializer.Serialize(backend + "/")}}
                model_provider = "seat"
                [model_providers.seat]
                name = "OpenAI"
                base_url = {{JsonSerializer.Serialize(lane)}}
                requires_openai_auth = true
                supports_websockets = false


                {{otel}}
                """);
            instructions = """
                Deploy `requirements.toml` to `/etc/codex/requirements.toml` by MDM to pin the provider
                and enroll in the HTTPS policy server. Use `config.toml` in CODEX_HOME for user-level testing.
                Emulated ChatGPT logins discover a copy of the platform bundle at the vendor emulator through chatgpt_base_url.
                For an emulated seat set CODEX_HOME to its emulated/<email> directory with auth.json.
                Set CODEX_CA_CERTIFICATE to the generated ca.pem when using the local HTTPS listener.
                The local CA changes on restart. Never distribute it as a production trust root.
                """;
        }
        Write(dir, "README.md", $$"""
            # {{plan.Id}}

            {{instructions}}

            Replace `${AIP_TELEMETRY_TOKEN}` with the value of `{{plan.Token!.Name}}` from the secret store
            in a private deployment copy. The placeholder is literal. Do not commit credentials.
            Only use a trusted platform origin. It receives the seat bearer.
            Regeneration replaces local emulated logins and rotates their tokens.
            """);
    }

    private static void Write(string directory, string name, string text)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(temp, options)) writer.Write(text);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
