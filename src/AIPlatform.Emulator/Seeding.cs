using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary><c>seedProjects[]</c>, applied create-if-missing at every start (spec §8.5): re-applying
/// configuration never overwrites state changed at runtime. A seeded registration gets no key.</summary>
internal static class Seeding
{
    public static void Apply(EmulatorConfig config, PlatformStore store, ILogger log, Func<UpstreamConfig, IReadOnlyCollection<string>?>? counted = null)
    {
        lock (store.Gate)
        {
            var changed = false;
            foreach (var seed in config.SeedProjects)
            {
                if (!Ids.IsId(seed.Id))
                {
                    log.LogWarning("Seed project '{Id}' skipped: not a valid project id", seed.Id);
                    continue;
                }
                var project = store.Project(seed.Id);
                if (project is null)
                {
                    project = new ProjectRecord
                    {
                        Id = seed.Id,
                        DisplayName = string.IsNullOrWhiteSpace(seed.DisplayName) ? seed.Id : seed.DisplayName,
                        Tier = seed.Tier is { } t && config.Tiers.ContainsKey(t) ? t : config.DefaultTier,
                        CreatedAt = DateTimeOffset.UtcNow,
                    };
                    if (seed.Owner is { Length: > 0 } owner) project.Members[owner] = "owner";
                    foreach (var m in seed.Members) project.Members.TryAdd(m, "member");
                    foreach (var (role, model) in seed.RoleMapping ?? []) project.RoleMapping[role] = model?.DeepClone();
                    store.Doc.Projects.Add(project);
                    changed = true;
                }
                // Attributes and data grants (P§8.2): filled when missing, so a state from before they existed gets them.
                if (project.Attributes is null && seed.Attributes is { Count: > 0 } attributes)
                {
                    project.Attributes = Domain.CleanAttributes(attributes);
                    changed = true;
                }
                foreach (var product in seed.DataProducts ?? [])
                    if (!store.Doc.DataGrants.Any(g => g.Project == project.Id && g.DataProduct == product))
                    {
                        store.Doc.DataGrants.Add(new DataGrantRecord { Project = project.Id, DataProduct = product, GrantedAt = DateTimeOffset.UtcNow, GrantedBy = "seed" });
                        changed = true;
                    }
                // Opt-in repo (P§8.2): marked pending here, made by the git reconcile loop.
                if (seed.Repo && config.Git.Enabled && project.Repo is null)
                {
                    project.Repo = new RepoRecord { State = "pending", UpdatedAt = DateTimeOffset.UtcNow };
                    changed = true;
                }

                foreach (var app in seed.Apps ?? [])
                {
                    if (!Ids.IsId(app.Id) || !ControlPlane.Stages.ContainsKey(app.Stage)) continue;
                    if (store.App(project.Id, app.Id) is null)
                    {
                        store.Doc.Apps.Add(new AppRecord
                        {
                            Project = project.Id, Id = app.Id, DisplayName = app.DisplayName ?? app.Id,
                            Owner = seed.Owner ?? "", CreatedAt = DateTimeOffset.UtcNow,
                            Source = app.Request?["source"] is JsonObject s ? (JsonObject)s.DeepClone() : null,
                        });
                        changed = true;
                    }
                    if (store.Registration(project.Id, app.Id, app.Stage) is null)
                    {
                        var request = app.Request ?? new JsonObject { ["roles"] = new JsonArray(new JsonObject { ["name"] = "chat" }) };
                        if (Grants.Validate(request) is { } invalid)
                        {
                            log.LogWarning("Seed registration {Project}/{App} skipped: {Message}", project.Id, app.Id, invalid.Message);
                            continue;
                        }
                        var reg = new RegistrationRecord { Project = project.Id, App = app.Id, Stage = app.Stage, CreatedAt = DateTimeOffset.UtcNow };
                        Grants.Compute(config, project, reg, request, counted);
                        store.Doc.Registrations.Add(reg);
                        changed = true;
                    }
                }
            }
            // Seed activity: once into a fresh state, dated relative to that first start (P§4.9).
            if (!store.Doc.SeedActivityWritten && config.SeedActivity.Count > 0)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var line in config.SeedActivity.OrderByDescending(a => a.HoursAgo))
                    store.AppendActivity(new ActivityRecord
                    {
                        At = now.AddHours(-Math.Max(0, line.HoursAgo)),
                        Actor = line.Actor ?? config.Platform.Operator,
                        Kind = "seed",
                        Project = string.IsNullOrWhiteSpace(line.Project) ? null : line.Project,
                        Text = line.Text,
                        Link = line.Link,
                    });
                store.Doc.SeedActivityWritten = true;
                changed = true;
            }
            if (changed) store.Save();
        }
    }
}
