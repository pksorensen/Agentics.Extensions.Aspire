using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);
var sourceRoot = builder.Configuration["EmulatorSourceRoot"] ?? Path.GetFullPath("../../src", builder.AppHostDirectory);
var live = builder.Configuration.GetValue<bool>("LiveVendors");
var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
{
    o.SourceProject = Path.Combine(sourceRoot, "AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    o.Name = "Tangkraft seat plans";
})
.WithUser("anders.berg@seat.test", "Anders Berg", admin: true)
.WithPlanStorage(PlanStorage.Sqlite)
.WithPlanTelemetry(t => t.Required().Content(TelemetryContent.Reject));

const string repo = "https://git.example.test/tangkraft/demo-a";
void Claude(AnthropicOptions a) => a.Plans(p =>
{
    var plan = p.ClaudeTeam("claude-team", seatPrice: 150m, currency: "USD").Project("demo-a", repo);
    if (!live) plan.Seat("anders.berg@seat.test", "Anders Berg", premium: true);
});

void ChatGpt(OpenAIOptions o) => o.Plans(p =>
{
    var plan = p.ChatGptBusiness("chatgpt", seatPrice: 30m).Project("demo-a", repo)
        .Policy(x => x.SandboxModes("read-only", "workspace-write").ReasoningEffort("medium"));
    if (!live) plan.Seat("mikkel.lund@seat.test", "Mikkel Lund");
});

if (live)
{
    ai.WithAnthropic(Claude).WithOpenAIOrganization(ChatGpt);
}
else
{
    var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e =>
        e.FromSource(Path.Combine(sourceRoot, "Anthropic.Emulator/Anthropic.Emulator.csproj")));
    var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e =>
        e.FromSource(Path.Combine(sourceRoot, "OpenAIOrganization.Emulator/OpenAIOrganization.Emulator.csproj")));
    ai.WithAnthropic(anthropic, Claude).WithOpenAIOrganization(openai, ChatGpt);
}

builder.Build().Run();

public partial class SeatPlansAppHost;
