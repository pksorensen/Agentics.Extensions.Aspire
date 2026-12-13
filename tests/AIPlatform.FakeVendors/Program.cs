namespace AIPlatform.FakeVendors;

/// <summary>One fake as a process. Not called <c>Program</c>: the emulator's tests reference this assembly beside
/// the emulator's own <c>Program</c>.</summary>
public static class FakeVendorHost
{
    // FAKE_VENDOR picks the service (vercel | anthropic | hetzner); FAKE_API_KEY is the one key it accepts; FAKE_ADMIN_KEY
    // guards GET /_fake/requests/last.
    public static int Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);   // the fake sets the service's own Server header
        var app = builder.Build();
        var state = new FakeVendorState
        {
            ApiKey = builder.Configuration["FAKE_API_KEY"] ?? "fake-vendor-key",
            AdminKey = builder.Configuration["FAKE_ADMIN_KEY"] ?? "fake-vendor-admin",
        };
        switch (builder.Configuration["FAKE_VENDOR"])
        {
            case "vercel": FakeVercelApp.Map(app, state); break;
            case "anthropic": FakeAnthropicApp.Map(app, state); break;
            case "hetzner":
                // Both hosts in one: the management API (/v1/inference_tokens) and inference (/v1/chat/completions, …).
                FakeHetznerApp.Map(app, new FakeHetznerState { ApiToken = builder.Configuration["FAKE_ADMIN_KEY"] ?? FakeHetznerState.AdminToken });
                break;
            default: Console.Error.WriteLine("FAKE_VENDOR must be vercel, anthropic or hetzner."); return 2;
        }
        app.Run();
        return 0;
    }
}
