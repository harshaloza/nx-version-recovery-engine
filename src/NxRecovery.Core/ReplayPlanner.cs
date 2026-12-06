using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NxRecovery.Core;

/// <summary>A live body's replayable tail: its last features, all of supported types, to be re-created in NX 10
/// on top of the body's state just before <see cref="SeedBefore"/>.</summary>
public sealed record TailPlan(string BodyJid, IReadOnlyList<string> Tail)
{
    public string SeedBefore => Tail[0];
}

/// <summary>Why a body's group is or is not in the replay script.</summary>
public sealed record GroupDecision(string BodyJid, int ManifestIndex, IReadOnlyList<string> Tail, bool Scripted, string Reason);

public sealed record ReplayScript(string Tsv, IReadOnlyList<GroupDecision> Groups)
{
    public int ScriptedGroups => Groups.Count(g => g.Scripted);
    public int ScriptedFeatures => Groups.Where(g => g.Scripted).Sum(g => g.Tail.Count);
}

/// <summary>
/// Phase 4 seeded tail replay, controller side. Every live body is rebuilt in NX 10 from the exact body state before its
/// last features (a "seed", exported by the NX 12 feature extractor with the model rolled back) plus those last features
/// re-created as real NX 10 features. This class decides the tails (from the Phase 3 inspection) and turns the
/// extractor's output into the replay script executed by the NX 10 rebuild journal. It never decides that a replay
/// succeeded: the journal validates every body against its source and undoes it on any difference.
/// </summary>
public static class ReplayPlanner
{
    /// <summary>Feature types the NX 10 replay can re-create.</summary>
    public static readonly IReadOnlySet<string> SupportedTypes =
        new HashSet<string>(StringComparer.Ordinal) { "EXTRUDE", "UNITE", "SUBTRACT", "INTERSECT", "BLEND", "CHAMFER", "OFFSET_REGION", "Resize Face", "DRAFT" };

    /// <summary>Parents that are not bodies; a sketch's or datum's geometry is carried as fixed curves.</summary>
    static readonly IReadOnlySet<string> NonBodyParents = new HashSet<string>(StringComparer.Ordinal) { "SKETCH", "DATUM_CSYS" };

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ step 1: tails from the inspection

    /// <summary>
    /// For each live body: the longest suffix of its features (by timestamp) whose types are supported and whose parents
    /// are the body's own earlier features (present in the seed), other tail members, or sketches / datum CSYS.
    /// </summary>
    public static IReadOnlyList<TailPlan> PlanTails(JsonNode inspection)
    {
        var features = new Dictionary<string, (long Ts, string Type, string[] Parents)>(StringComparer.Ordinal);
        foreach (var f in inspection["features"]?["items"]?.AsArray() ?? new JsonArray())
        {
            if (f is null) continue;
            string jid = (string?)f["journalId"] ?? "";
            long ts = long.TryParse(f["timestamp"]?.ToString(), NumberStyles.Integer, Inv, out var t) ? t : -1;
            var parents = (f["parents"]?.AsArray() ?? new JsonArray()).Select(p => (string?)p ?? "").ToArray();
            features[jid] = (ts, (string?)f["type"] ?? "", parents);
        }

        var plans = new List<TailPlan>();
        foreach (var b in inspection["bodies"]?["items"]?.AsArray() ?? new JsonArray())
        {
            if (b is null || (bool?)b["live"] != true) continue;
            var own = (b["features"]?.AsArray() ?? new JsonArray()).Select(x => (string?)x ?? "")
                      .Where(features.ContainsKey).OrderBy(x => features[x].Ts).ToList();
            var ownSet = own.ToHashSet(StringComparer.Ordinal);
            var tail = new List<string>();
            for (int i = own.Count - 1; i >= 0; i--)
            {
                var f = features[own[i]];
                if (!SupportedTypes.Contains(f.Type)) break;
                bool parentsOk = f.Parents.All(p => ownSet.Contains(p) || tail.Contains(p) ||
                                                    (features.TryGetValue(p, out var pf) && NonBodyParents.Contains(pf.Type)));
                if (!parentsOk) break;
                tail.Insert(0, own[i]);
            }
            if (tail.Count > 0) plans.Add(new TailPlan((string?)b["journalId"] ?? "", tail));
        }
        return plans;
    }

