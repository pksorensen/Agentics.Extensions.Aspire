using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>One commit on the project's branch, as the git host's <c>/log</c> reports it.</summary>
public sealed record PipelineCommit(string Sha, string Message, string Author, DateTimeOffset WhenUtc)
{
    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
}

/// <summary>
/// DEMO → PROD per project (port contract P§4.3). DEMO is the newest commit on the branch, read from the
/// git host on every call; PROD is the commit an admin approved. Only reports from a deployer and the
/// approval are stored (in <c>state.json</c>). A 10 s poll, and in container mode the git host's push
/// webhook, announce new commits as <c>pipeline.commit</c> activity.
/// </summary>
public sealed class Pipelines(EmulatorConfig config, PlatformStore store, IHttpClientFactory http, ILogger<Pipelines> log)
    : BackgroundService
{
    public const int CommitLimit = 10;
    private static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(3);
    private readonly HashSet<string> _hooked = new(StringComparer.Ordinal);

    private GitConfig Git => config.Git;

    private string RepoPath(string project) =>
        $"{Git.Url}/_mgmt/repos/{Uri.EscapeDataString(Git.Owner!)}/{Uri.EscapeDataString(project)}/repo";

    /// <summary>The newest commits on the branch. <c>Ok</c> is false when the git host could not be asked;
    /// a repo nobody pushed to yet is ok with no commits.</summary>
    public async Task<(bool Ok, List<PipelineCommit> Commits)> CommitsAsync(string project, int limit, CancellationToken ct)
    {
        if (!Git.Enabled) return (false, []);
        lock (store.Gate)
            if (store.Project(project)?.Repo is not { State: "ready" }) return (false, []);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(LogTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{RepoPath(project)}/log?ref={Uri.EscapeDataString("refs/heads/" + Git.Branch)}&limit={limit}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Git.AdminToken ?? "");
            using var response = await http.CreateClient(GitHost.ClientName).SendAsync(request, cts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return (true, []); // nothing pushed to the branch yet
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Git host answered {Status} for the log of {Project}", (int)response.StatusCode, project);
                return (false, []);
            }
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token)) is not JsonArray array) return (true, []);
            var commits = new List<PipelineCommit>();
            foreach (var c in array.OfType<JsonObject>())
            {
                var sha = c["hash"]?.GetValue<string>() ?? "";
                if (sha.Length == 0) continue;
                var message = (c["message"]?.GetValue<string>() ?? "").Trim().Split('\n')[0].Trim();
                var when = Date(c["committerWhen"]) ?? Date(c["authorWhen"]) ?? DateTimeOffset.UtcNow;
                commits.Add(new PipelineCommit(sha, message, c["authorName"]?.GetValue<string>() ?? "", when.ToUniversalTime()));
            }
            return (true, commits);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("Git host not reachable for the log of {Project}: {Message}", project, e.Message);
            return (false, []);
        }
    }

    private static DateTimeOffset? Date(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) && d.Year > 1 ? d : null;

    /// <summary>Announces a new head once (activity <c>pipeline.commit</c>).</summary>
    public void ObserveHead(string project, PipelineCommit? head)
    {
        if (head is null) return;
        lock (store.Gate)
        {
            var record = store.Project(project);
            if (record is null) return;
            record.Pipeline ??= new PipelineRecord();
            if (string.Equals(record.Pipeline.LastHead, head.Sha, StringComparison.OrdinalIgnoreCase)) return;
            record.Pipeline.LastHead = head.Sha;
            store.Save();
            store.AppendActivity(new ActivityRecord
            {
                At = DateTimeOffset.UtcNow,
                Actor = head.Author,
                Kind = "pipeline.commit",
                Project = project,
                Text = $"{head.Author} pushed {head.ShortSha} \"{head.Message}\" to {project}. DEMO runs it; PROD waits for approval.",
                Link = $"#/projects/{project}",
            });
        }
    }

    /// <summary>The pipeline document (P§4.3). Call with <see cref="PlatformStore.Gate"/> held.</summary>
    public JsonObject View(ProjectRecord project, List<PipelineCommit> commits, bool gitOk, DateTimeOffset now)
    {
        var urls = Git.Pipelines.GetValueOrDefault(project.Id);
        var record = project.Pipeline;
        var head = commits.FirstOrDefault();

        var demo = new JsonObject { ["state"] = "none", ["commit"] = null, ["sinceUtc"] = null, ["url"] = null, ["reported"] = false };
        if (head is not null)
        {
            var reported = record?.DemoReported is { } r && string.Equals(r, head.Sha, StringComparison.OrdinalIgnoreCase);
            // Once a deployer reports for this project, DEMO is deploying until it reports this commit.
            // Without one, it is deploying for DeploySeconds after the commit time.
            var live = reported || (record?.DemoReported is null && now - head.WhenUtc >= TimeSpan.FromSeconds(Git.DeploySeconds));
            demo["state"] = live ? "live" : "deploying";
            demo["commit"] = head.Sha;
            demo["sinceUtc"] = Time.Iso(reported ? record!.DemoReportedAt ?? head.WhenUtc : head.WhenUtc);
            demo["url"] = urls?.Demo;
            demo["reported"] = reported;
        }

        // An approval is a record, not a git read: it stays visible while the git host is down.
        var prodApproval = record?.Prod;
        var prod = new JsonObject
        {
            ["state"] = prodApproval is null ? "none" : "live",
            ["commit"] = prodApproval?.Commit,
            ["message"] = prodApproval?.Message,
            ["approvedBy"] = prodApproval?.ApprovedBy,
            ["approvedByUsername"] = prodApproval?.ApprovedByUsername,
            ["approvedOn"] = Time.Iso(prodApproval?.ApprovedOn),
            ["reason"] = prodApproval?.Reason,
            ["url"] = prodApproval is null ? null : urls?.Prod,
        };

        int pending;
        if (commits.Count == 0) pending = 0;
        else if (prodApproval is null) pending = commits.Count;
        else
        {
            var index = commits.FindIndex(c => string.Equals(c.Sha, prodApproval.Commit, StringComparison.OrdinalIgnoreCase));
            pending = index < 0 ? commits.Count : index;
        }

        return new JsonObject
        {
            ["project"] = project.Id,
            ["remote"] = $"{config.PublicUrl}/x/agentics/git/{project.Id}.git",
            ["commits"] = new JsonArray(commits.Select(c => (JsonNode)new JsonObject
            {
                ["sha"] = c.Sha, ["shortSha"] = c.ShortSha, ["message"] = c.Message, ["author"] = c.Author, ["whenUtc"] = Time.Iso(c.WhenUtc),
            }).ToArray()),
            ["environments"] = new JsonObject { ["demo"] = demo, ["prod"] = prod },
            ["pendingChanges"] = pending,
        };
    }

    /// <summary>Registers the platform's push webhook on a repo (container mode only). Best effort.</summary>
    private async Task HookAsync(string project, CancellationToken ct)
    {
        if (!Git.HookEnabled || Git.HookUrl is null || _hooked.Contains(project)) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(LogTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Put, $"{RepoPath(project)}/webhooks/platform")
            {
                Content = JsonContent.Create(new { url = Git.HookUrl, secret = Git.HookSecret }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Git.AdminToken ?? "");
            using var response = await http.CreateClient(GitHost.ClientName).SendAsync(request, cts.Token);
            if (response.IsSuccessStatusCode) _hooked.Add(project);
            else log.LogWarning("Git host answered {Status} registering the push webhook of {Project}", (int)response.StatusCode, project);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
        }
    }

    /// <summary>One poll pass: every project with a ready repo.</summary>
    public async Task PollAsync(CancellationToken ct)
    {
        if (!Git.Enabled) return;
        List<string> ids;
        lock (store.Gate)
            ids = store.Doc.Projects.Where(p => p.Repo is { State: "ready" }).Select(p => p.Id).ToList();
        foreach (var id in ids)
        {
            await HookAsync(id, ct);
            var (ok, commits) = await CommitsAsync(id, 1, ct);
            if (ok) ObserveHead(id, commits.FirstOrDefault());
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Git.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PollAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("Pipeline poll failed: {Message}", e.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(Git.ReconcileSeconds), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}

/// <summary>The pipeline endpoints of port contract P§4.3, under <c>/x/agentics</c>.</summary>
internal static class PipelineEndpoints
{
    public static void Map(RouteGroupBuilder x)
    {
        x.MapGet("/projects/{p}/pipeline", Get);
        x.MapPost("/projects/{p}/pipeline/approve", Approve);
        x.MapPost("/projects/{p}/pipeline/environments/{env}/deployed", Deployed);
        x.MapGet("/projects/{p}/pipeline.json", Public);
        x.MapPost("/hooks/git", Hook);
    }

    private static bool Enabled(HttpContext context) => context.RequestServices.GetRequiredService<EmulatorConfig>().Git.Enabled;

    private static async Task<IResult> Get(HttpContext context, string p, Pipelines pipelines, PlatformStore store)
    {
        if (!Enabled(context)) return Results.NotFound();
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        lock (store.Gate)
            if ((Ids.IsId(p) ? store.Project(p) : null) is not { } project || ControlPlane.Membership(project, caller) is null)
                return Problem.NotFound(context, $"No project '{p}'.");
        var (ok, commits) = await pipelines.CommitsAsync(p, Pipelines.CommitLimit, context.RequestAborted);
        if (ok) pipelines.ObserveHead(p, commits.FirstOrDefault());
        lock (store.Gate)
        {
            if (store.Project(p) is not { } project) return Problem.NotFound(context, $"No project '{p}'.");
            return Json(pipelines.View(project, commits, ok, DateTimeOffset.UtcNow));
        }
    }

    /// <summary>Approve exactly the commit DEMO runs (never "the newest" implicitly). Needs <c>ai.admin</c>:
    /// a browser gets it by a step-up sign-in and keeps it in memory only (O-04 a).</summary>
    private static async Task<IResult> Approve(HttpContext context, string p, Pipelines pipelines, PlatformStore store)
    {
        if (!Enabled(context)) return Results.NotFound();
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        lock (store.Gate)
            if ((Ids.IsId(p) ? store.Project(p) : null) is not { } project || ControlPlane.Membership(project, caller) is null)
                return Problem.NotFound(context, $"No project '{p}'.");
        if (!caller.IsAdmin) return Problem.Scope(context, "ai.admin");
        bool hasRepo;
        lock (store.Gate) hasRepo = store.Project(p)?.Repo is not null;
        if (!hasRepo) return Problem.Of(context, 409, "nothing_to_approve", $"{p} has no repository, so DEMO runs nothing.");

        JsonObject? body;
        try { body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted) as JsonObject; }
        catch (JsonException) { body = null; }
        var commit = Grants.Str(body?["commit"])?.Trim();
        if (string.IsNullOrEmpty(commit)) return Problem.Invalid(context, "Body {\"commit\": \"<full sha>\"} is required: approval never takes the newest commit implicitly.");
        var reason = Grants.Str(body?["reason"]);

        // Always the live head, never a cached one: a push that lands while IT looks is never approved unseen.
        var (ok, commits) = await pipelines.CommitsAsync(p, Pipelines.CommitLimit, context.RequestAborted);
        if (!ok) return Problem.Of(context, 503, "git_unavailable", "The git host cannot be asked for DEMO's commit right now. Try again shortly.");
        var head = commits.FirstOrDefault();
        if (head is null) return Problem.Of(context, 409, "nothing_to_approve", $"Nothing has been pushed to {p}'s DEMO yet.");
        if (!string.Equals(head.Sha, commit, StringComparison.OrdinalIgnoreCase))
            return Problem.Of(context, 409, "commit_not_on_demo", $"DEMO runs {head.ShortSha}, not {commit}. Reload and approve what DEMO runs.",
                b => b["demoCommit"] = head.Sha);
        pipelines.ObserveHead(p, head);

        lock (store.Gate)
        {
            if (store.Project(p) is not { } project) return Problem.NotFound(context, $"No project '{p}'.");
            project.Pipeline ??= new PipelineRecord();
            var now = DateTimeOffset.UtcNow;
            project.Pipeline.Prod = new ProdApproval
            {
                Commit = head.Sha,
                Message = head.Message,
                ApprovedBy = caller.Name,
                ApprovedByUsername = caller.Username,
                ApprovedOn = now,
                Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            };
            store.Save();
            store.AppendActivity(new ActivityRecord
            {
                At = now,
                Actor = caller.Name,
                Kind = "pipeline.approved",
                Project = p,
                Text = $"{caller.Name} approved {head.ShortSha} \"{head.Message}\" of {p} for PROD.",
                Link = $"#/projects/{p}",
            });
            return Json(pipelines.View(project, commits, ok, now));
        }
    }

    /// <summary>A deployer (the reader secret R, or the project's own key) reports the commit it runs.</summary>
    private static async Task<IResult> Deployed(HttpContext context, string p, string env, PlatformStore store)
    {
        if (!Enabled(context)) return Results.NotFound();
        var who = GitEndpoints.Identify(context, GitEndpoints.Presented(context.Request));
        if (who.Kind == GitEndpoints.Kind.None) return Problem.Unauthorized(context, "Use the reader secret (aipgr_) or the project's key (aip_).");
        if (!(who.Kind == GitEndpoints.Kind.Reader || (who.Kind == GitEndpoints.Kind.Key && who.KeyProject == p)))
            return Problem.Of(context, 403, "forbidden", $"Only the reader secret or {p}'s own key may report a deployment of {p}.");
        if (env is not ("demo" or "prod")) return Problem.NotFound(context, $"No environment '{env}'. Environments are demo and prod.");

        JsonObject? body;
        try { body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted) as JsonObject; }
        catch (JsonException) { body = null; }
        var commit = Grants.Str(body?["commit"])?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(commit) || commit.Length != 40 || !commit.All(Uri.IsHexDigit))
            return Problem.Invalid(context, "Body {\"commit\": \"<40-hex sha>\"} is required.");

        lock (store.Gate)
        {
            if ((Ids.IsId(p) ? store.Project(p) : null) is not { } project) return Problem.NotFound(context, $"No project '{p}'.");
            project.Pipeline ??= new PipelineRecord();
            var now = DateTimeOffset.UtcNow;
            if (env == "prod")
            {
                if (project.Pipeline.Prod is not { } prod || !string.Equals(prod.Commit, commit, StringComparison.OrdinalIgnoreCase))
                    return Problem.Of(context, 409, "commit_not_approved", $"{commit[..7]} is not the commit approved for {p}'s PROD.");
                project.Pipeline.ProdReported = commit;
                project.Pipeline.ProdReportedAt = now;
            }
            else
            {
                project.Pipeline.DemoReported = commit;
                project.Pipeline.DemoReportedAt = now;
            }
            store.Save();
        }
        return Results.NoContent();
    }

    /// <summary>Anonymous, for the Foundry emulator's <c>show_pipeline</c>: the PROD approval only, no
    /// commit list, no address, no person identifier beyond the approver's display name.</summary>
    private static IResult Public(HttpContext context, string p, PlatformStore store)
    {
        if (!Enabled(context)) return Results.NotFound();
        lock (store.Gate)
        {
            if ((Ids.IsId(p) ? store.Project(p) : null) is not { } project) return Results.NotFound();
            JsonNode? prod = project.Pipeline?.Prod is { } a
                ? new JsonObject { ["commit"] = a.Commit, ["message"] = a.Message, ["approvedBy"] = a.ApprovedBy, ["approvedOn"] = Time.Iso(a.ApprovedOn) }
                : null;
            context.Response.Headers.CacheControl = "no-store";
            return Json(new JsonObject { ["prod"] = prod, ["domain"] = null });
        }
    }

    /// <summary>pks-agent-git's signed <c>repository.pushed</c> webhook (container mode).</summary>
    private static async Task<IResult> Hook(HttpContext context, EmulatorConfig config, Pipelines pipelines)
    {
        if (!config.Git.HookEnabled) return Results.NotFound();
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        var raw = buffer.ToArray();
        var timestamp = context.Request.Headers["X-Agentics-Timestamp"].ToString();
        var signature = context.Request.Headers["X-Agentics-Signature"].ToString();
        if (!long.TryParse(timestamp, out var seconds)
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > 300
            || !signature.StartsWith("sha256=", StringComparison.Ordinal))
            return Results.Text("Unsigned or stale webhook.\n", "text/plain", statusCode: 401);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(config.Git.HookSecret!),
            (byte[])[.. Encoding.UTF8.GetBytes(timestamp + "."), .. raw]);
        byte[] given;
        try { given = Convert.FromHexString(signature[7..]); }
        catch (FormatException) { given = []; }
        if (!CryptographicOperations.FixedTimeEquals(expected, given))
            return Results.Text("Bad webhook signature.\n", "text/plain", statusCode: 401);

        JsonObject? body;
        try { body = JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { body = null; }
        var project = Grants.Str(body?["project"]);
        var owner = Grants.Str(body?["owner"]);
        var branchRef = "refs/heads/" + config.Git.Branch;
        var touchesBranch = body?["updates"] is JsonArray updates
            && updates.OfType<JsonObject>().Any(u => Grants.Str(u["ref"]) == branchRef);
        if (Grants.Str(body?["type"]) == "repository.pushed" && touchesBranch && owner == config.Git.Owner && Ids.IsId(project))
        {
            var (ok, commits) = await pipelines.CommitsAsync(project!, 1, context.RequestAborted);
            if (ok) pipelines.ObserveHead(project!, commits.FirstOrDefault());
        }
        return Results.NoContent();
    }

    private static IResult Json(JsonObject body) => Results.Content(body.ToJsonString(Wire.Options), "application/json");
}
