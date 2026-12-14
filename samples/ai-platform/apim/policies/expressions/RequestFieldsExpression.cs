// The policy expression of fragment-aip-request-fields.xml. generate.py copies the statements between the two marker
// lines (BEGIN EXPRESSION, END EXPRESSION) into the fragment (comment lines dropped, whitespace folded), after the lines that bind the parameters
// below from "context". The test suite compiles this file as C# 7.3 against Newtonsoft.Json and runs it next to the
// platform's own check (RequestFields.Check) over the same requests, so the gateway and the emulator judge alike.
//
// Rules for what goes between BEGIN and END, because API Management runs it as a multi-statement expression:
//   - only the .NET types of the policy-expression allow-list (Newtonsoft.Json.Linq, List, Dictionary, HashSet,
//     StringBuilder, Regex.IsMatch/Match, string, char, int, Convert, Math, Linq); no Func or Action variables,
//     no tuples, no local functions, no recursion, no out var, no string interpolation;
//   - no "//" except at the start of a comment line, and never two braces of the same kind next to each other
//     (API Management reads a doubled brace as a named-value reference).
//
// NOT RUN on a live API Management instance: the behaviour is tested here, the gateway's acceptance is not.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Newtonsoft.Json.Linq;

namespace AIPlatform.ApimExpressions
{
    public static class RequestFieldsExpression
    {
        /// <summary>The verdict on one request, as JSON: <c>{"status":…,"code":…,"param":…,"message":…}</c> for a
        /// refusal, <c>{"body":"…"}</c> when the body is to be replaced, <c>{}</c> when it goes as sent.</summary>
        /// <param name="path">The request's original path.</param>
        /// <param name="surface"><c>openai</c> or <c>anthropic</c> (the gate's <c>aip-surface</c>).</param>
        /// <param name="body">The request body as text.</param>
        /// <param name="reg">The registration (the product policy's <c>aip-registration</c>).</param>
        /// <param name="route">The grant's entry for the model the caller named (the gate's <c>aip-route</c>).</param>
        /// <param name="model">The model the caller named (the gate's <c>aip-model</c>).</param>
        /// <param name="beta">The <c>anthropic-beta</c> request header, or empty.</param>
        /// <param name="baseline">The platform's rules per protocol (request-fields.baseline.json).</param>
        public static string Verdict(string path, string surface, string body, string reg, string route, string model, string beta, string baseline)
        {
            // BEGIN EXPRESSION
            int status = 0;
            string code = null;
            string param = null;
            string message = null;
            string result = "{}";
            do
            {
                // ---- the protocol, from the path ----
                string protocol = null;
                bool countOnly = false;
                // Exact paths only. Azure OpenAI's classic /openai/deployments/{name}/... serves the deployment the
                // path names and ignores the body's model, so a suffix match would let a caller reach a deployment
                // outside the grant. The v1 paths take the deployment from the body, which this fragment rewrites.
                string trimmed = path.EndsWith("/", StringComparison.Ordinal) ? path.Substring(0, path.Length - 1) : path;
                if (trimmed == "/openai/v1/chat/completions") { protocol = "openai.chat"; }
                else if (trimmed == "/openai/v1/responses") { protocol = "openai.responses"; }
                else if (trimmed == "/openai/v1/embeddings") { protocol = "openai.embeddings"; }
                else if (trimmed == "/anthropic/v1/messages/count_tokens") { protocol = "anthropic.messages"; countOnly = true; }
                else if (trimmed == "/anthropic/v1/messages") { protocol = "anthropic.messages"; }
                if (protocol == null || protocol.StartsWith("anthropic.", StringComparison.Ordinal) != (surface == "anthropic"))
                {
                    status = 404; code = "not_found";
                    message = "This platform serves POST /openai/v1/chat/completions, /openai/v1/responses, /openai/v1/embeddings, /anthropic/v1/messages and /anthropic/v1/messages/count_tokens, and GET models.";
                    break;
                }
                JObject entry = JObject.Parse(route);
                if (!((JArray)entry["protocols"]).Any(x => (string)x == protocol))
                {
                    status = 403; code = "model_not_allowed"; param = "model";
                    message = "Model '" + model + "' is not reachable over " + protocol + ".";
                    break;
                }

                // ---- headers ----
                JObject registration = JObject.Parse(reg);
                JArray betas = registration["betas"] as JArray;
                if (surface == "anthropic" && betas != null && beta.Length > 0)
                {
                    string refusedBeta = beta.Split(',').Select(b => b.Trim()).Where(b => b.Length > 0).FirstOrDefault(b => !betas.Any(a => (string)a == b));
                    if (refusedBeta != null)
                    {
                        status = 400; code = "invalid_request";
                        message = "anthropic-beta: '" + refusedBeta + "' is not offered by this platform.";
                        break;
                    }
                }

                // ---- strict JSON: one pass over the text ----
                // Anything a strict reader refuses is refused here (comments, NaN, single quotes, trailing commas,
                // a second value), and so is a member named twice in any object: the platform would judge one and
                // the model service might use the other. Positions of the top two levels are kept for the edits.
                List<char> kinds = new List<char>();
                List<HashSet<string>> names = new List<HashSet<string>>();
                List<string> ats = new List<string>();
                List<int> counts = new List<int>();
                List<string> topName = new List<string>();
                List<int> topNameStart = new List<int>();
                List<int> topValueStart = new List<int>();
                List<int> topValueEnd = new List<int>();
                List<bool> topNull = new List<bool>();
                List<bool> topObject = new List<bool>();
                List<int> childParent = new List<int>();
                List<string> childName = new List<string>();
                List<int> childNameStart = new List<int>();
                List<int> childValueEnd = new List<int>();
                Regex number = new Regex("\\G-?(?:0|[1-9][0-9]*)(?:\\.[0-9]+)?(?:[eE][+-]?[0-9]+)?");
                int i = 0;
                int n = body.Length;
                int state = 0;
                int open = -1;
                bool done = false;
                bool bad = false;
                string memberAt = "";
                string duplicate = null;
                while (true)
                {
                    while (i < n && (body[i] == ' ' || body[i] == '\t' || body[i] == '\n' || body[i] == '\r')) { i++; }
                    if (i >= n) { bad = !done; break; }
                    if (done) { bad = true; break; }
                    char c = body[i];
                    if (state == 0 || state == 5)
                    {
                        if (state == 5 && c == ']')
                        {
                            i++;
                        }
                        else
                        {
                            string valueAt = kinds.Count == 0 ? "" : kinds[kinds.Count - 1] == 'o' ? memberAt : ats[ats.Count - 1] + "[" + counts[counts.Count - 1] + "]";
                            if (kinds.Count > 0 && kinds[kinds.Count - 1] == 'a') { counts[counts.Count - 1] = counts[counts.Count - 1] + 1; }
                            if (kinds.Count == 1) { topValueStart[topValueStart.Count - 1] = i; }
                            if (kinds.Count == 0 && c != '{') { bad = true; break; }
                            if (c == '{' || c == '[')
                            {
                                if (kinds.Count == 0) { open = i + 1; }
                                if (kinds.Count == 1 && c == '{') { topObject[topObject.Count - 1] = true; }
                                kinds.Add(c == '{' ? 'o' : 'a');
                                names.Add(new HashSet<string>(StringComparer.Ordinal));
                                ats.Add(valueAt);
                                counts.Add(0);
                                i++;
                                state = c == '{' ? 1 : 5;
                                continue;
                            }
                            if (c == '"')
                            {
                                int j = i + 1;
                                while (j < n && body[j] != '"')
                                {
                                    if (body[j] < ' ') { bad = true; break; }
                                    if (body[j] == '\\')
                                    {
                                        if (j + 1 >= n) { bad = true; break; }
                                        char e = body[j + 1];
                                        if (e == 'u')
                                        {
                                            if (j + 5 >= n || !Regex.IsMatch(body.Substring(j + 2, 4), "^[0-9a-fA-F]{4}$")) { bad = true; break; }
                                            j += 6;
                                            continue;
                                        }
                                        if ("\"\\/bfnrt".IndexOf(e) < 0) { bad = true; break; }
                                        j += 2;
                                        continue;
                                    }
                                    j++;
                                }
                                if (bad || j >= n) { bad = true; break; }
                                i = j + 1;
                            }
                            else if (c == '-' || (c >= '0' && c <= '9'))
                            {
                                Match m = number.Match(body, i);
                                if (m.Groups[0].Length == 0) { bad = true; break; }
                                i += m.Groups[0].Length;
                            }
                            else if (string.CompareOrdinal(body, i, "true", 0, 4) == 0) { i += 4; }
                            else if (string.CompareOrdinal(body, i, "false", 0, 5) == 0) { i += 5; }
                            else if (string.CompareOrdinal(body, i, "null", 0, 4) == 0)
                            {
                                if (kinds.Count == 1) { topNull[topNull.Count - 1] = true; }
                                i += 4;
                            }
                            else { bad = true; break; }
                            if (kinds.Count == 1) { topValueEnd[topValueEnd.Count - 1] = i; }
                            if (kinds.Count == 2 && kinds[1] == 'o') { childValueEnd[childValueEnd.Count - 1] = i; }
                            state = 4;
                            continue;
                        }
                    }
                    else if (state == 1 || state == 2)
                    {
                        if (state == 1 && c == '}')
                        {
                            i++;
                        }
                        else if (c == '"')
                        {
                            StringBuilder key = new StringBuilder();
                            int j = i + 1;
                            while (j < n && body[j] != '"')
                            {
                                if (body[j] < ' ') { bad = true; break; }
                                if (body[j] == '\\')
                                {
                                    if (j + 1 >= n) { bad = true; break; }
                                    char e = body[j + 1];
                                    if (e == 'u')
                                    {
                                        if (j + 5 >= n || !Regex.IsMatch(body.Substring(j + 2, 4), "^[0-9a-fA-F]{4}$")) { bad = true; break; }
                                        key.Append((char)Convert.ToInt32(body.Substring(j + 2, 4), 16));
                                        j += 6;
                                        continue;
                                    }
                                    int k = "\"\\/bfnrt".IndexOf(e);
                                    if (k < 0) { bad = true; break; }
                                    key.Append("\"\\/\b\f\n\r\t"[k]);
                                    j += 2;
                                    continue;
                                }
                                key.Append(body[j]);
                                j++;
                            }
                            if (bad || j >= n) { bad = true; break; }
                            string name = key.ToString();
                            string at = ats[ats.Count - 1];
                            memberAt = at.Length == 0 ? name : at + "." + name;
                            if (!names[names.Count - 1].Add(name)) { duplicate = memberAt; break; }
                            if (kinds.Count == 1)
                            {
                                topName.Add(name); topNameStart.Add(i); topValueStart.Add(-1); topValueEnd.Add(-1); topNull.Add(false); topObject.Add(false);
                            }
                            if (kinds.Count == 2 && kinds[1] == 'o')
                            {
                                childParent.Add(topName.Count - 1); childName.Add(name); childNameStart.Add(i); childValueEnd.Add(-1);
                            }
                            i = j + 1;
                            state = 3;
                            continue;
                        }
                        else { bad = true; break; }
                    }
                    else if (state == 3)
                    {
                        if (c != ':') { bad = true; break; }
                        i++;
                        state = 0;
                        continue;
                    }
                    else
                    {
                        if (c == ',') { i++; state = kinds[kinds.Count - 1] == 'o' ? 2 : 0; continue; }
                        if (!((c == '}' && kinds[kinds.Count - 1] == 'o') || (c == ']' && kinds[kinds.Count - 1] == 'a'))) { bad = true; break; }
                        i++;
                    }
                    kinds.RemoveAt(kinds.Count - 1);
                    names.RemoveAt(names.Count - 1);
                    ats.RemoveAt(ats.Count - 1);
                    counts.RemoveAt(counts.Count - 1);
                    if (kinds.Count == 1) { topValueEnd[topValueEnd.Count - 1] = i; }
                    if (kinds.Count == 2 && kinds[1] == 'o') { childValueEnd[childValueEnd.Count - 1] = i; }
                    if (kinds.Count == 0) { done = true; }
                    state = 4;
                }
                if (duplicate != null)
                {
                    status = 400; code = "invalid_request"; param = duplicate;
                    message = duplicate + ": named more than once.";
                    break;
                }
                JObject doc = null;
                if (!bad)
                {
                    try { doc = JObject.Parse(body); }
                    catch (Exception) { bad = true; }
                }
                if (bad)
                {
                    status = 400; code = "invalid_request"; param = "body";
                    message = "The request body is not JSON this platform can read; nothing was sent.";
                    break;
                }

                // ---- the rules of this model and protocol: the platform's, then the registration's changes ----
                List<string> order = new List<string>();
                Dictionary<string, JObject> byPath = new Dictionary<string, JObject>(StringComparer.Ordinal);
                JArray own = JObject.Parse(baseline)[protocol] as JArray;
                if (own != null)
                {
                    foreach (JToken r in own) { order.Add((string)r["p"]); byPath[(string)r["p"]] = (JObject)r; }
                }
                JObject fields = entry["fields"] as JObject;
                JObject delta = fields == null ? null : fields[protocol] as JObject;
                if (delta != null)
                {
                    if (delta["drop"] is JArray)
                    {
                        foreach (JToken d in (JArray)delta["drop"]) { byPath.Remove((string)d); }
                    }
                    if (delta["set"] is JArray)
                    {
                        foreach (JToken r in (JArray)delta["set"])
                        {
                            if (!order.Contains((string)r["p"])) { order.Add((string)r["p"]); }
                            byPath[(string)r["p"]] = (JObject)r;
                        }
                    }
                }
                List<JObject> rules = order.Where(p => byPath.ContainsKey(p)).Select(p => byPath[p]).ToList();

                // ---- members at the top two levels ----
                List<string> strip = new List<string>();
                List<string> insertName = new List<string>();
                List<JToken> insertValue = new List<JToken>();
                foreach (JObject rule in rules)
                {
                    string p = (string)rule["p"];
                    if (p.IndexOfAny(new[] { '[', '*', '{' }) >= 0 || p.Split('.').Length > 2) { continue; }
                    string[] parts = p.Split('.');
                    JToken value = doc[parts[0]];
                    if (parts.Length == 2) { value = value != null && value.Type == JTokenType.Object ? value[parts[1]] : null; }
                    bool present = value != null && value.Type != JTokenType.Null;
                    string action = (string)rule["a"];
                    if (action == "refuse" && present)
                    {
                        code = "field_not_allowed"; param = p; message = p + ": " + (string)rule["r"];
                        break;
                    }
                    if (action == "strip" && present) { strip.Add(p); }
                    if (action == "allow" && present && !((JArray)rule["v"]).Any(a => JToken.DeepEquals(a, value)))
                    {
                        string shown = value.ToString(Newtonsoft.Json.Formatting.None);
                        if (shown.Length > 80) { shown = shown.Substring(0, 77) + "..."; }
                        code = "field_not_allowed"; param = p;
                        message = p + ": " + shown + " is not allowed on this platform; " + (string)rule["r"] + " ("
                            + (((JArray)rule["v"]).Count == 0 ? "leave it out" : "allowed: " + string.Join(", ", ((JArray)rule["v"]).Select(a => a.ToString(Newtonsoft.Json.Formatting.None)))) + ").";
                        break;
                    }
                    if (action == "allow" && !present && rule["i"] != null && parts.Length == 1 && !countOnly)
                    {
                        insertName.Add(p); insertValue.Add(rule["i"]);
                    }
                }
                if (code != null) { status = 400; break; }

                // ---- deeper members, and arrays of typed elements ----
                HashSet<string> groups = new HashSet<string>(StringComparer.Ordinal);
                foreach (JObject rule in rules)
                {
                    string p = (string)rule["p"];
                    if (!(p.IndexOfAny(new[] { '[', '*', '{' }) >= 0 || p.Split('.').Length > 2)) { continue; }
                    int brace = p.IndexOf('{');
                    string predicate = brace < 0 ? null : p.Substring(brace + 1, p.Length - brace - 2);
                    string group = brace < 0 ? null : p.Substring(0, brace) + "{" + predicate.Split('=')[0] + "}";
                    if (group != null && !groups.Add(group)) { continue; }
                    List<string> steps = (brace < 0 ? p : p.Substring(0, brace)).Split('.').ToList();
                    if (group != null) { steps[steps.Count - 1] = steps[steps.Count - 1].Substring(0, steps[steps.Count - 1].Length - 3); }
                    // An untyped rule (input[*].id, "u": "type"): walk to the elements, then take the member only
                    // from an element whose type member is absent or null.
                    string untyped = rule["u"] != null && rule["u"].Type == JTokenType.String ? (string)rule["u"] : null;
                    string untypedMember = null;
                    if (untyped != null) { untypedMember = steps[steps.Count - 1]; steps.RemoveAt(steps.Count - 1); }

                    List<JToken> walk = new List<JToken>();
                    List<string> walkAt = new List<string>();
                    List<int> walkStep = new List<int>();
                    List<JToken> found = new List<JToken>();
                    List<string> foundAt = new List<string>();
                    walk.Add(doc); walkAt.Add(""); walkStep.Add(0);
                    for (int w = 0; w < walk.Count; w++)
                    {
                        JToken node = walk[w];
                        if (node == null || node.Type == JTokenType.Null) { continue; }
                        if (walkStep[w] == steps.Count) { found.Add(node); foundAt.Add(walkAt[w]); continue; }
                        if (node.Type != JTokenType.Object) { continue; }
                        string step = steps[walkStep[w]];
                        string here0 = walkAt[w];
                        if (step == "*")
                        {
                            foreach (JProperty prop in ((JObject)node).Properties())
                            {
                                walk.Add(prop.Value); walkAt.Add(here0.Length == 0 ? prop.Name : here0 + "." + prop.Name); walkStep.Add(walkStep[w] + 1);
                            }
                            continue;
                        }
                        bool each = step.EndsWith("[*]", StringComparison.Ordinal);
                        string member = each ? step.Substring(0, step.Length - 3) : step;
                        JToken child = node[member];
                        if (child == null) { continue; }
                        string here = here0.Length == 0 ? member : here0 + "." + member;
                        if (!each) { walk.Add(child); walkAt.Add(here); walkStep.Add(walkStep[w] + 1); continue; }
                        if (child.Type != JTokenType.Array) { continue; }
                        int index = 0;
                        foreach (JToken element in (JArray)child)
                        {
                            walk.Add(element); walkAt.Add(here + "[" + index + "]"); walkStep.Add(walkStep[w] + 1);
                            index++;
                        }
                    }

                    if (untyped != null)
                    {
                        List<JToken> held = new List<JToken>();
                        List<string> heldAt = new List<string>();
                        for (int f = 0; f < found.Count; f++)
                        {
                            if (found[f].Type != JTokenType.Object) { continue; }
                            JToken typed = found[f][untyped];
                            if (typed != null && typed.Type != JTokenType.Null) { continue; }
                            JToken member = found[f][untypedMember];
                            if (member == null || member.Type == JTokenType.Null) { continue; }
                            held.Add(member); heldAt.Add(foundAt[f] + "." + untypedMember);
                        }
                        found = held; foundAt = heldAt;
                    }
                    if (group == null)
                    {
                        string action = (string)rule["a"];
                        for (int f = 0; f < found.Count && code == null; f++)
                        {
                            if (action == "refuse" || action == "strip")
                            {
                                code = "field_not_allowed"; param = foundAt[f]; message = foundAt[f] + ": " + (string)rule["r"];
                            }
                            else if (action == "allow" && !((JArray)rule["v"]).Any(a => a.Type != JTokenType.Null && JToken.DeepEquals(a, found[f])))
                            {
                                string shown = found[f].ToString(Newtonsoft.Json.Formatting.None);
                                if (shown.Length > 80) { shown = shown.Substring(0, 77) + "..."; }
                                code = "field_not_allowed"; param = foundAt[f];
                                message = foundAt[f] + ": " + shown + " is not allowed on this platform; " + (string)rule["r"] + " ("
                                    + (((JArray)rule["v"]).Count == 0 ? "leave it out" : "allowed: " + string.Join(", ", ((JArray)rule["v"]).Select(a => a.ToString(Newtonsoft.Json.Formatting.None)))) + ").";
                            }
                        }
                        if (code != null) { break; }
                        continue;
                    }

                    // The list (a predicate without "=") and the families of this array; the longest family that
                    // matches a type decides, else the list does.
                    string typeMember = predicate.Split('=')[0];
                    JObject list = rules.FirstOrDefault(r => (string)r["p"] == group);
                    List<JObject> families = rules.Where(r => ((string)r["p"]).StartsWith(group.Substring(0, group.Length - 1) + "=", StringComparison.Ordinal))
                        .OrderByDescending(r => ((string)r["p"]).Length).ToList();
                    for (int f = 0; f < found.Count && code == null; f++)
                    {
                        if (found[f].Type != JTokenType.Array)
                        {
                            if (list == null) { continue; }
                            code = "field_not_allowed"; param = foundAt[f];
                            message = foundAt[f] + ": must be an array on this platform; " + (string)list["r"] + ".";
                            break;
                        }
                        int k = 0;
                        foreach (JToken element in (JArray)found[f])
                        {
                            string here = foundAt[f] + "[" + k + "]";
                            k++;
                            if (element.Type != JTokenType.Object)
                            {
                                if (list == null) { continue; }
                                code = "field_not_allowed"; param = here;
                                message = here + ": must be an object on this platform; " + (string)list["r"] + ".";
                                break;
                            }
                            string typeAt = here + "." + typeMember;
                            JToken typeValue = element[typeMember];
                            string type = null;
                            if (typeValue != null && typeValue.Type != JTokenType.Null)
                            {
                                if (typeValue.Type != JTokenType.String)
                                {
                                    if (list == null) { continue; }
                                    code = "field_not_allowed"; param = typeAt;
                                    message = typeAt + ": " + typeValue.ToString(Newtonsoft.Json.Formatting.None) + " is not allowed on this platform; " + (string)list["r"] + ".";
                                    break;
                                }
                                type = (string)typeValue;
                            }
                            JObject family = type == null ? null : families.FirstOrDefault(r =>
                            {
                                string pattern = ((string)r["p"]).Substring(group.Length);
                                pattern = pattern.Substring(0, pattern.Length - 1);
                                return pattern.EndsWith("*", StringComparison.Ordinal)
                                    ? type.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.Ordinal)
                                    : pattern == type;
                            });
                            if (family != null && (string)family["a"] == "refuse")
                            {
                                code = "field_not_allowed"; param = typeAt;
                                message = typeAt + ": \"" + type + "\" is not allowed on this platform; " + (string)family["r"] + ".";
                                break;
                            }
                            if (family == null && list != null && !((JArray)list["v"]).Any(a => a.Type == JTokenType.Null ? type == null
                                : type != null && (((string)a).EndsWith("*", StringComparison.Ordinal)
                                    ? type.StartsWith(((string)a).Substring(0, ((string)a).Length - 1), StringComparison.Ordinal)
                                        && Regex.IsMatch(type.Substring(((string)a).Length - 1), "^(?:[a-z0-9]+_)?(?:[0-9]{8}|[0-9]{4}_[0-9]{2}_[0-9]{2})$")
                                    : (string)a == type)))
                            {
                                code = "field_not_allowed"; param = typeAt;
                                message = typeAt + ": " + (type == null ? "an element without \"" + typeMember + "\"" : "\"" + type + "\"") + " is not allowed on this platform; " + (string)list["r"] + ".";
                                break;
                            }
                            if (type == null || list == null || !(list["c"] is JArray)) { continue; }
                            foreach (JToken condition in (JArray)list["c"])
                            {
                                string pattern = (string)condition["t"];
                                if (!(pattern.EndsWith("*", StringComparison.Ordinal) ? type.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.Ordinal) : pattern == type)) { continue; }
                                Match dated = Regex.Match(type, "([0-9]{8}|[0-9]{4}_[0-9]{2}_[0-9]{2})$");
                                string date = dated.Groups[1].Success ? dated.Groups[1].Value.Replace("_", "") : "";
                                if (condition["f"] != null && condition["f"].Type == JTokenType.String && string.CompareOrdinal(date, (string)condition["f"]) < 0) { continue; }
                                JToken at = element;
                                foreach (string part in ((string)condition["m"]).Split('.'))
                                {
                                    at = at != null && at.Type == JTokenType.Object ? at[part] : null;
                                }
                                if (at == null || at.Type == JTokenType.Null || !JToken.DeepEquals(at, condition["v"]))
                                {
                                    code = "field_not_allowed"; param = here + "." + (string)condition["m"];
                                    message = param + ": \"" + type + "\" needs " + (string)condition["m"] + " " + condition["v"].ToString(Newtonsoft.Json.Formatting.None) + " on this platform; " + (string)condition["r"] + ".";
                                    break;
                                }
                            }
                            if (code != null) { break; }
                        }
                    }
                    if (code != null) { break; }
                }
                if (code != null) { status = 400; break; }

