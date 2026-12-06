// NX 12 batch journal: Feature Extractor v1.0 (read-only; NEVER saves; works on a working copy).
// args: <part copy> <outDir> [plan.tsv]
//   writes <outDir>\features.json and, for each SEED in the plan, <outDir>\seeds\seed_NNN.x_t
// plan.tsv (written by the controller), tab separated:
//   REF  <featureJid>                     capture this feature's references (edges, section, bodies)
//                                          with the model rolled back to the feature (edit with rollback)
//   SEED <bodyJid> <beforeFeatureJid>     export the body's state just before that feature (Parasolid v27).
//                                          The REF lines since the previous SEED form this seed's group: every
//                                          boolean tool body of the group that exists at that state is exported
//                                          too ("toolSeeds"), so the replay can redo booleans with external tools.
// Every feature: type, timestamp, parents, bodies it acts on, expressions (name, formula, value, unit).
// Supported types also get their parameters: DATUM_CSYS, SKETCH, EXTRUDE, BLEND, CHAMFER, UNITE/SUBTRACT/INTERSECT,
// OFFSET_REGION, Resize Face, DRAFT (faces as position data: type, bounding box, mid-parameter point and normal).
// C# 5 only (NX journal compiler); no System.Core (no LINQ / HashSet).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;

public static class Nx12Features
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static UFSession uf;
    static Part part;

    public static void Main(string[] args)
    {
        string prt = args[0], outDir = args[1], planFile = args.Length > 2 ? args[2] : null;
        uf = UFSession.GetUFSession();
        var J = new StringBuilder("{\n\"extractor\": \"Nx12Features 1.2\",\n\"nxProcess\": \"NX 12\",\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var refs = new List<string>(); var seeds = new List<string[]>(); var groups = new List<List<string>>();
            var group = new List<string>();
            if (planFile != null)
                foreach (string line in File.ReadAllLines(planFile))
                {
                    string[] f = line.Split('\t');
                    if (f.Length >= 2 && f[0] == "REF") { refs.Add(f[1]); group.Add(f[1]); }
                    else if (f.Length >= 3 && f[0] == "SEED") { seeds.Add(new[] { f[1], f[2] }); groups.Add(group); group = new List<string>(); }
                }

            Tag pt; UFPart.LoadStatus ls;
            uf.Part.Open(prt, out pt, out ls);
            part = (Part)NXOpen.Utilities.NXObjectManager.Get(pt);
            J.Append("\"file\": " + Q(prt) + ",\n\"loadFailed\": " + B(ls.failed) + ",\n");

            Feature[] all = part.Features.GetFeatures();
            var byJid = new Dictionary<string, Feature>();
            Array.Sort(all, delegate(Feature a, Feature b) { return a.Timestamp.CompareTo(b.Timestamp); });
            timeline = all;
            foreach (Feature f in all) byJid[f.JournalIdentifier] = f;

            // 1. every feature, parameters read at the final model state
            J.Append("\"features\": [");
            for (int i = 0; i < all.Length; i++)
            {
                Feature f = all[i];
                J.Append(i > 0 ? ",\n  " : "\n  ");
                J.Append(FeatureJson(f, false));
            }
            J.Append("],\n");

            // 2. references of planned features, each read with the model rolled back to that feature
            J.Append("\"references\": [");
            for (int i = 0; i < refs.Count; i++)
            {
                J.Append(i > 0 ? ",\n  " : "\n  ");
                Feature f;
                if (!byJid.TryGetValue(refs[i], out f)) { J.Append("{\"journalId\": " + Q(refs[i]) + ", \"error\": \"feature not found\"}"); continue; }
                string r;
                try
                {
                    string cur = RollTo(f);
                    r = FeatureJson(f, true);
                    r = r.Substring(0, r.Length - 1) + ", \"currentFeature\": " + Q(cur) + "}";
                }
                catch (Exception ex) { r = "{\"journalId\": " + Q(refs[i]) + ", \"error\": " + Q("rollback: " + ex.Message) + "}"; }
                J.Append(r);
            }
            J.Append("],\n");

            // 3. seeds: body state just before a feature
            J.Append("\"seeds\": [");
            string seedDir = Path.Combine(outDir, "seeds");
            if (seeds.Count > 0) Directory.CreateDirectory(seedDir);
            for (int i = 0; i < seeds.Count; i++)
            {
                J.Append(i > 0 ? ",\n  " : "\n  ");
                J.Append(Seed(i, seeds[i][0], seeds[i][1], groups[i], byJid, seedDir));
            }
            J.Append("],\n");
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
        File.WriteAllText(Path.Combine(outDir, "features.json"), J.ToString());
    }

    // ---------------------------------------------------------------- features

    static string FeatureJson(Feature f, bool withRefs)
    {
        var sb = new StringBuilder();
        string type = Safe(() => f.FeatureType);
        sb.Append("{\"journalId\": " + Q(f.JournalIdentifier) + ", \"timestamp\": " + Safe(() => f.Timestamp.ToString(Inv)) +
                  ", \"type\": " + Q(type) + ", \"name\": " + Q(Safe(() => f.GetFeatureName())) + ", \"class\": " + Q(f.GetType().Name) +
                  ", \"suppressed\": " + B(SafeBool(() => f.Suppressed)));
        if (!withRefs)
        {
            sb.Append(", \"parents\": [");
            try { Feature[] ps = f.GetParents(); for (int i = 0; i < ps.Length; i++) sb.Append((i > 0 ? ", " : "") + Q(ps[i].JournalIdentifier)); } catch { }
            sb.Append("], \"bodies\": [");
            try
            {
                BodyFeature bf = f as BodyFeature;
                if (bf != null) { Body[] bs = bf.GetBodies(); for (int i = 0; i < bs.Length; i++) sb.Append((i > 0 ? ", " : "") + Q(bs[i].JournalIdentifier)); }
            }
            catch { }
            sb.Append("], \"expressions\": [");
            try
            {
                Expression[] es = f.GetExpressions();
                for (int i = 0; i < es.Length; i++) sb.Append((i > 0 ? ", " : "") + ExprJson(es[i]));
            }
            catch { }
            sb.Append("]");
        }
        string d;
        try { d = Detail(f, type, withRefs); }
        catch (Exception ex) { d = "{\"error\": " + Q(ex.GetType().Name + ": " + ex.Message) + "}"; }
        if (d != null) sb.Append(", \"detail\": " + d);
        return sb.Append("}").ToString();
    }

    static string ExprJson(Expression e)
    {
        string unit = Safe(() => e.Units == null ? "" : e.Units.TypeName);
        string val = "null"; try { if (e.Type == "Number") val = N(e.Value); } catch { }
        return "{\"name\": " + Q(e.Name) + ", \"rhs\": " + Q(Safe(() => e.RightHandSide)) + ", \"value\": " + val + ", \"unit\": " + Q(unit) + "}";
    }

    static string Detail(Feature f, string type, bool withRefs)
    {
        if (f is Extrude) return ExtrudeDetail(f, withRefs);
        if (f is EdgeBlend) return BlendDetail(f, withRefs);
        if (f is Chamfer) return ChamferDetail(f, withRefs);
        if (f is BooleanFeature) return BooleanDetail(f);
        if (f is SketchFeature) return SketchDetail((SketchFeature)f);
        if (f is DatumCsys) return CsysDetail(f);
        if (type == "OFFSET_REGION") return OffsetRegionDetail(f, withRefs);
        if (type == "Resize Face") return ResizeFaceDetail(f, withRefs);
        if (type == "DRAFT") return DraftDetail(f, withRefs);
        return null;
    }

    static string ExtrudeDetail(Feature f, bool withRefs)
    {
        ExtrudeBuilder eb = part.Features.CreateExtrudeBuilder(f);
        try
        {
            var sb = new StringBuilder("{\"kind\": \"EXTRUDE\"");
            Section sec = eb.Section;
            sb.Append(", \"section\": {\"rules\": [");
            SectionData[] sd; sec.GetSectionData(out sd);
            int k = 0;
            var sketchFeats = new List<string>();
            foreach (SectionData d in sd)
            {
                SelectionIntentRule[] rules; d.GetRules(out rules);
                foreach (SelectionIntentRule r in rules)
                {
                    string rt = Safe(() => r.Type.ToString());
                    sb.Append((k++ > 0 ? ", " : "") + "{\"type\": " + Q(rt));
                    CurveFeatureRule cfr = r as CurveFeatureRule;
                    if (cfr != null)
                    {
                        Feature[] fs; cfr.GetData(out fs);
                        sb.Append(", \"features\": [");
                        for (int i = 0; i < fs.Length; i++) { sb.Append((i > 0 ? ", " : "") + Q(fs[i].JournalIdentifier)); sketchFeats.Add(fs[i].JournalIdentifier); }
                        sb.Append("]");
                    }
                    sb.Append("}");
                }
            }
            sb.Append("]");
            if (withRefs)
            {
                NXObject[] outs; sec.GetOutputCurves(out outs);
                sb.Append(", \"outputs\": [");
                for (int i = 0; i < outs.Length; i++) sb.Append((i > 0 ? ", " : "") + GeomJson(outs[i]));
                sb.Append("]");
            }
            sb.Append("}");
            Direction dir = eb.Direction;
            if (dir != null) sb.Append(", \"direction\": {\"origin\": " + P(dir.Origin) + ", \"vector\": " + V(dir.Vector) + "}");
            sb.Append(", \"start\": " + ExtendJson(eb.Limits.StartExtend) + ", \"end\": " + ExtendJson(eb.Limits.EndExtend));
            sb.Append(", \"symmetric\": " + B(SafeBool(() => eb.Limits.SymmetricOption)));
            sb.Append(", \"boolean\": {\"type\": " + Q(Safe(() => eb.BooleanOperation.Type.ToString())) + ", \"targets\": [");
            try { Body[] t = eb.BooleanOperation.GetTargetBodies(); for (int i = 0; i < t.Length; i++) sb.Append((i > 0 ? ", " : "") + Q(t[i].JournalIdentifier)); } catch { }
            sb.Append("]}");
            sb.Append(", \"draft\": " + Q(Safe(() => eb.Draft.DraftOption.ToString())));
            sb.Append(", \"offset\": " + Q(Safe(() => eb.Offset.Option.ToString())));
            Expression os = null, oe = null; try { os = eb.Offset.StartOffset; oe = eb.Offset.EndOffset; } catch { }
            if (os != null) sb.Append(", \"offsetStart\": " + Q(Safe(() => os.RightHandSide)) + ", \"offsetStartValue\": " + N(SafeNum(() => os.Value)));
            if (oe != null) sb.Append(", \"offsetEnd\": " + Q(Safe(() => oe.RightHandSide)) + ", \"offsetEndValue\": " + N(SafeNum(() => oe.Value)));
            return sb.Append("}").ToString();
        }
        finally { eb.Destroy(); }
    }

    static string ExtendJson(Extend e)
    {
        string t = Safe(() => e.TrimType.ToString());
        Expression v = null; try { v = e.Value; } catch { }
        return "{\"type\": " + Q(t) + (v != null ? ", \"rhs\": " + Q(Safe(() => v.RightHandSide)) + ", \"value\": " + N(SafeNum(() => v.Value)) + ", \"expression\": " + Q(Safe(() => v.Name)) : "") + "}";
    }

    static string BlendDetail(Feature f, bool withRefs)
    {
        EdgeBlendBuilder bb = part.Features.CreateEdgeBlendBuilder(f);
        try
        {
            var sb = new StringBuilder("{\"kind\": \"BLEND\", \"chainsets\": [");
            int n = bb.GetNumberOfValidChainsets();
            for (int i = 0; i < n; i++)
            {
                ScCollector c; Expression r; bool valid;
                bb.GetChainsetAndStatus(i, out c, out r, out valid);
                sb.Append((i > 0 ? ", " : "") + "{\"valid\": " + B(valid) + ", \"radiusRhs\": " + Q(Safe(() => r.RightHandSide)) + ", \"radius\": " + N(SafeNum(() => r.Value)) + ", \"expression\": " + Q(Safe(() => r.Name)));
                if (withRefs) sb.Append(", \"edges\": " + CollectorGeom(c));
                sb.Append("}");
            }
            return sb.Append("]}").ToString();
        }
        finally { bb.Destroy(); }
    }

    static string ChamferDetail(Feature f, bool withRefs)
    {
        ChamferBuilder cb = part.Features.CreateChamferBuilder(f);
        try
        {
            var sb = new StringBuilder("{\"kind\": \"CHAMFER\"");
            sb.Append(", \"option\": " + Q(Safe(() => cb.Option.ToString())) + ", \"firstOffset\": " + Q(Safe(() => cb.FirstOffset)) +
                      ", \"secondOffset\": " + Q(Safe(() => cb.SecondOffset)) + ", \"angle\": " + Q(Safe(() => cb.Angle)));
            if (withRefs) sb.Append(", \"edges\": " + CollectorGeom(cb.SmartCollector));
            return sb.Append("}").ToString();
        }
        finally { cb.Destroy(); }
    }

    static string BooleanDetail(Feature f)
    {
        BooleanBuilder bb = part.Features.CreateBooleanBuilderUsingCollector((BooleanFeature)f);
        try
        {
            var sb = new StringBuilder("{\"kind\": \"BOOLEAN\", \"operation\": " + Q(Safe(() => bb.Operation.ToString())) + ", \"targets\": [");
            try { Body[] t = bb.Targets.GetArray(); for (int i = 0; i < t.Length; i++) sb.Append((i > 0 ? ", " : "") + Q(t[i].JournalIdentifier)); } catch { }
            sb.Append("], \"tools\": [");
            try
            {
                TaggedObject[] o = bb.ToolBodyCollector.GetObjects(); int k = 0;
                var tl = new List<string>();
                foreach (TaggedObject x in o) { Body b = x as Body; if (b != null) { sb.Append((k++ > 0 ? ", " : "") + Q(b.JournalIdentifier)); tl.Add(b.JournalIdentifier); } }
                toolsByFeature[f.JournalIdentifier] = tl;
            }
            catch { }
            sb.Append("], \"copyTargets\": " + B(SafeBool(() => bb.CopyTargets)) + ", \"copyTools\": " + B(SafeBool(() => bb.CopyTools)));
            return sb.Append("}").ToString();
        }
        finally { bb.Destroy(); }
    }

    static string OffsetRegionDetail(Feature f, bool withRefs)
    {
        AdmOffsetRegionBuilder b = part.Features.CreateAdmOffsetRegionBuilder((AdmOffsetRegion)f);
        try
        {
            Expression d = b.Distance;
            var sb = new StringBuilder("{\"kind\": \"OFFSET_REGION\", \"distanceRhs\": " + Q(Safe(() => d.RightHandSide)) + ", \"distance\": " + N(SafeNum(() => d.Value)) +
                                       ", \"reverse\": " + B(SafeBool(() => b.ReverseDirection)) +
                                       ", \"overflow\": " + Q(Safe(() => b.FaceChangeOverflowBehavior.FaceChangeOption.ToString())) +
                                       ", \"recognition\": " + Recognition(b.FaceToOffset));
            if (withRefs) sb.Append(", \"faces\": " + FacesJson(b.FaceToOffset.FaceCollector.GetObjects()));
            return sb.Append("}").ToString();
        }
        finally { b.Destroy(); }
    }

    static string ResizeFaceDetail(Feature f, bool withRefs)
    {
        AdmResizeFaceBuilder b = part.Features.CreateAdmResizeFaceBuilder((AdmResizeFace)f);
        try
        {
            Expression d = null, a = null; try { d = b.Diameter; } catch { } try { a = b.Angle; } catch { }
            var sb = new StringBuilder("{\"kind\": \"RESIZE_FACE\", \"diameterRhs\": " + Q(d == null ? "" : Safe(() => d.RightHandSide)) +
                                       ", \"diameter\": " + N(d == null ? double.NaN : SafeNum(() => d.Value)) +
                                       ", \"angleRhs\": " + Q(a == null ? "" : Safe(() => a.RightHandSide)) + ", \"angle\": " + N(a == null ? double.NaN : SafeNum(() => a.Value)) +
                                       ", \"recognition\": " + Recognition(b.FaceToResize));
            if (withRefs) sb.Append(", \"faces\": " + FacesJson(b.FaceToResize.FaceCollector.GetObjects()));
            return sb.Append("}").ToString();
        }
        finally { b.Destroy(); }
    }

    /// <summary>Which face relations NX adds automatically to the selected faces (they change which faces move).</summary>
    static string Recognition(FaceRecognitionBuilder r)
    {
        return "{\"coaxial\": " + B(SafeBool(() => r.CoaxialEnabled)) + ", \"coplanar\": " + B(SafeBool(() => r.CoplanarEnabled)) +
               ", \"coplanarAxes\": " + B(SafeBool(() => r.CoplanarAxesEnabled)) + ", \"equalDiameter\": " + B(SafeBool(() => r.EqualDiameterEnabled)) +
               ", \"offset\": " + B(SafeBool(() => r.OffsetEnabled)) + ", \"parallel\": " + B(SafeBool(() => r.ParallelEnabled)) +
               ", \"perpendicular\": " + B(SafeBool(() => r.PerpendicularEnabled)) + ", \"symmetric\": " + B(SafeBool(() => r.SymmetricEnabled)) +
               ", \"tangent\": " + B(SafeBool(() => r.TangentEnabled)) + ", \"thicknessChain\": " + B(SafeBool(() => r.ThicknessChainEnabled)) +
               ", \"useFaceBrowse\": " + B(SafeBool(() => r.UseFaceBrowse)) + "}";
    }

    static string DraftDetail(Feature f, bool withRefs)
    {
        DraftBuilder b = part.Features.CreateDraftBuilder(f);
        try
        {
            var sb = new StringBuilder("{\"kind\": \"DRAFT\"");
            sb.Append(", \"type\": " + Q(Safe(() => b.TypeOfDraft.ToString())) + ", \"referencesMethod\": " + Q(Safe(() => b.DraftReferencesMethod.ToString())) +
                      ", \"method\": " + Q(Safe(() => b.DraftIsoclineOrTruedraft.ToString())) + ", \"bothSides\": " + B(SafeBool(() => b.DraftBothSides)) +
                      ", \"symmetricAngle\": " + B(SafeBool(() => b.SymmetricAngle)) + ", \"allInstances\": " + B(SafeBool(() => b.DraftAllInstances)));
            Direction dir = null; try { dir = b.Direction; } catch { }
            if (dir != null) sb.Append(", \"direction\": {\"origin\": " + P(dir.Origin) + ", \"vector\": " + V(dir.Vector) + "}");
            int edgeSets = 0, twoSets = 0;
            try { edgeSets = b.EdgeSetAngleExpressionList.Length; } catch { }
            try { twoSets = b.TwoDimensionFaceSetsData.Length; } catch { }
            sb.Append(", \"edgeSets\": " + edgeSets + ", \"twoSidedSets\": " + twoSets);
            sb.Append(", \"faceSets\": [");
            ExpressionCollectorSet[] sets = new ExpressionCollectorSet[0];
            try { sets = b.FaceSetAngleExpressionList.GetContents(); } catch { }
            for (int i = 0; i < sets.Length; i++)
            {
                ExpressionCollectorSet st = sets[i];
                Expression e = null; try { e = st.ItemValue; } catch { }
                sb.Append((i > 0 ? ", " : "") + "{\"angleRhs\": " + Q(e == null ? "" : Safe(() => e.RightHandSide)) + ", \"angle\": " + N(e == null ? double.NaN : SafeNum(() => e.Value)) +
                          ", \"flip\": " + B(SafeBool(() => st.ItemFlipFlag)));
                if (withRefs) sb.Append(", \"faces\": " + FacesJson(st.Collector.GetObjects()));
                sb.Append("}");
            }
            sb.Append("], \"edgeSetList\": [");
            ExpressionCollectorSet[] es = new ExpressionCollectorSet[0];
            try { es = b.EdgeSetAngleExpressionList.GetContents(); } catch { }
            for (int i = 0; i < es.Length; i++)
            {
                ExpressionCollectorSet st = es[i];
                Expression e = null; try { e = st.ItemValue; } catch { }
                sb.Append((i > 0 ? ", " : "") + "{\"angleRhs\": " + Q(e == null ? "" : Safe(() => e.RightHandSide)) + ", \"angle\": " + N(e == null ? double.NaN : SafeNum(() => e.Value)) +
                          ", \"flip\": " + B(SafeBool(() => st.ItemFlipFlag)));
                if (withRefs) sb.Append(", \"edges\": " + CollectorGeom(st.Collector));
                sb.Append("}");
            }
            sb.Append("]");
            if (withRefs)
            {
                TaggedObject[] stat = new TaggedObject[0];
                try { stat = b.StationaryReference.GetObjects(); } catch { }
                sb.Append(", \"stationary\": " + FacesJson(stat));
            }
            return sb.Append("}").ToString();
        }
        finally { b.Destroy(); }
    }

    /// <summary>Faces (and datum planes) as position data that identifies them in another session:
    /// face type, bounding box, and the point and normal at the middle of the face's parameter range.</summary>
    static string FacesJson(TaggedObject[] objs)
    {
        var sb = new StringBuilder("[");
        int k = 0;
        foreach (TaggedObject o in objs)
        {
            sb.Append(k++ > 0 ? ", " : "");
            Face fc = o as Face; DatumPlane dp = o as DatumPlane;
            if (fc != null) sb.Append(FaceJson(fc.Tag, Safe(() => fc.GetBody().JournalIdentifier)));
            else if (dp != null) sb.Append("{\"class\": \"DatumPlane\", \"origin\": " + P(dp.Origin) + ", \"normal\": " + V(dp.Normal) + "}");
            else sb.Append("{\"class\": " + Q(o.GetType().Name) + "}");
        }
        return sb.Append("]").ToString();
    }

    static string FaceJson(Tag t, string body)
    {
        var sb = new StringBuilder("{\"class\": \"Face\", \"body\": " + Q(body));
        try
        {
            int ft; uf.Modl.AskFaceType(t, out ft);
            double[] bb = new double[6]; uf.Modl.AskBoundingBox(t, bb);
            double[] uv = new double[4]; uf.Modl.AskFaceUvMinmax(t, uv);
            double[] prm = { (uv[0] + uv[1]) / 2, (uv[2] + uv[3]) / 2 };
            double[] pt = new double[3], u1 = new double[3], v1 = new double[3], u2 = new double[3], v2 = new double[3], nrm = new double[3], rad = new double[2];
            uf.Modl.AskFaceProps(t, prm, pt, u1, v1, u2, v2, nrm, rad);
            sb.Append(", \"faceType\": " + ft + ", \"bbox\": [" + string.Join(",", Array.ConvertAll(bb, N)) + "], \"point\": [" + N(pt[0]) + "," + N(pt[1]) + "," + N(pt[2]) +
                      "], \"normal\": [" + N(nrm[0]) + "," + N(nrm[1]) + "," + N(nrm[2]) + "]");
        }
        catch (Exception ex) { sb.Append(", \"error\": " + Q(ex.Message)); }
        return sb.Append("}").ToString();
    }

    static string SketchDetail(SketchFeature f)
    {
        Sketch s = f.Sketch;
        Matrix3x3 m = s.Orientation.Element;
        var sb = new StringBuilder("{\"kind\": \"SKETCH\", \"name\": " + Q(s.Name) + ", \"origin\": " + P(s.Origin) +
            ", \"x\": [" + N(m.Xx) + "," + N(m.Xy) + "," + N(m.Xz) + "], \"y\": [" + N(m.Yx) + "," + N(m.Yy) + "," + N(m.Yz) + "]");
        int dof = -1; string status = Safe(() => s.GetStatus(out dof).ToString());
        sb.Append(", \"status\": " + Q(status) + ", \"dofNeeded\": " + dof);
        sb.Append(", \"curves\": [");
        NXObject[] geo = s.GetAllGeometry();
        int k = 0, unsupported = 0;
        foreach (NXObject g in geo)
        {
            if (g is Point) continue;
            string spec = CurveSpec(g);
            if (spec == null)
            { unsupported++; spec = "OTHER\t" + g.GetType().Name; }
            sb.Append((k++ > 0 ? ", " : "") + "{\"journalId\": " + Q(g.JournalIdentifier) + ", \"spec\": " + Q(spec) + "}");
        }
        sb.Append("], \"unsupportedCurves\": " + unsupported + ", \"dimensions\": [");
        try
        {
            Expression[] es = s.GetAllExpressions();
            for (int i = 0; i < es.Length; i++) sb.Append((i > 0 ? ", " : "") + ExprJson(es[i]));
        }
        catch { }
        return sb.Append("]}").ToString();
    }

    static string CsysDetail(Feature f)
    {
        Tag csys, origin; Tag[] axes, planes;
        uf.Modl.AskDatumCsysComponents(f.Tag, out csys, out origin, out axes, out planes);
        Tag mtx; double[] o = new double[3];
        uf.Csys.AskCsysInfo(csys, out mtx, o);
        double[] mv = new double[9];
        uf.Csys.AskMatrixValues(mtx, mv);
        return "{\"kind\": \"DATUM_CSYS\", \"origin\": [" + N(o[0]) + "," + N(o[1]) + "," + N(o[2]) + "], \"x\": [" + N(mv[0]) + "," + N(mv[1]) + "," + N(mv[2]) +
               "], \"y\": [" + N(mv[3]) + "," + N(mv[4]) + "," + N(mv[5]) + "]}";
    }

    // ---------------------------------------------------------------- references

    static string CollectorGeom(ScCollector c)
    {
        var sb = new StringBuilder("[");
        TaggedObject[] objs = c.GetObjects();
        int k = 0;
        foreach (TaggedObject o in objs) { NXObject x = o as NXObject; if (x != null) sb.Append((k++ > 0 ? ", " : "") + GeomJson(x)); }
        return sb.Append("]").ToString();
    }

    /// <summary>Position data that identifies an edge or curve geometrically in another session: ends, midpoint, owning body.</summary>
    static string GeomJson(NXObject o)
    {
        var sb = new StringBuilder("{\"class\": " + Q(o.GetType().Name));
        Edge e = o as Edge;
        if (e != null)
        {
            sb.Append(", \"body\": " + Q(Safe(() => e.GetBody().JournalIdentifier)) + ", \"edgeType\": " + Q(Safe(() => e.SolidEdgeType.ToString())));
            double[] p1 = new double[3], p2 = new double[3]; int nv = 0;
            try { uf.Modl.AskEdgeVerts(e.Tag, p1, p2, out nv); } catch { }
            sb.Append(", \"vertexCount\": " + nv);
        }
        else
        {
            sb.Append(", \"sourceJournalId\": " + Q(o.JournalIdentifier) + ", \"spec\": " + Q(CurveSpec(o)));
        }
        sb.Append(", \"p0\": " + CurvePoint(o.Tag, 0.0) + ", \"pm\": " + CurvePoint(o.Tag, 0.5) + ", \"p1\": " + CurvePoint(o.Tag, 1.0));
        double len = SafeNum(() => { IBaseCurve bc = o as IBaseCurve; return bc != null ? bc.GetLength() : double.NaN; });
        sb.Append(", \"length\": " + N(len));
        return sb.Append("}").ToString();
    }

    /// <summary>Exact definition of a line or arc: "LINE\tx y z\tx y z" or
    /// "ARC\tcx cy cz\txx xy xz\tyx yy yz\tr\tstart\tend" (tab separated, angles in radians); null for other curves.</summary>
    static string CurveSpec(NXObject g)
    {
        Line l = g as Line; Arc a = g as Arc;
        if (l != null) return "LINE\t" + Pt(l.StartPoint) + "\t" + Pt(l.EndPoint);
        if (a == null) return null;
        var o = a.CenterPoint; var am = a.Matrix.Element;
        return "ARC\t" + N(o.X) + "\t" + N(o.Y) + "\t" + N(o.Z) + "\t" + N(am.Xx) + "\t" + N(am.Xy) + "\t" + N(am.Xz) + "\t" +
               N(am.Yx) + "\t" + N(am.Yy) + "\t" + N(am.Yz) + "\t" + N(a.Radius) + "\t" + N(a.StartAngle) + "\t" + N(a.EndAngle);
    }

    static string CurvePoint(Tag t, double parm)
    {
        try
        {
            double[] p = new double[3], tg = new double[3], pn = new double[3], bn = new double[3]; double tor, rad;
            uf.Modl.AskCurveProps(t, parm, p, tg, pn, bn, out tor, out rad);
            return "[" + N(p[0]) + "," + N(p[1]) + "," + N(p[2]) + "]";
        }
        catch { return "null"; }
    }

    // ---------------------------------------------------------------- seeds

    static Dictionary<string, List<string>> toolsByFeature = new Dictionary<string, List<string>>();

    static string Seed(int i, string bodyJid, string beforeJid, List<string> group, Dictionary<string, Feature> byJid, string seedDir)
    {
        string head = "{\"index\": " + i + ", \"body\": " + Q(bodyJid) + ", \"beforeFeature\": " + Q(beforeJid);
        try
        {
            Feature before;
            if (!byJid.TryGetValue(beforeJid, out before)) return head + ", \"ok\": false, \"error\": \"feature not found\"}";
            string curJid = RollTo(before);
            var present = new Dictionary<string, Body>();
            foreach (Body b in part.Bodies) present[b.JournalIdentifier] = b;
            Body body;
            if (!present.TryGetValue(bodyJid, out body)) return head + ", \"currentFeature\": " + Q(curJid) + ", \"ok\": false, \"error\": \"body not present at this state\"}";
            string file = Path.Combine(seedDir, string.Format(Inv, "seed_{0:000}.x_t", i));
            string r = ExportOne(body.Tag, file);
            bool ok = r.Contains("\"ok\": true");
            // tool bodies of the group's booleans that exist at this state
            var tools = new StringBuilder(); var done = new Dictionary<string, bool>(); int t = 0;
            foreach (string g in group)
            {
                List<string> tl;
                if (!toolsByFeature.TryGetValue(g, out tl)) continue;
                foreach (string tj in tl)
                {
                    if (tj == bodyJid || done.ContainsKey(tj)) continue;
                    done[tj] = true;
                    Body tb;
                    tools.Append(tools.Length > 0 ? ", " : "");
                    if (!present.TryGetValue(tj, out tb)) { tools.Append("{\"body\": " + Q(tj) + ", \"forFeature\": " + Q(g) + ", \"present\": false}"); continue; }
                    string tf = Path.Combine(seedDir, string.Format(Inv, "seed_{0:000}_tool_{1:000}.x_t", i, t++));
                    string tr = ExportOne(tb.Tag, tf);
                    if (!tr.Contains("\"ok\": true")) ok = false;
                    tools.Append("{\"body\": " + Q(tj) + ", \"forFeature\": " + Q(g) + ", \"present\": true, \"file\": " + Q(tf) + Metrics(tb) + ", \"export\": " + tr + "}");
                }
            }
            return head + ", \"currentFeature\": " + Q(curJid) + ", \"file\": " + Q(file) + Metrics(body) + ", \"export\": " + r +
                   ", \"toolSeeds\": [" + tools + "], \"ok\": " + B(ok) + "}";
        }
        catch (Exception ex) { return head + ", \"ok\": false, \"error\": " + Q(ex.Message) + "}"; }
    }

    static Feature[] timeline;

    /// <summary>Rolls the model back to the state just before <paramref name="f"/> by making the previous feature in the
    /// timeline current, and returns the current feature as NX reports it. Throws if NX did not roll back.
    /// (SetEditWithRollbackFeature alone does not change the model state in a batch session.)</summary>
    static string RollTo(Feature f)
    {
        int i = Array.IndexOf(timeline, f);
        if (i <= 0) throw new InvalidOperationException("no feature before " + f.JournalIdentifier);
        Feature prev = timeline[i - 1];
        prev.MakeCurrentFeature();
        Tag cur; uf.Modl.AskCurrentFeature(part.Tag, out cur);
        string curJid = "";
        try { curJid = ((NXObject)NXOpen.Utilities.NXObjectManager.Get(cur)).JournalIdentifier; } catch { }
        // a sub-feature (sketch inside an extrude, pattern instance: "SKETCH(457:1B)") is reported as its owner ("SKETCH(457)")
        string pj = prev.JournalIdentifier;
        int colon = pj.IndexOf(':'), open = pj.LastIndexOf('(', colon < 0 ? 0 : colon);
        string owner = colon > 0 && open >= 0 && pj.EndsWith(")") ? pj.Substring(0, colon) + ")" : pj;
        if (curJid != pj && curJid != owner) throw new InvalidOperationException("rollback failed: current feature is " + curJid + ", expected " + prev.JournalIdentifier);
        return curJid;
    }

    static string Metrics(Body body)
    {
        try
        {
            double[] acc = new double[11]; acc[0] = 0.999999;
            double[] mp = new double[47], st = new double[13];
            uf.Modl.AskMassProps3d(new[] { body.Tag }, 1, body.IsSolidBody ? 1 : 2, 3, 1.0, 1, acc, mp, st);
            double[] bbox = new double[6]; uf.Modl.AskBoundingBox(body.Tag, bbox);
            return ", \"volume_mm3\": " + N(body.IsSolidBody ? mp[1] * 1000.0 : double.NaN) + ", \"area_mm2\": " + N(mp[0] * 100.0) +
                   ", \"bbox_mm\": [" + string.Join(",", Array.ConvertAll(bbox, N)) + "]";
        }
        catch (Exception ex) { return ", \"metricsError\": " + Q(ex.Message); }
    }

    static string ExportOne(Tag tag, string file)
    {
        if (File.Exists(file)) return "{\"ok\": false, \"error\": \"target exists\"}";
        int nUn = 0; UFPs.Unexported[] un = null; string err = null;
        try { uf.Ps.ExportLinkedData(new[] { tag }, 1, file, 270, null, out nUn, out un); }
        catch (NXException ex) { err = ex.ErrorCode + ": " + ex.Message; }
        bool ok = err == null && nUn == 0 && File.Exists(file);
        return string.Format(Inv, "{{\"ok\": {0}, \"bytes\": {1}, \"unexported\": {2}, \"error\": {3}}}",
            B(ok), File.Exists(file) ? new FileInfo(file).Length : 0, nUn, err == null ? "null" : Q(err));
    }

    // ---------------------------------------------------------------- helpers

    static string P(Point3d p) { return "[" + N(p.X) + "," + N(p.Y) + "," + N(p.Z) + "]"; }
    static string V(Vector3d v) { return "[" + N(v.X) + "," + N(v.Y) + "," + N(v.Z) + "]"; }
    static string Pt(Point3d p) { return N(p.X) + "\t" + N(p.Y) + "\t" + N(p.Z); }
    static string Safe(Func<string> f) { try { return f() ?? ""; } catch { return ""; } }
    static bool SafeBool(Func<bool> f) { try { return f(); } catch { return false; } }
    static double SafeNum(Func<double> f) { try { return f(); } catch { return double.NaN; } }
    static string B(bool b) { return b ? "true" : "false"; }
    static string N(double d) { return double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", Inv); }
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
