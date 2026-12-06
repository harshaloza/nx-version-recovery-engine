// NX 10 batch journal: rebuild a recovered part from per-object v27 transmit files + manifest.
// Creates a NEW NX 10 part; never touches source files. Every object is imported and decorated
// on its own: a failure on one object is logged and the rest continue (geometry is never
// sacrificed for properties).
// args: <manifest.tsv> <output .prt> <result .json>
// C# 5 only; no System.Core.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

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
                if (isBody)
                {
                    try { uf.Ps.ImportData(file, out tags); }
                    catch (NXException ex) { notes.Add("import " + ex.ErrorCode + ": " + ex.Message); }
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

            J.AppendFormat(Inv, "\"nxProcess\": \"NX 10\",\n\"output\": {0},\n\"outputBytes\": {1},\n\"bodies\": {{\"requested\": {2}, \"imported\": {3}}},\n\"curves\": {{\"requested\": {4}, \"imported\": {5}}},\n\"objectsCreated\": {6},\n\"reopen\": {{\"loadFailed\": {7}, \"bodies\": {8}, \"curves\": {9}}},\n\"partNotes\": [{10}],\n\"objects\": [{11}],\n\"warningCount\": {12},\n\"status\": \"ok\"\n}}",
                Q(prt), new FileInfo(prt).Length, bodiesReq, bodiesOk, curvesReq, curvesOk, created, ls.failed ? "true" : "false", nb, nc,
                string.Join(", ", partNotes.ConvertAll(Q).ToArray()), objs, warnCount);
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
