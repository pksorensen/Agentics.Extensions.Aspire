using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);
var sourceRoot = builder.Configuration["EmulatorSourceRoot"] ?? Path.GetFullPath("../../src", builder.AppHostDirectory);
var live = builder.Configuration.GetValue<bool>("LiveVendors");
var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
{
    o.SourceProject = Path.Combine(sourceRoot, "AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    o.Name = "Tangkraft seat plans";
    // Claude 2.1.353 key users also send the effort beta; the sample opts in explicitly.
    o.AnthropicBetas = ["claude-code-20250219", "interleaved-thinking-2025-05-14",
        "fine-grained-tool-streaming-2025-05-14", "token-efficient-tools-2025-02-19",
        "context-management-2025-06-27", "thinking-token-count-2026-05-13",
        "advanced-tool-use-2025-11-20", "effort-2025-11-24"];
})
.WithDataBoundary("global")
.WithUser("anders.berg@seat.test", "Anders Berg", admin: true)
.WithStorage(PlanStorage.Sqlite)
.WithTelemetry(t => t.Required().Content(TelemetryContent.Reject))
.WithProject("demo-a", repository: "https://git.example.test/tangkraft/demo-a");

void Claude(AnthropicOptions a) => a.SeatPlan(seatPrice: 150);
void ChatGpt(OpenAIOptions o) => o.SeatPlan(30,
    s => s.Policy(x => x.SandboxModes("read-only", "workspace-write").ReasoningEffort("medium")));

if (live)
{
    ai.WithAnthropic(Claude).WithOpenAIOrganization(ChatGpt);
}
else
{
    var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e =>
        e.WithSeat("anders.berg@seat.test", "Anders Berg")
            .FromSource(Path.Combine(sourceRoot, "Anthropic.Emulator/Anthropic.Emulator.csproj")));
    var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e =>
        e.WithSeat("mikkel.lund@seat.test", "Mikkel Lund")
            .FromSource(Path.Combine(sourceRoot, "OpenAIOrganization.Emulator/OpenAIOrganization.Emulator.csproj")));
    ai.WithAnthropic(anthropic, a => { Claude(a); a.Models(m => m.Add("chat", "claude-sonnet-5-5")); })
        .WithOpenAIOrganization(openai, ChatGpt);
}

builder.Build().Run();

public partial class SeatPlansAppHost;
