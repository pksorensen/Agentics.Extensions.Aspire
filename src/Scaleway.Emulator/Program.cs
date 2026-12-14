using Aspire.Hosting.Scaleway.Emulator;

// A thin host. Everything is in the hosting package so the emulator ships as a NuGet
// package as well as an image, the same split Hetzner.Emulator and VercelAIGateway.Emulator use.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddScalewayEmulator(builder.Configuration);

var app = builder.Build();
app.MapScalewayEmulator();
app.Run();

public partial class Program;