                // ---- the edits, as text: every other character goes as it came ----
                List<int> editStart = new List<int>();
                List<int> editLength = new List<int>();
                List<string> editText = new List<string>();
                int modelAt = topName.IndexOf("model");
                string deployment = (string)entry["d"];
                if (modelAt >= 0 && deployment != model)
                {
                    editStart.Add(topValueStart[modelAt]); editLength.Add(topValueEnd[modelAt] - topValueStart[modelAt]); editText.Add(new JValue(deployment).ToString(Newtonsoft.Json.Formatting.None));
                }
                HashSet<string> stripTop = new HashSet<string>(strip.Where(s => s.IndexOf('.') < 0), StringComparer.Ordinal);
                for (int level = 0; level <= topName.Count; level++)
                {
                    List<string> memberName = new List<string>();
                    List<int> memberStart = new List<int>();
                    List<int> memberEnd = new List<int>();
                    HashSet<string> gone = new HashSet<string>(StringComparer.Ordinal);
                    if (level == 0)
                    {
                        memberName = topName; memberStart = topNameStart; memberEnd = topValueEnd; gone = stripTop;
                    }
                    else
                    {
                        string parent = topName[level - 1];
                        if (stripTop.Contains(parent)) { continue; }
                        foreach (string s in strip.Where(s => s.StartsWith(parent + ".", StringComparison.Ordinal))) { gone.Add(s.Substring(parent.Length + 1)); }
                        if (gone.Count == 0) { continue; }
                        for (int ch = 0; ch < childName.Count; ch++)
                        {
                            if (childParent[ch] != level - 1) { continue; }
                            memberName.Add(childName[ch]); memberStart.Add(childNameStart[ch]); memberEnd.Add(childValueEnd[ch]);
                        }
                    }
                    for (int a = 0; a < memberName.Count; a++)
                    {
                        if (!gone.Contains(memberName[a])) { continue; }
                        int first = a;
                        while (a + 1 < memberName.Count && gone.Contains(memberName[a + 1])) { a++; }
                        int from = a + 1 < memberName.Count ? memberStart[first] : first > 0 ? memberEnd[first - 1] : memberStart[first];
                        int to = a + 1 < memberName.Count ? memberStart[a + 1] : memberEnd[a];
                        editStart.Add(from); editLength.Add(to - from); editText.Add("");
                    }
                }
                StringBuilder head = new StringBuilder();
                for (int a = 0; a < insertName.Count; a++)
                {
                    int existing = topName.IndexOf(insertName[a]);
                    if (existing >= 0 && topNull[existing])
                    {
                        editStart.Add(topValueStart[existing]); editLength.Add(4); editText.Add(insertValue[a].ToString(Newtonsoft.Json.Formatting.None));
                        continue;
                    }
                    if (head.Length > 0) { head.Append(','); }
                    head.Append(new JValue(insertName[a]).ToString(Newtonsoft.Json.Formatting.None)).Append(':').Append(insertValue[a].ToString(Newtonsoft.Json.Formatting.None));
                }
                if (head.Length > 0)
                {
                    if (topName.Count - topName.Count(t => stripTop.Contains(t)) > 0) { head.Append(','); }
                    editStart.Add(open); editLength.Add(0); editText.Add(head.ToString());
                }
                if (editStart.Count == 0) { break; }
                List<int> sorted = Enumerable.Range(0, editStart.Count).OrderBy(e => editStart[e]).ThenBy(e => editLength[e]).ToList();
                StringBuilder edited = new StringBuilder(body.Length + 64);
                int copied = 0;
                foreach (int e in sorted)
                {
                    if (editStart[e] < copied) { throw new Exception("Overlapping edits."); }
                    edited.Append(body, copied, editStart[e] - copied).Append(editText[e]);
                    copied = editStart[e] + editLength[e];
                }
                edited.Append(body, copied, body.Length - copied);
                result = new JObject(new JProperty("body", edited.ToString())).ToString(Newtonsoft.Json.Formatting.None);
            }
            while (false);
            if (code != null)
            {
                result = new JObject(
                    new JProperty("status", status),
                    new JProperty("code", code),
                    new JProperty("param", param == null ? (JToken)JValue.CreateNull() : param),
                    new JProperty("message", message)).ToString(Newtonsoft.Json.Formatting.None);
            }
            return result;
            // END EXPRESSION
        }
    }
}
