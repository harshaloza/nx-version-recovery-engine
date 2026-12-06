// NX 12 batch journal: PRT Inspector v1.1 (read-only) + optional Parasolid v27 export.
// NEVER saves the part. Operates on a working copy only.
// args: <part copy> <outDir> [export]
//  - writes <outDir>\inspection.json
//  - with "export": one v27 transmit file per LIVE body (<outDir>\xt\body_NNN.x_t) and per
//    non-sketch curve (<outDir>\xt\curve_NNN.x_t), plus <outDir>\manifest.tsv: the sidecar
//    carrying what Parasolid does not (names, layers, colours, blank state, attributes,
//    part attributes, layer states, layer categories) for the NX 10 rebuild.
// C# 5 only (NX journal compiler); no System.Core (no LINQ / HashSet).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx12Inspect
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static UFSession uf;
    static List<Body> liveBodies = new List<Body>();
    static List<string> skippedBodies = new List<string>();
    static List<Curve> freeCurves = new List<Curve>();   // curves that are not sketch members

    public static void Main(string[] args)
    {
        string prt = args[0], outDir = args[1];
        bool doExport = args.Length > 2 && args[2] == "export";
        uf = UFSession.GetUFSession();
        var J = new StringBuilder("{\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var kv = new UFPs.KernelVersion();
            uf.Ps.AskKernelVersion(ref kv);
            J.AppendFormat(Inv, "\"inspector\": \"Nx12Inspect 1.1\",\n\"nxProcess\": \"NX 12\",\n\"parasolidKernel\": \"{0}.{1}.{2}\",\n\"file\": {3},\n",
                kv.major_revision, kv.minor_revision, kv.build_number, Q(prt));

            Tag pt; UFPart.LoadStatus ls;
            uf.Part.Open(prt, out pt, out ls);
            J.AppendFormat(Inv, "\"load\": {{\"failed\": {0}, \"nParts\": {1}, \"seconds\": {2}, \"messages\": [{3}]}},\n",
                B(ls.failed), ls.n_parts, N(sw.Elapsed.TotalSeconds), LoadMsgs(ls));
            Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(pt);

            int units; uf.Part.AskUnits(pt, out units);
            J.Append("\"units\": " + Q(units == 1 ? "mm" : "inch") + ",\n");
            J.Append("\"isAssembly\": " + B(p.ComponentAssembly != null && p.ComponentAssembly.RootComponent != null) + ",\n");
            J.Append("\"saveHistory\": " + Try(() => History(pt)) + ",\n");
            J.Append("\"partAttributes\": " + Try(() => Attrs.Json(p)) + ",\n");
            J.Append("\"layers\": " + Try(() => Layers(p)) + ",\n");

            var bodies = new List<Body>();
            foreach (Body b in p.Bodies) bodies.Add(b);
            J.Append("\"bodies\": " + Try(() => Bodies(bodies)) + ",\n");
            J.Append("\"features\": " + Try(() => Features(p)) + ",\n");
            J.Append("\"expressions\": " + Try(() => Expressions(p)) + ",\n");
            J.Append("\"sketches\": " + Try(() => Sketches(p)) + ",\n");
            J.Append("\"curves\": " + Try(() => Curves(p)) + ",\n");
            J.Append("\"datums\": " + Try(() => Count(p.Datums)) + ",\n");
            J.Append("\"points\": " + Try(() => Points(p)) + ",\n");
            J.Append("\"drawingSheets\": " + Try(() => DrawingSheets(p)) + ",\n");
            J.Append("\"pmi\": " + Try(() => "{\"count\": " + p.PmiManager.Pmis.ToArray().Length + "}") + ",\n");

            if (doExport) J.Append("\"export\": " + Try(() => Export(p, units, outDir)) + ",\n");
            J.AppendFormat(Inv, "\"totalSeconds\": {0},\n\"status\": \"ok\"\n}}", N(sw.Elapsed.TotalSeconds));
        }
        catch (Exception ex)
        {
            J.Append("\"status\": \"failed\",\n\"error\": " + Q(ex.ToString()) + "\n}");
        }
        finally
        {
            try { uf.Part.CloseAll(); } catch { }   // close WITHOUT saving
        }
        File.WriteAllText(Path.Combine(outDir, "inspection.json"), J.ToString());
    }

    // ---------- sections ----------

    static string LoadMsgs(UFPart.LoadStatus ls)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < ls.n_parts; i++)
        {
            string msg; try { uf.UF.GetFailMessage(ls.statuses[i], out msg); } catch { msg = "?"; }
            sb.Append((i > 0 ? ", " : "") + "{\"file\": " + Q(ls.file_names[i]) + ", \"status\": " + ls.statuses[i] + ", \"message\": " + Q(msg) + "}");
        }
        return sb.ToString();
    }

    static string History(Tag pt)
    {
        IntPtr list;
        uf.Part.CreateHistoryList(out list);
        uf.Part.AskPartHistory(pt, list);
        int n; uf.Part.AskNumHistories(list, out n);
        var sb = new StringBuilder("[");
        for (int i = 0; i < n; i++)
        {
            string prog, user, mach; int ver, t;
            uf.Part.AskNthHistory(list, i, out prog, out user, out mach, out ver, out t);
            var when = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(t);
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"program\": {2}, \"machine\": {3}, \"version\": {4}, \"utc\": {5}, \"note\": {6}}}",
                i > 0 ? ", " : "", i, Q(prog), Q(mach), ver, Q(when.ToString("o")), Q(i == 0 ? "current session load" : "save"));
        }
        return sb.Append("]").ToString();
    }

    static string Layers(Part p)
    {
        var sb = new StringBuilder("{\"workLayer\": " + p.Layers.WorkLayer + ", \"states\": [");
        for (int i = 1; i <= 256; i++) sb.Append((i > 1 ? "," : "") + Q(p.Layers.GetState(i).ToString()));
        sb.Append("], \"categories\": [");
        int n = 0;
        foreach (NXOpen.Layer.Category c in p.LayerCategories)
        {
            int[] m = new int[0]; try { m = c.GetMemberLayers(); } catch { }
            sb.Append((n++ > 0 ? ", " : "") + "{\"name\": " + Q(c.Name) + ", \"description\": " + Q(Safe(() => c.Description)) + ", \"layers\": [" + string.Join(",", Array.ConvertAll(m, x => x.ToString(Inv))) + "]}");
        }
        return sb.Append("]}").ToString();
    }

    static string Bodies(List<Body> bodies)
    {
        var sb = new StringBuilder("{\"items\": [");
        int solids = 0, sheets = 0, conv = 0;
        double vol = 0, area = 0;
        for (int i = 0; i < bodies.Count; i++)
        {
            Body b = bodies[i];
            bool isConv = false; try { isConv = b.IsConvergentBody; } catch { }
            if (b.IsSolidBody) solids++; else if (b.IsSheetBody) sheets++;
            if (isConv) conv++;
            double[] bbox = new double[6];
            string bb = "null";
            try { uf.Modl.AskBoundingBox(b.Tag, bbox); bb = "[" + string.Join(",", Array.ConvertAll(bbox, N)) + "]"; } catch { }
            double v = double.NaN, a = double.NaN; string mpErr = null;
            try
            {
                double[] acc = new double[11]; acc[0] = 0.999999;
                double[] mp = new double[47], st = new double[13];
                uf.Modl.AskMassProps3d(new[] { b.Tag }, 1, b.IsSolidBody ? 1 : 2, 3, 1.0, 1, acc, mp, st);
                a = mp[0] * 100.0;
                if (b.IsSolidBody) { v = mp[1] * 1000.0; vol += v; }
                area += a;
            }
            catch (Exception ex) { mpErr = ex.Message; }
            if (mpErr == null) liveBodies.Add(b); else skippedBodies.Add(Q(b.JournalIdentifier + " [" + mpErr + "]"));
            string feats = "[]";
            try { feats = "[" + string.Join(", ", Array.ConvertAll(b.GetFeatures(), f => Q(f.JournalIdentifier))) + "]"; } catch { }
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"tag\": {2}, \"live\": {3}, \"name\": {4}, \"journalId\": {5}, \"layer\": {6}, \"color\": {7}, \"blanked\": {8}, \"solid\": {9}, \"sheet\": {10}, \"convergent\": {11}, \"volume_mm3\": {12}, \"area_mm2\": {13}, \"bbox_mm\": {14}, \"attributes\": {15}, \"features\": {16}, \"massPropsError\": {17}}}",
                i > 0 ? ",\n  " : "\n  ", i, (uint)b.Tag, B(mpErr == null), Q(b.Name), Q(b.JournalIdentifier), b.Layer, b.Color, B(b.IsBlanked),
                B(b.IsSolidBody), B(b.IsSheetBody), B(isConv),
                double.IsNaN(v) ? "null" : N(v), double.IsNaN(a) ? "null" : N(a), bb, Try(() => Attrs.Json(b)), feats, mpErr == null ? "null" : Q(mpErr));
        }
        sb.AppendFormat(Inv, "], \"bodyCount\": {0}, \"liveCount\": {1}, \"solidCount\": {2}, \"sheetCount\": {3}, \"convergentCount\": {4}, \"totalSolidVolume_mm3\": {5}, \"totalArea_mm2\": {6}}}",
            bodies.Count, liveBodies.Count, solids, sheets, conv, N(vol), N(area));
        return sb.ToString();
    }

    static string Features(Part p)
    {
        var all = p.Features.GetFeatures();
        var types = new SortedDictionary<string, int>();
        var sb = new StringBuilder("{\"items\": [");
        int suppressed = 0, withErrors = 0, withWarnings = 0;
        for (int i = 0; i < all.Length; i++)
        {
            var f = all[i];
            string type = Safe(() => f.FeatureType);
            int c; types.TryGetValue(type, out c); types[type] = c + 1;
            bool sup = false; try { sup = f.Suppressed; } catch { }
            if (sup) suppressed++;
            string[] errs = SafeArr(() => f.GetFeatureErrorMessages());
            string[] warns = SafeArr(() => f.GetFeatureWarningMessages());
            if (errs.Length > 0) withErrors++;
            if (warns.Length > 0) withWarnings++;
            string parents = "[]", children = "0", exprs = "[]";
            try { parents = "[" + string.Join(", ", Array.ConvertAll(f.GetParents(), x => Q(x.JournalIdentifier))) + "]"; } catch { }
            try { children = f.GetChildren().Length.ToString(Inv); } catch { }
            try { exprs = "[" + string.Join(", ", Array.ConvertAll(f.GetExpressions(), x => Q(x.Name))) + "]"; } catch { }
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"timestamp\": {2}, \"journalId\": {3}, \"name\": {4}, \"type\": {5}, \"suppressed\": {6}, \"parents\": {7}, \"childCount\": {8}, \"expressions\": {9}, \"errors\": {10}, \"warnings\": {11}}}",
                i > 0 ? ",\n  " : "\n  ", i, Safe(() => f.Timestamp.ToString(Inv)), Q(f.JournalIdentifier), Q(Safe(() => f.GetFeatureName())), Q(type), B(sup),
                parents, children, exprs, Arr(errs), Arr(warns));
        }
        sb.Append("],\n \"typeHistogram\": {");
        int k = 0;
        foreach (var kv in types) sb.Append((k++ > 0 ? ", " : "") + Q(kv.Key) + ": " + kv.Value);
        sb.AppendFormat(Inv, "}}, \"featureCount\": {0}, \"suppressedCount\": {1}, \"withErrors\": {2}, \"withWarnings\": {3}}}", all.Length, suppressed, withErrors, withWarnings);
        return sb.ToString();
    }

    static string Expressions(Part p)
    {
        var sb = new StringBuilder("{\"items\": [");
        int n = 0;
        foreach (Expression e in p.Expressions)
        {
            string unit = Safe(() => e.Units == null ? "" : e.Units.JournalIdentifier);
            sb.AppendFormat(Inv, "{0}{{\"name\": {1}, \"type\": {2}, \"rhs\": {3}, \"value\": {4}, \"unit\": {5}}}",
                n > 0 ? ",\n  " : "\n  ", Q(e.Name), Q(Safe(() => e.Type)), Q(Safe(() => e.RightHandSide)),
                Safe(() => e.Type == "Number" ? N(e.Value) : "null"), Q(unit));
            n++;
        }
        return sb.Append("], \"count\": " + n + "}").ToString();
    }

    static Dictionary<Tag, string> sketchMembers = new Dictionary<Tag, string>();

    static string Sketches(Part p)
    {
        var sb = new StringBuilder("{\"items\": [");
        int n = 0;
        foreach (Sketch s in p.Sketches)
        {
            NXObject[] geo = new NXObject[0];
            try { geo = s.GetAllGeometry(); foreach (var g in geo) sketchMembers[g.Tag] = s.JournalIdentifier; } catch { }
            string feat = Safe(() => s.Feature == null ? "" : s.Feature.JournalIdentifier);
            sb.AppendFormat(Inv, "{0}{{\"name\": {1}, \"journalId\": {2}, \"feature\": {3}, \"geometryCount\": {4}}}",
                n > 0 ? ",\n  " : "\n  ", Q(s.Name), Q(s.JournalIdentifier), Q(feat), geo.Length);
            n++;
        }
        return sb.Append("], \"count\": " + n + "}").ToString();
    }

    // must run after Sketches() (needs sketchMembers)
    static string Curves(Part p)
    {
        var sb = new StringBuilder("{\"items\": [");
        int n = 0, inSketch = 0;
        foreach (Curve c in p.Curves)
        {
            string sk; bool member = sketchMembers.TryGetValue(c.Tag, out sk);
            if (member) { inSketch++; continue; }          // sketch curves: listed under sketches, rebuilt with sketches later
            freeCurves.Add(c);
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"journalId\": {2}, \"class\": {3}, \"name\": {4}, \"layer\": {5}, \"color\": {6}, \"blanked\": {7}, \"length_mm\": {8}, \"bbox_mm\": {9}, \"attributes\": {10}}}",
                n > 0 ? ",\n  " : "\n  ", n, Q(c.JournalIdentifier), Q(c.GetType().Name), Q(c.Name), c.Layer, c.Color, B(c.IsBlanked),
                Safe(() => N(c.GetLength())), Bbox(c.Tag), Try(() => Attrs.Json(c)));
            n++;
        }
        return sb.AppendFormat(Inv, "], \"freeCount\": {0}, \"sketchMemberCount\": {1}}}", n, inSketch).ToString();
    }

    static string Points(Part p)
    {
        var sb = new StringBuilder("{\"items\": [");
        int n = 0;
        foreach (Point pt in p.Points)
        {
            var c = pt.Coordinates;
            sb.AppendFormat(Inv, "{0}{{\"journalId\": {1}, \"layer\": {2}, \"blanked\": {3}, \"xyz\": [{4},{5},{6}]}}",
                n++ > 0 ? ", " : "", Q(pt.JournalIdentifier), pt.Layer, B(pt.IsBlanked), N(c.X), N(c.Y), N(c.Z));
        }
        return sb.Append("], \"count\": " + n + "}").ToString();
    }

    static string DrawingSheets(Part p)
    {
        var s = p.DrawingSheets.ToArray();
        return "{\"count\": " + s.Length + ", \"names\": [" + string.Join(", ", Array.ConvertAll(s, x => Q(x.Name))) + "]}";
    }

    static string Count(System.Collections.IEnumerable c)
    {
        int n = 0; foreach (var o in c) n++;
        return "{\"count\": " + n + "}";
    }

    // ---------- export: one transmit file per object + manifest sidecar ----------

    static string Export(Part p, int units, string outDir)
    {
        string xtDir = Path.Combine(outDir, "xt");
        Directory.CreateDirectory(xtDir);
        var M = new StringBuilder();
        M.Append("# NX Version Recovery Engine manifest v1 (tab separated, \\t \\n \\\\ escaped)\n");
        M.Append("UNITS\t" + (units == 1 ? "1" : "2") + "\n");
        foreach (var a in Attrs.Tsv(p)) M.Append("PART_ATTR\t" + a + "\n");
        M.Append("WORK_LAYER\t" + p.Layers.WorkLayer + "\n");
        for (int i = 1; i <= 256; i++) M.Append("LAYER\t" + i + "\t" + p.Layers.GetState(i) + "\n");
        foreach (NXOpen.Layer.Category c in p.LayerCategories)
        {
            int[] m = new int[0]; try { m = c.GetMemberLayers(); } catch { }
            M.Append("CATEGORY\t" + E(c.Name) + "\t" + E(Safe(() => c.Description)) + "\t" + string.Join(",", Array.ConvertAll(m, x => x.ToString(Inv))) + "\n");
        }

        var sb = new StringBuilder("{\"skippedNonLiveBodies\": [" + string.Join(", ", skippedBodies.ToArray()) + "], \"bodies\": [");
        int okB = 0, okC = 0;
        for (int i = 0; i < liveBodies.Count; i++)
        {
            Body b = liveBodies[i];
            string file = Path.Combine(xtDir, string.Format(Inv, "body_{0:000}.x_t", i));
            string r = ExportOne(b.Tag, file);
            if (r.Contains("\"ok\": true")) okB++;
            sb.Append((i > 0 ? ",\n  " : "\n  ") + "{\"index\": " + i + ", \"journalId\": " + Q(b.JournalIdentifier) + ", \"result\": " + r + "}");
            M.Append("BODY\t" + i + "\t" + E(file) + "\t" + E(b.JournalIdentifier) + "\t" + E(b.Name) + "\t" + b.Layer + "\t" + b.Color + "\t" + (b.IsBlanked ? 1 : 0) + "\n");
            foreach (var a in Attrs.Tsv(b)) M.Append("BODY_ATTR\t" + i + "\t" + a + "\n");
        }
        sb.Append("], \"curves\": [");
        for (int i = 0; i < freeCurves.Count; i++)
        {
            Curve c = freeCurves[i];
            string file = Path.Combine(xtDir, string.Format(Inv, "curve_{0:000}.x_t", i));
            string r = ExportOne(c.Tag, file);
            if (r.Contains("\"ok\": true")) okC++;
            sb.Append((i > 0 ? ",\n  " : "\n  ") + "{\"index\": " + i + ", \"journalId\": " + Q(c.JournalIdentifier) + ", \"result\": " + r + "}");
            // NX 10's UF_PS_import_data and Parasolid importer both create nothing from wire bodies
            // (verified), so curves are carried analytically. Source length + bbox travel with them
            // so NX 10 can self-check each recreated curve.
            double[] cb = new double[6]; try { uf.Modl.AskBoundingBox(c.Tag, cb); } catch { }
            string cl = Safe(() => N(c.GetLength()));
            M.Append("CURVE\t" + i + "\t" + E(file) + "\t" + E(c.JournalIdentifier) + "\t" + E(c.Name) + "\t" + c.Layer + "\t" + c.Color + "\t" + (c.IsBlanked ? 1 : 0) +
                     "\t" + cl + "\t" + string.Join("\t", Array.ConvertAll(cb, N)) + "\t" + CurveGeom(c) + "\n");
            foreach (var a in Attrs.Tsv(c)) M.Append("CURVE_ATTR\t" + i + "\t" + a + "\n");
        }
        File.WriteAllText(Path.Combine(outDir, "manifest.tsv"), M.ToString(), new UTF8Encoding(false));
        sb.AppendFormat(Inv, "], \"bodiesExported\": {0}, \"bodiesRequested\": {1}, \"curvesExported\": {2}, \"curvesRequested\": {3}, \"parasolidVersion\": 270, \"manifest\": {4}}}",
            okB, liveBodies.Count, okC, freeCurves.Count, Q(Path.Combine(outDir, "manifest.tsv")));
        return sb.ToString();
    }

    // Analytic definition of a curve for exact recreation in NX 10 (absolute coordinates, part units, radians).
    static string CurveGeom(Curve c)
    {
        var line = c as Line;
        if (line != null)
        {
            var s = line.StartPoint; var e = line.EndPoint;
            return "LINE\t" + N(s.X) + "\t" + N(s.Y) + "\t" + N(s.Z) + "\t" + N(e.X) + "\t" + N(e.Y) + "\t" + N(e.Z);
        }
        var arc = c as Arc;
        if (arc != null)
        {
            var o = arc.CenterPoint; var m = arc.Matrix.Element;
            return "ARC\t" + N(o.X) + "\t" + N(o.Y) + "\t" + N(o.Z) + "\t" + N(m.Xx) + "\t" + N(m.Xy) + "\t" + N(m.Xz) + "\t" +
                   N(m.Yx) + "\t" + N(m.Yy) + "\t" + N(m.Yz) + "\t" + N(arc.Radius) + "\t" + N(arc.StartAngle) + "\t" + N(arc.EndAngle);
        }
        return "OTHER\t" + c.GetType().Name;
    }

    static string ExportOne(Tag tag, string file)
    {
        if (File.Exists(file)) return "{\"ok\": false, \"error\": \"target exists\"}";
        int nUn = 0; UFPs.Unexported[] un = null; string err = null;
        try { uf.Ps.ExportLinkedData(new[] { tag }, 1, file, 270, null, out nUn, out un); }
        catch (NXException ex) { err = ex.ErrorCode + ": " + ex.Message; }
        string unMsg = "null";
        if (un != null && un.Length > 0)
        {
            string m; try { uf.UF.GetFailMessage(un[0].fail_code, out m); } catch { m = "?"; }
            unMsg = Q(un[0].fail_code + ": " + m);
        }
        bool ok = err == null && nUn == 0 && File.Exists(file);
        return string.Format(Inv, "{{\"ok\": {0}, \"bytes\": {1}, \"unexported\": {2}, \"unexportedReason\": {3}, \"error\": {4}}}",
            B(ok), File.Exists(file) ? new FileInfo(file).Length : 0, nUn, unMsg, err == null ? "null" : Q(err));
    }

    // ---------- helpers ----------
    static string Bbox(Tag t)
    {
        double[] bb = new double[6];
        try { uf.Modl.AskBoundingBox(t, bb); return "[" + string.Join(",", Array.ConvertAll(bb, N)) + "]"; } catch { return "null"; }
    }
    internal static string Try(Func<string> f) { try { return f(); } catch (Exception ex) { return "{\"error\": " + Q(ex.Message) + "}"; } }
    internal static string Safe(Func<string> f) { try { return f() ?? ""; } catch { return ""; } }
    static string[] SafeArr(Func<string[]> f) { try { return f() ?? new string[0]; } catch { return new string[0]; } }
    static string Arr(string[] a) { return "[" + string.Join(", ", Array.ConvertAll(a, Q)) + "]"; }
    internal static string B(bool b) { return b ? "true" : "false"; }
    internal static string N(double d) { return double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", Inv); }
    internal static string E(string s)   // TSV field escape
    {
        if (s == null) return "";
        return s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
    }
    internal static string Q(string s)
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

// User attributes: read as JSON (report) and as TSV fields (manifest).
// TSV attribute fields: type, category, title, value, unitJournalId, array(0/1), arrayIndex, ownedBySystem(0/1), inherited(0/1)
public static class Attrs
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static NXObject.AttributeInformation[] Get(NXObject o)
    {
        try { return o.GetUserAttributes(); } catch { return new NXObject.AttributeInformation[0]; }
    }

    public static string Value(NXObject.AttributeInformation a)
    {
        switch (a.Type)
        {
            case NXObject.AttributeType.Boolean: return a.BooleanValue ? "true" : "false";
            case NXObject.AttributeType.Integer: return a.IntegerValue.ToString(Inv);
            case NXObject.AttributeType.Real: return a.RealValue.ToString("R", Inv);
            case NXObject.AttributeType.String: return a.StringValue ?? "";
            case NXObject.AttributeType.Time: return a.TimeValue ?? "";
            case NXObject.AttributeType.Reference: return a.ReferenceValue ?? "";
            default: return "";
        }
    }

    static string Unit(NXObject.AttributeInformation a)
    {
        try { return a.Unit == null ? "" : a.Unit.JournalIdentifier; } catch { return ""; }
    }

    public static string Json(NXObject o)
    {
        var sb = new StringBuilder("[");
        var all = Get(o);
        for (int i = 0; i < all.Length; i++)
        {
            var a = all[i];
            sb.AppendFormat(Inv, "{0}{{\"title\": {1}, \"category\": {2}, \"type\": {3}, \"value\": {4}, \"unit\": {5}, \"array\": {6}, \"index\": {7}, \"system\": {8}, \"inherited\": {9}}}",
                i > 0 ? ", " : "", Nx12Inspect.Q(a.Title), Nx12Inspect.Q(a.Category), Nx12Inspect.Q(a.Type.ToString()), Nx12Inspect.Q(Value(a)), Nx12Inspect.Q(Unit(a)),
                Nx12Inspect.B(a.Array), a.ArrayElementIndex, Nx12Inspect.B(a.OwnedBySystem), Nx12Inspect.B(a.Inherited));
        }
        return sb.Append("]").ToString();
    }

    public static List<string> Tsv(NXObject o)
    {
        var r = new List<string>();
        foreach (var a in Get(o))
            r.Add(a.Type + "\t" + Nx12Inspect.E(a.Category) + "\t" + Nx12Inspect.E(a.Title) + "\t" + Nx12Inspect.E(Value(a)) + "\t" + Nx12Inspect.E(Unit(a)) + "\t" +
                  (a.Array ? 1 : 0) + "\t" + a.ArrayElementIndex + "\t" + (a.OwnedBySystem ? 1 : 0) + "\t" + (a.Inherited ? 1 : 0));
        return r;
    }
}