    /// <summary>The extractor's plan: REF for every tail feature, then SEED for the body (the REFs since the
    /// previous SEED form the seed's group, used to export external boolean tool bodies with the seed).</summary>
    public static string ExtractorPlan(IEnumerable<TailPlan> tails)
    {
        var sb = new StringBuilder();
        foreach (var t in tails)
        {
            foreach (var j in t.Tail) sb.Append("REF\t").Append(j).Append('\n');
            sb.Append("SEED\t").Append(t.BodyJid).Append('\t').Append(t.SeedBefore).Append('\n');
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ step 2: replay script from the extractor output

    /// <summary>Builds the NX 10 replay script. A group that uses anything the replay cannot re-create is left out with
    /// its reason (that body is then imported as its final geometry, exactly as in Phase 3).</summary>
    /// <param name="features">features.json from the NX 12 feature extractor</param>
    /// <param name="inspection">the Phase 3 inspection (final volume, area, bounding box of every body)</param>
    /// <param name="manifestTsv">the Phase 3 manifest (BODY index of every source body)</param>
    public static ReplayScript WriteScript(IReadOnlyList<TailPlan> tails, JsonNode features, JsonNode inspection, string manifestTsv)
    {
        var manifestIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in manifestTsv.Split('\n'))
        {
            var f = line.TrimEnd('\r').Split('\t');
            if (f.Length > 3 && f[0] == "BODY" && int.TryParse(f[1], NumberStyles.Integer, Inv, out int idx)) manifestIndex[Unescape(f[3])] = idx;
        }
        var finals = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var b in inspection["bodies"]?["items"]?.AsArray() ?? new JsonArray())
            if (b is not null && (bool?)b["live"] == true) finals[(string?)b["journalId"] ?? ""] = b;
        var refs = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var r in features["references"]?.AsArray() ?? new JsonArray())
            if (r is not null) refs[(string?)r["journalId"] ?? ""] = r;
        var seeds = new List<JsonNode>();
        foreach (var s in features["seeds"]?.AsArray() ?? new JsonArray()) if (s is not null) seeds.Add(s);

