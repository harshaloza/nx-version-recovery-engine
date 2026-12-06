// NX 10 probe: what does NX's Parasolid importer create from a wire-body transmit file?
// Creates a throwaway NEW part (never saved), imports each given x_t, reports created objects.
// args: <scratch part path> <result json> <x_t> [<x_t> ...]
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class Nx10ProbeCurveImport
{
    public static void Main(string[] args)
    {
        UFSession uf = UFSession.GetUFSession();
        var sb = new StringBuilder("{\"results\": [");
        try
        {
            Tag pt; uf.Part.New(args[0], 1, out pt);
            Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(pt);
            for (int i = 2; i < args.Length; i++)
            {
                int c0 = 0, b0 = 0; foreach (Curve c in p.Curves) c0++; foreach (Body b in p.Bodies) b0++;
                string err = null; var made = new List<string>();
                try
                {
                    Importer imp = p.ImportManager.CreateParasolidImporter();
                    imp.FileName = args[i];
                    imp.Commit();
                    foreach (NXObject o in imp.GetCommittedObjects()) made.Add(o.GetType().Name);
                    imp.Destroy();
                }
                catch (Exception ex) { err = ex.Message; }
                int c1 = 0, b1 = 0; var newCurves = new List<string>();
                foreach (Curve c in p.Curves) { c1++; }
                foreach (Body b in p.Bodies) b1++;
                foreach (Curve c in p.Curves) newCurves.Add(c.GetType().Name + " len=" + c.GetLength().ToString("R"));
                sb.Append((i > 2 ? ", " : "") + "{\"file\": \"" + Path.GetFileName(args[i]) + "\", \"error\": " + (err == null ? "null" : "\"" + err.Replace("\"", "'") + "\"") +
                    ", \"committed\": [" + string.Join(", ", made.ConvertAll(x => "\"" + x + "\"").ToArray()) + "], \"curvesBefore\": " + c0 + ", \"curvesAfter\": " + c1 +
                    ", \"bodiesBefore\": " + b0 + ", \"bodiesAfter\": " + b1 + ", \"allCurves\": [" + string.Join(", ", newCurves.ConvertAll(x => "\"" + x + "\"").ToArray()) + "]}");
            }
            uf.Part.CloseAll();   // never saved
        }
        catch (Exception ex) { sb.Append("], \"fatal\": \"" + ex.Message.Replace("\"", "'") + "\""); File.WriteAllText(args[1], sb.Append("}").ToString()); return; }
        File.WriteAllText(args[1], sb.Append("]}").ToString());
    }

    public static int GetUnloadOption(string dummy) { return (int)Session.LibraryUnloadOption.Immediately; }
}
