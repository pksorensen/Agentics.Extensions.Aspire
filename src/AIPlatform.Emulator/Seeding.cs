using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary><c>seedProjects[]</c>, applied create-if-missing at every start (spec §8.5): re-applying
/// configuration never overwrites state changed at runtime. A seeded registration gets no key.</summary>
internal static class Seeding
{
    public static void Apply(EmulatorConfig config, PlatformStore store, ILogger log)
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
                        Grants.Compute(config, project, reg, request);
                        store.Doc.Registrations.Add(reg);
                        changed = true;
                    }
                }
            }
            if (changed) store.Save();
        }
    }
}
