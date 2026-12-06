// NX 10 batch journal: independent verification in a fresh NX 10 process (read-only, never saves).
// Records load status, units, and for every body/curve: geometry metrics + name, layer, colour,
// blank state and user attributes; plus part attributes, work layer, layer states, categories.
// args: <part file> <json out>
// C# 5 only; no System.Core.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx10Verify
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static void Main(string[] args)
    {
        UFSession uf = UFSession.GetUFSession();
        string json;
        string stage = "start";
        bool opened = false;
        try
        {
            var kv = new UFPs.KernelVersion();
            uf.Ps.AskKernelVersion(ref kv);
            Tag t; UFPart.LoadStatus ls;
            stage = "open";
            uf.Part.Open(args[0], out t, out ls);
            opened = true;
            stage = "measure";
            Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(t);
            int units; uf.Part.AskUnits(t, out units);
            var bodies = new List<Body>();
            foreach (Body b in p.Bodies) bodies.Add(b);
            var sb = new StringBuilder();
            sb.AppendFormat(Inv, "{{\"nxProcess\": \"NX 10 (fresh process)\", \"parasolidKernel\": \"{0}.{1}.{2}\", \"opened\": true, \"loadFailed\": {3}, \"units\": \"{4}\",\n",
                kv.major_revision, kv.minor_revision, kv.build_number, ls.failed ? "true" : "false", units == 1 ? "mm" : "inch");
            sb.Append("\"metrics\": " + Metrics.Part(uf, bodies) + ",\n");
            sb.Append("\"sketches\": " + Metrics.Sketches(p) + ",\n");
            sb.Append("\"curves\": " + Metrics.Curves(uf, p) + ",\n");
            sb.Append("\"features\": " + Metrics.Features(p) + ",\n");
            sb.Append("\"partAttributes\": " + Metrics.Attrs(p) + ",\n");
            sb.Append("\"layers\": " + Metrics.Layers(p) + ",\n");
            sb.Append("\"status\": \"ok\"}");
            json = sb.ToString();
            stage = "close";
            uf.Part.CloseAll();
        }
        catch (NXException ex) { json = "{\"opened\": " + (opened ? "true" : "false") + ", \"failedStage\": " + Metrics.Q(stage) + ", \"errorCode\": " + ex.ErrorCode + ", \"message\": " + Metrics.Q(ex.Message) + ", \"status\": \"failed\"}"; }
        catch (Exception ex) { json = "{\"opened\": " + (opened ? "true" : "false") + ", \"failedStage\": " + Metrics.Q(stage) + ", \"error\": " + Metrics.Q(ex.ToString()) + ", \"status\": \"failed\"}"; }
        File.WriteAllText(args[1], json);
    }

    public static int GetUnloadOption(string dummy) { return (int)Session.LibraryUnloadOption.Immediately; }
}

