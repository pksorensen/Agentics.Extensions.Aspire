using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>
/// Turns a spec §8.7 request into a grant: model-role resolution (spec §10.2), then the boundary,
/// attestation and protocol filters (contracts C§3.6), then limits.
/// </summary>
internal static class Grants
{
    public sealed record RequestError(string Message);

    /// <summary>Validates the request body's shape. Null when it is well-formed.</summary>
    public static RequestError? Validate(JsonObject body)
    {
        if (body["roles"] is not JsonArray roles) return new("'roles' is required and must be an array.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in roles)
        {
            if (node is not JsonObject role) return new("Each role must be an object.");
            var name = Str(role["name"]);
            if (!Ids.IsModelName(name)) return new($"Role name '{name}' is not a valid model role (spec §5.4).");
            if (!seen.Add(name!)) return new($"Role '{name}' is listed twice.");
            if (role["protocols"] is not null and not JsonArray) return new($"role '{name}': 'protocols' must be an array.");
            if (role["boundary"] is not null and not JsonArray) return new($"role '{name}': 'boundary' must be an array.");
            if (role["prefer"] is not null and not JsonArray) return new($"role '{name}': 'prefer' must be an array.");
        }
        if (body["dataBoundary"] is not null and not JsonArray) return new("'dataBoundary' must be an array.");
        if (body["context"] is JsonObject context)
        {
            foreach (var (key, value) in context)
            {
                if (!Ids.IsContextKey(key)) return new($"Context key '{key}' must match ^[A-Za-z][A-Za-z0-9]*$.");
                if (value is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.String) return new($"Context value '{key}' must be a string.");
            }
        }
        else if (body["context"] is not null) return new("'context' must be an object of strings.");
        if (body["requestedLimits"] is not null and not JsonObject) return new("'requestedLimits' must be an object.");
        if (body["recording"] is JsonValue rec && rec.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            return new("'recording' must be a boolean.");
        return null;
    }

    internal static string? Str(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : null;

    internal static List<string> Strings(JsonNode? node) =>
        node is JsonArray a ? a.Select(Str).Where(s => s is not null).Select(s => s!).ToList() : [];

    private static string Join(IEnumerable<string> values) => string.Join(", ", values);

    /// <summary>Computes the grant into <paramref name="reg"/>. Status <c>active</c> or <c>denied</c> in slice 1.</summary>
    /// <param name="counted">The limits a platform component counts at the request for an upstream on the passthrough
    /// data plane (<see cref="Native.NativeCapabilities.CountedLimits"/>); null: none.</param>
    public static void Compute(EmulatorConfig config, ProjectRecord project, RegistrationRecord reg, JsonObject body,
        Func<UpstreamConfig, IReadOnlyCollection<string>?>? counted = null)
    {
        var reasons = new List<Reason>();
        var roles = new Dictionary<string, GrantedRole>(StringComparer.Ordinal);
        var projectBoundary = config.ProjectPolicy.DataBoundary;
        var requested = Strings(body["dataBoundary"]);
        var boundary = requested.Count > 0 ? requested : [.. projectBoundary];
        var floor = config.ProjectPolicy.AttestationFloor;
        if (Str(body["minimumAttestation"]) is { } minimum && !Geo.MeetsFloor(floor, minimum)) floor = minimum;
        var denied = false;

        foreach (var role in body["roles"]!.AsArray().OfType<JsonObject>())
        {
            var name = Str(role["name"])!;
            var kind = Str(role["kind"]) ?? "chat";
            var required = Strings(role["protocols"]);
            if (kind == "embedding" && !required.Contains("openai.embeddings")) required.Add("openai.embeddings");
            var roleBoundary = Strings(role["boundary"]);

            void Deny(string code, string message)
            {
                reasons.Add(new Reason { Code = code, Message = $"role '{name}': {message}" });
                denied = true;
            }

            // A protocol no platform model speaks at all: no resolution can help (C§3.10 'embed').
            var missing = required.FirstOrDefault(p => !config.Models.Any(m => m.Protocols.Contains(p)));
            if (missing is not null) { Deny("protocol.unavailable", $"no platform model speaks {missing}"); continue; }

            var model = Resolve(config, project, reg.Stage, name, role, boundary, required);
            if (model is null) { Deny("role.unknown", "not mapped by the project, not a platform model and not a well-known role"); continue; }

            var withinRequest = Geo.Within(model.Geography, boundary);
            var withinProject = Geo.Within(model.Geography, projectBoundary);
            var withinRole = roleBoundary.Count == 0 || Geo.Within(model.Geography, roleBoundary);
            if (!withinRequest || !withinProject || !withinRole)
            {
                var limit = !withinRequest ? boundary : !withinProject ? projectBoundary : roleBoundary;
                Deny("boundary.unmeetable", $"{model.Id} is served in {Join(model.Geography)}, outside {Join(limit)}");
                continue;
            }
            if (!Geo.MeetsFloor(model.Attestation, floor))
            {
                Deny("attestation.below_floor", $"{model.Id} is attested '{model.Attestation}', below the floor '{floor}'");
                continue;
            }
            var unspoken = required.FirstOrDefault(p => !model.Protocols.Contains(p));
            if (unspoken is not null)
            {
                Deny("protocol.unavailable", $"{model.Id} does not speak {unspoken}");
                continue;
            }
            roles[name] = new GrantedRole { Model = model.Id, Geography = [.. model.Geography], Attestation = model.Attestation, Protocols = [.. model.Protocols] };
        }

        // Limits: the tier's, lowered (never raised) by the request; a cap is a reason, not a denial.
        var tier = config.Tiers.GetValueOrDefault(project.Tier) ?? config.Tiers[config.DefaultTier];
        var limits = new Limits { TokensPerMinute = tier.TokensPerMinute, TokensPerMonth = tier.TokensPerMonth, RequestsPerMinute = tier.RequestsPerMinute };
        if (body["requestedLimits"] is JsonObject rl)
        {
            void Cap(string member, long policy, Action<long> set)
            {
                if (rl[member] is not JsonValue v || !v.TryGetValue<long>(out var asked) || asked <= 0) return;
                if (policy > 0 && asked > policy)
                    reasons.Add(new Reason { Code = "limits.capped", Message = $"{member} capped at {policy} by tier '{project.Tier}'" });
                else set(asked);
            }
            Cap("tokensPerMinute", limits.TokensPerMinute, v => limits.TokensPerMinute = v);
            Cap("tokensPerMonth", limits.TokensPerMonth, v => limits.TokensPerMonth = v);
            // Counted at admission on both data planes (LimitWindows), so a self-limit is always enforced [D9.7-4].
            Cap("requestsPerMinute", limits.RequestsPerMinute, v => limits.RequestsPerMinute = v);
        }
        // Spec §9.7 [D9.7-7]: on the passthrough plane the platform reads no answer, so it learns tokens from the
        // upstream's usage report, late, or never; it cannot bound a token limit's overshoot. Unless a platform
        // component in front of the upstream counts that limit at the request (a proxy or API management the operator
        // runs), the limit is left out of the grant with limits.unsupported (§8.7 rule 6). Requests are counted at
        // admission on either plane.
        var unsupported = new List<string>();
        foreach (var upstream in roles.Values.Select(r => config.FindUpstream(config.Models.FirstOrDefault(m => m.Id == r.Model)?.Upstream ?? ""))
                     .Where(u => u is { IsPassthrough: true }).Distinct())
        {
            var by = counted?.Invoke(upstream!) ?? [];
            foreach (var (name, value) in new[] { ("tokensPerMinute", limits.TokensPerMinute), ("tokensPerMonth", limits.TokensPerMonth) })
                if (value > 0 && !by.Contains(name) && !unsupported.Contains(name)) unsupported.Add(name);
        }
        foreach (var name in unsupported)
            reasons.Add(new Reason { Code = "limits.unsupported", Message = $"{name} is not enforced: a model of this grant is served on the passthrough data plane, where this platform learns token counts only late" });
        limits.Unsupported = unsupported.Count > 0 ? unsupported : null;

        reg.Request = (JsonObject)body.DeepClone();
        reg.Status = denied ? "denied" : "active";
        reg.Reasons = reasons;
        reg.Roles = roles;
        reg.Limits = limits;
        reg.Boundary = boundary;
        var context = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body["context"] is JsonObject ctx)
            foreach (var (k, v) in ctx) context[k] = Str(v)!;
        if (!context.Keys.Any(k => string.Equals(k, "projectName", StringComparison.OrdinalIgnoreCase)))
            context["projectName"] = project.DisplayName;
        reg.Context = context;
        reg.UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>First match wins (spec §10.2): project mapping, same-named platform model, prefer, tier default.</summary>
    private static ModelConfig? Resolve(EmulatorConfig config, ProjectRecord project, string stage, string name,
        JsonObject role, IReadOnlyCollection<string> boundary, List<string> required)
    {
        if (project.RoleMapping.TryGetValue(name, out var mapped))
        {
            var target = mapped switch
            {
                JsonValue v => Str(v),
                JsonObject perStage => Str(perStage[stage]),
                _ => null,
            };
            if (target is not null) return config.FindModel(target);
        }
        if (config.FindModel(name) is { } same) return same;
        foreach (var family in Strings(role["prefer"]))
        {
            var hit = config.Models.FirstOrDefault(m => m.Family == family && Geo.Within(m.Geography, boundary) && required.All(m.Protocols.Contains));
            if (hit is not null) return hit;
        }
        return config.TierDefaults.TryGetValue(name, out var def) ? config.FindModel(def) : null;
    }

    /// <summary>The spec §8.7 grant object.</summary>
    public static JsonObject Render(EmulatorConfig config, RegistrationRecord reg)
    {
        var roles = new JsonObject();
        foreach (var (name, r) in reg.Roles.OrderBy(r => r.Key, StringComparer.Ordinal))
            roles[name] = new JsonObject
            {
                ["model"] = r.Model,
                // A role granted before Draft 3 may still hold `global` in state: published as `unknown`.
                ["geography"] = new JsonArray(Geo.Normalise(r.Geography).Select(g => (JsonNode)g).ToArray()),
                ["attestation"] = r.Attestation,
                ["protocols"] = new JsonArray(r.Protocols.Select(p => (JsonNode)p).ToArray()),
            };
        return new JsonObject
        {
            ["project"] = reg.Project,
            ["app"] = reg.App,
            ["stage"] = reg.Stage,
            ["status"] = reg.Status,
            ["approvalUrl"] = null,
            ["reasons"] = new JsonArray(reg.Reasons.Select(r => (JsonNode)new JsonObject { ["code"] = r.Code, ["message"] = r.Message }).ToArray()),
            ["roles"] = roles,
            ["limits"] = reg.Limits.Render(),
            ["credentialKinds"] = new JsonArray("key"),
            ["pendingRevision"] = null,
            ["suspended"] = reg.Suspended,
            ["inference"] = InferenceEcho(config, reg),
        };
    }

    /// <summary>spec §8.7 <c>inference</c> [D6.3-1]: <c>openai</c> if and only if a granted role's platform model speaks
    /// an <c>openai.*</c> protocol, <c>anthropic</c> if and only if one speaks <c>anthropic.messages</c>. A grant that
    /// is not active has no model to reach, so it echoes neither.</summary>
    private static JsonObject InferenceEcho(EmulatorConfig config, RegistrationRecord reg)
    {
        var echo = new JsonObject();
        if (reg.Status != "active") return echo;
        var protocols = reg.Roles.Values.SelectMany(r => r.Protocols).ToHashSet(StringComparer.Ordinal);
        if (protocols.Any(p => p.StartsWith("openai.", StringComparison.Ordinal))) echo["openai"] = config.OpenAIBase;
        if (protocols.Contains(DataPlane.Anthropic)) echo["anthropic"] = config.AnthropicBase;
        return echo;
    }

    /// <summary>What an L3 caller may name in <c>model</c>: granted roles and granted platform models.</summary>
    public static ModelConfig? ResolveForCall(EmulatorConfig config, RegistrationRecord reg, string? model)
    {
        if (model is null) return null;
        if (reg.Roles.TryGetValue(model, out var role)) return config.FindModel(role.Model);
        if (reg.Roles.Values.Any(r => r.Model == model)) return config.FindModel(model);
        return null;
    }
}
