using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Hetzner.Emulator;

/// <summary>
/// The inference part of the management API, <c>https://api.hetzner.com/v1</c>: inference tokens, their
/// models and usage, the model catalogue and the token types. Authenticated with a Hetzner API token as
/// <c>Authorization: Bearer</c>. Shapes and error bodies as measured on 2026-12-13 and as the published
/// OpenAPI document describes them.
/// </summary>
internal static partial class HetznerManagement
{
    /// <summary>The status <c>invalid_input</c> answers with. 422 is what the real API answered for an
    /// invalid <c>label_selector</c> (measured), and what the OpenAPI document gives <c>invalid_input</c>; it is used
    /// for every validation failure, <c>cost_cap</c> included (that body was measured, its status was not).</summary>
    internal const int InvalidInputStatus = 422;

    private const int RateLimit = 3600;

    [GeneratedRegex("^[a-z0-9._-]+$")] private static partial Regex NamePattern();
    [GeneratedRegex(@"^(0|[1-9][0-9]*)\.[0-9]{2}$")] private static partial Regex MoneyPattern();
    [GeneratedRegex(@"^([a-z0-9A-Z]([a-z0-9A-Z._/-]{0,251}[a-z0-9A-Z])?)$")] private static partial Regex LabelKey();
    [GeneratedRegex(@"^(([a-z0-9A-Z]([a-z0-9A-Z._-]{0,61}[a-z0-9A-Z])?)?)$")] private static partial Regex LabelValue();

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var state = http.RequestServices.GetRequiredService<HetznerState>();
            http.Response.Headers["ratelimit-limit"] = RateLimit.ToString(CultureInfo.InvariantCulture);
            http.Response.Headers["ratelimit-remaining"] = (RateLimit - 1).ToString(CultureInfo.InvariantCulture);
            http.Response.Headers["ratelimit-reset"] = state.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var header = http.Request.Headers.Authorization.ToString();
            var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
            if (!state.ApiTokens.Contains(token))
                return (object?)Error(401, "unauthorized", "the token you have provided is invalid", details: false);
            if (state.TakeFault("management", null) is { } fault)
                return (object?)(fault.Body is { } raw
                    ? new RawResult(fault.Status, raw, "application/json")
                    : Error(fault.Status, fault.Status == 429 ? "rate_limit_exceeded" : "service_error", "injected failure"));
            return await next(context);
        });

        group.MapGet("/inference_tokens", List);
        group.MapPost("/inference_tokens", Create);
        group.MapGet("/inference_tokens/{id}", IResult (string id, HetznerState state) =>
            Lookup(state, id) is { } t ? Ok(new JsonObject { ["inference_token"] = TokenJson(state, t) }) : NotFound());
        group.MapPut("/inference_tokens/{id}", Update);
        group.MapDelete("/inference_tokens/{id}", IResult (string id, HetznerState state) =>
            Lookup(state, id) is { } t && state.Delete(t.Id) ? Results.NoContent() : NotFound());
        group.MapGet("/inference_tokens/{id}/models", IResult (string id, HetznerState state) =>
            Lookup(state, id) is { } t
                ? Ok(new JsonObject { ["models"] = new JsonArray(HetznerCatalog.Models.Select(m => (JsonNode)TokenModelJson(state, t, m)).ToArray()) })
                : NotFound());
        group.MapGet("/inference_models", (HttpContext http, HetznerState state) =>
            Paginated(http, "inference_models", HetznerCatalog.Models.Select(m => (JsonNode)ModelJson(state, m)).ToList()));
        group.MapGet("/inference_models/{id}", IResult (string id, HetznerState state) =>
            int.TryParse(id, out var n) && HetznerCatalog.FindById(n) is { } m
                ? Ok(new JsonObject { ["inference_model"] = ModelJson(state, m) })
                : Error(404, "not_found", "no such inference model"));
        group.MapGet("/inference_token_types", (HttpContext http) => Paginated(http, "inference_token_types", [TokenType()]));
        group.MapGet("/inference_token_types/{id}", IResult (string id) =>
            id == "1" ? Ok(new JsonObject { ["inference_token_type"] = TokenType() }) : Error(404, "not_found", "no such inference token type"));
    }

    // ------------------------------------------------------------------ handlers

    private static IResult List(HttpContext http, HetznerState state)
    {
        var query = http.Request.Query;
        IEnumerable<HetznerToken> tokens = state.Tokens;
        if (query["name"].ToString() is { Length: > 0 } name) tokens = tokens.Where(t => t.Name == name);
        if (query["inference_token_type"].ToString() is { Length: > 0 } type && type != "usgb") tokens = [];
        if (query["label_selector"].ToString() is { Length: > 0 } selector)
        {
            if (LabelSelector.Parse(selector) is not { } match)
                return Invalid("label_selector", $"could not parse label_selector term: '{selector}'");
            tokens = tokens.Where(t => match(t.Labels));
        }
        var sorts = query["sort"].Where(s => !string.IsNullOrEmpty(s)).SelectMany(s => s!.Split(',')).ToList();
        foreach (var sort in Enumerable.Reverse(sorts))
        {
            var (field, desc) = sort.Split(':') switch
            {
                [var f] => (f, false),
                [var f, "asc"] => (f, false),
                [var f, "desc"] => (f, true),
                _ => ("", false),
            };
            Func<HetznerToken, IComparable> key = field switch
            {
                "id" => t => t.Id,
                "name" => t => t.Name,
                "created" => t => t.Created,
                _ => null!,
            };
            if (key is null) return Invalid("sort", $"invalid sort value '{sort}'");
            tokens = desc ? tokens.OrderByDescending(key) : tokens.OrderBy(key);
        }
        if (sorts.Count == 0) tokens = tokens.OrderBy(t => t.Id);
        return Paginated(http, "inference_tokens", tokens.Select(t => (JsonNode)TokenJson(state, t)).ToList());
    }

    private static async Task<IResult> Create(HttpContext http, HetznerState state)
    {
        if (await ReadBody(http) is not { } body) return JsonError();
        var name = body["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : null;
        if (name is null) return Invalid("name", "Missing data for required field.");
        if (ValidateName(name) is { } badName) return badName;
        if (body["inference_token_type"] is not JsonValue tv || !tv.TryGetValue<string>(out var type) || type.Length == 0)
            return Invalid("inference_token_type", "Missing data for required field.");
        if (type != "usgb") return Error(404, "not_found", "inference token type not found");
        if (ReadLabels(body, out var labels) is { } badLabels) return badLabels;
        var cap = 10.00m;
        if (body["cost_cap"] is not null && ReadCostCap(body, out cap) is { } badCap) return badCap;
        if (state.NameTaken(name)) return Uniqueness("name");
        if (state.Count >= state.Behaviour.TokenLimit)
            return new RawResult(403, new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["code"] = "resource_limit_exceeded",
                    ["message"] = "inference token limit exceeded",
                    ["details"] = new JsonObject { ["limits"] = new JsonArray(new JsonObject { ["name"] = "inference_token_limit" }) },
                },
            }.ToJsonString(HetznerJson.Wire), "application/json");

        var token = state.Create(name, labels, cap);
        return Ok(new JsonObject { ["inference_token"] = TokenJson(state, token), ["key"] = token.Key }, 201);
    }

    private static async Task<IResult> Update(string id, HttpContext http, HetznerState state)
    {
        if (Lookup(state, id) is not { } token) return NotFound();
        if (await ReadBody(http) is not { } body) return JsonError();
        string? name = null;
        if (body["name"] is not null)
        {
            if (body["name"] is not JsonValue n || !n.TryGetValue<string>(out name)) return Invalid("name", "Not a valid string.");
            if (ValidateName(name) is { } badName) return badName;
            if (state.NameTaken(name, token.Id)) return Uniqueness("name");
        }
        Dictionary<string, string>? labels = null;
        if (body["labels"] is not null && ReadLabels(body, out labels) is { } badLabels) return badLabels;
        decimal? cap = null;
        if (body["cost_cap"] is not null)
        {
            if (ReadCostCap(body, out var c) is { } badCap) return badCap;
            cap = c;
        }
        state.Update(token, name, labels, cap);
        return Ok(new JsonObject { ["inference_token"] = TokenJson(state, token) });
    }

    // ------------------------------------------------------------------ validation

    private static IResult? ValidateName(string name)
    {
        if (name.Length is < 1 or > 192) return Invalid("name", "Length must be between 1 and 192.");
        if (!NamePattern().IsMatch(name)) return Invalid("name", "String does not match expected pattern.");
        if (name.All(char.IsAsciiDigit)) return Invalid("name", "Name must not consist of numbers only.");
        if (name.StartsWith("hetzner.cloud", StringComparison.Ordinal) || name.StartsWith("hetzner.de", StringComparison.Ordinal)
            || name.StartsWith("hetzner.com", StringComparison.Ordinal))
            return Invalid("name", "Name must not start with a reserved prefix.");
        return null;
    }

    private static IResult? ReadLabels(JsonObject body, out Dictionary<string, string> labels)
    {
        labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body["labels"] is null) return null;
        if (body["labels"] is not JsonObject obj) return Invalid("labels", "Not a valid mapping type.");
        foreach (var (key, value) in obj)
        {
            if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) return Invalid("labels", $"label value of '{key}' is not a string");
            if (!LabelKey().IsMatch(key) || !LabelValue().IsMatch(text) || text.Length > 63)
                return Invalid("labels", $"label '{key}' is not valid");
            labels[key] = text;
        }
        return null;
    }

    /// <summary><c>cost_cap.net</c>: a two-decimal string from 1.00 to 20000.00.</summary>
    private static IResult? ReadCostCap(JsonObject body, out decimal cap)
    {
        cap = 0;
        if (body["cost_cap"] is not JsonObject obj || obj["net"] is not JsonValue v || !v.TryGetValue<string>(out var net))
            return Invalid("cost_cap", "Missing data for required field 'net'.");
        if (!MoneyPattern().IsMatch(net) || !decimal.TryParse(net, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out cap))
            return Invalid("cost_cap", "String does not match expected pattern.");
        if (cap is < 1.00m or > 20000.00m) return Invalid("cost_cap", "must be between 1.00 and 20000.00");
        return null;
    }

    private static async Task<JsonObject?> ReadBody(HttpContext http)
    {
        try { return await JsonNode.ParseAsync(http.Request.Body) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static HetznerToken? Lookup(HetznerState state, string id) => long.TryParse(id, out var n) ? state.Find(n) : null;

    // ------------------------------------------------------------------ shapes

    private static JsonObject Money(decimal net, decimal vat) => new()
    {
        ["net"] = HetznerCatalog.Money(net),
        ["gross"] = HetznerCatalog.Money(HetznerCatalog.Ceil4(net * (1 + vat))),
    };

    private static JsonObject TokenType() => new()
    {
        ["id"] = 1,
        ["name"] = "usgb",
        ["kind"] = "usage_based",
        ["description"] = "Usage-based",
        ["available"] = true,
        ["deprecation"] = null,
        ["prices"] = new JsonObject
        {
            ["hourly"] = new JsonObject { ["net"] = "0.0000", ["gross"] = "0.0000" },
            ["monthly"] = new JsonObject { ["net"] = "0.0000", ["gross"] = "0.0000" },
        },
    };

    internal static JsonObject TokenJson(HetznerState state, HetznerToken token) => new()
    {
        ["id"] = token.Id,
        ["name"] = token.Name,
        ["labels"] = new JsonObject(token.Labels.Select(l => KeyValuePair.Create<string, JsonNode?>(l.Key, l.Value))),
        ["inference_token_type"] = TokenType(),
        ["key_prefix"] = token.KeyPrefix,
        ["cost_cap"] = new JsonObject { ["net"] = token.CostCap.ToString("0.00", CultureInfo.InvariantCulture) },
        ["usage"] = Money(HetznerCatalog.Ceil4(state.MonthCost(token)), state.Behaviour.Vat),
        ["created"] = token.Created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
    };

    private static JsonObject Prices(HetznerState state, HetznerModel m)
    {
        var vat = state.Behaviour.Vat;
        return new JsonObject
        {
            ["unbatched"] = new JsonObject
            {
                ["input"] = Money(m.InputPrice, vat),
                ["cached"] = m.CachedPrice is { } c ? Money(c, vat) : null,
                ["output"] = m.OutputPrice is { } o ? Money(o, vat) : null,
                ["hours"] = null,
            },
            ["batched"] = new JsonObject { ["input"] = null, ["cached"] = null, ["output"] = null, ["hours"] = null },
        };
    }

    private static JsonObject ModelBase(HetznerModel m) => new()
    {
        ["id"] = m.Id,
        ["name"] = m.Name,
        ["description"] = m.Description,
        ["category"] = "public",
        ["quantization"] = m.Quantization,
        ["parameter_size"] = m.ParameterSize,
        ["context_size"] = m.ContextSize,
        ["tasks"] = new JsonArray(m.Tasks.Select(t => (JsonNode)t).ToArray()),
        // The real API sends each vendor's logo as a base64 SVG; the emulator has none to send.
        ["icon"] = null,
        ["deprecation"] = null,
    };

    private static JsonObject ModelJson(HetznerState state, HetznerModel m)
    {
        var json = ModelBase(m);
        json["prices"] = Prices(state, m);
        return json;
    }

    /// <summary>A model as one token sees it: its request limit and this month's usage, one line per kind,
    /// each line's cost rounded up to the ten-thousandth.</summary>
    private static JsonObject TokenModelJson(HetznerState state, HetznerToken token, HetznerModel m)
    {
        var vat = state.Behaviour.Vat;
        var usage = state.MonthUsage(token, m);
        var costs = HetznerState.LineCosts(m, usage);
        JsonObject Line(long amount, decimal cost) => new()
        {
            ["amount"] = amount.ToString(CultureInfo.InvariantCulture),
            ["usage"] = Money(HetznerCatalog.Ceil4(cost), vat),
        };
        var json = ModelBase(m);
        json["inference_token"] = token.Id;
        json["request_limit"] = state.Behaviour.RequestsPerMinute;
        json["usages"] = new JsonObject
        {
            ["unbatched"] = new JsonObject
            {
                ["input"] = Line(usage.Input, costs[0]),
                ["cached"] = m.CachedPrice is null ? null : Line(usage.Cached, costs[1]),
                ["output"] = m.OutputPrice is null ? null : Line(usage.Output, costs[2]),
                ["hours"] = null,
            },
            ["batched"] = new JsonObject { ["input"] = null, ["cached"] = null, ["output"] = null, ["hours"] = null },
        };
        return json;
    }

    private static IResult Paginated(HttpContext http, string key, List<JsonNode> items)
    {
        var query = http.Request.Query;
        var page = int.TryParse(query["page"], out var p) && p > 0 ? p : 1;
        var perPage = int.TryParse(query["per_page"], out var pp) && pp > 0 ? Math.Min(pp, 50) : 25;
        var last = Math.Max(1, (items.Count + perPage - 1) / perPage);
        return Ok(new JsonObject
        {
            [key] = new JsonArray(items.Skip((page - 1) * perPage).Take(perPage).ToArray()),
            ["meta"] = new JsonObject
            {
                ["pagination"] = new JsonObject
                {
                    ["page"] = page,
                    ["per_page"] = perPage,
                    ["previous_page"] = page > 1 ? page - 1 : null,
                    ["next_page"] = page < last ? page + 1 : null,
                    ["last_page"] = last,
                    ["total_entries"] = items.Count,
                },
            },
        });
    }

    // ------------------------------------------------------------------ errors

    private static RawResult Ok(JsonObject body, int status = 200) => new(status, body.ToJsonString(HetznerJson.Wire), "application/json");

    internal static RawResult Error(int status, string code, string message, JsonNode? detailNode = null, bool details = true)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (details) error["details"] = detailNode;
        return new RawResult(status, new JsonObject { ["error"] = error }.ToJsonString(HetznerJson.Wire), "application/json");
    }

    private static RawResult NotFound() => Error(404, "not_found", "no such inference token");

    private static RawResult JsonError() => Error(400, "json_error", "invalid JSON in request body");

    internal static RawResult Invalid(string field, string message) =>
        Error(InvalidInputStatus, "invalid_input", $"invalid input in field '{field}'", new JsonObject
        {
            ["fields"] = new JsonArray(new JsonObject { ["name"] = field, ["messages"] = new JsonArray(message) }),
        });

    private static RawResult Uniqueness(string field) =>
        Error(409, "uniqueness_error", $"{field} is already used", new JsonObject
        {
            ["fields"] = new JsonArray(new JsonObject { ["name"] = field }),
        });
}

