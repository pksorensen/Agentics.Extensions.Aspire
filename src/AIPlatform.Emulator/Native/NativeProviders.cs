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
        ;

    public static IServiceCollection AddNativeProvider<T>(this IServiceCollection services) where T : class, INativeKeyProvider =>
        services.AddSingleton<INativeKeyProvider, T>();
}
