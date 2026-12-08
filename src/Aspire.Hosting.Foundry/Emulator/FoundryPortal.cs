using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Aspire.Hosting.Foundry.Emulator;

/// <summary>
/// A read-only web view of the emulator, shaped like a model portal's account pages:
/// <c>GET /</c> and <c>GET /portal/{tab}</c>. Server-rendered, self-contained (no
/// external assets, so it works offline) and strictly read-only. It answers only
/// those exact GET routes, so every API route keeps its behaviour, and it never
/// prints a key value: keys are shown masked and snippets read <c>$FOUNDRY_API_KEY</c>.
/// </summary>
internal static class FoundryPortal
{
    private static readonly string[] Tabs = ["overview", "deployments", "models", "usage", "keys", "scenarios"];
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/", (HttpContext c) => Render(c, "overview", null));
        endpoints.MapGet("/portal", (HttpContext c) => Render(c, "overview", null));
        endpoints.MapGet("/portal/{tab}", (string tab, HttpContext c) => Render(c, tab.ToLowerInvariant(), null));
        endpoints.MapGet("/portal/deployments/{name}", (string name, HttpContext c) => Render(c, "deployments", name));
    }

    private sealed record Page(HttpContext Context, FoundryState State, FoundryUsageStore Usage, FoundryScenarioStore Scenarios, FoundryAccount? Account)
    {
        public string Base => State.BaseUrl(Context.Request);
        public string Endpoint => Account is null ? Base : $"{Base}/{Account.Name}";
        public string OpenAiV1 => $"{Endpoint}/openai/v1";

        public string Link(string tab, string? deployment = null)
        {
            var path = tab == "overview" && deployment is null ? "/" : $"/portal/{tab}";
            if (deployment is not null) path += "/" + Uri.EscapeDataString(deployment);
            return State.Accounts.Count > 1 && Account is not null ? $"{path}?account={Uri.EscapeDataString(Account.Name)}" : path;
        }

        public IReadOnlyList<FoundryUsageRecord> AccountUsage() => Account is null ? [] :
            Usage.Snapshot().Where(r => string.Equals(r.Account, Account.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static IResult Render(HttpContext context, string tab, string? deployment)
    {
        var services = context.RequestServices;
        var state = (FoundryState)services.GetService(typeof(FoundryState))!;
        var usage = (FoundryUsageStore)services.GetService(typeof(FoundryUsageStore))!;
        var scenarios = (FoundryScenarioStore)services.GetService(typeof(FoundryScenarioStore))!;

        var requested = context.Request.Query["account"].ToString();
        var account = (requested.Length > 0 ? state.FindAccount(requested) : null) ?? state.Accounts.FirstOrDefault();
        var page = new Page(context, state, usage, scenarios, account);

        var status = 200;
        var body = new StringBuilder();
        string title;
        if (!Tabs.Contains(tab))
        {
            status = 404;
            title = "Not found";
            Empty(body, "Page not found", $"There is no page called '{tab}'.", page.Link("overview"), "Back to overview");
        }
        else if (account is null)
        {
            title = "No account";
            Empty(body, "No account is seeded",
                "This emulator was started without an account. The AppHost passes accounts, deployments and keys in FOUNDRY_EMULATOR_JSON.", null, null);
        }
        else
        {
            title = tab switch
            {
                "deployments" => deployment ?? "Deployments",
                "models" => "Models",
                "usage" => "Usage",
                "keys" => "Keys and endpoint",
                "scenarios" => "Scenarios",
                _ => "Overview",
            };
            switch (tab)
            {
                case "deployments" when deployment is not null:
                    if (account.FindDeployment(deployment) is { } dep) DeploymentDetail(body, page, dep);
                    else
                    {
                        status = 404;
                        Empty(body, "Deployment not found", $"'{deployment}' is not a deployment on {account.Name}.", page.Link("deployments"), "All deployments");
                    }
                    break;
                case "deployments": Deployments(body, page); break;
                case "models": Models(body, page); break;
                case "usage": Usage(body, page); break;
                case "keys": Keys(body, page); break;
                case "scenarios": Scenarios(body, page); break;
                default: Overview(body, page); break;
            }
        }

        var crumb = tab == "deployments" && deployment is not null && status == 200;
        var html = Layout(page, tab, title, body.ToString(), crumb);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:; connect-src 'self'; form-action 'self'; base-uri 'none'";
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);
    }

    // ---------------------------------------------------------------- pages

    private static void Overview(StringBuilder b, Page p)
    {
        var a = p.Account!;
        var usage = p.AccountUsage();
        var errors = p.Scenarios.LoadErrors;
        var models = a.Deployments.Values.Select(d => (d.ModelFormat, d.ModelName, d.ModelVersion)).Distinct().Count();

        b.Append("<section class=\"cards\">");
        Card(b, "Deployments", N(a.Deployments.Count), "model deployments", p.Link("deployments"));
        Card(b, "Models", N(models), "distinct model versions", p.Link("models"));
        Card(b, "Requests", N(usage.Sum(r => (long)r.Requests)), "metered calls, all time", p.Link("usage"));
        Card(b, "Tokens", Compact(usage.Sum(r => r.TotalTokens)), "prompt + completion", p.Link("usage"));
        Card(b, "Keys", N(a.Keys.Count + p.State.GatewayKeys.Count), $"{a.Keys.Count} account · {p.State.GatewayKeys.Count} gateway", p.Link("keys"));
        Card(b, "Scenarios", N(p.Scenarios.All.Count), errors.Count == 0 ? "loaded, no errors" : $"{errors.Count} failed to load", p.Link("scenarios"), errors.Count > 0);
        b.Append("</section>");

        b.Append("<div class=\"grid2\">");

        b.Append("<section class=\"panel\"><header><h2>Health</h2><a class=\"muted small\" href=\"/healthz\">/healthz</a></header><dl class=\"kv\">");
        Kv(b, "Status", errors.Count == 0
            ? "<span class=\"state ok\"><i></i>Healthy</span>"
            : "<span class=\"state warn\"><i></i>Running with scenario errors</span>", raw: true);
        Kv(b, "Accounts", N(p.State.Accounts.Count));
        Kv(b, "Scenarios", N(p.Scenarios.All.Count));
        Kv(b, "Scenario folder", p.Scenarios.Directory is { Length: > 0 } dir ? $"<code>{H(dir)}</code>" : "<span class=\"muted\">none</span>", raw: true);
        Kv(b, "Authentication", p.State.Behaviour.RequireAuth ? "Key or bearer token required" : "Open (no key needed)");
        Kv(b, "Last call", usage.Where(r => !r.Seeded).Select(r => (DateTimeOffset?)r.Timestamp).LastOrDefault() is { } last
            ? Ago(last) : "<span class=\"muted\">no live calls yet</span>", raw: true);
        b.Append("</dl>");
        if (errors.Count > 0)
        {
            b.Append("<div class=\"callout err\"><strong>scenarioErrors</strong><ul>");
            foreach (var e in errors) b.Append("<li><code>").Append(H(e)).Append("</code></li>");
            b.Append("</ul></div>");
        }
        b.Append("</section>");

        b.Append("<section class=\"panel\"><header><h2>Get started</h2></header>");
        b.Append("<p class=\"muted\">Point any OpenAI-compatible client at the v1 endpoint and use a deployment name as the model.</p>");
        CopyField(b, "OpenAI v1 endpoint", p.OpenAiV1 + "/", "gs-v1");
        CopyField(b, "API key", "$FOUNDRY_API_KEY", "gs-key", copyable: false, note: "Values are never shown here. See Keys.");
        b.Append("<p><a class=\"btn\" href=\"").Append(H(p.Link("deployments"))).Append("\">View deployments</a></p>");
        b.Append("</section>");

        b.Append("</div>");

        b.Append("<section class=\"panel\"><header><h2>Deployments</h2><a class=\"small\" href=\"").Append(H(p.Link("deployments"))).Append("\">See all</a></header>");
        DeploymentTable(b, p, compact: true);
        b.Append("</section>");

        if (a.Projects.Count > 0 || a.Aliases.Count > 0 || a.Tags.Count > 0)
        {
            b.Append("<section class=\"panel\"><header><h2>Projects, aliases and tags</h2></header><dl class=\"kv\">");
            if (a.Projects.Count > 0) Kv(b, "Projects", Chips(a.Projects), raw: true);
            if (a.Aliases.Count > 0) Kv(b, "Aliases", Chips(a.Aliases), raw: true);
            foreach (var t in a.Tags.OrderBy(t => t.Key, StringComparer.Ordinal)) Kv(b, t.Key, t.Value);
            b.Append("</dl></section>");
        }

        if (p.State.Accounts.Count > 1)
        {
            b.Append("<section class=\"panel\"><header><h2>All accounts</h2></header><div class=\"tablewrap\"><table><thead><tr>")
             .Append("<th>Name</th><th>Kind</th><th>Region</th><th>Resource group</th><th class=\"num\">Deployments</th></tr></thead><tbody>");
            foreach (var other in p.State.Accounts)
            {
                var href = $"/?account={Uri.EscapeDataString(other.Name)}";
                b.Append("<tr class=\"rowlink\" data-href=\"").Append(H(href)).Append("\"><td><a href=\"").Append(H(href)).Append("\">").Append(H(other.Name)).Append("</a></td><td>")
                 .Append(H(KindLabel(other.Kind))).Append("</td><td>").Append(H(RegionLabel(other.Location))).Append("</td><td>").Append(H(other.ResourceGroup))
                 .Append("</td><td class=\"num\">").Append(N(other.Deployments.Count)).Append("</td></tr>");
            }
            b.Append("</tbody></table></div></section>");
        }
    }

    private static void Deployments(StringBuilder b, Page p)
    {
        b.Append("<p class=\"lede\">Model deployments on this account. A client names the deployment, not the model, in <code>model</code>. Select one for its endpoint and code samples.</p>");
        b.Append("<section class=\"panel flush\">");
        DeploymentTable(b, p, compact: false);
        b.Append("</section>");
    }

    private static void DeploymentTable(StringBuilder b, Page p, bool compact)
    {
        var deps = p.Account!.Deployments.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
        if (deps.Length == 0)
        {
            b.Append("<p class=\"muted pad\">No deployments yet.</p>");
            return;
        }
        b.Append("<div class=\"tablewrap\"><table><thead><tr><th>Deployment name</th><th>Model</th><th>Version</th>");
        if (!compact) b.Append("<th>Publisher</th>");
        b.Append("<th>Deployment type</th><th class=\"num\">Capacity</th><th>State</th>");
        if (!compact) b.Append("<th>Scenario</th>");
        b.Append("</tr></thead><tbody>");
        foreach (var d in deps)
        {
            var href = p.Link("deployments", d.Name);
            b.Append("<tr class=\"rowlink\" data-href=\"").Append(H(href)).Append("\"><td><a class=\"strong\" href=\"").Append(H(href)).Append("\">").Append(H(d.Name)).Append("</a>");
            if (!compact && d.Aliases is { Count: > 0 } aliases) b.Append("<div class=\"sub\">also ").Append(H(string.Join(", ", aliases))).Append("</div>");
            b.Append("</td><td>").Append(H(d.ModelName)).Append("</td><td><code>").Append(H(d.ModelVersion)).Append("</code></td>");
            if (!compact) b.Append("<td>").Append(H(d.ModelFormat)).Append("</td>");
            b.Append("<td>").Append(H(SkuLabel(d.SkuName, p.Account.Location))).Append("<div class=\"sub\">").Append(H(d.SkuName)).Append("</div></td>")
             .Append("<td class=\"num\">").Append(H(CapacityLabel(d))).Append("</td>")
             .Append("<td><span class=\"state ok\"><i></i>Succeeded</span></td>");
            if (!compact) b.Append("<td>").Append(d.Scenario is { Length: > 0 } s ? $"<code>{H(s)}</code>" : "<span class=\"muted\">—</span>").Append("</td>");
            b.Append("</tr>");
        }
        b.Append("</tbody></table></div>");
    }

    private static void DeploymentDetail(StringBuilder b, Page p, FoundryDeploymentSeed d)
    {
        var a = p.Account!;
        var records = p.AccountUsage().Where(r => string.Equals(r.Deployment, d.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        var classicChat = $"{p.Endpoint}/openai/deployments/{d.Name}/chat/completions?api-version=2024-10-21";

        b.Append("<div class=\"grid2 wide-left\">");
        b.Append("<section class=\"panel\"><header><h2>Deployment info</h2><span class=\"state ok\"><i></i>Succeeded</span></header><dl class=\"kv\">");
        Kv(b, "Deployment name", d.Name);
        Kv(b, "Model name", d.ModelName);
        Kv(b, "Model version", d.ModelVersion);
        Kv(b, "Publisher", d.ModelFormat);
        Kv(b, "Deployment type", $"{H(SkuLabel(d.SkuName, a.Location))} <span class=\"muted\">({H(d.SkuName)})</span>", raw: true);
        Kv(b, "Capacity", CapacityLabel(d));
        if (d.Aliases is { Count: > 0 }) Kv(b, "Also answers to", Chips(d.Aliases), raw: true);
        Kv(b, "Scenario", d.Scenario is { Length: > 0 } s ? $"<code>{H(s)}</code> <span class=\"muted\">plays on every call</span>" : "<span class=\"muted\">none (trigger rules decide)</span>", raw: true);
        b.Append("</dl></section>");

        b.Append("<section class=\"panel\"><header><h2>Usage</h2><a class=\"small\" href=\"").Append(H(p.Link("usage"))).Append("\">All usage</a></header><dl class=\"kv\">");
        Kv(b, "Requests", N(records.Sum(r => (long)r.Requests)));
        Kv(b, "Prompt tokens", N(records.Sum(r => r.InputTokens)));
        Kv(b, "Completion tokens", N(records.Sum(r => r.OutputTokens)));
        Kv(b, "Last call", records.Length == 0 ? "<span class=\"muted\">never</span>" : Ago(records.Max(r => r.Timestamp)), raw: true);
        b.Append("</dl></section>");
        b.Append("</div>");

        b.Append("<section class=\"panel\"><header><h2>Endpoint</h2></header>");
        CopyField(b, "Target URI (OpenAI v1)", p.OpenAiV1 + "/", "ep-v1");
        CopyField(b, "Responses", p.OpenAiV1 + "/responses", "ep-resp");
        CopyField(b, "Chat completions (dated API)", classicChat, "ep-chat");
        CopyField(b, "Key", MaskedKeyName(a), "ep-key", copyable: false, note: "Send it as an api-key header or as a Bearer token. Snippets read it from $FOUNDRY_API_KEY.");
        b.Append("</section>");

        var name = d.Name;
        var curl = $$"""
            curl "{{p.OpenAiV1}}/responses" \
              -H "Content-Type: application/json" \
              -H "api-key: $FOUNDRY_API_KEY" \
              -d '{"model": "{{name}}", "input": "Say hello in one sentence."}'
            """;
        var curlChat = $$"""
            curl "{{classicChat}}" \
              -H "Content-Type: application/json" \
              -H "api-key: $FOUNDRY_API_KEY" \
              -d '{"messages": [{"role": "user", "content": "Say hello in one sentence."}]}'
            """;
        var python = $$"""
            import os
            from openai import OpenAI

            client = OpenAI(
                base_url="{{p.OpenAiV1}}/",
                api_key=os.environ["FOUNDRY_API_KEY"],
            )

            response = client.responses.create(
                model="{{name}}",
                input="Say hello in one sentence.",
            )
            print(response.output_text)
            """;
        var js = $$"""
            import OpenAI from "openai";

            const client = new OpenAI({
              baseURL: "{{p.OpenAiV1}}/",
              apiKey: process.env.FOUNDRY_API_KEY,
            });

            const response = await client.responses.create({
              model: "{{name}}",
              input: "Say hello in one sentence.",
            });
            console.log(response.output_text);
            """;
        var csharp = $$"""
            using System.ClientModel;
            using OpenAI;
            using OpenAI.Chat;

            var client = new ChatClient(
                model: "{{name}}",
                credential: new ApiKeyCredential(Environment.GetEnvironmentVariable("FOUNDRY_API_KEY")!),
                options: new OpenAIClientOptions { Endpoint = new Uri("{{p.OpenAiV1}}/") });

            ChatCompletion completion = await client.CompleteChatAsync("Say hello in one sentence.");
            Console.WriteLine(completion.Content[0].Text);
            """;

        b.Append("<section class=\"panel\"><header><h2>Code samples</h2><span class=\"muted small\">OpenAI SDK · key from <code>$FOUNDRY_API_KEY</code></span></header>");
        b.Append("<div class=\"tabs\" role=\"tablist\">");
        var samples = new (string Id, string Label, string Code)[]
        {
            ("curl", "curl · Responses", curl), ("curl-chat", "curl · Chat completions", curlChat),
            ("python", "Python", python), ("js", "JavaScript", js), ("csharp", "C#", csharp),
        };
        for (var i = 0; i < samples.Length; i++)
            b.Append("<button type=\"button\" role=\"tab\" class=\"tab").Append(i == 0 ? " on" : "").Append("\" data-tab=\"").Append(samples[i].Id)
             .Append("\" aria-selected=\"").Append(i == 0 ? "true" : "false").Append("\">").Append(H(samples[i].Label)).Append("</button>");
        b.Append("</div>");
        for (var i = 0; i < samples.Length; i++)
            b.Append("<div class=\"code\" data-pane=\"").Append(samples[i].Id).Append('"').Append(i == 0 ? "" : " hidden").Append("><button type=\"button\" class=\"copy\" data-copy=\"code-")
             .Append(samples[i].Id).Append("\">Copy</button><pre id=\"code-").Append(samples[i].Id).Append("\">").Append(H(samples[i].Code.Replace("\r", ""))).Append("</pre></div>");
        b.Append("</section>");
    }

    private static void Models(StringBuilder b, Page p)
    {
        var groups = p.Account!.Deployments.Values
            .GroupBy(d => (d.ModelFormat, d.ModelName, d.ModelVersion))
            .OrderBy(g => g.Key.ModelName, StringComparer.Ordinal).ThenByDescending(g => g.Key.ModelVersion, StringComparer.Ordinal)
            .ToArray();
        b.Append("<p class=\"lede\">The models this account serves. The emulator has no model catalogue of its own, so this list is derived from the account's deployments.</p>");
        if (groups.Length == 0)
        {
            b.Append("<p class=\"muted\">No models: the account has no deployments.</p>");
            return;
        }
        b.Append("<section class=\"models\">");
        foreach (var g in groups)
        {
            var deps = g.OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
            b.Append("<article class=\"model\"><div class=\"mhead\"><span class=\"glyph\">").Append(H(Initials(g.Key.ModelName))).Append("</span><div><h3>")
             .Append(H(g.Key.ModelName)).Append("</h3><div class=\"sub\">").Append(H(g.Key.ModelFormat)).Append(" · version <code>").Append(H(g.Key.ModelVersion))
             .Append("</code></div></div></div>");
            b.Append("<div class=\"chips\"><span class=\"chip\">").Append(H(Family(g.Key.ModelName))).Append("</span>");
            foreach (var sku in deps.Select(d => SkuLabel(d.SkuName, p.Account.Location)).Distinct()) b.Append("<span class=\"chip\">").Append(H(sku)).Append("</span>");
            b.Append("</div><div class=\"mdeps\"><span class=\"muted small\">Deployed as</span>");
            foreach (var d in deps)
                b.Append("<a class=\"deplink\" href=\"").Append(H(p.Link("deployments", d.Name))).Append("\">").Append(H(d.Name)).Append("<span>").Append(H(CapacityLabel(d))).Append("</span></a>");
            b.Append("</div></article>");
        }
        b.Append("</section>");
    }

    private static void Usage(StringBuilder b, Page p)
    {
        var a = p.Account!;
        var records = p.AccountUsage();
        var live = records.Where(r => !r.Seeded).ToArray();
        var rows = a.Deployments.Keys.Concat(records.Select(r => r.Deployment))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.Ordinal)
            .Select(name =>
            {
                var rs = records.Where(r => string.Equals(r.Deployment, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                return (Name: name, Model: a.FindDeployment(name)?.ModelName ?? rs.FirstOrDefault()?.Model ?? "", Records: rs);
            }).ToArray();

        b.Append("<div class=\"livebar\"><span class=\"pulse\"></span><span>Live · refreshes every 5 s · updated <time id=\"updated\">")
         .Append(DateTimeOffset.UtcNow.ToString("HH:mm:ss", Inv)).Append(" UTC</time></span><button type=\"button\" class=\"btn ghost small\" id=\"pause\">Pause</button></div>");

        b.Append("<div id=\"live\">");
        b.Append("<section class=\"cards\">");
        Card(b, "Requests", N(records.Sum(r => (long)r.Requests)), $"{N(live.Length)} live this run", null);
        Card(b, "Prompt tokens", Compact(records.Sum(r => r.InputTokens)), $"{Compact(records.Sum(r => r.CachedInputTokens))} cached", null);
        Card(b, "Completion tokens", Compact(records.Sum(r => r.OutputTokens)), $"{Compact(records.Sum(r => r.ReasoningTokens))} reasoning", null);
        var failed = records.Where(r => r.StatusCode >= 400).Sum(r => (long)r.Requests);
        Card(b, "Errors", N(failed), failed == 0 ? "no failed calls" : "status 4xx/5xx", null, failed > 0);
        b.Append("</section>");

        b.Append("<section class=\"panel flush\"><header><h2>By deployment</h2></header><div class=\"tablewrap\"><table><thead><tr>")
         .Append("<th>Deployment</th><th>Model</th><th class=\"num\">Requests</th><th class=\"num\">Prompt tokens</th><th class=\"num\">Cached</th>")
         .Append("<th class=\"num\">Completion tokens</th><th class=\"num\">Total</th><th>Last call</th></tr></thead><tbody>");
        foreach (var r in rows)
        {
            b.Append("<tr><td><a class=\"strong\" href=\"").Append(H(p.Link("deployments", r.Name))).Append("\">").Append(H(r.Name)).Append("</a></td><td>").Append(H(r.Model))
             .Append("</td><td class=\"num\">").Append(N(r.Records.Sum(x => (long)x.Requests)))
             .Append("</td><td class=\"num\">").Append(N(r.Records.Sum(x => x.InputTokens)))
             .Append("</td><td class=\"num\">").Append(N(r.Records.Sum(x => x.CachedInputTokens)))
             .Append("</td><td class=\"num\">").Append(N(r.Records.Sum(x => x.OutputTokens)))
             .Append("</td><td class=\"num strong\">").Append(N(r.Records.Sum(x => x.TotalTokens)))
             .Append("</td><td>").Append(r.Records.Length == 0 ? "<span class=\"muted\">never</span>" : Ago(r.Records.Max(x => x.Timestamp))).Append("</td></tr>");
        }
        b.Append("</tbody><tfoot><tr><td>Total</td><td></td><td class=\"num\">").Append(N(records.Sum(x => (long)x.Requests)))
         .Append("</td><td class=\"num\">").Append(N(records.Sum(x => x.InputTokens)))
         .Append("</td><td class=\"num\">").Append(N(records.Sum(x => x.CachedInputTokens)))
         .Append("</td><td class=\"num\">").Append(N(records.Sum(x => x.OutputTokens)))
         .Append("</td><td class=\"num\">").Append(N(records.Sum(x => x.TotalTokens))).Append("</td><td></td></tr></tfoot></table></div></section>");

        b.Append("<section class=\"panel flush\"><header><h2>Recent calls</h2><span class=\"muted small\">newest first · this run</span></header>");
        if (live.Length == 0)
            b.Append("<p class=\"muted pad\">No calls yet. Make a request against a deployment and it shows up here within five seconds.</p>");
        else
        {
            b.Append("<div class=\"tablewrap\"><table><thead><tr><th>Time</th><th>Deployment</th><th>Operation</th><th>Caller</th><th class=\"num\">Prompt</th><th class=\"num\">Completion</th><th>Status</th><th>Scenario</th></tr></thead><tbody>");
            foreach (var r in live.OrderByDescending(r => r.Timestamp).Take(25))
            {
                var who = r.Customer ?? r.SubscriptionId ?? r.Caller;
                b.Append("<tr><td>").Append(Ago(r.Timestamp)).Append("</td><td>").Append(H(r.Deployment)).Append("</td><td><code>").Append(H(r.Operation)).Append(r.Stream ? " · stream" : "")
                 .Append("</code></td><td>").Append(H(who)).Append(r.Agent is { Length: > 0 } ag ? $"<div class=\"sub\">{H(ag)}</div>" : "")
                 .Append("</td><td class=\"num\">").Append(N(r.InputTokens)).Append("</td><td class=\"num\">").Append(N(r.OutputTokens))
                 .Append("</td><td><span class=\"status ").Append(r.StatusCode >= 400 ? "bad" : "good").Append("\">").Append(r.StatusCode.ToString(Inv)).Append("</span></td><td>")
                 .Append(r.Scenario is { } s ? $"<code>{H(s)}</code>{(r.ScenarioStep is { } st ? $" <span class=\"muted\">step {st.ToString(Inv)}</span>" : "")}" : "<span class=\"muted\">—</span>")
                 .Append("</td></tr>");
            }
            b.Append("</tbody></table></div>");
        }
        b.Append("</section>");
        b.Append("</div>");
        b.Append("<p class=\"muted small\">JSON: <a href=\"/_emulator/usage?groupBy=deployment\">/_emulator/usage?groupBy=deployment</a> · <a href=\"/_emulator/usage/records\">/_emulator/usage/records</a></p>");
    }

    private static void Keys(StringBuilder b, Page p)
    {
        var a = p.Account!;
        b.Append("<section class=\"panel\"><header><h2>Endpoint</h2></header>");
        b.Append("<p class=\"muted\">Use either key with the endpoint below. Key values are never shown in this page; the AppHost that started the emulator has them.</p>");
        CopyField(b, "Endpoint", p.Endpoint + "/", "k-ep");
        CopyField(b, "OpenAI v1 endpoint", p.OpenAiV1 + "/", "k-v1");
        CopyField(b, "Location / Region", a.Location, "k-loc", copyable: false);
        b.Append("</section>");

        b.Append("<section class=\"panel flush\"><header><h2>Account keys</h2><span class=\"muted small\">valid on ").Append(H(a.Name)).Append("</span></header><div class=\"tablewrap\"><table><thead><tr>")
         .Append("<th>Name</th><th>Value</th><th>Customer</th><th>Project</th></tr></thead><tbody>");
        foreach (var k in a.Keys.Values.OrderBy(k => k.Name, StringComparer.Ordinal))
            b.Append("<tr><td class=\"strong\">").Append(H(k.Name)).Append("</td><td><code class=\"mask\">").Append(H(Mask(k.Value))).Append("</code></td><td>")
             .Append(Opt(k.Customer)).Append("</td><td>").Append(Opt(k.Project)).Append("</td></tr>");
        b.Append("</tbody></table></div></section>");

        b.Append("<section class=\"panel flush\"><header><h2>Gateway keys</h2><span class=\"muted small\">emulator-wide, one per customer and person</span></header>");
        if (p.State.GatewayKeys.IsEmpty) b.Append("<p class=\"muted pad\">None. A gateway key binds calls to a customer and a person; mint one with <code>POST /_emulator/keys</code>.</p>");
        else
        {
            b.Append("<div class=\"tablewrap\"><table><thead><tr><th>Name</th><th>Value</th><th>Customer</th><th>Subscription</th><th>User</th><th>Initiative</th></tr></thead><tbody>");
            foreach (var k in p.State.GatewayKeys.Values.OrderBy(k => k.Name, StringComparer.Ordinal))
                b.Append("<tr><td class=\"strong\">").Append(H(k.Name)).Append("</td><td><code class=\"mask\">").Append(H(Mask(k.Value))).Append("</code></td><td>")
                 .Append(Opt(k.Customer)).Append("</td><td>").Append(Opt(k.SubscriptionId)).Append("</td><td>").Append(Opt(k.UserPrincipal)).Append("</td><td>")
                 .Append(Opt(k.Initiative)).Append("</td></tr>");
            b.Append("</tbody></table></div>");
        }
        b.Append("</section>");
    }

    private static void Scenarios(StringBuilder b, Page p)
    {
        var errors = p.Scenarios.LoadErrors;
        var builtIn = FoundryScenarioStore.BuiltIns().Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bound = p.State.Accounts.SelectMany(a => a.Deployments.Values.Where(d => d.Scenario is { Length: > 0 }).Select(d => (d.Scenario!, d.Name)))
            .ToLookup(x => x.Item1, x => x.Name, StringComparer.OrdinalIgnoreCase);

        b.Append("<p class=\"lede\">Scripted conversations the emulator plays instead of a model. A scenario is chosen by a deployment that binds it, by a <code>sim-</code> key, or by its trigger matching the first user message.</p>");
        b.Append("<section class=\"panel\"><dl class=\"kv\">");
        Kv(b, "Folder", p.Scenarios.Directory is { Length: > 0 } dir ? $"<code>{H(dir)}</code>" : "<span class=\"muted\">none configured (FOUNDRY_SCENARIOS_DIR)</span>", raw: true);
        Kv(b, "Loaded", N(p.Scenarios.All.Count));
        Kv(b, "Load errors", errors.Count == 0 ? "<span class=\"state ok\"><i></i>None</span>" : $"<span class=\"state bad\"><i></i>{N(errors.Count)}</span>", raw: true);
        b.Append("</dl>");
        if (errors.Count > 0)
        {
            b.Append("<div class=\"callout err\"><strong>scenarioErrors</strong><ul>");
            foreach (var e in errors) b.Append("<li><code>").Append(H(e)).Append("</code></li>");
            b.Append("</ul></div>");
        }
        b.Append("</section>");

        b.Append("<section class=\"panel flush\"><div class=\"tablewrap\"><table><thead><tr><th>Scenario</th><th>Source</th><th>Match rule</th><th class=\"num\">Steps</th><th>When used up</th></tr></thead><tbody>");
        foreach (var s in p.Scenarios.All)
        {
            b.Append("<tr><td><span class=\"strong\">").Append(H(s.Name)).Append("</span>");
            if (s.Description is { Length: > 0 } desc) b.Append("<div class=\"sub wrap\">").Append(H(desc)).Append("</div>");
            b.Append("</td><td>").Append(builtIn.Contains(s.Name) ? "<span class=\"chip\">built-in</span>" : "<span class=\"chip accent\">loaded</span>").Append("</td><td>");
            var rules = new List<string>();
            if (s.Trigger?.PromptRegex is { Length: > 0 } rx) rules.Add($"first message matches <code>{H(rx)}</code>");
            if (s.Trigger?.Deployments is { Count: > 0 } only) rules.Add($"only on {H(string.Join(", ", only))}");
            if (bound[s.Name].Any()) rules.Add($"bound to deployment {H(string.Join(", ", bound[s.Name]))}");
            if (rules.Count == 0) rules.Add($"<span class=\"muted\">on request: key <code>sim-{H(s.Name)}</code> or header <code>x-foundry-sim</code></span>");
            b.Append(string.Join("<br>", rules)).Append("</td><td class=\"num\">").Append(N(s.Steps.Count)).Append("</td><td><code>").Append(H(s.OnExhausted)).Append("</code></td></tr>");
        }
        b.Append("</tbody></table></div></section>");
    }

    // ---------------------------------------------------------------- layout

    private static string Layout(Page p, string tab, string title, string content, bool crumb = false)
    {
        var a = p.Account;
        var b = new StringBuilder(16 * 1024);
        b.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
         .Append("<meta name=\"color-scheme\" content=\"light dark\"><title>").Append(H(title)).Append(a is null ? "" : " · " + H(a.Name)).Append(" · Foundry emulator</title>")
         .Append("<link rel=\"icon\" href=\"data:image/svg+xml,").Append(Uri.EscapeDataString(IconSvg)).Append("\">")
         .Append("<style>").Append(Css).Append("</style></head><body>");

        // top bar
        b.Append("<header class=\"top\"><a class=\"brand\" href=\"").Append(H(p.Link("overview"))).Append("\">").Append(IconSvg).Append("<span>Foundry emulator</span></a>");
        if (a is not null)
            b.Append("<span class=\"sep\">/</span><span class=\"crumb\">").Append(H(a.Name)).Append("</span>");
        b.Append("<span class=\"grow\"></span>");
        if (p.State.Accounts.Count > 1 && a is not null)
        {
            b.Append("<form class=\"switch\" method=\"get\" action=\"").Append(H(tab == "overview" ? "/" : "/portal/" + tab)).Append("\"><label for=\"acct\">Account</label><select id=\"acct\" name=\"account\">");
            foreach (var other in p.State.Accounts)
                b.Append("<option value=\"").Append(H(other.Name)).Append('"').Append(other == a ? " selected" : "").Append('>').Append(H(other.Name)).Append("</option>");
            b.Append("</select><noscript><button class=\"btn small\">Go</button></noscript></form>");
        }
        b.Append("<span class=\"localnote\" title=\"Everything on this page is served by a local process. Nothing here exists in any cloud subscription.\"><i></i>Local emulator — no Azure resources</span></header>");

        b.Append("<div class=\"shell\"><nav class=\"side\" aria-label=\"Sections\">");
        NavItem(b, p, tab, "overview", "Overview", IconHome);
        b.Append("<div class=\"navhead\">Models + endpoints</div>");
        NavItem(b, p, tab, "deployments", "Deployments", IconCube);
        NavItem(b, p, tab, "models", "Models", IconGrid);
        b.Append("<div class=\"navhead\">Monitor</div>");
        NavItem(b, p, tab, "usage", "Usage", IconChart);
        b.Append("<div class=\"navhead\">Settings</div>");
        NavItem(b, p, tab, "keys", "Keys and endpoint", IconKey);
        NavItem(b, p, tab, "scenarios", "Scenarios", IconScript);
        b.Append("<div class=\"navfoot\"><div class=\"muted small\">Emulator API</div><a href=\"/healthz\">/healthz</a><a href=\"/_emulator/accounts\">/_emulator/accounts</a><a href=\"/_emulator/scenarios\">/_emulator/scenarios</a></div>");
        b.Append("</nav><main>");

        if (a is not null)
        {
            // The full essentials on Overview, one compact line everywhere else, the way a portal does it.
            var full = tab == "overview";
            b.Append("<section class=\"resource").Append(full ? "" : " compact").Append("\"><div class=\"rtitle\"><span class=\"rglyph\">").Append(IconCube).Append("</span><div><h1>").Append(H(a.Name)).Append("</h1><div class=\"sub\">")
             .Append(H(KindLabel(a.Kind))).Append("</div></div></div>");
            b.Append("<dl class=\"essentials\">");
            Ess(b, "Region", H(RegionLabel(a.Location)) + (full ? $" <span class=\"muted\">({H(a.Location)})</span>" : ""));
            if (full) Ess(b, "Kind", H(a.Kind));
            Ess(b, "Resource group", H(a.ResourceGroup));
            if (full) Ess(b, "Subscription ID", $"<code class=\"nowrap\">{H(a.SubscriptionId)}</code>");
            Ess(b, "Endpoint", $"<span class=\"inlinecopy\"><code id=\"hdr-ep\">{H(p.Endpoint)}/</code><button type=\"button\" class=\"copy mini\" data-copy=\"hdr-ep\" title=\"Copy endpoint\">Copy</button></span>", wide: full);
            b.Append("</dl></section>");
        }

        if (crumb) b.Append("<nav class=\"crumbs\"><a href=\"").Append(H(p.Link("deployments"))).Append("\">Deployments</a><span>/</span><span>").Append(H(title)).Append("</span></nav>");
        if (a is not null) b.Append("<h2 class=\"pagetitle").Append(crumb ? " tight" : "").Append("\">").Append(H(title)).Append("</h2>");
        b.Append(content);
        b.Append("</main></div><div id=\"toast\" role=\"status\" aria-live=\"polite\"></div><script>").Append(Js).Append("</script></body></html>");
        return b.ToString();
    }

    private static void NavItem(StringBuilder b, Page p, string current, string tab, string label, string icon) =>
        b.Append("<a class=\"nav").Append(current == tab ? " on" : "").Append("\" href=\"").Append(H(p.Link(tab))).Append('"')
         .Append(current == tab ? " aria-current=\"page\"" : "").Append('>').Append(icon).Append("<span>").Append(H(label)).Append("</span></a>");

    private static void Ess(StringBuilder b, string label, string html, bool wide = false) =>
        b.Append("<div").Append(wide ? " class=\"wide\"" : "").Append("><dt>").Append(H(label)).Append("</dt><dd>").Append(html).Append("</dd></div>");

    private static void Card(StringBuilder b, string label, string value, string sub, string? href, bool alert = false)
    {
        b.Append(href is null ? "<div class=\"card" : "<a class=\"card link").Append(alert ? " alert" : "").Append('"');
        if (href is not null) b.Append(" href=\"").Append(H(href)).Append('"');
        b.Append("><div class=\"clabel\">").Append(H(label)).Append("</div><div class=\"cvalue\">").Append(H(value)).Append("</div><div class=\"csub\">").Append(H(sub)).Append("</div>")
         .Append(href is null ? "</div>" : "</a>");
    }

    private static void Kv(StringBuilder b, string label, string value, bool raw = false) =>
        b.Append("<div><dt>").Append(H(label)).Append("</dt><dd>").Append(raw ? value : H(value)).Append("</dd></div>");

    private static void CopyField(StringBuilder b, string label, string value, string id, bool copyable = true, string? note = null)
    {
        b.Append("<div class=\"field\"><label for=\"").Append(id).Append("\">").Append(H(label)).Append("</label><div class=\"fieldrow\"><code id=\"").Append(id).Append("\">")
         .Append(H(value)).Append("</code>");
        if (copyable) b.Append("<button type=\"button\" class=\"copy\" data-copy=\"").Append(id).Append("\">Copy</button>");
        b.Append("</div>");
        if (note is not null) b.Append("<div class=\"sub\">").Append(H(note)).Append("</div>");
        b.Append("</div>");
    }

    private static void Empty(StringBuilder b, string heading, string text, string? href, string? linkText)
    {
        b.Append("<section class=\"empty\"><h1>").Append(H(heading)).Append("</h1><p>").Append(H(text)).Append("</p>");
        if (href is not null) b.Append("<a class=\"btn\" href=\"").Append(H(href)).Append("\">").Append(H(linkText)).Append("</a>");
        b.Append("</section>");
    }

    // ---------------------------------------------------------------- formatting

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string N(long n) => n.ToString("N0", Inv);
    private static string Opt(string? s) => s is { Length: > 0 } ? H(s) : "<span class=\"muted\">—</span>";
    private static string Chips(IEnumerable<string> items) => "<span class=\"chips\">" + string.Concat(items.Select(i => $"<span class=\"chip\">{H(i)}</span>")) + "</span>";

    private static string Compact(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1_000_000_000d).ToString("0.##", Inv) + "B",
        >= 1_000_000 => (n / 1_000_000d).ToString("0.##", Inv) + "M",
        >= 10_000 => (n / 1_000d).ToString("0.#", Inv) + "K",
        _ => N(n),
    };

    /// <summary>Never the key: a fixed run of dots and the last four characters, the way a portal shows a key before "show".</summary>
    internal static string Mask(string value) => value.Length <= 8 ? "••••••••" : "••••••••••••" + value[^4..];

    private static string MaskedKeyName(FoundryAccount a) =>
        a.Keys.Values.OrderBy(k => k.Name, StringComparer.Ordinal).FirstOrDefault() is { } k ? $"{k.Name}  {Mask(k.Value)}" : "none";

    private static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t;
        var text = d.TotalSeconds < 5 ? "just now"
            : d.TotalSeconds < 60 ? $"{(int)d.TotalSeconds} s ago"
            : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes} min ago"
            : d.TotalHours < 24 ? $"{(int)d.TotalHours} h ago"
            : $"{(int)d.TotalDays} d ago";
        var iso = t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", Inv) + " UTC";
        return $"<time datetime=\"{H(t.ToString("O", Inv))}\" title=\"{H(iso)}\">{H(text)}</time>";
    }

    private static string Initials(string model)
    {
        var parts = model.Split(['-', '.', ' ', '_'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "?" : string.Concat(parts.Take(2).Select(x => char.ToUpperInvariant(x[0])));
    }

    private static string Family(string model) =>
        model.Contains("codex", StringComparison.OrdinalIgnoreCase) ? "Code generation"
        : model.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "Embeddings"
        : model.Contains("mini", StringComparison.OrdinalIgnoreCase) || model.Contains("nano", StringComparison.OrdinalIgnoreCase) ? "Chat completion · small"
        : model.Contains("image", StringComparison.OrdinalIgnoreCase) ? "Image generation"
        : model.Contains("whisper", StringComparison.OrdinalIgnoreCase) || model.Contains("transcribe", StringComparison.OrdinalIgnoreCase) ? "Speech to text"
        : "Chat completion";

    private static string KindLabel(string kind) => kind switch
    {
        "AIServices" => "AI Services account",
        "OpenAI" => "OpenAI account",
        _ => kind,
    };

    private static readonly HashSet<string> EuRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "swedencentral", "westeurope", "northeurope", "francecentral", "germanywestcentral", "italynorth",
        "polandcentral", "spaincentral", "norwayeast", "switzerlandnorth", "swedensouth", "francesouth",
    };

    private static readonly HashSet<string> UsRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "eastus", "eastus2", "westus", "westus2", "westus3", "centralus", "northcentralus", "southcentralus", "westcentralus",
    };

    private static string Zone(string location) => EuRegions.Contains(location) ? " (EU)" : UsRegions.Contains(location) ? " (US)" : "";

    internal static string SkuLabel(string sku, string location) => sku switch
    {
        "GlobalStandard" => "Global standard",
        "DataZoneStandard" => "Data zone" + Zone(location),
        "Standard" => "Standard (regional)",
        "GlobalProvisionedManaged" => "Global provisioned",
        "DataZoneProvisionedManaged" => "Data zone provisioned" + Zone(location),
        "ProvisionedManaged" => "Provisioned (regional)",
        "GlobalBatch" => "Global batch",
        "DataZoneBatch" => "Data zone batch" + Zone(location),
        "DeveloperTier" => "Developer",
        _ => sku,
    };

    private static string CapacityLabel(FoundryDeploymentSeed d) => d.SkuName.Contains("Provisioned", StringComparison.OrdinalIgnoreCase)
        ? $"{N(d.Capacity)} PTU"
        : $"{N(d.Capacity)}K TPM";

    private static string RegionLabel(string location) => location.ToLowerInvariant() switch
    {
        "swedencentral" => "Sweden Central",
        "westeurope" => "West Europe",
        "northeurope" => "North Europe",
        "francecentral" => "France Central",
        "germanywestcentral" => "Germany West Central",
        "italynorth" => "Italy North",
        "polandcentral" => "Poland Central",
        "spaincentral" => "Spain Central",
        "norwayeast" => "Norway East",
        "switzerlandnorth" => "Switzerland North",
        "uksouth" => "UK South",
        "eastus" => "East US",
        "eastus2" => "East US 2",
        "westus" => "West US",
        "westus3" => "West US 3",
        _ => location,
    };

    // ---------------------------------------------------------------- assets

    private const string IconSvg =
        "<svg class=\"logo\" viewBox=\"0 0 24 24\" width=\"22\" height=\"22\" aria-hidden=\"true\"><rect x=\"2\" y=\"2\" width=\"20\" height=\"20\" rx=\"6\" fill=\"#6d5ce7\"/>" +
        "<path d=\"M8 17V7h8M8 12h6\" stroke=\"#fff\" stroke-width=\"2.2\" fill=\"none\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/></svg>";

    private const string IconHome = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M4 11l8-7 8 7v8a1 1 0 0 1-1 1h-5v-6h-4v6H5a1 1 0 0 1-1-1z\"/></svg>";
    private const string IconCube = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M12 3l8 4.5v9L12 21l-8-4.5v-9z M4 7.5l8 4.5 8-4.5 M12 12v9\"/></svg>";
    private const string IconGrid = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M4 4h7v7H4z M13 4h7v7h-7z M4 13h7v7H4z M13 13h7v7h-7z\"/></svg>";
    private const string IconChart = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M4 20h16 M7 16v-5 M12 16V6 M17 16v-8\"/></svg>";
    private const string IconKey = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M14 10a4 4 0 1 1-1.2-2.8 M12.8 12.8L20 20 M17 17l2-2 M15 15l1.5-1.5\"/><circle cx=\"9\" cy=\"10\" r=\"4\"/></svg>";
    private const string IconScript = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M6 3h9l4 4v14H6z M15 3v4h4 M9 12h7 M9 16h5\"/></svg>";

    private const string Css = """
        :root{color-scheme:light dark;--bg:#f6f6f8;--panel:#fff;--panel2:#fafafb;--text:#1b1b1f;--muted:#5f6068;--line:#e3e3e8;--line2:#efeff3;
          --accent:#5b4bd5;--accent-bg:#efedfc;--accent-text:#4a3bc0;--ok:#127a3e;--ok-bg:#e5f4ea;--warn:#8a5a00;--warn-bg:#fff4d6;--bad:#b4232c;--bad-bg:#fdecec;
          --code-bg:#f3f3f6;--top:#fff;--nav-on:#ecebf8;--shadow:0 1px 2px rgba(20,20,40,.05),0 1px 1px rgba(20,20,40,.03)}
        @media (prefers-color-scheme:dark){:root{--bg:#17171b;--panel:#202026;--panel2:#25252c;--text:#ececf1;--muted:#a3a3ad;--line:#34343c;--line2:#2b2b32;
          --accent:#a296ff;--accent-bg:#2e2a4a;--accent-text:#c3bbff;--ok:#5fd38d;--ok-bg:#1b3326;--warn:#f0c060;--warn-bg:#3a3016;--bad:#ff8a8f;--bad-bg:#3d1f22;
          --code-bg:#2a2a31;--top:#1d1d22;--nav-on:#2c2a40;--shadow:none}}
        *{box-sizing:border-box}html,body{margin:0}
        body{background:var(--bg);color:var(--text);font:14px/1.5 system-ui,-apple-system,"Segoe UI",Roboto,"Helvetica Neue",Arial,sans-serif;-webkit-font-smoothing:antialiased}
        a{color:var(--accent-text);text-decoration:none}a:hover{text-decoration:underline}
        code,pre{font-family:ui-monospace,"Cascadia Code","SF Mono",Menlo,Consolas,monospace;font-size:12.5px}
        code{background:var(--code-bg);padding:1px 5px;border-radius:4px;overflow-wrap:anywhere}
        .top{position:sticky;top:0;z-index:5;display:flex;align-items:center;gap:10px;height:48px;padding:0 16px;background:var(--top);border-bottom:1px solid var(--line)}
        .brand{display:flex;align-items:center;gap:8px;color:var(--text);font-weight:600}.brand:hover{text-decoration:none}
        .sep{color:var(--muted)}.crumb{color:var(--muted)}.grow{flex:1}
        .localnote{display:inline-flex;align-items:center;gap:6px;font-size:12px;color:var(--warn);background:var(--warn-bg);border-radius:999px;padding:3px 10px;white-space:nowrap}
        .localnote i{width:7px;height:7px;border-radius:50%;background:currentColor}
        .switch{display:flex;align-items:center;gap:6px;font-size:12px;color:var(--muted)}
        select{font:inherit;font-size:13px;color:var(--text);background:var(--panel);border:1px solid var(--line);border-radius:6px;padding:4px 8px}
        .shell{display:grid;grid-template-columns:232px 1fr;min-height:calc(100vh - 48px)}
        .side{border-right:1px solid var(--line);background:var(--panel);padding:12px 8px;position:sticky;top:48px;height:calc(100vh - 48px);overflow:auto;display:flex;flex-direction:column}
        .nav{display:flex;align-items:center;gap:10px;padding:7px 10px;border-radius:6px;color:var(--text);margin:1px 0}
        .nav:hover{background:var(--panel2);text-decoration:none}.nav.on{background:var(--nav-on);font-weight:600;position:relative}
        .nav.on::before{content:"";position:absolute;left:0;top:8px;bottom:8px;width:3px;border-radius:2px;background:var(--accent)}
        .nav svg,.rglyph svg{width:18px;height:18px;fill:none;stroke:currentColor;stroke-width:1.6;stroke-linejoin:round;stroke-linecap:round;flex:none}
        .nav.on svg{color:var(--accent)}
        .navhead{font-size:11px;text-transform:uppercase;letter-spacing:.06em;color:var(--muted);padding:14px 10px 4px}
        .navfoot{margin-top:auto;padding:12px 10px 4px;border-top:1px solid var(--line2);display:flex;flex-direction:column;gap:2px;font-size:12px}
        main{padding:20px 28px 48px;max-width:1280px;min-width:0}
        .resource{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:16px 20px;box-shadow:var(--shadow)}
        .rtitle{display:flex;gap:12px;align-items:center}
        .rglyph{display:grid;place-items:center;width:40px;height:40px;border-radius:10px;background:var(--accent-bg);color:var(--accent)}.rglyph svg{width:22px;height:22px}
        h1{font-size:20px;margin:0;line-height:1.2;font-weight:600}h2{font-size:15px;margin:0;font-weight:600}h3{font-size:15px;margin:0}
        .pagetitle{font-size:18px;margin:22px 0 12px}
        .sub{color:var(--muted);font-size:12.5px}.sub.wrap{max-width:46ch}.muted{color:var(--muted)}.small{font-size:12px}.strong{font-weight:600}
        .essentials{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,.7fr) minmax(0,1fr) minmax(0,1.5fr);gap:10px 24px;margin:16px 0 0;padding-top:14px;border-top:1px solid var(--line2)}
        .resource.compact{display:flex;align-items:center;gap:32px;padding:12px 20px}
        .resource.compact .rglyph{width:34px;height:34px}.resource.compact h1{font-size:17px}
        .resource.compact .essentials{display:flex;flex:1;gap:32px;margin:0;padding:0;border:0;justify-content:flex-end;flex-wrap:wrap}
        code.nowrap{word-break:normal;white-space:nowrap}
        .essentials div{min-width:0}.essentials .wide{grid-column:1/-1}
        .essentials dt{font-size:12px;color:var(--muted)}.essentials dd{margin:2px 0 0;overflow:hidden;text-overflow:ellipsis}
        .inlinecopy{display:inline-flex;align-items:center;gap:8px;max-width:100%}
        .lede{color:var(--muted);max-width:80ch;margin:0 0 14px}
        .cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:12px;margin:0 0 16px}
        .card{display:block;background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:14px 16px;color:var(--text);box-shadow:var(--shadow)}
        .card.link:hover{border-color:var(--accent);text-decoration:none}
        .card.alert{border-color:var(--bad)}.card.alert .cvalue{color:var(--bad)}
        .clabel{font-size:12px;color:var(--muted)}.cvalue{font-size:26px;font-weight:600;line-height:1.25;margin:2px 0;font-variant-numeric:tabular-nums}.csub{font-size:12px;color:var(--muted)}
        .grid2{display:grid;grid-template-columns:1fr 1fr;gap:16px}.grid2.wide-left{grid-template-columns:3fr 2fr}
        .panel{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:16px 20px;margin:0 0 16px;box-shadow:var(--shadow);min-width:0}
        .panel>header{display:flex;align-items:center;justify-content:space-between;gap:12px;margin:0 0 12px}
        .panel.flush{padding:0;overflow:hidden}.panel.flush>header{padding:14px 20px 0}.pad{padding:4px 20px 16px;margin:0}
        .kv{margin:0;display:grid;gap:0}.kv>div{display:grid;grid-template-columns:170px 1fr;gap:12px;padding:7px 0;border-bottom:1px solid var(--line2)}.kv>div:last-child{border-bottom:0}
        .kv dt{color:var(--muted)}.kv dd{margin:0;min-width:0}
        .tablewrap{overflow-x:auto}
        table{width:100%;border-collapse:collapse;font-size:13.5px}
        th{text-align:left;font-weight:600;font-size:12px;color:var(--muted);padding:10px 14px;border-bottom:1px solid var(--line);white-space:nowrap;background:var(--panel2)}
        td{padding:10px 14px;border-bottom:1px solid var(--line2);vertical-align:top}
        tbody tr:last-child td{border-bottom:0}
        tfoot td{border-top:1px solid var(--line);font-weight:600;background:var(--panel2)}
        th.num,td.num{text-align:right;font-variant-numeric:tabular-nums;white-space:nowrap}
        tr.rowlink{cursor:pointer}tr.rowlink:hover td{background:var(--panel2)}
        .state{display:inline-flex;align-items:center;gap:6px;white-space:nowrap}.state i{width:8px;height:8px;border-radius:50%;background:currentColor}
        .state.ok{color:var(--ok)}.state.warn{color:var(--warn)}.state.bad{color:var(--bad)}
        .status{display:inline-block;font-size:12px;font-weight:600;border-radius:4px;padding:0 6px}.status.good{color:var(--ok);background:var(--ok-bg)}.status.bad{color:var(--bad);background:var(--bad-bg)}
        .chips{display:inline-flex;flex-wrap:wrap;gap:6px}
        .chip{display:inline-block;white-space:nowrap;font-size:12px;border:1px solid var(--line);border-radius:999px;padding:1px 9px;background:var(--panel2);color:var(--text)}
        .chip.accent{border-color:transparent;background:var(--accent-bg);color:var(--accent-text)}
        .callout{border-radius:8px;padding:10px 14px;margin-top:12px}.callout ul{margin:6px 0 0;padding-left:18px}.callout.err{background:var(--bad-bg);color:var(--bad)}
        .callout.err code{background:transparent;color:inherit}
        .btn{display:inline-block;font:inherit;font-weight:600;font-size:13px;border-radius:6px;padding:6px 14px;background:var(--accent);color:#fff;border:1px solid var(--accent);cursor:pointer}
        .btn:hover{text-decoration:none;filter:brightness(1.07)}
        @media (prefers-color-scheme:dark){.btn{color:#17171b}}
        .btn.ghost{background:transparent;color:var(--accent-text);border-color:var(--line)}.btn.small{padding:2px 10px;font-size:12px}
        .field{margin:0 0 12px}.field label{display:block;font-size:12px;color:var(--muted);margin-bottom:4px}
        .fieldrow{display:flex;gap:8px;align-items:stretch}
        .fieldrow code{flex:1;display:block;padding:7px 10px;border:1px solid var(--line);background:var(--panel2);border-radius:6px;font-size:13px;min-width:0}
        .copy{font:inherit;font-size:12px;font-weight:600;color:var(--accent-text);background:var(--panel);border:1px solid var(--line);border-radius:6px;padding:4px 12px;cursor:pointer;white-space:nowrap}
        .copy:hover{border-color:var(--accent)}.copy.mini{padding:1px 8px}
        .crumbs{font-size:13px;color:var(--muted);margin:20px 0 0;display:flex;gap:6px}.pagetitle.tight{margin-top:2px}
        .tabs{display:flex;gap:2px;border-bottom:1px solid var(--line);margin:0 0 12px;overflow-x:auto}
        .tab{font:inherit;font-size:13px;background:none;border:0;border-bottom:2px solid transparent;padding:8px 12px;color:var(--muted);cursor:pointer;white-space:nowrap}
        .tab.on{color:var(--text);border-bottom-color:var(--accent);font-weight:600}.tab:hover{color:var(--text)}
        .code{position:relative}.code .copy{position:absolute;top:8px;right:8px}
        pre{margin:0;background:var(--code-bg);border:1px solid var(--line);border-radius:8px;padding:14px 16px;overflow:auto;line-height:1.55;color:var(--text)}
        .models{display:grid;grid-template-columns:repeat(auto-fill,minmax(300px,1fr));gap:14px}
        .model{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:16px;box-shadow:var(--shadow);display:flex;flex-direction:column;gap:12px}
        .mhead{display:flex;gap:12px;align-items:center}
        .glyph{display:grid;place-items:center;width:40px;height:40px;border-radius:10px;background:var(--accent-bg);color:var(--accent-text);font-weight:700;font-size:14px;flex:none}
        .mdeps{display:flex;flex-direction:column;gap:6px;border-top:1px solid var(--line2);padding-top:10px}
        .deplink{display:flex;justify-content:space-between;gap:8px;font-weight:600}.deplink span{color:var(--muted);font-weight:400;font-size:12.5px}
        .livebar{display:flex;align-items:center;gap:10px;font-size:12.5px;color:var(--muted);margin:-4px 0 12px}
        .pulse{width:8px;height:8px;border-radius:50%;background:var(--ok);box-shadow:0 0 0 0 var(--ok);animation:pulse 2s infinite}
        .paused .pulse{animation:none;background:var(--muted)}
        @keyframes pulse{0%{box-shadow:0 0 0 0 color-mix(in srgb,var(--ok) 60%,transparent)}70%{box-shadow:0 0 0 7px transparent}100%{box-shadow:0 0 0 0 transparent}}
        .empty{max-width:560px;margin:60px auto;text-align:center}.empty p{color:var(--muted)}
        #toast{position:fixed;bottom:20px;left:50%;transform:translateX(-50%) translateY(20px);opacity:0;background:var(--text);color:var(--bg);padding:6px 14px;border-radius:6px;font-size:13px;transition:.2s;pointer-events:none}
        #toast.show{opacity:1;transform:translateX(-50%)}
        @media (max-width:900px){.shell{grid-template-columns:1fr}.side{display:none}.grid2,.grid2.wide-left{grid-template-columns:1fr}.essentials{grid-template-columns:1fr 1fr}main{padding:16px}.localnote{display:none}}
        """;

    // Reads everything from the DOM; nothing from the seed is ever placed inside this script.
    private const string Js = """
        (function(){
          var toast=document.getElementById('toast'),tt;
          function say(m){toast.textContent=m;toast.classList.add('show');clearTimeout(tt);tt=setTimeout(function(){toast.classList.remove('show')},1400);}
          function copy(text){
            if(navigator.clipboard&&window.isSecureContext){return navigator.clipboard.writeText(text);}
            var t=document.createElement('textarea');t.value=text;t.style.position='fixed';t.style.opacity='0';document.body.appendChild(t);t.select();
            try{document.execCommand('copy');}finally{document.body.removeChild(t);}return Promise.resolve();
          }
          document.addEventListener('click',function(e){
            var c=e.target.closest('[data-copy]');
            if(c){var el=document.getElementById(c.getAttribute('data-copy'));if(el){copy(el.textContent).then(function(){say('Copied');});}return;}
            var t=e.target.closest('[data-tab]');
            if(t){var bar=t.parentNode,sec=bar.parentNode;
              bar.querySelectorAll('[data-tab]').forEach(function(x){var on=x===t;x.classList.toggle('on',on);x.setAttribute('aria-selected',on?'true':'false');});
              sec.querySelectorAll('[data-pane]').forEach(function(p){p.hidden=p.getAttribute('data-pane')!==t.getAttribute('data-tab');});return;}
            var r=e.target.closest('tr[data-href]');
            if(r&&!e.target.closest('a,button')){location.href=r.getAttribute('data-href');}
          });
          var sel=document.getElementById('acct');if(sel){sel.addEventListener('change',function(){sel.form.submit();});}
          var live=document.getElementById('live');
          if(live){
            var paused=false,btn=document.getElementById('pause'),bar=btn.parentNode;
            btn.addEventListener('click',function(){paused=!paused;btn.textContent=paused?'Resume':'Pause';bar.classList.toggle('paused',paused);});
            setInterval(function(){
              if(paused||document.hidden)return;
              fetch(location.href,{headers:{'Accept':'text/html'},cache:'no-store'}).then(function(r){return r.ok?r.text():null;}).then(function(h){
                if(!h)return;var d=new DOMParser().parseFromString(h,'text/html');var n=d.getElementById('live');
                if(n){live.innerHTML=n.innerHTML;var u=d.getElementById('updated');if(u)document.getElementById('updated').textContent=u.textContent;}
              }).catch(function(){});
            },5000);
          }
        })();
        """;
}
