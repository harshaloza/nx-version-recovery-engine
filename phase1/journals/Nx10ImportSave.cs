// NX 10 batch journal (Phase 1 toolchain probe).
// 1) Tries to open an NX 12-saved part (negative control: NX 10 is expected to refuse it).
// 2) Creates a NEW NX 10 part, imports a Parasolid transmit file, measures, saves, closes.
// 3) Reopens the saved part in NX 10, measures, saves again, closes, reopens, measures.
// args: <runDir> <x_t file> <nx12 part for negative control | "-">
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx10ImportSave
{
    public static void Main(string[] args)
    {
        string runDir = args[0], xt = args[1], nx12Part = args.Length > 2 ? args[2] : "-";
        UFSession uf = UFSession.GetUFSession();
        var json = new StringBuilder("{\n");
        try
        {
            var kv = new UFPs.KernelVersion();
            uf.Ps.AskKernelVersion(ref kv);
            json.AppendFormat(CultureInfo.InvariantCulture, "  \"nxProcess\": \"NX 10\",\n  \"parasolidKernel\": \"{0}.{1}.{2}\",\n", kv.major_revision, kv.minor_revision, kv.build_number);

            // 1) negative control
            if (nx12Part != "-")
            {
                string res;
                try
                {
                    Tag t; UFPart.LoadStatus ls;
                    uf.Part.Open(nx12Part, out t, out ls);
                    res = "{\"opened\": true, \"failed\": " + ls.failed + "}";
                    uf.Part.CloseAll();
                }
                catch (NXException ex) { res = "{\"opened\": false, \"errorCode\": " + ex.ErrorCode + ", \"message\": " + Metrics.Q(ex.Message) + "}"; }
                json.Append("  \"openNx12PartInNx10\": " + res + ",\n");
            }

            // 2) import + save
            string prt = Path.Combine(runDir, "recovered_nx10.prt");
            if (File.Exists(prt)) throw new IOException("output already exists: " + prt);
            Tag part;
            uf.Part.New(prt, 1 /* UF_PART_METRIC */, out part);
            Tag[] imported;
            uf.Ps.ImportData(xt, out imported);
            json.Append("  \"importedBodyTags\": " + imported.Length + ",\n");
            json.Append("  \"afterImport\": " + Measure(uf, part) + ",\n");
            uf.Part.Save();
            uf.Part.CloseAll();

            // 3) reopen, measure, save, close, reopen, measure
            for (int pass = 1; pass <= 2; pass++)
            {
                Tag rp; UFPart.LoadStatus ls;
                uf.Part.Open(prt, out rp, out ls);
                json.Append("  \"reopen" + pass + "\": " + Measure(uf, rp) + ",\n");
                if (pass == 1) uf.Part.Save();
                uf.Part.CloseAll();
            }
            json.Append("  \"outputFile\": " + Metrics.Q(prt) + ",\n  \"outputBytes\": " + new FileInfo(prt).Length + ",\n  \"status\": \"ok\"\n}");
        }
        catch (Exception ex)
        {
            json.Append("  \"status\": \"failed\",\n  \"error\": " + Metrics.Q(ex.ToString()) + "\n}");
        }
        File.WriteAllText(Path.Combine(runDir, "nx10_import.json"), json.ToString());
    }

    static string Measure(UFSession uf, Tag partTag)
    {
        Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(partTag);
        int units; uf.Part.AskUnits(partTag, out units);
        var bodies = new List<Body>();
        foreach (Body b in p.Bodies) bodies.Add(b);
        return "{\"units\": " + (units == 1 ? "\"mm\"" : "\"inch\"") + ", \"metrics\": " + Metrics.Part(uf, bodies) + "}";
    }

    public static int GetUnloadOption(string dummy) { return (int)Session.LibraryUnloadOption.Immediately; }
}

public static class Metrics
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Q(string s)
    {
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
    }

    static string N(double d) { return d.ToString("R", Inv); }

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
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"solid\": {2}, \"sheet\": {3}, \"measured\": {4}, \"volume_mm3\": {5}, \"area_mm2\": {6}, \"bbox_mm\": {7}, \"error\": {8}}}",
                i == 0 ? "" : ", ", i, b.IsSolidBody ? "true" : "false", b.IsSheetBody ? "true" : "false", err == null ? "true" : "false",
                double.IsNaN(v) ? "null" : N(v), double.IsNaN(a) ? "null" : N(a),
                err != null && bbox[0] == 0 && bbox[3] == 0 ? "null" : "[" + N(bbox[0]) + "," + N(bbox[1]) + "," + N(bbox[2]) + "," + N(bbox[3]) + "," + N(bbox[4]) + "," + N(bbox[5]) + "]",
                err == null ? "null" : Q(err));
        }
        sb.AppendFormat(Inv, "], \"bodyCount\": {0}, \"measuredCount\": {1}, \"solidCount\": {2}, \"sheetCount\": {3}, \"totalVolume_mm3\": {4}, \"totalArea_mm2\": {5}}}",
            bodies.Count, measured, solids, sheets, N(vol), N(area));
        return sb.ToString();
    }
}
