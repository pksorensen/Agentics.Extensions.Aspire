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
        var codex = config.Plans.SingleOrDefault(p => p.Profile == "chatgpt-seat" && p.Policy is not null);
        if (codex is not null)
            app.MapGet("/codex/config/bundle", () => Results.Json(Bundle(codex, config.PublicUrl!)));
        // Classify credentials before the existing §9 endpoints, including models and vendor extensions.
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "";
            var vendor = path.StartsWith("/anthropic/", StringComparison.Ordinal) ? "anthropic-seat"
                : path.StartsWith("/openai/", StringComparison.Ordinal) ? "chatgpt-seat" : null;
            var auth = context.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : "";
            // Platform keys (any header §9.2 accepts) and requests without a credential keep the §9 pipeline and its errors.
            if (vendor is null || DataPlane.Presented(context) is not { } presented
                || presented.Value.StartsWith(config.KeyPrefix, StringComparison.Ordinal))
            { await next(context); return; }
            var seat = vendor == "anthropic-seat"
                ? token.StartsWith("sk-ant-oat01-", StringComparison.Ordinal) ||
                    (token.Length > 0 && context.Request.Headers["anthropic-beta"].ToString().Contains("oauth-", StringComparison.Ordinal))
                : ChatGptCredential(token, context.Request.Headers["chatgpt-account-id"]);
            var plan = config.Plans.SingleOrDefault(p => p.Profile == vendor);
            if (!seat || plan is null)
            {
                await DataPlane.Invalid(context, vendor == "anthropic-seat" ? DataPlane.Anthropic : "openai.responses").ExecuteAsync(context);
                return;
            }
            using var client = clients.CreateClient(ClientName);
            await PlanRelay.Send(context, plan.Id, profiles[plan.Id], ledger, client);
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
        api.MapGet("/", () => Results.Json(ledger.ObservedPlans().Select(id =>
        {
            var p = ledger.Settings(id)!;
            var snapshot = ledger.Snapshot(id);
            var seen = snapshot.Calls.Select(c => c.At).Concat(snapshot.Telemetry.Select(t => t.At)).ToArray();
            return new { id, p.Profile, p.Period, p.PricePerSeat, p.Currency, snapshot.Seats,
                organization = snapshot.Calls.FirstOrDefault()?.Workspace ?? snapshot.Telemetry.FirstOrDefault()?.Workspace,
                planType = snapshot.Calls.FirstOrDefault()?.PlanType,
                firstSeen = seen.Min(), lastSeen = seen.Max() };
        })));
        api.MapGet("/{planId}/seats", (HttpContext c, string planId) =>
            !ledger.ObservedPlans().Contains(planId) ? Problem.NotFound(c, "Unknown plan.") : Results.Json(ledger.Snapshot(planId).Seats));
        api.MapGet("/{planId}/calls", (HttpContext c, string planId) =>
        {
            if (!ledger.ObservedPlans().Contains(planId)) return Problem.NotFound(c, "Unknown plan.");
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
            var plan = ledger.Settings(planId);
            if (plan is null || !ledger.ObservedPlans().Contains(planId)) return Problem.NotFound(c, "Unknown plan.");
            var month = Time.MonthStart(DateTimeOffset.UtcNow);
            if (!Bound(c, "from", month, out var from) || !Bound(c, "to", month.AddMonths(1), out var to) || from >= to)
                return Problem.Invalid(c, "Expected from < to, as ISO dates or timestamps.");
            var snapshot = ledger.Snapshot(planId);
            return Results.Json(compliance ? Compliance(plan, snapshot, from, to) : Allocation(plan, snapshot, from, to));
        }
    }

    private static bool ChatGptCredential(string token, string? account)
    {
        if (string.IsNullOrWhiteSpace(account)) return false;
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return false;
            var claims = JsonSerializer.Deserialize<JsonElement>(Ids.FromBase64Url(parts[1]));
            return claims.Text("https://api.openai.com/auth", "chatgpt_account_id") is not null;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException) { return false; }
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
        var telemetryFindings = snapshot.Calls.Where(c => c.At >= from && c.At < to && c.Tokens is not null &&
                (c.Source == "telemetry" || (!c.Joined && c.At <= cutoff)))
            .GroupBy(c => new { c.PrincipalId, c.SessionId, reason = c.Source == "telemetry" ? "bypassed-lane" : "missing-telemetry" })
            .Select(g => new
            {
                g.Key.PrincipalId, g.Key.SessionId, g.Key.reason, count = g.Count(),
                first = g.Min(c => c.At), last = g.Max(c => c.At),
            }).ToArray();
        var organizationFindings = snapshot.Calls.Where(c => c.At >= from && c.At < to && c.UnlistedOrganization)
            .GroupBy(c => new { c.PrincipalId, c.SessionId, reason = "unlisted-organization" })
            .Select(g => new { g.Key.PrincipalId, g.Key.SessionId, g.Key.reason, count = g.Count(),
                first = g.Min(c => c.At), last = g.Max(c => c.At) });
        var findings = telemetryFindings.Concat(organizationFindings).ToArray();
        return new
        {
            plan = plan.Id, from, to, required, findings,
            violations = findings.Where(f => f.reason == "unlisted-organization" || (required && f.reason == "missing-telemetry")),
        };
    }

    private sealed record ProjectAllocation(string Project, decimal WeightedTokens, decimal Share, decimal Amount);

    internal static object Allocation(PlanConfig plan, PlanSnapshot snapshot, DateTimeOffset from, DateTimeOffset to)
    {
        var price = plan.PricePerSeat * Periods(from, to);
        var usage = snapshot.Calls.Where(c => c.At >= from && c.At < to && c.Tokens is not null && c.Confidence != "invalid"
                && (c.Source != "telemetry" || plan.Telemetry?.IncludeInAllocation != false))
            .ToLookup(c => c.PrincipalId);
        var seats = snapshot.Seats.Where(seat => snapshot.Calls.Any(c => c.PrincipalId == seat.PrincipalId &&
            c.Confidence != "invalid" && c.At >= Time.MonthStart(from) && c.At < to)).Select(seat =>
        {
            var seatPrice = (plan.Prices?.GetValueOrDefault(seat.Tier ?? "", plan.Prices.GetValueOrDefault(seat.PlanType ?? "", plan.PricePerSeat))
                ?? plan.PricePerSeat) * Periods(from, to);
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
                var amount = last ? seatPrice - amounts : seatPrice * share;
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
