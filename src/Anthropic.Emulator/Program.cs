using Aspire.Hosting.AnthropicOrganization.Emulator;

// A thin host. Everything is in the hosting package so the emulator ships as a NuGet
// package as well as an image, the same split Hetzner.Emulator and Foundry.Emulator use.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAnthropicEmulator(builder.Configuration);

var app = builder.Build();
app.MapAnthropicEmulator();
app.Run();

public partial class Program;
