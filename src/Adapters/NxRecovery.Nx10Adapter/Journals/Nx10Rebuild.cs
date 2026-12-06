// NX 10 batch journal: rebuild a recovered part from per-object v27 transmit files + manifest.
// Creates a NEW NX 10 part; never touches source files. Every object is imported and decorated
// on its own: a failure on one object is logged and the rest continue (geometry is never
// sacrificed for properties).
// args: <manifest.tsv> <output .prt> <result .json> [replay.tsv]
// With replay.tsv (Phase 4, seeded tail replay): a body that has a replay group is rebuilt from its
// seed (the exact body state before its last features) plus those features recreated as real NX 10
// features (sketch, extrude, blend, chamfer, boolean). The result must match the source body's final
// volume, area and bounding box; on any failure or mismatch everything done for that body is undone
// and the final body is imported exactly as without replay. Geometry is never traded for features.
// C# 5 only; no System.Core.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;
using NXOpen.Features;
using NXOpen.GeometricUtilities;

public static class Nx10Rebuild
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static UFSession uf;
    static StringBuilder log = new StringBuilder();
    static int warnCount = 0;

    public static void Main(string[] args)
    {
        string manifest = args[0], prt = args[1], resultJson = args[2];
        uf = UFSession.GetUFSession();
        var J = new StringBuilder("{\n");
        try
        {
            if (File.Exists(prt)) throw new IOException("output already exists: " + prt);
            var lines = File.ReadAllLines(manifest, Encoding.UTF8);
            int units = 1;
            foreach (var l in lines) if (l.StartsWith("UNITS\t")) units = int.Parse(l.Split('\t')[1], Inv);

            Tag pt;
            uf.Part.New(prt, units, out pt);
            Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(pt);   // UF_PART_new makes it the work + display part

            // collect per-object attribute lines first
            var bodyAttrs = new Dictionary<int, List<string[]>>();
            var curveAttrs = new Dictionary<int, List<string[]>>();
            foreach (var l in lines)
            {
                var f = Split(l);
                if (f[0] == "BODY_ATTR") Add(bodyAttrs, int.Parse(f[1], Inv), Sub(f, 2));
                else if (f[0] == "CURVE_ATTR") Add(curveAttrs, int.Parse(f[1], Inv), Sub(f, 2));
            }

            var replay = args.Length > 3 ? Replay.Load(args[3]) : new Dictionary<int, Replay.Group>();
            var replayJson = new StringBuilder();

            var objs = new StringBuilder();
            int bodiesOk = 0, bodiesReq = 0, curvesOk = 0, curvesReq = 0, created = 0;
            foreach (var l in lines)
            {
                var f = Split(l);
                if (f[0] != "BODY" && f[0] != "CURVE") continue;
                bool isBody = f[0] == "BODY";
                int idx = int.Parse(f[1], Inv);
                if (isBody) bodiesReq++; else curvesReq++;
                string file = f[2], srcId = f[3], name = f[4];
                int layer = int.Parse(f[5], Inv), color = int.Parse(f[6], Inv);
                bool blank = f[7] == "1";
                var notes = new List<string>();
                Tag[] tags = new Tag[0];
                Replay.Group grp;
                if (isBody && replay.TryGetValue(idx, out grp))
                {
                    Tag rt = Replay.Run(p, uf, grp);
                    replayJson.Append((replayJson.Length > 0 ? ",\n  " : "\n  ") + grp.Json());
                    if (rt != Tag.Null) tags = new[] { rt };
                    else notes.Add("parametric replay not kept (" + grp.Reason + "): final body imported instead");
                }
                if (isBody)
                {
                    if (tags.Length == 0)
                    {
                        try { uf.Ps.ImportData(file, out tags); }
                        catch (NXException ex) { notes.Add("import " + ex.ErrorCode + ": " + ex.Message); }
                    }
                }
                else
                {
                    Tag ct = RecreateCurve(p, f, notes);
                    if (ct != Tag.Null) tags = new[] { ct };
                }
                var kinds = new List<string>();
                foreach (Tag t in tags)
                {
                    created++;
                    int ty, st; uf.Obj.AskTypeAndSubtype(t, out ty, out st);
                    kinds.Add(ty + "/" + st);
                    var d = NXOpen.Utilities.NXObjectManager.Get(t) as DisplayableObject;
                    if (d == null) { notes.Add("imported object " + ty + "/" + st + " is not displayable"); continue; }
                    Step(notes, "layer", () => d.Layer = layer);
                    Step(notes, "color", () => d.Color = color);
                    if (name.Length > 0) Step(notes, "name", () => d.SetName(name));
                    List<string[]> al;
                    if ((isBody ? bodyAttrs : curveAttrs).TryGetValue(idx, out al)) foreach (var a in al) ApplyAttr(p, d, a, notes);
                    if (blank) Step(notes, "blank", () => d.Blank());
                    Step(notes, "redisplay", () => d.RedisplayObject());
                }
                bool ok = tags.Length > 0;
                if (ok) { if (isBody) bodiesOk++; else curvesOk++; }
                warnCount += notes.Count;
                objs.AppendFormat(Inv, "{0}{{\"kind\": {1}, \"index\": {2}, \"sourceJournalId\": {3}, \"imported\": {4}, \"createdTypes\": [{5}], \"notes\": [{6}]}}",
                    objs.Length > 0 ? ",\n  " : "\n  ", Q(f[0]), idx, Q(srcId), tags.Length, string.Join(", ", kinds.ConvertAll(Q).ToArray()), string.Join(", ", notes.ConvertAll(Q).ToArray()));
            }

            // part-level data
            var partNotes = new List<string>();
            foreach (var l in lines)
            {
                var f = Split(l);
                if (f[0] == "PART_ATTR") ApplyAttr(p, p, Sub(f, 1), partNotes);
            }
            foreach (var l in lines)
            {
                var f = Split(l);
                if (f[0] != "CATEGORY") continue;
                string cname = f[1], cdesc = f[2];
                var lays = new List<int>();
                foreach (var s in f[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) lays.Add(int.Parse(s, Inv));
                bool exists = false;
                foreach (NXOpen.Layer.Category c in p.LayerCategories) if (c.Name == cname) exists = true;
                if (exists) { partNotes.Add("category '" + cname + "' already exists in new part (kept NX 10 default)"); continue; }
                Step(partNotes, "category " + cname, () => p.LayerCategories.CreateCategory(cname, cdesc, lays.ToArray()));
            }
            int work = 1;
            foreach (var l in lines) if (l.StartsWith("WORK_LAYER\t")) work = int.Parse(l.Split('\t')[1], Inv);
            Step(partNotes, "work layer", () => p.Layers.WorkLayer = work);
            foreach (var l in lines)
            {
                var f = Split(l);
                if (f[0] != "LAYER") continue;
                int n = int.Parse(f[1], Inv);
                if (n == work) continue;
                NXOpen.Layer.State s;
                try { s = (NXOpen.Layer.State)Enum.Parse(typeof(NXOpen.Layer.State), f[2]); }
                catch { partNotes.Add("layer " + n + ": unknown state " + f[2]); continue; }
                if (s == NXOpen.Layer.State.WorkLayer) continue;
                if (p.Layers.GetState(n) != s) Step(partNotes, "layer " + n, () => p.Layers.SetState(n, s));
            }
            warnCount += partNotes.Count;

            uf.Part.Save();
            uf.Part.CloseAll();

            // reopen in this process to prove the saved file loads
            Tag rp; UFPart.LoadStatus ls;
            uf.Part.Open(prt, out rp, out ls);
            Part r = (Part)NXOpen.Utilities.NXObjectManager.Get(rp);
            int nb = 0, nc = 0; foreach (Body b in r.Bodies) nb++; foreach (Curve c in r.Curves) nc++;
            uf.Part.CloseAll();

            J.AppendFormat(Inv, "\"nxProcess\": \"NX 10\",\n\"output\": {0},\n\"outputBytes\": {1},\n\"bodies\": {{\"requested\": {2}, \"imported\": {3}}},\n\"curves\": {{\"requested\": {4}, \"imported\": {5}}},\n\"objectsCreated\": {6},\n\"reopen\": {{\"loadFailed\": {7}, \"bodies\": {8}, \"curves\": {9}}},\n\"partNotes\": [{10}],\n\"objects\": [{11}],\n\"replay\": [{13}],\n\"warningCount\": {12},\n\"status\": \"ok\"\n}}",
                Q(prt), new FileInfo(prt).Length, bodiesReq, bodiesOk, curvesReq, curvesOk, created, ls.failed ? "true" : "false", nb, nc,
                string.Join(", ", partNotes.ConvertAll(Q).ToArray()), objs, warnCount, replayJson);
        }
        catch (Exception ex)
        {
            J.Append("\"status\": \"failed\",\n\"error\": " + Q(ex.ToString()) + "\n}");
        }
        File.WriteAllText(resultJson, J.ToString());
    }

    // CURVE fields: 0 CURVE,1 idx,2 file,3 jid,4 name,5 layer,6 color,7 blank,8 length,9-14 bbox,15 kind,16.. params
    // Recreates the curve exactly from its analytic definition, then self-checks length and bbox
    // against the source values; a curve that does not match is deleted and reported, never kept.
    static Tag RecreateCurve(Part p, string[] f, List<string> notes)
    {
        if (f.Length < 16) { notes.Add("curve line has no geometry (old manifest)"); return Tag.Null; }
        string kind = f[15];
        Curve c = null;
        try
        {
            if (kind == "LINE")
                c = p.Curves.CreateLine(new Point3d(D(f[16]), D(f[17]), D(f[18])), new Point3d(D(f[19]), D(f[20]), D(f[21])));
            else if (kind == "ARC")
                c = p.Curves.CreateArc(new Point3d(D(f[16]), D(f[17]), D(f[18])), new Vector3d(D(f[19]), D(f[20]), D(f[21])),
                                       new Vector3d(D(f[22]), D(f[23]), D(f[24])), D(f[25]), D(f[26]), D(f[27]));
            else { notes.Add("curve type " + (f.Length > 16 ? f[16] : "?") + " not supported yet: not carried"); return Tag.Null; }
        }
        catch (Exception ex) { notes.Add("create " + kind + ": " + ex.Message); return Tag.Null; }

        double srcLen = D(f[8]);
        double len = c.GetLength();
        double[] bb = new double[6]; uf.Modl.AskBoundingBox(c.Tag, bb);
        double bbd = 0; for (int k = 0; k < 6; k++) bbd = Math.Max(bbd, Math.Abs(bb[k] - D(f[9 + k])));
        double lrel = srcLen == 0 ? Math.Abs(len) : Math.Abs(len - srcLen) / srcLen;
        if (lrel > 1e-9 || bbd > 1e-6)
        {
            notes.Add(string.Format(Inv, "REJECTED {0}: self-check failed (length rel diff {1:R}, bbox diff {2:R} mm); curve deleted", kind, lrel, bbd));
            try { uf.Obj.DeleteObject(c.Tag); } catch { }
            return Tag.Null;
        }
        return c.Tag;
    }

    static double D(string s) { return double.Parse(s, NumberStyles.Float, Inv); }

    // attribute fields: type, category, title, value, unit, array, index, system, inherited
    static void ApplyAttr(Part p, NXObject o, string[] a, List<string> notes)
    {
        if (a.Length < 9) { notes.Add("bad attribute line"); return; }
        string title = a[2];
        if (a[7] == "1") { notes.Add("attr '" + title + "': system-owned, not copied"); return; }
        if (a[8] == "1") { notes.Add("attr '" + title + "': inherited, not copied"); return; }
        try
        {
            var info = new NXObject.AttributeInformation();
            info.Type = (NXObject.AttributeType)Enum.Parse(typeof(NXObject.AttributeType), a[0]);
            info.Category = a[1];
            info.Title = title;
            info.Array = a[5] == "1";
            info.ArrayElementIndex = int.Parse(a[6], Inv);
            string v = a[3];
            switch (info.Type)
            {
                case NXObject.AttributeType.Boolean: info.BooleanValue = v == "true"; break;
                case NXObject.AttributeType.Integer: info.IntegerValue = int.Parse(v, Inv); break;
                case NXObject.AttributeType.Real: info.RealValue = double.Parse(v, Inv); break;
                case NXObject.AttributeType.String: info.StringValue = v; break;
                case NXObject.AttributeType.Time: info.TimeValue = v; break;
                case NXObject.AttributeType.Reference: info.ReferenceValue = v; break;
                default: notes.Add("attr '" + title + "': type " + a[0] + " not supported"); return;
            }
            if (a[4].Length > 0)
            {
                try { info.Unit = p.UnitCollection.FindObject(a[4]); }
                catch { notes.Add("attr '" + title + "': unit " + a[4] + " not found in NX 10, value kept without unit"); }
            }
            o.SetUserAttribute(info, Update.Option.Now);
        }
        catch (Exception ex) { notes.Add("attr '" + title + "': " + ex.Message); }
    }

    static void Step(List<string> notes, string what, Action a)
    {
        try { a(); } catch (Exception ex) { notes.Add(what + ": " + ex.Message); }
    }

    static string[] Split(string l)
    {
        var raw = l.Split('\t');
        for (int i = 0; i < raw.Length; i++) raw[i] = U(raw[i]);
        return raw;
    }

    static string U(string s)   // undo TSV escaping
    {
        if (s.IndexOf('\\') < 0) return s;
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

    static string[] Sub(string[] a, int from) { var r = new string[a.Length - from]; Array.Copy(a, from, r, 0, r.Length); return r; }
    static void Add(Dictionary<int, List<string[]>> d, int k, string[] v) { List<string[]> l; if (!d.TryGetValue(k, out l)) d[k] = l = new List<string[]>(); l.Add(v); }

    static string Q(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (char ch in s)
        {
            if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
            else if (ch < 32) sb.AppendFormat(Inv, "\\u{0:x4}", (int)ch);
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }

    public static int GetUnloadOption(string dummy) { return (int)Session.LibraryUnloadOption.Immediately; }
}

/// <summary>
/// Phase 4 seeded tail replay. Executes a replay script written by the controller (NxRecovery.Core.ReplayPlanner);
/// all planning happens there, this class only executes and validates. Script (UTF-8, tab separated):
///   GROUP   idx srcBodyJid                  start of one body's group (idx = manifest BODY index)
///   SEED    file                            body state before the tail (Parasolid v27), becomes srcBodyJid
///   TOOL    srcBodyJid file                 an external boolean tool body at the same state
///   EXPECT  volume area x0 y0 z0 x1 y1 z1   the source body's final state (mm, mm2, mm)
///   CURVE   fid LINE x y z x y z | ARC cx cy cz xx xy xz yx yy yz r start end    section curve of feature fid
///   EXTRUDE fid dx dy dz ox oy oz startRhs endRhs boolType targetJid|- offsetOption offStartRhs offEndRhs
///   BLEND   fid targetJid radiusRhs (9 numbers per edge: p0 pm p1)...   consecutive lines with one fid = chainsets
///   CHAMFER fid targetJid option firstOffset secondOffset angle (9 numbers per edge)...
///   BOOLEAN fid operation targetJid tool...  tool = F:fid (all bodies of a replayed feature) or B:srcBodyJid (TOOL)
///   END
/// Every feature is created through the NX 10 builders, with its expression formulas taken from the source. After the
/// last feature the body must match EXPECT (volume and area relative 1e-6, bounding box 1e-4 mm) and no other body
/// made by the group may remain; otherwise the whole group is undone (undo mark) and the caller imports the final body.
/// </summary>
public static class Replay
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const double PosTol = 1e-4, RelTol = 1e-6;

    public class Group
    {
        public int Index; public string SrcBody; public string Seed;
        public List<string[]> Tools = new List<string[]>();
        public double[] Expect;
        public List<string[]> Ops = new List<string[]>();
        public string Reason = "";
        public bool Kept;
        public List<string> Log = new List<string>();
        public string Metrics = "null";
        public int FeaturesCreated, SketchesCreated;

        public string Json()
        {
            return "{\"index\": " + Index + ", \"sourceBody\": " + Qs(SrcBody) + ", \"kept\": " + (Kept ? "true" : "false") +
                   ", \"reason\": " + Qs(Reason) + ", \"featuresCreated\": " + FeaturesCreated + ", \"sketchesCreated\": " + SketchesCreated +
                   ", \"result\": " + Metrics + ", \"log\": [" + string.Join(", ", Log.ConvertAll(Qs).ToArray()) + "]}";
        }
    }

    public static Dictionary<int, Group> Load(string file)
    {
        var d = new Dictionary<int, Group>();
        Group g = null;
        foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
        {
            if (line.Length == 0) continue;
            string[] f = line.Split('\t');
            switch (f[0])
            {
                case "GROUP": g = new Group(); g.Index = int.Parse(f[1], Inv); g.SrcBody = f[2]; break;
                case "SEED": g.Seed = f[1]; break;
                case "TOOL": g.Tools.Add(new[] { f[1], f[2] }); break;
                case "EXPECT": g.Expect = new double[8]; for (int i = 0; i < 8; i++) g.Expect[i] = D(f[1 + i]); break;
                case "END": d[g.Index] = g; g = null; break;
                default: g.Ops.Add(f); break;
            }
        }
        return d;
    }

    /// <summary>Runs one group. Returns the tag of the finished body when it matches, else Tag.Null with everything undone.</summary>
    public static Tag Run(Part p, UFSession uf, Group g)
    {
        Session s = Session.GetSession();
        var before = new Dictionary<Tag, bool>();
        foreach (Body b in p.Bodies) before[b.Tag] = true;
        Session.UndoMarkId mark = s.SetUndoMark(Session.MarkVisibility.Invisible, "NxRecovery replay " + g.Index);
        Tag result = Tag.Null;
        try
        {
            result = Execute(p, uf, g);
            // nothing else the group made may remain
            int extra = 0;
            foreach (Body b in p.Bodies) if (!before.ContainsKey(b.Tag) && b.Tag != result) extra++;
            if (extra > 0) throw new Exception(extra + " extra bodies remain after the replay");
            string why = Check(uf, result, g);
            if (why != null) throw new Exception(why);
            g.Kept = true;
            g.Reason = "matches the source body";
            s.DeleteUndoMark(mark, null);
            return result;
        }
        catch (Exception ex)
        {
            g.Reason = ex.Message;
            if (result != Tag.Null && g.Metrics == "null") g.Metrics = MetricsJson(uf, result);
            try { s.UndoToMark(mark, null); } catch (Exception ux) { g.Log.Add("undo: " + ux.Message); }
            try { s.DeleteUndoMark(mark, null); } catch { }
            int left = 0;
            foreach (Body b in p.Bodies) if (!before.ContainsKey(b.Tag)) left++;
            if (left > 0) { g.Reason += "; UNDO LEFT " + left + " BODIES"; g.Log.Add("undo left " + left + " bodies in the part"); }
            g.Kept = false;
            return Tag.Null;
        }
    }

    static Tag Execute(Part p, UFSession uf, Group g)
    {
        var bodies = new Dictionary<string, Body>();          // srcBodyJid -> NX 10 body
        var featBodies = new Dictionary<string, Body[]>();    // replayed fid -> its new bodies
        Body seed = ImportOne(uf, g.Seed);
        bodies[g.SrcBody] = seed;
        foreach (string[] t in g.Tools) bodies[t[0]] = ImportOne(uf, t[1]);
        g.Log.Add("seed and " + g.Tools.Count + " tool bodies imported");

        var curves = new Dictionary<string, List<string[]>>();
        for (int i = 0; i < g.Ops.Count; i++)
        {
            string[] o = g.Ops[i];
            string fid = o[1];
            switch (o[0])
            {
                case "CURVE":
                {
                    List<string[]> l;
                    if (!curves.TryGetValue(fid, out l)) curves[fid] = l = new List<string[]>();
                    l.Add(o);
                    break;
                }
                case "EXTRUDE":
                {
                    List<string[]> l;
                    if (!curves.TryGetValue(fid, out l)) throw new Exception(fid + ": no section curves");
                    featBodies[fid] = Extrude(p, uf, g, o, l, bodies);
                    break;
                }
                case "BLEND":
                {
                    var sets = new List<string[]> { o };
                    while (i + 1 < g.Ops.Count && g.Ops[i + 1][0] == "BLEND" && g.Ops[i + 1][1] == fid) sets.Add(g.Ops[++i]);
                    Blend(p, uf, g, sets, Get(bodies, o[2]));
                    break;
                }
                case "CHAMFER": Chamfer(p, uf, g, o, Get(bodies, o[2])); break;
                case "BOOLEAN": Boolean(p, g, o, bodies, featBodies); break;
                case "OFFSET_REGION": OffsetRegion(p, uf, g, o, bodies); break;
                case "RESIZE_FACE": ResizeFace(p, uf, g, o, bodies); break;
                case "DRAFT":
                {
                    var sets = new List<string[]> { o };
                    while (i + 1 < g.Ops.Count && g.Ops[i + 1][0] == "DRAFT" && g.Ops[i + 1][1] == fid) sets.Add(g.Ops[++i]);
                    Draft(p, uf, g, sets, bodies);
                    break;
                }
                default: throw new Exception("unknown replay line " + o[0]);
            }
        }
        Body final = Get(bodies, g.SrcBody);
        return final.Tag;
    }

    // ------------------------------------------------------------------ features

    static Body[] Extrude(Part p, UFSession uf, Group g, string[] o, List<string[]> curveLines, Dictionary<string, Body> bodies)
    {
        string fid = o[1];
        var crvs = new List<Curve>();
        foreach (string[] c in curveLines) crvs.Add(MakeCurve(p, c));
        var objs = new List<NXObject>(); foreach (Curve c in crvs) objs.Add(c);

        // profile: a sketch on the section plane when the curves are planar, else the curves themselves
        Feature sketchFeat = null;
        try { sketchFeat = MakeSketch(p, uf, g, fid, crvs); }
        catch (Exception ex) { g.Log.Add(fid + ": sketch not made (" + ex.Message + "), profile kept as curves"); }

        ExtrudeBuilder eb = p.Features.CreateExtrudeBuilder(null);
        try
        {
            eb.DistanceTolerance = 0.01;
            Section sec = p.Sections.CreateSection(0.0095, 0.01, 0.5);
            eb.Section = sec;
            SelectionIntentRule rule = sketchFeat != null
                ? (SelectionIntentRule)p.ScRuleFactory.CreateRuleCurveFeature(new[] { sketchFeat })
                : (SelectionIntentRule)p.ScRuleFactory.CreateRuleCurveDumb(crvs.ToArray());
            sec.AddToSection(new[] { rule }, crvs[0], null, null, new Point3d(0, 0, 0), Section.Mode.Create, false);
            eb.Direction = p.Directions.CreateDirection(new Point3d(D(o[5]), D(o[6]), D(o[7])), new Vector3d(D(o[2]), D(o[3]), D(o[4])),
                                                         SmartObject.UpdateOption.WithinModeling);
            eb.Limits.StartExtend.TrimType = Extend.ExtendType.Value;
            eb.Limits.EndExtend.TrimType = Extend.ExtendType.Value;
            eb.Limits.StartExtend.Value.RightHandSide = o[8];
            eb.Limits.EndExtend.Value.RightHandSide = o[9];
            eb.Draft.DraftOption = SimpleDraft.SimpleDraftType.NoDraft;
            eb.Offset.Option = (NXOpen.GeometricUtilities.Type)Enum.Parse(typeof(NXOpen.GeometricUtilities.Type), o[12]);
            if (o[12] != "NoOffset")
            {
                eb.Offset.StartOffset.RightHandSide = o[13];
                eb.Offset.EndOffset.RightHandSide = o[14];
            }
            eb.BooleanOperation.Type = (BooleanOperation.BooleanType)Enum.Parse(typeof(BooleanOperation.BooleanType), o[10]);
            if (o[11] != "-") eb.BooleanOperation.SetTargetBodies(new[] { Get(bodies, o[11]) });
            Feature f = eb.CommitFeature();
            g.FeaturesCreated++;
            Body[] made = new Body[0];
            if (o[10] == "Create") made = ((BodyFeature)f).GetBodies();
            g.Log.Add(fid + " -> " + f.JournalIdentifier + (made.Length > 0 ? " (" + made.Length + " bodies)" : ""));
            return made;
        }
        finally { eb.Destroy(); }
    }

    static Feature MakeSketch(Part p, UFSession uf, Group g, string fid, List<Curve> crvs)
    {
        // plane: normal from an arc, else from two non-parallel lines; X from the first curve
        double[] n = null, x = null, org = null;
        var pts = new List<double[]>();
        foreach (Curve c in crvs)
        {
            Arc a = c as Arc; Line l = c as Line;
            if (a != null)
            {
                var m = a.Matrix.Element;
                double[] an = Cross(new[] { m.Xx, m.Xy, m.Xz }, new[] { m.Yx, m.Yy, m.Yz });
                if (n == null) { n = an; x = new[] { m.Xx, m.Xy, m.Xz }; org = new[] { a.CenterPoint.X, a.CenterPoint.Y, a.CenterPoint.Z }; }
                else if (Norm(Cross(n, an)) > 1e-9) throw new Exception("arcs are not coplanar");
                pts.Add(new[] { a.CenterPoint.X, a.CenterPoint.Y, a.CenterPoint.Z });
            }
            else if (l != null)
            {
                pts.Add(new[] { l.StartPoint.X, l.StartPoint.Y, l.StartPoint.Z });
                pts.Add(new[] { l.EndPoint.X, l.EndPoint.Y, l.EndPoint.Z });
            }
            else throw new Exception("unsupported curve");
        }
        if (n == null)
        {
            double[] d1 = null;
            foreach (Curve c in crvs)
            {
                Line l = (Line)c;
                double[] d = Unit(new[] { l.EndPoint.X - l.StartPoint.X, l.EndPoint.Y - l.StartPoint.Y, l.EndPoint.Z - l.StartPoint.Z });
                if (d1 == null) { d1 = d; x = d; org = new[] { l.StartPoint.X, l.StartPoint.Y, l.StartPoint.Z }; }
                else if (Norm(Cross(d1, d)) > 1e-6) { n = Unit(Cross(d1, d)); break; }
            }
            if (n == null) throw new Exception("profile does not define a plane");
        }
        n = Unit(n);
        foreach (double[] q in pts)
            if (Math.Abs(Dot(new[] { q[0] - org[0], q[1] - org[1], q[2] - org[2] }, n)) > 1e-6) throw new Exception("profile is not planar");
        x = Unit(x);
        double[] y = Cross(n, x);

        string name = "RECOVERED_" + (g.SketchesCreated + 1).ToString(Inv) + "_G" + g.Index.ToString(Inv);
        Tag sk;
        uf.Sket.InitializeSketch(ref name, out sk);
        try
        {
            double[] mtx = { x[0], x[1], x[2], y[0], y[1], y[2], org[0], org[1], org[2] };
            uf.Sket.CreateSketch(name, 2, mtx, new Tag[2], new int[2], 1, out sk);
            var tags = new Tag[crvs.Count];
            for (int i = 0; i < crvs.Count; i++) tags[i] = crvs[i].Tag;
            uf.Sket.AddObjects(sk, tags.Length, tags);
            uf.Sket.UpdateSketch(sk);
        }
        finally { uf.Sket.TerminateSketch(); }
        Sketch sketch = (Sketch)NXOpen.Utilities.NXObjectManager.Get(sk);
        g.SketchesCreated++;
        g.Log.Add(fid + ": sketch " + name + " with " + crvs.Count + " curves (geometry fixed, no dimensions)");
        return sketch.Feature;
    }

    static void Blend(Part p, UFSession uf, Group g, List<string[]> sets, Body target)
    {
        EdgeBlendBuilder bb = p.Features.CreateEdgeBlendBuilder(null);
        try
        {
            bb.Tolerance = 0.01;
            foreach (string[] o in sets)
            {
                Edge[] edges = MatchEdges(uf, target, o, 4, g, o[1]);
                ScCollector col = p.ScCollectors.CreateCollector();
                col.ReplaceRules(new SelectionIntentRule[] { p.ScRuleFactory.CreateRuleEdgeDumb(edges) }, false);
                bb.AddChainset(col, o[3]);
            }
            Feature f = bb.CommitFeature();
            g.FeaturesCreated++;
            g.Log.Add(sets[0][1] + " -> " + f.JournalIdentifier);
        }
        finally { bb.Destroy(); }
    }

    static void Chamfer(Part p, UFSession uf, Group g, string[] o, Body target)
    {
        ChamferBuilder cb = p.Features.CreateChamferBuilder(null);
        try
        {
            Edge[] edges = MatchEdges(uf, target, o, 7, g, o[1]);
            ScCollector col = p.ScCollectors.CreateCollector();
            col.ReplaceRules(new SelectionIntentRule[] { p.ScRuleFactory.CreateRuleEdgeDumb(edges) }, false);
            cb.Option = (ChamferBuilder.ChamferOption)Enum.Parse(typeof(ChamferBuilder.ChamferOption), o[3]);
            cb.FirstOffset = o[4];
            cb.SecondOffset = o[5];
            cb.Angle = o[6];
            cb.Tolerance = 0.01;
            cb.SmartCollector = col;
            Feature f = cb.CommitFeature();
            g.FeaturesCreated++;
            g.Log.Add(o[1] + " -> " + f.JournalIdentifier);
        }
        finally { cb.Destroy(); }
    }

    static void Boolean(Part p, Group g, string[] o, Dictionary<string, Body> bodies, Dictionary<string, Body[]> featBodies)
    {
        var tools = new List<Body>();
        for (int i = 4; i < o.Length; i++)
        {
            string t = o[i];
            if (t.StartsWith("F:"))
            {
                Body[] fb;
                if (!featBodies.TryGetValue(t.Substring(2), out fb) || fb.Length == 0) throw new Exception(o[1] + ": tool feature " + t + " has no bodies");
                tools.AddRange(fb);
            }
            else if (t.StartsWith("B:")) tools.Add(Get(bodies, t.Substring(2)));
            else throw new Exception(o[1] + ": bad tool " + t);
        }
        BooleanBuilder bb = p.Features.CreateBooleanBuilderUsingCollector(null);
        try
        {
            bb.Operation = (Feature.BooleanType)Enum.Parse(typeof(Feature.BooleanType), o[2]);
            bb.Targets.Add(Get(bodies, o[3]));
            ScCollector col = p.ScCollectors.CreateCollector();
            col.ReplaceRules(new SelectionIntentRule[] { p.ScRuleFactory.CreateRuleBodyDumb(tools.ToArray()) }, false);
            bb.ToolBodyCollector = col;
            Feature f = bb.CommitFeature();
            g.FeaturesCreated++;
            g.Log.Add(o[1] + " -> " + f.JournalIdentifier + " (" + tools.Count + " tools)");
        }
        finally { bb.Destroy(); }
    }

    // OFFSET_REGION fid distanceRhs reverse overflow useFaceBrowse faces(14 each)
    static void OffsetRegion(Part p, UFSession uf, Group g, string[] o, Dictionary<string, Body> bodies)
    {
        Face[] faces = MatchFaces(uf, bodies, o, 6, g, o[1]);
        AdmOffsetRegionBuilder b = p.Features.CreateAdmOffsetRegionBuilder(null);
        try
        {
            SetFaces(p, b.FaceToOffset, faces, o[5]);
            b.Distance.RightHandSide = o[2];
            b.ReverseDirection = bool.Parse(o[3]);
            b.FaceChangeOverflowBehavior.FaceChangeOption =
                (FaceChangeOverflowBehavior.Option)Enum.Parse(typeof(FaceChangeOverflowBehavior.Option), o[4]);
            Feature f = b.CommitFeature();
            g.FeaturesCreated++;
            g.Log.Add(o[1] + " -> " + f.JournalIdentifier + " (" + faces.Length + " faces)");
        }
        finally { b.Destroy(); }
    }

    // RESIZE_FACE fid diameterRhs angleRhs useFaceBrowse faces(14 each)
    static void ResizeFace(Part p, UFSession uf, Group g, string[] o, Dictionary<string, Body> bodies)
    {
        Face[] faces = MatchFaces(uf, bodies, o, 5, g, o[1]);
        AdmResizeFaceBuilder b = p.Features.CreateAdmResizeFaceBuilder(null);
        try
        {
            SetFaces(p, b.FaceToResize, faces, o[4]);
            b.Diameter.RightHandSide = o[2];
            if (o[3].Length > 0 && o[3] != "0") b.Angle.RightHandSide = o[3];
            Feature f = b.CommitFeature();
            g.FeaturesCreated++;
            g.Log.Add(o[1] + " -> " + f.JournalIdentifier + " (" + faces.Length + " faces)");
        }
        finally { b.Destroy(); }
    }

    /// <summary>Exactly the recorded faces: every relation that would add faces automatically is switched off.</summary>
    static void SetFaces(Part p, FaceRecognitionBuilder r, Face[] faces, string useFaceBrowse)
    {
        r.CoaxialEnabled = false; r.CoplanarEnabled = false; r.CoplanarAxesEnabled = false; r.EqualDiameterEnabled = false;
        r.OffsetEnabled = false; r.ParallelEnabled = false; r.PerpendicularEnabled = false; r.SymmetricEnabled = false;
        r.TangentEnabled = false; r.ThicknessChainEnabled = false;
        r.UseFaceBrowse = bool.Parse(useFaceBrowse);
        r.ReplaceRules(new SelectionIntentRule[] { p.ScRuleFactory.CreateRuleFaceDumb(faces) }, false);
    }

    // DRAFT fid body type method referencesMethod dx dy dz ox oy oz bothSides symmetricAngle allInstances angleRhs flip edges(9 each)
    // (consecutive DRAFT lines with the same fid are the edge sets of one feature)
    static void Draft(Part p, UFSession uf, Group g, List<string[]> sets, Dictionary<string, Body> bodies)
    {
        string[] h = sets[0];
        Body target = Get(bodies, h[2]);
        DraftBuilder b = p.Features.CreateDraftBuilder(null);
        try
        {
            b.TypeOfDraft = (DraftBuilder.Type)Enum.Parse(typeof(DraftBuilder.Type), h[3]);
            b.DraftIsoclineOrTruedraft = (DraftBuilder.Method)Enum.Parse(typeof(DraftBuilder.Method), h[4]);
            b.DraftReferencesMethod = (DraftBuilder.DraftReferencesMethods)Enum.Parse(typeof(DraftBuilder.DraftReferencesMethods), h[5]);
            b.Direction = p.Directions.CreateDirection(new Point3d(D(h[9]), D(h[10]), D(h[11])), new Vector3d(D(h[6]), D(h[7]), D(h[8])),
                                                       SmartObject.UpdateOption.WithinModeling);
            b.DraftBothSides = bool.Parse(h[12]);
            b.SymmetricAngle = bool.Parse(h[13]);
            b.DraftAllInstances = bool.Parse(h[14]);
            b.DistanceTolerance = 0.01;
            b.AngleTolerance = 0.5;   // degrees, as the other replayed features; unset it fails with "Angle tolerance is too small"
            foreach (string[] o in sets)
            {
                Edge[] edges = MatchEdges(uf, target, o, 17, g, o[1]);
                ScCollector col = p.ScCollectors.CreateCollector();
                col.ReplaceRules(new SelectionIntentRule[] { p.ScRuleFactory.CreateRuleEdgeDumb(edges) }, false);
                ExpressionCollectorSet s = p.CreateExpressionCollectorSet(col, o[15], "Degrees", 0);
                s.ItemFlipFlag = bool.Parse(o[16]);
                b.EdgeSetAngleExpressionList.Append(s);
            }
            Feature f = b.CommitFeature();
            g.FeaturesCreated++;
            g.Log.Add(h[1] + " -> " + f.JournalIdentifier + " (" + sets.Count + " edge sets)");
        }
        finally { b.Destroy(); }
    }

    // ------------------------------------------------------------------ helpers

    const double FaceBoxTol = 1e-3;

    /// <summary>Finds each recorded face (body, type, bbox6, point3, normal3 = 14 fields) on the named replay body:
    /// same face type, same bounding box, the recorded point lies on the face, and the normal there agrees. Exactly one
    /// face must match; anything else fails the group.</summary>
    static Face[] MatchFaces(UFSession uf, Dictionary<string, Body> bodies, string[] o, int first, Group g, string fid)
    {
        var found = new List<Face>();
        int wanted = 0;
        for (int k = first; k + 14 <= o.Length; k += 14)
        {
            wanted++;
            Body body = Get(bodies, o[k]);
            int type = int.Parse(o[k + 1], Inv);
            double[] box = new double[6], pt = new double[3], nrm = new double[3];
            for (int j = 0; j < 6; j++) box[j] = D(o[k + 2 + j]);
            for (int j = 0; j < 3; j++) { pt[j] = D(o[k + 8 + j]); nrm[j] = D(o[k + 11 + j]); }
            var hits = new List<Face>();
            string nearest = "no face of that type";
            double best = double.MaxValue;
            foreach (Face fc in body.GetFaces())
            {
                try
                {
                    int ft; uf.Modl.AskFaceType(fc.Tag, out ft);
                    if (ft != type) continue;
                    double[] bb = new double[6]; uf.Modl.AskBoundingBox(fc.Tag, bb);
                    double boxDiff = 0;
                    for (int j = 0; j < 6; j++) boxDiff = Math.Max(boxDiff, Math.Abs(bb[j] - box[j]));
                    double[] prm = new double[2], on = new double[3];
                    uf.Modl.AskFaceParm(fc.Tag, pt, prm, on);
                    double dist = Math.Sqrt((on[0] - pt[0]) * (on[0] - pt[0]) + (on[1] - pt[1]) * (on[1] - pt[1]) + (on[2] - pt[2]) * (on[2] - pt[2]));
                    double[] q = new double[3], u1 = new double[3], v1 = new double[3], u2 = new double[3], v2 = new double[3], n = new double[3], rad = new double[2];
                    uf.Modl.AskFaceProps(fc.Tag, prm, q, u1, v1, u2, v2, n, rad);
                    double dot = Dot(n, nrm);
                    if (boxDiff <= FaceBoxTol && dist <= PosTol && dot >= 0.9999) hits.Add(fc);
                    else if (boxDiff + dist < best)
                    {
                        best = boxDiff + dist;
                        nearest = "nearest: bbox diff " + boxDiff.ToString("G3", Inv) + " mm, point " + dist.ToString("G3", Inv) + " mm, normal dot " + dot.ToString("G6", Inv);
                    }
                }
                catch { }
            }
            if (hits.Count == 0) throw new Exception(fid + ": face " + wanted + " not found on " + o[k] + " (" + nearest + ")");
            if (hits.Count > 1) throw new Exception(fid + ": face " + wanted + " is ambiguous (" + hits.Count + " faces match)");
            found.Add(hits[0]);
        }
        if (found.Count == 0) throw new Exception(fid + ": no faces");
        return found.ToArray();
    }

    /// <summary>Finds the target body's edges at the recorded positions (start, middle, end; either direction).</summary>
    static Edge[] MatchEdges(UFSession uf, Body body, string[] o, int first, Group g, string fid)
    {
        Edge[] all = body.GetEdges();
        var pos = new double[all.Length][];
        for (int i = 0; i < all.Length; i++) pos[i] = EdgePoints(uf, all[i].Tag);
        var found = new List<Edge>();
        int wanted = 0;
        for (int k = first; k + 9 <= o.Length; k += 9)
        {
            wanted++;
            double[] w = new double[9];
            for (int j = 0; j < 9; j++) w[j] = D(o[k + j]);
            Edge hit = null;
            bool closed = Dist(w, 0, w, 6) <= PosTol;
            for (int i = 0; i < all.Length && hit == null; i++)
            {
                double[] e = pos[i];
                if (e == null || Dist(e, 3, w, 3) > PosTol) continue;
                bool same = Dist(e, 0, w, 0) <= PosTol && Dist(e, 6, w, 6) <= PosTol;
                bool rev = Dist(e, 0, w, 6) <= PosTol && Dist(e, 6, w, 0) <= PosTol;
                if (same || rev) hit = all[i];
            }
            if (hit == null && closed)
            {
                // a closed edge's start point depends on its parametrisation, which an earlier replayed feature may
                // have changed: the recorded start and middle points must both lie on exactly one closed edge
                var cands = new List<Edge>();
                for (int i = 0; i < all.Length; i++)
                    if (pos[i] != null && Dist(pos[i], 0, pos[i], 6) <= PosTol && OnCurve(uf, all[i].Tag, w, 0) && OnCurve(uf, all[i].Tag, w, 3)) cands.Add(all[i]);
                if (cands.Count == 1) { hit = cands[0]; g.Log.Add(fid + ": closed edge " + wanted + " matched by position on the curve"); }
                else if (cands.Count > 1) throw new Exception(fid + ": closed edge " + wanted + " is ambiguous (" + cands.Count + " edges)");
            }
            if (hit == null) throw new Exception(fid + ": edge " + wanted + " not found on the body");
            found.Add(hit);
        }
        if (found.Count == 0) throw new Exception(fid + ": no edges");
        return found.ToArray();
    }

    static bool OnCurve(UFSession uf, Tag t, double[] w, int i)
    {
        IntPtr ev = IntPtr.Zero;
        try
        {
            double parm; double[] on = new double[3];
            uf.Eval.Initialize(t, out ev);
            uf.Eval.EvaluateClosestPoint(ev, new[] { w[i], w[i + 1], w[i + 2] }, out parm, on);
            return Dist(on, 0, w, i) <= PosTol;
        }
        catch { return false; }
        finally { if (ev != IntPtr.Zero) try { uf.Eval.Free(ev); } catch { } }
    }

    static double[] EdgePoints(UFSession uf, Tag t)
    {
        try
        {
            var r = new double[9];
            double[] q = new double[3], tg = new double[3], pn = new double[3], bn = new double[3]; double tor, rad;
            double[] parms = { 0.0, 0.5, 1.0 };
            for (int k = 0; k < 3; k++)
            {
                uf.Modl.AskCurveProps(t, parms[k], q, tg, pn, bn, out tor, out rad);
                r[k * 3] = q[0]; r[k * 3 + 1] = q[1]; r[k * 3 + 2] = q[2];
            }
            return r;
        }
        catch { return null; }
    }

    static Curve MakeCurve(Part p, string[] c)
    {
        if (c[2] == "LINE") return p.Curves.CreateLine(new Point3d(D(c[3]), D(c[4]), D(c[5])), new Point3d(D(c[6]), D(c[7]), D(c[8])));
        if (c[2] == "ARC")
            return p.Curves.CreateArc(new Point3d(D(c[3]), D(c[4]), D(c[5])), new Vector3d(D(c[6]), D(c[7]), D(c[8])),
                                      new Vector3d(D(c[9]), D(c[10]), D(c[11])), D(c[12]), D(c[13]), D(c[14]));
        throw new Exception(c[1] + ": curve type " + c[2] + " not supported");
    }

    static Body ImportOne(UFSession uf, string file)
    {
        Tag[] tags;
        uf.Ps.ImportData(file, out tags);
        if (tags.Length != 1) throw new Exception(Path.GetFileName(file) + ": expected 1 body, got " + tags.Length);
        return (Body)NXOpen.Utilities.NXObjectManager.Get(tags[0]);
    }

    static Body Get(Dictionary<string, Body> bodies, string jid)
    {
        Body b;
        if (!bodies.TryGetValue(jid, out b)) throw new Exception("body " + jid + " is not available in the replay");
        return b;
    }

    static string Check(UFSession uf, Tag body, Group g)
    {
        double[] m = Measure(uf, body);
        g.Metrics = MetricsJson(m);
        double[] e = g.Expect;
        double dv = Math.Abs(m[0] - e[0]) / Math.Max(Math.Abs(e[0]), 1e-12), da = Math.Abs(m[1] - e[1]) / Math.Max(Math.Abs(e[1]), 1e-12), db = 0;
        for (int i = 0; i < 6; i++) db = Math.Max(db, Math.Abs(m[2 + i] - e[2 + i]));
        if (dv <= RelTol && da <= RelTol && db <= PosTol) return null;
        return string.Format(Inv, "result differs from the source body: volume rel {0:E2}, area rel {1:E2}, bbox {2:E2} mm", dv, da, db);
    }

    static double[] Measure(UFSession uf, Tag body)
    {
        double[] acc = new double[11]; acc[0] = 0.999999;
        double[] mp = new double[47], st = new double[13];
        uf.Modl.AskMassProps3d(new[] { body }, 1, 1, 3, 1.0, 1, acc, mp, st);
        double[] bb = new double[6]; uf.Modl.AskBoundingBox(body, bb);
        return new[] { mp[1] * 1000.0, mp[0] * 100.0, bb[0], bb[1], bb[2], bb[3], bb[4], bb[5] };
    }

    static string MetricsJson(UFSession uf, Tag body) { try { return MetricsJson(Measure(uf, body)); } catch { return "null"; } }
    static string MetricsJson(double[] m)
    {
        return "{\"volume_mm3\": " + m[0].ToString("R", Inv) + ", \"area_mm2\": " + m[1].ToString("R", Inv) + ", \"bbox_mm\": [" +
               string.Join(",", Array.ConvertAll(new[] { m[2], m[3], m[4], m[5], m[6], m[7] }, v => v.ToString("R", Inv))) + "]}";
    }

    static double Dist(double[] a, int i, double[] b, int j)
    {
        double dx = a[i] - b[j], dy = a[i + 1] - b[j + 1], dz = a[i + 2] - b[j + 2];
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
    static double[] Cross(double[] a, double[] b) { return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
    static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
    static double Norm(double[] a) { return Math.Sqrt(Dot(a, a)); }
    static double[] Unit(double[] a) { double n = Norm(a); return new[] { a[0] / n, a[1] / n, a[2] / n }; }
    static double D(string s) { return double.Parse(s, NumberStyles.Float, Inv); }
    static string Qs(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (char ch in s)
        {
            if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
            else if (ch < 32) sb.AppendFormat(Inv, "\\u{0:x4}", (int)ch);
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }
}
