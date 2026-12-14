using Aspire.Hosting.OpenAIOrganization.Emulator;

// A thin host. Everything is in the hosting package so the emulator ships as a NuGet
// package as well as an image, the same split Hetzner.Emulator uses.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenAIOrganizationEmulator(builder.Configuration);

var app = builder.Build();
app.MapOpenAIOrganizationEmulator();
app.Run();

public partial class Program;
