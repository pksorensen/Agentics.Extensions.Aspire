namespace AIPlatform.FakeGateway;

/// <summary>The gateway as a process. Not called <c>Program</c>: the emulator's tests reference this assembly
/// beside the emulator's own <c>Program</c>.</summary>
public static class FakeGatewayHost
{
    // FAKEGW_ADMIN_KEY guards /admin; FAKEGW_SHARED_KEY, when set, is one key that reaches every model (mode A).
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var app = builder.Build();
        FakeGatewayApp.Map(app, new FakeGatewayState
        {
            AdminKey = builder.Configuration["FAKEGW_ADMIN_KEY"] ?? "fake-gateway-admin",
            SharedKey = builder.Configuration["FAKEGW_SHARED_KEY"],
        });
        app.Run();
    }
}