/// <summary>Hetzner's label selector: comma-separated terms, each <c>k</c>, <c>!k</c>, <c>k=v</c>,
/// <c>k==v</c>, <c>k!=v</c>, <c>k in (a,b)</c> or <c>k notin (a,b)</c>; all must hold.</summary>
internal static partial class LabelSelector
{
    [GeneratedRegex(@"^\s*(?<key>[A-Za-z0-9._/-]+)\s+(?<op>in|notin)\s+\((?<values>[^()]*)\)\s*$")] private static partial Regex SetTerm();
    [GeneratedRegex(@"^\s*(?<key>[A-Za-z0-9._/-]+)\s*(?<op>==|!=|=)\s*(?<value>[A-Za-z0-9._-]*)\s*$")] private static partial Regex EqTerm();
    [GeneratedRegex(@"^\s*(?<not>!)?\s*(?<key>[A-Za-z0-9._/-]+)\s*$")] private static partial Regex ExistsTerm();

    public static Func<IReadOnlyDictionary<string, string>, bool>? Parse(string selector)
    {
        var terms = new List<Func<IReadOnlyDictionary<string, string>, bool>>();
        foreach (var term in Split(selector))
        {
            if (SetTerm().Match(term) is { Success: true } set)
            {
                var key = set.Groups["key"].Value;
                var values = set.Groups["values"].Value.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).ToHashSet(StringComparer.Ordinal);
                var include = set.Groups["op"].Value == "in";
                terms.Add(l => l.TryGetValue(key, out var v) ? values.Contains(v) == include : !include);
            }
            else if (EqTerm().Match(term) is { Success: true } eq)
            {
                var key = eq.Groups["key"].Value;
                var value = eq.Groups["value"].Value;
                var equal = eq.Groups["op"].Value != "!=";
                terms.Add(l => l.TryGetValue(key, out var v) ? (v == value) == equal : !equal);
            }
            else if (ExistsTerm().Match(term) is { Success: true } exists)
            {
                var key = exists.Groups["key"].Value;
                var negate = exists.Groups["not"].Success;
                terms.Add(l => l.ContainsKey(key) != negate);
            }
            else return null;
        }
        return terms.Count == 0 ? null : l => terms.All(t => t(l));
    }

    /// <summary>Splits on commas outside parentheses.</summary>
    private static IEnumerable<string> Split(string selector)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < selector.Length; i++)
        {
            if (selector[i] == '(') depth++;
            else if (selector[i] == ')') depth--;
            else if (selector[i] == ',' && depth == 0)
            {
                yield return selector[start..i];
                start = i + 1;
            }
        }
        yield return selector[start..];
    }
}
