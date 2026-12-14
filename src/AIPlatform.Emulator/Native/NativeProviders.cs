namespace AIPlatform.Emulator.Native;

/// <summary>The native-key providers this platform knows. One line per provider; the class lives in its own file.</summary>
public static class NativeProviders
{
    public static IServiceCollection AddNativeProviders(this IServiceCollection services) => services
        .AddNativeProvider<NoneProvider>()
        .AddNativeProvider<FakeGatewayProvider>()
        .AddNativeProvider<LiteLlmProvider>()
        .AddNativeProvider<OpenAIProvider>()
        .AddNativeProvider<AzureApimProvider>()
        .AddNativeProvider<AnthropicProvider>()
        .AddNativeProvider<HetznerProvider>()
        .AddNativeProvider<ScalewayProvider>()
        .AddVercelProvider()
        ;

    /// <summary>Vercel also checks its catalogue at start, before the platform answers anything.</summary>
    private static IServiceCollection AddVercelProvider(this IServiceCollection services)
    {
        services.AddSingleton<VercelProvider>();
        services.AddSingleton<INativeKeyProvider>(sp => sp.GetRequiredService<VercelProvider>());
        return services.AddHostedService(sp => sp.GetRequiredService<VercelProvider>());
    }

    public static IServiceCollection AddNativeProvider<T>(this IServiceCollection services) where T : class, INativeKeyProvider =>
        services.AddSingleton<INativeKeyProvider, T>();
}