        var sb = new StringBuilder();
        var decisions = new List<GroupDecision>();
        foreach (var t in tails)
        {
            int mi = manifestIndex.TryGetValue(t.BodyJid, out var m) ? m : -1;
            try
            {
                if (mi < 0) throw new ReplayUnsupported("body is not in the manifest");
                if (!finals.TryGetValue(t.BodyJid, out var fin)) throw new ReplayUnsupported("body has no final measurements");
                var seed = seeds.FirstOrDefault(s => (string?)s["body"] == t.BodyJid && (string?)s["beforeFeature"] == t.SeedBefore)
                           ?? throw new ReplayUnsupported("no seed exported");
                if ((bool?)seed["ok"] != true) throw new ReplayUnsupported("seed export failed: " + ((string?)seed["error"] ?? "see features.json"));
                string group = Group(t, mi, seed, fin, refs);
                sb.Append(group);
                decisions.Add(new GroupDecision(t.BodyJid, mi, t.Tail, true, "scripted"));
            }
            catch (ReplayUnsupported ex)
            {
                decisions.Add(new GroupDecision(t.BodyJid, mi, t.Tail, false, ex.Message));
            }
        }
        return new ReplayScript(sb.ToString(), decisions);
    }

    sealed class ReplayUnsupported(string message) : Exception(message);

    static readonly Regex OwnerFeature = new(@"^(.*\))\d*$", RegexOptions.CultureInvariant);

    static string Group(TailPlan t, int manifestIndex, JsonNode seed, JsonNode final, Dictionary<string, JsonNode> refs)
    {
        var sb = new StringBuilder();
        Line(sb, "GROUP", manifestIndex.ToString(Inv), t.BodyJid);
        Line(sb, "SEED", Req(seed, "file"));
        var tools = new Dictionary<string, string>(StringComparer.Ordinal);   // tool body jid -> "B:jid"
        foreach (var ts in seed["toolSeeds"]?.AsArray() ?? new JsonArray())
        {
            if (ts is null || (bool?)ts["present"] != true) continue;
            string jid = Req(ts, "body");
            Line(sb, "TOOL", jid, Req(ts, "file"));
            tools[jid] = "B:" + jid;
        }
        double vol = Num(final["volume_mm3"]), area = Num(final["area_mm2"]);
        var bbox = (final["bbox_mm"]?.AsArray() ?? throw new ReplayUnsupported("no final bounding box")).Select(Num).ToArray();
        if (bbox.Length != 6) throw new ReplayUnsupported("bad final bounding box");
        Line(sb, new[] { "EXPECT", F(vol), F(area) }.Concat(bbox.Select(F)).ToArray());

        var createdBy = new HashSet<string>(StringComparer.Ordinal);   // tail extrudes that create new bodies
        foreach (var fid in t.Tail)
        {
            if (!refs.TryGetValue(fid, out var r)) throw new ReplayUnsupported(fid + ": references not captured");
            if (r["error"] is not null) throw new ReplayUnsupported(fid + ": " + (string?)r["error"]);
            var d = r["detail"] ?? throw new ReplayUnsupported(fid + ": no parameters");
            if (d["error"] is not null) throw new ReplayUnsupported(fid + ": " + (string?)d["error"]);
            switch ((string?)d["kind"])
            {
                case "EXTRUDE": Extrude(sb, fid, d, t.BodyJid, createdBy); break;
                case "BLEND": Blend(sb, fid, d, t.BodyJid); break;
                case "CHAMFER": Chamfer(sb, fid, d, t.BodyJid); break;
                case "BOOLEAN": Boolean(sb, fid, d, t.BodyJid, tools, createdBy); break;
                case "OFFSET_REGION":
                    Line(sb, new[] { "OFFSET_REGION", fid, Rhs(d["distanceRhs"], fid), Bool(d["reverse"]), Req(d, "overflow"), FaceBrowse(d, fid) }
                             .Concat(Faces(d["faces"], fid, t.BodyJid, tools)).ToArray());
                    break;
                case "RESIZE_FACE":
                {
                    string angle = (string?)d["angleRhs"] ?? "";
                    Line(sb, new[] { "RESIZE_FACE", fid, Rhs(d["diameterRhs"], fid), angle.Length == 0 ? "0" : Rhs(d["angleRhs"], fid), FaceBrowse(d, fid) }
                             .Concat(Faces(d["faces"], fid, t.BodyJid, tools)).ToArray());
                    break;
                }
                case "DRAFT": Draft(sb, fid, d, t.BodyJid); break;
                default: throw new ReplayUnsupported(fid + ": kind " + (string?)d["kind"] + " not replayable");
            }
        }
        Line(sb, "END");
        return sb.ToString();
    }

    static void Extrude(StringBuilder sb, string fid, JsonNode d, string body, HashSet<string> createdBy)
    {
        if ((string?)d["draft"] != "NoDraft") throw new ReplayUnsupported(fid + ": draft " + (string?)d["draft"] + " not supported");
        if ((bool?)d["symmetric"] == true) throw new ReplayUnsupported(fid + ": symmetric limits not supported");
        foreach (var lim in new[] { "start", "end" })
            if ((string?)d[lim]?["type"] != "Value") throw new ReplayUnsupported(fid + ": " + lim + " limit " + (string?)d[lim]?["type"] + " not supported");
        string offset = (string?)d["offset"] ?? "";
        if (offset is not ("NoOffset" or "SingleOffset")) throw new ReplayUnsupported(fid + ": offset " + offset + " not supported");
        string op = (string?)d["boolean"]?["type"] ?? "";
        if (op is not ("Create" or "Unite" or "Subtract" or "Intersect")) throw new ReplayUnsupported(fid + ": boolean " + op + " not supported");
        var targets = (d["boolean"]?["targets"]?.AsArray() ?? new JsonArray()).Select(x => (string?)x ?? "").ToList();
        string target = "-";
        if (op != "Create")
        {
            if (targets.Count != 1 || targets[0] != body) throw new ReplayUnsupported(fid + ": target is not this body only (" + string.Join(", ", targets) + ")");
            target = body;
        }
        var outs = d["section"]?["outputs"]?.AsArray() ?? throw new ReplayUnsupported(fid + ": section not captured");
        if (outs.Count == 0) throw new ReplayUnsupported(fid + ": empty section");
        foreach (var o in outs)
        {
            string spec = (string?)o?["spec"] ?? "";
            if (!(spec.StartsWith("LINE\t") || spec.StartsWith("ARC\t"))) throw new ReplayUnsupported(fid + ": section curve " + (string?)o?["class"] + " not supported");
            Line(sb, new[] { "CURVE", fid }.Concat(spec.Split('\t')).ToArray());
        }
        var dir = d["direction"] ?? throw new ReplayUnsupported(fid + ": no direction");
        var v = Vec(dir["vector"], fid); var org = Vec(dir["origin"], fid);
        Line(sb, "EXTRUDE", fid, F(v[0]), F(v[1]), F(v[2]), F(org[0]), F(org[1]), F(org[2]),
             Rhs(d["start"]?["rhs"], fid), Rhs(d["end"]?["rhs"], fid), op, target, offset,
             (string?)d["offsetStart"] ?? "0", (string?)d["offsetEnd"] ?? "0");
        if (op == "Create") createdBy.Add(fid);
    }

    static void Blend(StringBuilder sb, string fid, JsonNode d, string body)
    {
        var sets = d["chainsets"]?.AsArray() ?? throw new ReplayUnsupported(fid + ": no chainsets");
        if (sets.Count == 0) throw new ReplayUnsupported(fid + ": no chainsets");
        foreach (var c in sets)
        {
            if ((bool?)c?["valid"] != true) throw new ReplayUnsupported(fid + ": invalid chainset");
            var edges = Edges(c!["edges"], fid, body);
            Line(sb, new[] { "BLEND", fid, body, Rhs(c["radiusRhs"], fid) }.Concat(edges).ToArray());
        }
    }

    static void Chamfer(StringBuilder sb, string fid, JsonNode d, string body)
    {
        var edges = Edges(d["edges"], fid, body);
        Line(sb, new[] { "CHAMFER", fid, body, (string?)d["option"] ?? "", Rhs(d["firstOffset"], fid), Rhs(d["secondOffset"], fid), Rhs(d["angle"], fid) }
                 .Concat(edges).ToArray());
    }

    static void Boolean(StringBuilder sb, string fid, JsonNode d, string body, Dictionary<string, string> tools, HashSet<string> createdBy)
    {
        if ((bool?)d["copyTargets"] == true || (bool?)d["copyTools"] == true) throw new ReplayUnsupported(fid + ": keep target/tool option not supported");
        string op = (string?)d["operation"] ?? "";
        if (op is not ("Unite" or "Subtract" or "Intersect")) throw new ReplayUnsupported(fid + ": operation " + op + " not supported");
        var targets = (d["targets"]?.AsArray() ?? new JsonArray()).Select(x => (string?)x ?? "").ToList();
        if (targets.Count != 1 || targets[0] != body) throw new ReplayUnsupported(fid + ": target is not this body only");
        var refs = new List<string>();
        foreach (var tn in d["tools"]?.AsArray() ?? new JsonArray())
        {
            string tj = (string?)tn ?? "";
            string r;
            if (tools.TryGetValue(tj, out var b)) r = b;
            else
            {
                var m = OwnerFeature.Match(tj);
                if (!m.Success || !createdBy.Contains(m.Groups[1].Value)) throw new ReplayUnsupported(fid + ": tool body " + tj + " is not available");
                r = "F:" + m.Groups[1].Value;
            }
            if (!refs.Contains(r)) refs.Add(r);
        }
        if (refs.Count == 0) throw new ReplayUnsupported(fid + ": no tools");
        Line(sb, new[] { "BOOLEAN", fid, op, body }.Concat(refs).ToArray());
    }

    /// <summary>Edge draft only: edge sets with their angles; no face sets, no two-sided sets, no stationary faces.</summary>
    static void Draft(StringBuilder sb, string fid, JsonNode d, string body)
    {
        if ((string?)d["type"] != "Edge") throw new ReplayUnsupported(fid + ": draft type " + (string?)d["type"] + " not supported");
        if ((bool?)d["bothSides"] == true) throw new ReplayUnsupported(fid + ": two-sided draft not supported");
        if ((d["faceSets"]?.AsArray().Count ?? 0) > 0 || ((int?)d["twoSidedSets"] ?? 0) > 0) throw new ReplayUnsupported(fid + ": face sets not supported");
        if ((d["stationary"]?.AsArray().Count ?? 0) > 0) throw new ReplayUnsupported(fid + ": stationary references not supported");
        var sets = d["edgeSetList"]?.AsArray() ?? throw new ReplayUnsupported(fid + ": edge sets not captured");
        if (sets.Count == 0 || sets.Count != ((int?)d["edgeSets"] ?? -1)) throw new ReplayUnsupported(fid + ": edge sets incomplete");
        var dir = d["direction"] ?? throw new ReplayUnsupported(fid + ": no direction");
        var v = Vec(dir["vector"], fid); var org = Vec(dir["origin"], fid);
        foreach (var st in sets)
        {
            var edges = Edges(st?["edges"], fid, body);
            Line(sb, new[] { "DRAFT", fid, body, "Edge", Req(d, "method"), Req(d, "referencesMethod"), F(v[0]), F(v[1]), F(v[2]), F(org[0]), F(org[1]), F(org[2]),
                             Bool(d["bothSides"]), Bool(d["symmetricAngle"]), Bool(d["allInstances"]), Rhs(st!["angleRhs"], fid), Bool(st["flip"]) }
                     .Concat(edges).ToArray());
        }
    }

    static readonly string[] RelationFlags = { "coaxial", "coplanar", "coplanarAxes", "equalDiameter", "offset", "parallel", "perpendicular", "symmetric", "tangent", "thicknessChain" };

    /// <summary>The replay selects exactly the recorded faces, so a feature that let NX add related faces is not replayable.</summary>
    static string FaceBrowse(JsonNode d, string fid)
    {
        var r = d["recognition"] ?? throw new ReplayUnsupported(fid + ": face recognition options not captured");
        foreach (var k in RelationFlags)
            if ((bool?)r[k] != false) throw new ReplayUnsupported(fid + ": face relation '" + k + "' is on");
        return Bool(r["useFaceBrowse"]);
    }

    /// <summary>Face positions (body, type, bbox 6, point 3, normal 3 = 14 fields each) on this body or a tool body
    /// that the group imports.</summary>
    static IEnumerable<string> Faces(JsonNode? faces, string fid, string body, Dictionary<string, string> tools)
    {
        var r = new List<string>();
        foreach (var f in faces?.AsArray() ?? new JsonArray())
        {
            if (f is null || (string?)f["class"] != "Face") throw new ReplayUnsupported(fid + ": reference " + (string?)f?["class"] + " is not a face");
            if (f["error"] is not null) throw new ReplayUnsupported(fid + ": face not measured (" + (string?)f["error"] + ")");
            string fb = (string?)f["body"] ?? "";
            if (fb != body && !tools.ContainsKey(fb)) throw new ReplayUnsupported(fid + ": face on a body the replay does not have (" + fb + ")");
            var box = f["bbox"]?.AsArray() ?? throw new ReplayUnsupported(fid + ": face without bounding box");
            if (box.Count != 6) throw new ReplayUnsupported(fid + ": bad face bounding box");
            r.Add(fb);
            r.Add(((int?)f["faceType"] ?? throw new ReplayUnsupported(fid + ": face without type")).ToString(Inv));
            r.AddRange(box.Select(Num).Select(F));
            r.AddRange(Vec(f["point"], fid).Select(F));
            r.AddRange(Vec(f["normal"], fid).Select(F));
        }
        if (r.Count == 0) throw new ReplayUnsupported(fid + ": no faces captured");
        return r;
    }

    static string Bool(JsonNode? n) => n is null ? throw new ReplayUnsupported("missing flag") : n.GetValue<bool>() ? "True" : "False";

    /// <summary>Edge positions (9 numbers each). References NX keeps to edges that later features replaced have no
    /// geometry and are dropped; at least one live edge on this body is required.</summary>
    static IEnumerable<string> Edges(JsonNode? edges, string fid, string body)
    {
        var r = new List<string>();
        foreach (var e in edges?.AsArray() ?? new JsonArray())
        {
            if (e is null || e["p0"] is null || e["pm"] is null || e["p1"] is null) continue;
            if ((string?)e["body"] != body) throw new ReplayUnsupported(fid + ": edge on another body (" + (string?)e["body"] + ")");
            foreach (var k in new[] { "p0", "pm", "p1" }) r.AddRange(Vec(e[k], fid).Select(F));
        }
        if (r.Count == 0) throw new ReplayUnsupported(fid + ": no live edges captured");
        return r;
    }

    // ------------------------------------------------------------------ helpers

    static double[] Vec(JsonNode? n, string fid)
    {
        var a = n?.AsArray() ?? throw new ReplayUnsupported(fid + ": missing vector");
        if (a.Count != 3) throw new ReplayUnsupported(fid + ": bad vector");
        return a.Select(Num).ToArray();
    }

    static double Num(JsonNode? n) => n is null ? throw new ReplayUnsupported("missing number") : n.GetValue<double>();

    static string Rhs(JsonNode? n, string fid)
    {
        string s = (string?)n ?? "";
        if (s.Length == 0) throw new ReplayUnsupported(fid + ": missing expression");
        if (s.IndexOfAny(new[] { '\t', '\n', '\r' }) >= 0) throw new ReplayUnsupported(fid + ": expression contains a tab or line break");
        return s;
    }

    static string Req(JsonNode n, string key) => (string?)n[key] ?? throw new ReplayUnsupported("missing " + key);

    static string F(double d) => d.ToString("R", Inv);

    static void Line(StringBuilder sb, params string[] fields)
    {
        foreach (var f in fields)
            if (f.IndexOfAny(new[] { '\t', '\n', '\r' }) >= 0) throw new ReplayUnsupported("field contains a tab or line break: " + f);
        sb.Append(string.Join('\t', fields)).Append('\n');
    }

    static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char n = s[++i];
                sb.Append(n == 't' ? '\t' : n == 'n' ? '\n' : n == 'r' ? '\r' : n);
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
