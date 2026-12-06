// NX 12 batch journal (Phase 1 toolchain probe).
// Builds a small synthetic 2-body part in a NEW file inside the run folder, saves it
// as an NX 12 native part, exports the bodies to Parasolid twice (native v30.1 and
// down-versioned v27.0) and writes measured metrics to JSON.
// args: <runDir>
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx12ProbeExport
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static void Main(string[] args)
    {
        string runDir = args[0];
        var log = new StringBuilder();
        var json = new StringBuilder("{\n");
        UFSession uf = UFSession.GetUFSession();
        try
        {
            var kv = new UFPs.KernelVersion();
            uf.Ps.AskKernelVersion(ref kv);
            json.AppendFormat(Inv, "  \"nxProcess\": \"NX 12\",\n  \"parasolidKernel\": \"{0}.{1}.{2}\",\n", kv.major_revision, kv.minor_revision, kv.build_number);

            string prt = Path.Combine(runDir, "probe_nx12.prt");
            Tag part;
            uf.Part.New(prt, 1 /* UF_PART_METRIC */, out part);

            Tag blk, cyl;
            uf.Modl.CreateBlock1(FeatureSigns.Nullsign, new double[] { 0, 0, 0 }, new[] { "100", "60", "40" }, out blk);
            uf.Modl.CreateCyl1(FeatureSigns.Nullsign, new double[] { 150, 30, 0 }, "50", "30", new double[] { 0, 0, 1 }, out cyl);
            uf.Part.Save();

            Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(part);
            var bodies = new List<Body>();
            foreach (Body b in p.Bodies) bodies.Add(b);
            json.Append("  \"source\": " + Metrics.Part(uf, bodies) + ",\n");

            var tags = bodies.ConvertAll(b => b.Tag).ToArray();
            json.Append("  \"exports\": [\n");
            int[] versions = { 0, 270 };
            for (int i = 0; i < versions.Length; i++)
            {
                string xt = Path.Combine(runDir, versions[i] == 0 ? "probe_native.x_t" : "probe_v270.x_t");
                if (File.Exists(xt)) throw new IOException("export target already exists: " + xt);
                int nUnexp; UFPs.Unexported[] unexp;
                string err = null;
                try { uf.Ps.ExportLinkedData(tags, tags.Length, xt, versions[i], null, out nUnexp, out unexp); }
                catch (NXException ex) { err = ex.ErrorCode + ": " + ex.Message; nUnexp = -1; }
                json.AppendFormat(Inv, "    {{\"requestedVersion\": {0}, \"file\": {1}, \"exists\": {2}, \"bytes\": {3}, \"unexported\": {4}, \"error\": {5}}}{6}\n",
                    versions[i], Metrics.Q(xt), File.Exists(xt) ? "true" : "false", File.Exists(xt) ? new FileInfo(xt).Length : 0,
                    nUnexp, err == null ? "null" : Metrics.Q(err), i < versions.Length - 1 ? "," : "");
            }
            json.Append("  ],\n  \"status\": \"ok\"\n}");
            uf.Part.CloseAll();
        }
        catch (Exception ex)
        {
            json.Append("  \"status\": \"failed\",\n  \"error\": " + Metrics.Q(ex.ToString()) + "\n}");
        }
        File.WriteAllText(Path.Combine(runDir, "nx12_probe.json"), json.ToString());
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

    // Volume/area/bbox per body, part units = mm. AskMassProps3d units=3 (g, cm) -> converted to mm.
    public static string Part(UFSession uf, List<Body> bodies)
    {
        var sb = new StringBuilder();
        int solids = 0, sheets = 0;
        double vol = 0, area = 0;
        sb.Append("{\"bodies\": [");
        for (int i = 0; i < bodies.Count; i++)
        {
            Body b = bodies[i];
            if (b.IsSolidBody) solids++; else if (b.IsSheetBody) sheets++;
            double[] bbox = new double[6];
            uf.Modl.AskBoundingBox(b.Tag, bbox);
            double v = double.NaN, a = double.NaN;
            if (b.IsSolidBody)
            {
                double[] acc = new double[11]; acc[0] = 0.999999;
                double[] mp = new double[47], st = new double[13];
                uf.Modl.AskMassProps3d(new[] { b.Tag }, 1, 1, 3, 1.0, 1, acc, mp, st);
                a = mp[0] * 100.0; v = mp[1] * 1000.0;
                vol += v; area += a;
            }
            sb.AppendFormat(Inv, "{0}{{\"index\": {1}, \"solid\": {2}, \"sheet\": {3}, \"volume_mm3\": {4}, \"area_mm2\": {5}, \"bbox_mm\": [{6},{7},{8},{9},{10},{11}]}}",
                i == 0 ? "" : ", ", i, b.IsSolidBody ? "true" : "false", b.IsSheetBody ? "true" : "false",
                double.IsNaN(v) ? "null" : N(v), double.IsNaN(a) ? "null" : N(a),
                N(bbox[0]), N(bbox[1]), N(bbox[2]), N(bbox[3]), N(bbox[4]), N(bbox[5]));
        }
        sb.AppendFormat(Inv, "], \"bodyCount\": {0}, \"solidCount\": {1}, \"sheetCount\": {2}, \"totalVolume_mm3\": {3}, \"totalArea_mm2\": {4}}}",
            bodies.Count, solids, sheets, N(vol), N(area));
        return sb.ToString();
    }
}
