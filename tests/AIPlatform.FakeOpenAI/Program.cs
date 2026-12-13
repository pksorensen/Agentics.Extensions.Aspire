namespace AIPlatform.FakeOpenAI;

/// <summary>The fake as a process. Not called <c>Program</c>: the emulator's tests reference this assembly
/// beside the emulator's own <c>Program</c>.</summary>
public static class FakeOpenAIHost
{
    // FAKEOPENAI_ADMIN_KEY guards /v1/organization. FAKEOPENAI_SHARED_KEY, when set, is one project key that is
    // not tied to a service account (mode A: one platform key).
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var app = builder.Build();
        FakeOpenAIApp.Map(app, new FakeOpenAIState
        {
            AdminKey = builder.Configuration["FAKEOPENAI_ADMIN_KEY"] ?? "sk-admin-fake",
            SharedKey = builder.Configuration["FAKEOPENAI_SHARED_KEY"],
        });
        app.Run();
    }
}
