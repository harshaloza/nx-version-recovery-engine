// Phase 6 diagnostic (NX 10; reads its inputs, saves nothing):
// Is a recovered body the same shape as the original NX 10 body, or only measured differently?
//   args: <original body .x_t (exported by NX 10 from the original part)> <recovered body .x_t (from NX 12, v27.0)> <output folder>
// In a new, unsaved part it imports both bodies and records, writing body_diff.json after every stage:
//   1. volume and area at two accuracies;  2. faces, edges, face types;
//   3. face-by-face match (same type, bounding box within 1e-5 mm); for faces without a match, the distance from points
//      of the recovered face (centre and 4 points of its parameter range) to the nearest original face of the same
//      bounding-box region, and the face type on each side.
// Version 1.0 also subtracted the bodies from each other; on an 11 MB freeform body that ran for more than 25 minutes
// (coincident faces everywhere) and was removed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx10BodyDiff
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static UFSession uf;
    static readonly List<string> parts = new List<string>();
    static string outFile;
    static DateTime t0;

    static void Save(string status)
    {
        File.WriteAllText(outFile, "{\"journal\": \"Nx10BodyDiff 1.1\", " + string.Join(", ", parts.ToArray()) +
                          (parts.Count > 0 ? ", " : "") + "\"status\": " + Q(status) + ", \"seconds\": " + N((DateTime.UtcNow - t0).TotalSeconds) + "}",
                          new UTF8Encoding(false));
    }

    public static void Main(string[] args)
    {
        string refXt = args[0], recXt = args[1], outDir = args[2];
        Directory.CreateDirectory(outDir);
        outFile = Path.Combine(outDir, "body_diff.json");
        t0 = DateTime.UtcNow;
        Session s = Session.GetSession();
        uf = UFSession.GetUFSession();
        try
        {
            s.Parts.NewDisplay(Path.Combine(outDir, "scratch_unsaved.prt"), Part.Units.Millimeters);
            Tag a = ImportOne(refXt), b = ImportOne(recXt);
            parts.Add("\"files\": {\"original\": " + Q(refXt) + ", \"originalBytes\": " + new FileInfo(refXt).Length +
                      ", \"recovered\": " + Q(recXt) + ", \"recoveredBytes\": " + new FileInfo(recXt).Length + "}");
            Save("running: measuring");
            parts.Add("\"measure\": {\"original\": " + Measure(a) + ", \"recovered\": " + Measure(b) + "}");
            Save("running: topology");
            Tag[] fa, fb; uf.Modl.AskBodyFaces(a, out fa); uf.Modl.AskBodyFaces(b, out fb);
            parts.Add("\"topology\": {\"original\": " + Topology(a, fa) + ", \"recovered\": " + Topology(b, fb) + "}");
            Save("running: face match");
            parts.Add("\"faceMatch\": " + FaceMatch(fa, fb));
            Save("ok");
        }
        catch (Exception ex) { parts.Add("\"error\": " + Q(ex.ToString())); Save("error"); }
        try { s.Parts.CloseAll(BasePart.CloseModified.CloseModified, null); } catch { }
    }

    static Tag ImportOne(string f)
    {
        Tag[] t; uf.Ps.ImportData(f, out t);
        if (t.Length != 1) throw new Exception(Path.GetFileName(f) + ": " + t.Length + " bodies");
        return t[0];
    }

    static double[] Box(Tag o) { double[] bb = new double[6]; uf.Modl.AskBoundingBox(o, bb); return bb; }

    static string Measure(Tag b)
    {
        var sb = new StringBuilder("{");
        double[] accs = { 0.999999, 0.99999999 };
        for (int k = 0; k < accs.Length; k++)
        {
            sb.Append((k > 0 ? ", " : "") + Q("acc" + accs[k].ToString("R", Inv)) + ": ");
            try
            {
                double[] acc = new double[11]; acc[0] = accs[k];
                double[] mp = new double[47], st = new double[13];
                uf.Modl.AskMassProps3d(new[] { b }, 1, 1, 3, 1.0, 1, acc, mp, st);
                sb.Append("{\"volume_mm3\": " + N(mp[1] * 1000.0) + ", \"area_mm2\": " + N(mp[0] * 100.0) + "}");
            }
            catch (Exception ex) { sb.Append("{\"error\": " + Q(ex.Message) + "}"); }
        }
        return sb.Append("}").ToString();
    }

    static int Type(Tag f) { int t; uf.Modl.AskFaceType(f, out t); return t; }

    static string Topology(Tag b, Tag[] faces)
    {
        var types = new SortedDictionary<int, int>();
        foreach (Tag f in faces) { int t = Type(f); int c; types.TryGetValue(t, out c); types[t] = c + 1; }
        Tag[] edges; uf.Modl.AskBodyEdges(b, out edges);
        var p = new List<string>();
        foreach (var kv in types) p.Add(Q(kv.Key.ToString(Inv)) + ": " + kv.Value);
        return "{\"faces\": " + faces.Length + ", \"edges\": " + edges.Length + ", \"faceTypes\": {" + string.Join(", ", p.ToArray()) + "}}";
    }

    static double BoxDiff(double[] x, double[] y) { double d = 0; for (int i = 0; i < 6; i++) d = Math.Max(d, Math.Abs(x[i] - y[i])); return d; }

    /// <summary>Distance from a point to a face's surface (projection), in mm.</summary>
    static double ToFace(Tag face, double[] p)
    {
        try
        {
            double[] prm = new double[2], on = new double[3];
            uf.Modl.AskFaceParm(face, p, prm, on);
            return Math.Sqrt((on[0] - p[0]) * (on[0] - p[0]) + (on[1] - p[1]) * (on[1] - p[1]) + (on[2] - p[2]) * (on[2] - p[2]));
        }
        catch { return double.NaN; }
    }

    static double[] PointAt(Tag face, double u, double v)
    {
        double[] q = new double[3], u1 = new double[3], v1 = new double[3], u2 = new double[3], v2 = new double[3], n = new double[3], r = new double[2];
        uf.Modl.AskFaceProps(face, new[] { u, v }, q, u1, v1, u2, v2, n, r);
        return q;
    }

    static string FaceMatch(Tag[] fa, Tag[] fb)
    {
        const double BoxTol = 1e-5;
        var boxA = new double[fa.Length][]; var typeA = new int[fa.Length]; var usedA = new bool[fa.Length];
        for (int i = 0; i < fa.Length; i++) { boxA[i] = Box(fa[i]); typeA[i] = Type(fa[i]); }
        int matched = 0;
        var unmatchedB = new List<int>();
        var boxB = new double[fb.Length][];
        for (int j = 0; j < fb.Length; j++)
        {
            boxB[j] = Box(fb[j]);
            int tb = Type(fb[j]), hit = -1;
            for (int i = 0; i < fa.Length && hit < 0; i++)
                if (!usedA[i] && typeA[i] == tb && BoxDiff(boxA[i], boxB[j]) <= BoxTol) hit = i;
            if (hit >= 0) { usedA[hit] = true; matched++; } else unmatchedB.Add(j);
        }
        var sb = new StringBuilder("{\"boxTolMm\": " + N(BoxTol) + ", \"matched\": " + matched + ", \"originalFaces\": " + fa.Length +
                                   ", \"recoveredFaces\": " + fb.Length + ", \"unmatchedRecovered\": " + unmatchedB.Count +
                                   ", \"unmatchedOriginal\": " + Array.FindAll(usedA, x => !x).Length + ", \"faces\": [");
        double worst = 0; int shown = 0;
        var typePairs = new SortedDictionary<string, int>();
        foreach (int j in unmatchedB)
        {
            // the nearest unused original face by bounding box: same face region, possibly another surface type
            int best = -1; double bd = double.MaxValue;
            for (int i = 0; i < fa.Length; i++) if (!usedA[i]) { double d = BoxDiff(boxA[i], boxB[j]); if (d < bd) { bd = d; best = i; } }
            double dev = double.NaN;
            int tb = Type(fb[j]);
            if (best >= 0)
            {
                double[] uv = new double[4];
                try
                {
                    uf.Modl.AskFaceUvMinmax(fb[j], uv);
                    double[][] pts = {
                        PointAt(fb[j], (uv[0] + uv[1]) / 2, (uv[2] + uv[3]) / 2),
                        PointAt(fb[j], uv[0] + (uv[1] - uv[0]) * 0.25, uv[2] + (uv[3] - uv[2]) * 0.25),
                        PointAt(fb[j], uv[0] + (uv[1] - uv[0]) * 0.75, uv[2] + (uv[3] - uv[2]) * 0.25),
                        PointAt(fb[j], uv[0] + (uv[1] - uv[0]) * 0.25, uv[2] + (uv[3] - uv[2]) * 0.75),
                        PointAt(fb[j], uv[0] + (uv[1] - uv[0]) * 0.75, uv[2] + (uv[3] - uv[2]) * 0.75) };
                    dev = 0;
                    foreach (double[] p in pts) dev = Math.Max(dev, ToFace(fa[best], p));
                }
                catch { }
                string key = typeA[best] + "->" + tb;
                int c; typePairs.TryGetValue(key, out c); typePairs[key] = c + 1;
                if (!double.IsNaN(dev)) worst = Math.Max(worst, dev);
            }
            if (shown++ < 200)
                sb.Append((shown > 1 ? ", " : "") + "{\"recoveredType\": " + tb + ", \"originalType\": " + (best >= 0 ? typeA[best].ToString(Inv) : "null") +
                          ", \"bboxDiffMm\": " + N(bd) + ", \"maxPointDeviationMm\": " + N(dev) + ", \"bbox\": [" + string.Join(",", Array.ConvertAll(boxB[j], N)) + "]}");
        }
        var tp = new List<string>();
        foreach (var kv in typePairs) tp.Add(Q(kv.Key) + ": " + kv.Value);
        return sb.Append("], \"typeChanges\": {" + string.Join(", ", tp.ToArray()) + "}, \"worstPointDeviationMm\": " + N(worst) + "}").ToString();
    }

    static string N(double d) { return double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", Inv); }
    static string Q(string s)
    {
        if (s == null) return "null";
        var sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    public static int GetUnloadOption(string dummy) { return (int)Session.LibraryUnloadOption.Immediately; }
}