public static class Metrics
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Q(string s)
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

    static string N(double d) { return double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", Inv); }
    static string B(bool b) { return b ? "true" : "false"; }

    public static string Part(UFSession uf, List<Body> bodies)
    {
        var sb = new StringBuilder();
        int solids = 0, sheets = 0, measured = 0;
        double vol = 0, area = 0;
        sb.Append("{\"bodies\": [");
        for (int i = 0; i < bodies.Count; i++)
        {
            Body b = bodies[i];
            if (b.IsSolidBody) solids++; else if (b.IsSheetBody) sheets++;
            // Each body is measured on its own: a body that cannot be measured (e.g. a body
            // removed by a later Delete Body / Split Body feature) is recorded, not fatal.
            double[] bbox = new double[6];
            string err = null;
            try { uf.Modl.AskBoundingBox(b.Tag, bbox); } catch (NXException ex) { err = "bbox " + ex.ErrorCode + ": " + ex.Message; }
            double v = double.NaN, a = double.NaN;
            if (err == null)
            {
                try
                {
                    double[] acc = new double[11]; acc[0] = 0.999999;
                    double[] mp = new double[47], st = new double[13];
                    uf.Modl.AskMassProps3d(new[] { b.Tag }, 1, b.IsSolidBody ? 1 : 2, 3, 1.0, 1, acc, mp, st);
                    a = mp[0] * 100.0;
                    if (b.IsSolidBody) v = mp[1] * 1000.0;
                }
                catch (NXException ex) { err = "massprops " + ex.ErrorCode + ": " + ex.Message; }
            }
            if (err == null) { measured++; if (!double.IsNaN(v)) vol += v; area += a; }
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"solid\": {2}, \"sheet\": {3}, \"measured\": {4}, \"volume_mm3\": {5}, \"area_mm2\": {6}, \"bbox_mm\": {7}, \"error\": {8}, \"name\": {9}, \"layer\": {10}, \"color\": {11}, \"blanked\": {12}, \"attributes\": {13}}}",
                i == 0 ? "\n  " : ",\n  ", i, B(b.IsSolidBody), B(b.IsSheetBody), B(err == null),
                N(v), N(a),
                err != null && bbox[0] == 0 && bbox[3] == 0 ? "null" : "[" + N(bbox[0]) + "," + N(bbox[1]) + "," + N(bbox[2]) + "," + N(bbox[3]) + "," + N(bbox[4]) + "," + N(bbox[5]) + "]",
                err == null ? "null" : Q(err), Q(b.Name), b.Layer, b.Color, B(b.IsBlanked), Attrs(b));
        }
        sb.AppendFormat(Inv, "], \"bodyCount\": {0}, \"measuredCount\": {1}, \"solidCount\": {2}, \"sheetCount\": {3}, \"totalVolume_mm3\": {4}, \"totalArea_mm2\": {5}}}",
            bodies.Count, measured, solids, sheets, N(vol), N(area));
        return sb.ToString();
    }

    // curves owned by sketches are listed under "sketches", not as curves (same rule as the NX 12 inspector)
    static Dictionary<Tag, bool> sketchMembers = new Dictionary<Tag, bool>();

    public static string Sketches(Part p)
    {
        var sb = new StringBuilder("{\"items\": [");
        int n = 0;
        foreach (Sketch s in p.Sketches)
        {
            NXObject[] geo = new NXObject[0];
            try { geo = s.GetAllGeometry(); foreach (NXObject g in geo) sketchMembers[g.Tag] = true; } catch { }
            string feat = ""; try { feat = s.Feature == null ? "" : s.Feature.JournalIdentifier; } catch { }
            sb.Append((n++ > 0 ? ",\n  " : "\n  ") + "{\"name\": " + Q(s.Name) + ", \"feature\": " + Q(feat) + ", \"geometryCount\": " + geo.Length + "}");
        }
        return sb.Append("], \"count\": " + n + "}").ToString();
    }

    /// <summary>The feature tree as NX 10 sees it after opening the saved part: count by type and suppressed features.</summary>
    public static string Features(Part p)
    {
        var byType = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var bad = new List<string>();
        NXOpen.Features.Feature[] all = p.Features.GetFeatures();
        foreach (NXOpen.Features.Feature f in all)
        {
            string t = "?"; try { t = f.FeatureType; } catch { }
            int c; byType.TryGetValue(t, out c); byType[t] = c + 1;
            try { if (f.Suppressed) bad.Add(f.JournalIdentifier + " suppressed"); } catch { }
        }
        var sb = new StringBuilder("{\"count\": " + all.Length + ", \"byType\": {");
        int k = 0;
        foreach (var kv in byType) sb.Append((k++ > 0 ? ", " : "") + Q(kv.Key) + ": " + kv.Value);
        sb.Append("}, \"problems\": [");
        for (int i = 0; i < bad.Count; i++) sb.Append((i > 0 ? ", " : "") + Q(bad[i]));
        return sb.Append("]}").ToString();
    }

    public static string Curves(UFSession uf, Part p)
    {
        var sb = new StringBuilder("{\"items\": [");
        int n = 0, inSketch = 0;
        foreach (Curve c in p.Curves)
        {
            if (sketchMembers.ContainsKey(c.Tag)) { inSketch++; continue; }
            double[] bb = new double[6]; string bbs = "null";
            try { uf.Modl.AskBoundingBox(c.Tag, bb); bbs = "[" + N(bb[0]) + "," + N(bb[1]) + "," + N(bb[2]) + "," + N(bb[3]) + "," + N(bb[4]) + "," + N(bb[5]) + "]"; } catch { }
            string len = "null"; try { len = N(c.GetLength()); } catch { }
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"class\": {2}, \"name\": {3}, \"layer\": {4}, \"color\": {5}, \"blanked\": {6}, \"length_mm\": {7}, \"bbox_mm\": {8}, \"attributes\": {9}}}",
                n > 0 ? ",\n  " : "\n  ", n, Q(c.GetType().Name), Q(c.Name), c.Layer, c.Color, B(c.IsBlanked), len, bbs, Attrs(c));
            n++;
        }
        return sb.Append("], \"count\": " + n + ", \"sketchCurves\": " + inSketch + "}").ToString();
    }

    public static string Layers(Part p)
    {
        var sb = new StringBuilder("{\"workLayer\": " + p.Layers.WorkLayer + ", \"states\": [");
        for (int i = 1; i <= 256; i++) sb.Append((i > 1 ? "," : "") + Q(p.Layers.GetState(i).ToString()));
        sb.Append("], \"categories\": [");
        int n = 0;
        foreach (NXOpen.Layer.Category c in p.LayerCategories)
        {
            int[] m = new int[0]; try { m = c.GetMemberLayers(); } catch { }
            string d = ""; try { d = c.Description; } catch { }
            sb.Append((n++ > 0 ? ", " : "") + "{\"name\": " + Q(c.Name) + ", \"description\": " + Q(d) + ", \"layers\": [" + string.Join(",", Array.ConvertAll(m, x => x.ToString(Inv))) + "]}");
        }
        return sb.Append("]}").ToString();
    }

    public static string Attrs(NXObject o)
    {
        NXObject.AttributeInformation[] all;
        try { all = o.GetUserAttributes(); } catch { return "[]"; }
        var sb = new StringBuilder("[");
        for (int i = 0; i < all.Length; i++)
        {
            var a = all[i];
            string v;
            switch (a.Type)
            {
                case NXObject.AttributeType.Boolean: v = a.BooleanValue ? "true" : "false"; break;
                case NXObject.AttributeType.Integer: v = a.IntegerValue.ToString(Inv); break;
                case NXObject.AttributeType.Real: v = a.RealValue.ToString("R", Inv); break;
                case NXObject.AttributeType.String: v = a.StringValue ?? ""; break;
                case NXObject.AttributeType.Time: v = a.TimeValue ?? ""; break;
                case NXObject.AttributeType.Reference: v = a.ReferenceValue ?? ""; break;
                default: v = ""; break;
            }
            string u = ""; try { u = a.Unit == null ? "" : a.Unit.JournalIdentifier; } catch { }
            sb.AppendFormat(Inv, "{0}{{\"title\": {1}, \"category\": {2}, \"type\": {3}, \"value\": {4}, \"unit\": {5}, \"array\": {6}, \"index\": {7}, \"system\": {8}, \"inherited\": {9}}}",
                i > 0 ? ", " : "", Q(a.Title), Q(a.Category), Q(a.Type.ToString()), Q(v), Q(u), B(a.Array), a.ArrayElementIndex, B(a.OwnedBySystem), B(a.Inherited));
        }
        return sb.Append("]").ToString();
    }
}
