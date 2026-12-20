using System.Security.Cryptography;
using System.Text;
using Aspire.Hosting.AI;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.OpenAIOrganization.Emulator;

namespace Aspire.Hosting;

public static class AIPlanExtensions
{
    public static IResourceBuilder<AIGatewayResource> WithPlanStorage(this IResourceBuilder<AIGatewayResource> gateway,
        PlanStorage storage)
    {
        gateway.Resource.PlanStorage = storage;
        return gateway;
    }

    public static IResourceBuilder<AIGatewayResource> WithPlanTelemetry(this IResourceBuilder<AIGatewayResource> gateway,
        Action<PlanTelemetryBuilder> configure)
    {
        configure(gateway.Resource.PlanTelemetry ??= new());
        return gateway;
    }

    internal static void AddPlans(this IResourceBuilder<AIGatewayResource> gateway, List<SeatPlanBuilder> plans,
        IResource? organization)
    {
        var ai = gateway.Resource;
        var app = gateway.ApplicationBuilder;
        var runner = app.CreateResourceBuilder(ai.Emulator ?? throw new InvalidOperationException("Call RunAsEmulator before Plans."));
        foreach (var plan in plans)
        {
            if (ai.Plans.Any(p => p.Id == plan.Id))
                throw new DistributedApplicationException($"Duplicate plan '{plan.Id}'.");
            plan.Organization = organization;
            if (ai.Plans.Count == 0 && app.ExecutionContext.IsRunMode)
            {
                var files = new PlanClientFiles(ai, app.AppHostDirectory);
                runner.OnResourceReady((_, _, ct) => files.GenerateAsync(ct));
                gateway.WithCommand("generate-client-files", "Generate client files", async context =>
                {
                    await files.GenerateAsync(context.CancellationToken).ConfigureAwait(false);
                    return CommandResults.Success();
                });
            }
            if (!plan.IsClaude && ai.Plans.All(p => p.IsClaude))
            {
                if (runner.Resource is ContainerResource container)
                {
                    app.CreateResourceBuilder(container).WithHttpsEndpoint(targetPort: 8443)
                        .WithEnvironment("ASPNETCORE_URLS", "http://+:8080;https://+:8443");
                }
                else runner.WithHttpsEndpoint(isProxied: false);
            }
            plan.Token ??= app.AddParameter($"{ai.Name}-{plan.Id}-telemetry",
                new GenerateParameterDefault { MinLength = 40, Special = false }, secret: true, persist: false).Resource;
            ai.Plans.Add(plan);
            // Defer until the entire AppHost has been declared. RunAsEmulator may follow WithAnthropic etc.
            app.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
            {
                if (plan.Vendor is { } vendor)
                {
                    if (ai.Plans.Count(p => p.Organization == organization) > 1)
                        throw new DistributedApplicationException("Each vendor emulator hosts one subscription. Use a separate resource per plan.");
                    Seed(plan);
                    AIGatewayHostingExtensions.AddWait(runner.Resource, app, vendor.Resource);
                }
                return Task.CompletedTask;
            });
        }
    }

    private static void Seed(SeatPlanBuilder plan)
    {
        if (plan.Organization is AnthropicOrganizationResource { Emulator: { } anthropic })
            anthropic.Settings.WithSeatPlan(new AnthropicSeatPlan(plan.Type, Seats: plan.Seats.Select(s =>
                new AnthropicSeatSeed(s.Email, s.Name, s.Premium ? "premium" : "standard", Guid.Parse(s.PrincipalId))).ToArray()));
        if (plan.Organization is OpenAIOrganizationResource { Emulator: { } openai })
            openai.Settings.WithSeatPlan(new OpenAISeatPlan(plan.Type, Seats: plan.Seats.Select(s =>
                new OpenAISeatSeed(s.Email, s.Name, s.PrincipalId)).ToArray()));
    }

    internal static async Task<IReadOnlyList<AIPlatformPlan>?> ConfigAsync(AIGatewayResource ai,
        List<(string Token, object Value)> tokens, CancellationToken ct)
    {
        if (ai.Plans.Count == 0) return null;
        var result = new List<AIPlatformPlan>();
        var telemetry = ai.PlanTelemetry ?? new();
        foreach (var plan in ai.Plans)
        {
            var upstream = plan.IsClaude ? AIGatewayAnthropicExtensions.DefaultOrigin : "https://chatgpt.com";
            if (plan.Vendor is { } vendor)
            {
                upstream = $"__AIP_PLAN_{result.Count}__";
                tokens.Add((upstream, vendor));
            }
            var token = await plan.Token!.GetValueAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token)) throw new DistributedApplicationException($"Missing {plan.Token.Name}.");
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            var source = new AIPlanSource(plan.Id, [plan.IsClaude ? "claude-code" : "codex"], hash);
            var policy = plan.PolicyOptions;
            result.Add(new(plan.Id, plan.Profile, upstream, plan.Price, plan.Currency,
                plan.Seats.Select(s => new AIPlatformSeat(s.PrincipalId, s.Email)).ToArray(), plan.Vendor is not null,
                new([source], telemetry.IsRequired, telemetry.Treatment == TelemetryContent.Allow ? "allow" : "reject", plan.Repositories),
                plan.IsClaude ? null : new(policy.Modes, policy.Effort,
                    telemetry.IsRequired ? await HttpsOriginAsync(ai, ct).ConfigureAwait(false) : null)));
        }
        return result;
    }

    internal static async Task<string> HttpsOriginAsync(AIGatewayResource ai, CancellationToken ct) =>
        ai.Options?.PublicUrl is { } url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? url.TrimEnd('/') : (await new EndpointReference(ai.Emulator!, "https").GetValueAsync(ct).ConfigureAwait(false))!;
}
