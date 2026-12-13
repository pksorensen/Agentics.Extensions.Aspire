using Aspire.Hosting.Hetzner.Emulator;

// A thin host. Everything is in the hosting package so the emulator ships as a NuGet
// package as well as an image, the same split Foundry.Emulator uses.

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHetznerEmulator(builder.Configuration);

var app = builder.Build();
app.MapHetznerEmulator();
app.Run();

public partial class Program;
