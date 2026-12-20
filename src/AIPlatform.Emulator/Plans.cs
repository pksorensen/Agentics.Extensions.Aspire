using System.Text.Json;

namespace AIPlatform.Emulator;

internal static class Plans
{
    internal const string ClientName = "plan-lane";

    public static void AddPlans(this IServiceCollection services)
    {
        services.AddSingleton<IPlanStore>(sp =>
        {
            var c = sp.GetRequiredService<EmulatorConfig>();
            return c.PlanStorage switch
            {
                "file" => new FilePlanStore(c.DataDir!),
                "sqlite" => new SqlitePlanStore(c.DataDir!),
                _ => throw new InvalidOperationException("planStorage must be file or sqlite."),
            };
        });
        services.AddSingleton<PlanLedger>();
        services.AddHttpClient(ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
            });
    }

    public static void Map(WebApplication app, EmulatorConfig config)
    {
        if (config.Plans.Count == 0) return;
        var profiles = config.Plans.ToDictionary(p => p.Id, p => PlanProfile.Load(config, p));
        var ledger = app.Services.GetRequiredService<PlanLedger>();
        var clients = app.Services.GetRequiredService<IHttpClientFactory>();
        PlanOtlp.Map(app, config, profiles, ledger);
        foreach (var plan in config.Plans.Where(p => p.Profile == "chatgpt-seat" && p.Policy is not null))
        {
            var bundle = Bundle(plan, config.PublicUrl!);
            app.MapGet($"/plans/{plan.Id}/codex/config/bundle", () => Results.Json(bundle));
            // Emulated clients can test policy without writing system requirements.
            // Live lanes continue to relay the vendor's own managed policy unchanged.
            if (plan.Emulated)
                app.MapGet($"/plans/{plan.Id}/backend-api/wham/config/bundle", () => Results.Json(bundle));
        }
        app.Map("/plans/{planId}/{**path}", async (HttpContext context) =>
        {
            var id = (string)context.Request.RouteValues["planId"]!;
            if (!profiles.TryGetValue(id, out var profile)) { context.Response.StatusCode = 404; return; }
            using var client = clients.CreateClient(ClientName);
            await PlanRelay.Send(context, id, profile, ledger, client);
        });

        var api = app.MapGroup("/api/v1/plans");
        api.AddEndpointFilter(async (invocation, next) =>
        {
            var c = invocation.HttpContext;
            var (caller, error) = ControlPlane.Authenticate(c, develop: false);
            if (caller is null) return error;
            if (!caller.IsAdmin) return Problem.Scope(c, "ai.admin");
            return await next(invocation);
        });
        api.MapGet("/", () => Results.Json(config.Plans.Select(p => new
        {
            p.Id, p.Profile, p.Period, p.PricePerSeat, p.Currency, ledger.Snapshot(p.Id).Seats,
        })));
        api.MapGet("/{planId}/calls", (HttpContext c, string planId) =>
        {
            if (!profiles.ContainsKey(planId)) return Problem.NotFound(c, "Unknown plan.");
            var snapshot = ledger.Snapshot(planId);
            var all = snapshot.Calls;
            var diagnostics = all.Where(call => call.Tokens is null).ToArray();
            return Results.Json(new
            {
                calls = all.Where(call => call.Tokens is not null), diagnostics, nonUsageCount = diagnostics.Length,
                snapshot.Telemetry,
                sessions = snapshot.Telemetry.Where(t => t.SessionId is not null).GroupBy(t => t.SessionId)
                    .Select(g => new { sessionId = g.Key, toolCalls = g.Sum(t => t.ToolCalls) }),
            });
        });
        api.MapPut("/sessions/{sessionId}", async (HttpContext c, string sessionId) =>
        {
            string? project;
            try { project = (await JsonSerializer.DeserializeAsync<JsonElement>(c.Request.Body, cancellationToken: c.RequestAborted)).Text("project"); }
            catch (JsonException) { project = null; }
            if (string.IsNullOrWhiteSpace(project)) return Problem.Invalid(c, "A project is required.");
            ledger.Append(new PlanSession(sessionId, project.Trim()));
            return Results.NoContent();
        });
        api.MapGet("/{planId}/allocation", (HttpContext c, string planId) => Report(c, planId, false));
        api.MapGet("/{planId}/compliance", (HttpContext c, string planId) => Report(c, planId, true));

        IResult Report(HttpContext c, string planId, bool compliance)
        {
            var plan = config.Plans.Find(p => p.Id == planId);
            if (plan is null) return Problem.NotFound(c, "Unknown plan.");
            var month = Time.MonthStart(DateTimeOffset.UtcNow);
            if (!Bound(c, "from", month, out var from) || !Bound(c, "to", month.AddMonths(1), out var to) || from >= to)
                return Problem.Invalid(c, "Expected from < to, as ISO dates or timestamps.");
            var snapshot = ledger.Snapshot(planId);
            return Results.Json(compliance ? Compliance(plan, snapshot, from, to) : Allocation(plan, snapshot, from, to));
        }
    }

    private static object Bundle(PlanConfig plan, string origin)
    {
        var policy = plan.Policy!;
        var defaults = policy.ReasoningEffort is { } effort
            ? $"model_reasoning_effort = {JsonSerializer.Serialize(effort)}\n" : "";
        var requirements = policy.SandboxModes is { } modes
            ? $"allowed_sandbox_modes = {JsonSerializer.Serialize(modes)}\n" : "";
        if (plan.Telemetry?.Required == true)
            requirements += Agentics.Plans.CodexTelemetry.Toml(policy.TelemetryOrigin ?? origin);

        object Layer(string contents) => new
        {
            enterprise_managed = contents.Length == 0 ? [] : new[] { new { id = plan.Id, name = plan.Id, contents } },
        };
        return new { config_toml = Layer(defaults), requirements_toml = Layer(requirements) };
    }

    private static bool Bound(HttpContext c, string name, DateTimeOffset fallback, out DateTimeOffset date)
    {
        date = fallback;
        return string.IsNullOrEmpty(c.Request.Query[name]) || Time.TryParse(c.Request.Query[name], out date);
    }

    // Half-open UTC interval. Each month contributes its own fraction of elapsed ticks.
    internal static decimal Periods(DateTimeOffset from, DateTimeOffset to)
    {
        decimal periods = 0;
        for (var month = Time.MonthStart(from); month < to; month = month.AddMonths(1))
        {
            var days = DateTime.DaysInMonth(month.Year, month.Month);
            var length = days * TimeSpan.TicksPerDay;
            periods += (Math.Min(to.Ticks, month.Ticks + length) - Math.Max(from.Ticks, month.Ticks)) / (decimal)length;
            if (month.Ticks + length >= to.Ticks) break;
        }
        return periods;
    }

    private static object Compliance(PlanConfig plan, PlanSnapshot snapshot, DateTimeOffset from, DateTimeOffset to)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-(plan.Telemetry?.GraceSeconds ?? 60));
        var required = plan.Telemetry?.Required == true;
        var findings = snapshot.Calls.Where(c => c.At >= from && c.At < to && c.Tokens is not null &&
                (c.Source == "telemetry" || (!c.Joined && c.At <= cutoff)))
            .GroupBy(c => new { c.PrincipalId, c.SessionId, reason = c.Source == "telemetry" ? "bypassed-lane" : "missing-telemetry" })
            .Select(g => new
            {
                g.Key.PrincipalId, g.Key.SessionId, g.Key.reason, count = g.Count(),
                first = g.Min(c => c.At), last = g.Max(c => c.At),
            }).ToArray();
        return new
        {
            plan = plan.Id, from, to, required, findings,
            violations = findings.Where(f => required && f.reason == "missing-telemetry"),
        };
    }

    private sealed record ProjectAllocation(string Project, decimal WeightedTokens, decimal Share, decimal Amount);

    private static object Allocation(PlanConfig plan, PlanSnapshot snapshot, DateTimeOffset from, DateTimeOffset to)
    {
        var price = plan.PricePerSeat * Periods(from, to);
        var usage = snapshot.Calls.Where(c => c.At >= from && c.At < to && c.Tokens is not null && c.Confidence != "invalid"
                && (c.Source != "telemetry" || plan.Telemetry?.IncludeInAllocation != false))
            .ToLookup(c => c.PrincipalId);
        var seats = snapshot.Seats.Select(seat =>
        {
            var weights = usage[seat.PrincipalId].GroupBy(c => c.Project)
                .ToDictionary(g => g.Key, g => g.Sum(c => c.WeightedTokens));
            var total = weights.Values.Sum();
            if (total == 0) weights["unattributed"] = 0;
            var projects = new List<ProjectAllocation>();
            decimal shares = 0, amounts = 0;
            // Put any decimal remainder on the largest share so the sums stay exact.
            foreach (var (project, weight) in weights.OrderBy(pair => pair.Value))
            {
                var last = projects.Count == weights.Count - 1;
                var share = last ? 1 - shares : total == 0 ? 0 : weight / total;
                var amount = last ? price - amounts : price * share;
                projects.Add(new(project, weight, share, amount));
                shares += share;
                amounts += amount;
            }
            var sources = usage[seat.PrincipalId].GroupBy(c => c.Source)
                .Select(g => new { source = g.Key, weightedTokens = g.Sum(c => c.WeightedTokens) });
            return new { seat.PrincipalId, seat.Email, weightedTokens = total, projects, sources };
        }).ToArray();
        var projects = seats.SelectMany(s => s.projects).GroupBy(p => p.Project).Select(g => new
        {
            project = g.Key, weightedTokens = g.Sum(p => p.WeightedTokens), amount = g.Sum(p => p.Amount),
        });
        return new { plan = plan.Id, from, to, plan.Currency, plan.PricePerSeat, proratedPricePerSeat = price, seats, projects };
    }
}
