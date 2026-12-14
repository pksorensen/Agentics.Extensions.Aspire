using Aspire.Hosting.VercelAIGateway.Emulator;

// A thin host. Everything is in the hosting package so the emulator ships as a NuGet
// package as well as an image, the same split Hetzner.Emulator and Foundry.Emulator use.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddVercelAIGatewayEmulator(builder.Configuration);

var app = builder.Build();
app.MapVercelAIGatewayEmulator();
app.Run();

public partial class Program;
