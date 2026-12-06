// NX 12 batch journal: builds a synthetic NX 12 test part that exercises what the real test file
// does not contain: body attributes of every type, part attributes, a blanked body, a tilted arc,
// a full circle, a line, custom layer category, hidden layer, non-default work layer.
// args: <new part path>   (must not exist; saved as NX 12 native)
using System;
using System.IO;
using NXOpen;
using NXOpen.UF;

public static class Nx12MakeSynthetic
{
    public static void Main(string[] args)
    {
        UFSession uf = UFSession.GetUFSession();
        if (File.Exists(args[0])) throw new IOException("exists: " + args[0]);
        Tag pt; uf.Part.New(args[0], 1, out pt);
        Part p = (Part)NXOpen.Utilities.NXObjectManager.Get(pt);

        Tag f1, f2, b1, b2;
        uf.Modl.CreateBlock1(FeatureSigns.Nullsign, new double[] { 0, 0, 0 }, new[] { "80", "50", "20" }, out f1);
        uf.Modl.CreateCyl1(FeatureSigns.Nullsign, new double[] { 120, 25, 0 }, "40", "24", new double[] { 0, 0, 1 }, out f2);
        uf.Modl.AskFeatBody(f1, out b1); uf.Modl.AskFeatBody(f2, out b2);
        var blk = (Body)NXOpen.Utilities.NXObjectManager.Get(b1);
        var cyl = (Body)NXOpen.Utilities.NXObjectManager.Get(b2);

        blk.Layer = 20; blk.Color = 186; blk.SetName("BLOCK_A");
        blk.SetUserAttribute("MATERIAL", -1, "EN8 steel, \"hardened\"\ttab", Update.Option.Now);   // quotes + tab: escaping test
        blk.SetUserAttribute("QTY", -1, 4, Update.Option.Now);
        blk.SetUserAttribute("MASS_FACTOR", -1, 1.2345678901234567, Update.Option.Now);
        var bi = new NXObject.AttributeInformation();
        bi.Type = NXObject.AttributeType.Boolean; bi.Title = "CHECKED"; bi.BooleanValue = true; bi.Category = "QA";
        blk.SetUserAttribute(bi, Update.Option.Now);
        blk.RedisplayObject();

        cyl.Layer = 21; cyl.Color = 36; cyl.SetName("PIN_B");
        cyl.SetUserAttribute("SUPPLIER", -1, "ACME", Update.Option.Now);
        cyl.Blank();

        var ln = p.Curves.CreateLine(new Point3d(-10, -10, 0), new Point3d(90, 60, 25.5));
        ln.Layer = 30; ln.Color = 6; ln.SetName("REF_LINE"); ln.RedisplayObject();
        var arc = p.Curves.CreateArc(new Point3d(10, 20, 30), new Vector3d(1, 0, 0), new Vector3d(0, 0.6, 0.8), 15.0, 0.3, 2.5);
        arc.Layer = 30; arc.Color = 211; arc.SetUserAttribute("NOTE", -1, "tilted arc", Update.Option.Now); arc.RedisplayObject();
        var circ = p.Curves.CreateArc(new Point3d(40, 25, -5), new Vector3d(0, 1, 0), new Vector3d(-1, 0, 0), 7.5, 0.0, 2 * Math.PI);
        circ.Layer = 31; circ.RedisplayObject();

        p.SetUserAttribute("PART_NO", -1, "P-1001", Update.Option.Now);
        p.SetUserAttribute("REV", -1, 3, Update.Option.Now);

        p.LayerCategories.CreateCategory("RECOVERY_TEST", "bodies of the synthetic part", new[] { 20, 21 });
        p.Layers.WorkLayer = 20;
        p.Layers.SetState(1, NXOpen.Layer.State.Selectable);
        p.Layers.SetState(31, NXOpen.Layer.State.Visible);   // visible but not selectable
        p.Layers.SetState(40, NXOpen.Layer.State.Hidden);

        uf.Part.Save();
        uf.Part.CloseAll();
    }

    public static int GetUnloadOption(string dummy) { return (int)Session.LibraryUnloadOption.Immediately; }
}
