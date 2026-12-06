// Control measurement (NX 10; works on working copies, saves no part):
// a body whose volume or area alone fails acceptance is measured once more, together with the same body of the original
// NX 10 part, after both have gone through the same NX 10 Parasolid export and import. NX measures a body slightly
// differently inside its own part than after a transfer (DABO, Phase 6: 1.26e-5 in volume, identical geometry), so the
// recovered body is compared with the original body measured the same way.
//   args: <reference working copy .prt> <recovered working copy .prt> <requests.tsv> <output folder>
//   requests.tsv, one line per body: recoveredIndex TAB referenceIndex TAB referenceBbox(6, comma) TAB recoveredBbox(6, comma)
//     (indices as Nx10Verify numbers them: the order of Part.Bodies; the bounding box confirms the body)
// Writes <output folder>/control.json after every stage, and keeps the exported bodies in <output folder>/xt.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx10ControlMeasure
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const double BoxTol = 1e-6;   // same file, same NX: the bounding box must be the one Nx10Verify measured
    static UFSession uf;
    static string outFile;
    static DateTime t0;

    sealed class Req
    {
        public int Rec, Ref; public double[] RefBox, RecBox;
        public string RefXt, RecXt, RefExport = "null", RecExport = "null", Original = "null", Recovered = "null";
        public string Json()
        {
            return "{\"recoveredIndex\": " + Rec + ", \"referenceIndex\": " + Ref + ", \"referenceExport\": " + RefExport + ", \"recoveredExport\": " + RecExport +
                   ", \"original\": " + Original + ", \"recovered\": " + Recovered + "}";
        }
    }
    static readonly List<Req> reqs = new List<Req>();

    static void Save(string status, string error)
    {
        var items = new List<string>();
        foreach (var r in reqs) items.Add(r.Json());
        File.WriteAllText(outFile, "{\"journal\": \"Nx10ControlMeasure 1.0\", \"bodies\": [" + string.Join(", ", items.ToArray()) + "], " +
                          (error != null ? "\"error\": " + Q(error) + ", " : "") +
                          "\"status\": " + Q(status) + ", \"seconds\": " + N((DateTime.UtcNow - t0).TotalSeconds) + "}", new UTF8Encoding(false));
    }

    public static void Main(string[] args)
    {
        string refPrt = args[0], recPrt = args[1], reqFile = args[2], outDir = args[3];
        string xtDir = Path.Combine(outDir, "xt");
        Directory.CreateDirectory(xtDir);
        outFile = Path.Combine(outDir, "control.json");
        t0 = DateTime.UtcNow;
        uf = UFSession.GetUFSession();
        Session s = Session.GetSession();
        try
        {
            foreach (string line in File.ReadAllLines(reqFile))
            {
                if (line.Trim().Length == 0) continue;
                string[] f = line.Split('\t');
                var r = new Req { Rec = int.Parse(f[0], Inv), Ref = int.Parse(f[1], Inv), RefBox = Box6(f[2]), RecBox = Box6(f[3]) };
                r.RefXt = Path.Combine(xtDir, string.Format(Inv, "original_body_{0:000}.x_t", r.Ref));
                r.RecXt = Path.Combine(xtDir, string.Format(Inv, "recovered_body_{0:000}.x_t", r.Rec));
                reqs.Add(r);
            }
            Save("running: export from the original NX 10 part", null);
            Export(refPrt, true);
            Save("running: export from the recovered part", null);
            Export(recPrt, false);
            Save("running: import and measure", null);

            s.Parts.NewDisplay(Path.Combine(outDir, "scratch_unsaved.prt"), Part.Units.Millimeters);
            foreach (var r in reqs)
            {
                r.Original = File.Exists(r.RefXt) ? ImportMeasure(r.RefXt) : "null";
                r.Recovered = File.Exists(r.RecXt) ? ImportMeasure(r.RecXt) : "null";
                Save("running: import and measure", null);
            }
            Save("ok", null);
        }
        catch (Exception ex) { Save("error", ex.ToString()); }
        try { s.Parts.CloseAll(BasePart.CloseModified.CloseModified, null); } catch { }
    }

    /// <summary>Opens one part, exports each requested body (found by index, confirmed by bounding box), closes it unsaved.</summary>
    static void Export(string prt, bool reference)
    {
        Tag t; UFPart.LoadStatus ls;
        uf.Part.Open(prt, out t, out ls);
        try
        {
            Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(t);
            var bodies = new List<Body>();
            foreach (Body b in p.Bodies) bodies.Add(b);
            foreach (var r in reqs)
            {
                int i = reference ? r.Ref : r.Rec;
                double[] want = reference ? r.RefBox : r.RecBox;
                string file = reference ? r.RefXt : r.RecXt;
                string res;
                if (i < 0 || i >= bodies.Count) res = "{\"ok\": false, \"error\": \"no body " + i + " (part has " + bodies.Count + ")\"}";
                else
                {
                    double[] bb = new double[6]; uf.Modl.AskBoundingBox(bodies[i].Tag, bb);
                    double d = 0; for (int k = 0; k < 6; k++) d = Math.Max(d, Math.Abs(bb[k] - want[k]));
                    if (d > BoxTol) res = "{\"ok\": false, \"error\": \"body " + i + " bounding box differs from the verify measurement by " + N(d) + " mm\"}";
                    else
                    {
                        uf.Ps.ExportData(new[] { bodies[i].Tag }, file);
                        res = "{\"ok\": true, \"file\": " + Q(file) + ", \"bytes\": " + new FileInfo(file).Length + ", \"bboxCheckMm\": " + N(d) + "}";
                    }
                }
                if (reference) r.RefExport = res; else r.RecExport = res;
            }
        }
        finally { uf.Part.CloseAll(); }
    }

    static string ImportMeasure(string xt)
    {
        try
        {
            Tag[] t; uf.Ps.ImportData(xt, out t);
            if (t.Length != 1) return "{\"error\": \"" + t.Length + " bodies in " + Path.GetFileName(xt) + "\"}";
            Tag b = t[0];
            int type; uf.Modl.AskBodyType(b, out type);
            bool solid = type == UFConstants.UF_MODL_SOLID_BODY;
            double[] acc = new double[11]; acc[0] = 0.999999;   // as Nx10Verify measures
            double[] mp = new double[47], st = new double[13];
            uf.Modl.AskMassProps3d(new[] { b }, 1, solid ? 1 : 2, 3, 1.0, 1, acc, mp, st);
            Tag[] faces, edges; uf.Modl.AskBodyFaces(b, out faces); uf.Modl.AskBodyEdges(b, out edges);
            var types = new SortedDictionary<int, int>();
            foreach (Tag f in faces) { int ft; uf.Modl.AskFaceType(f, out ft); int c; types.TryGetValue(ft, out c); types[ft] = c + 1; }
            var tp = new List<string>();
            foreach (var kv in types) tp.Add(Q(kv.Key.ToString(Inv)) + ": " + kv.Value);
            double[] bb = new double[6]; uf.Modl.AskBoundingBox(b, bb);
            return "{\"solid\": " + (solid ? "true" : "false") + ", \"volume_mm3\": " + (solid ? N(mp[1] * 1000.0) : "null") + ", \"area_mm2\": " + N(mp[0] * 100.0) +
                   ", \"faces\": " + faces.Length + ", \"edges\": " + edges.Length + ", \"faceTypes\": {" + string.Join(", ", tp.ToArray()) + "}" +
                   ", \"bbox_mm\": [" + string.Join(",", Array.ConvertAll(bb, N)) + "]}";
        }
        catch (Exception ex) { return "{\"error\": " + Q(ex.Message) + "}"; }
    }

    static double[] Box6(string s)
    {
        string[] p = s.Split(',');
        var r = new double[6];
        for (int i = 0; i < 6; i++) r[i] = double.Parse(p[i], Inv);
        return r;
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
