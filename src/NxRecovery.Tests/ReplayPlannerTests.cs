using System.Text.Json.Nodes;
using NxRecovery.Core;
using Xunit;

namespace NxRecovery.Tests;

/// <summary>Phase 4 seeded tail replay, controller side, on the real NX 12-saved part: its Phase 3 inspection, its
/// manifest and the NX 12 feature extractor's output (v1.2: seeds exported with the model rolled back; face references for offset region, resize face, draft).</summary>
public class ReplayPlannerTests
{
    static string Fx(params string[] p) => Path.Combine(new[] { AppContext.BaseDirectory, "Fixtures" }.Concat(p).ToArray());
    static JsonNode Inspection() => JsonNode.Parse(File.ReadAllText(Fx("real", "inspection.json")))!;
    static JsonNode Features() => JsonNode.Parse(File.ReadAllText(Fx("real", "features_v12.json")))!;
    static string Manifest() => File.ReadAllText(Fx("real", "manifest.tsv"));

    static ReplayScript Script(JsonNode? features = null)
    {
        var ins = Inspection();
        return ReplayPlanner.WriteScript(ReplayPlanner.PlanTails(ins), features ?? Features(), ins, Manifest());
    }

    static JsonNode Ref(JsonNode features, string jid) =>
        features["references"]!.AsArray().First(r => (string?)r!["journalId"] == jid)!;

    [Fact]
    public void Tails_of_the_real_part_match_the_analysis()
    {
        var tails = ReplayPlanner.PlanTails(Inspection());
        Assert.Equal(9, tails.Count);
        Assert.Equal(42, tails.Sum(t => t.Tail.Count));   // 26 in Phase 4; Phase 5 adds OFFSET_REGION, Resize Face, DRAFT
        var t326 = tails.Single(t => t.BodyJid == "EXTRUDE(326)");
        Assert.Equal("BLEND(433)", t326.SeedBefore);
        Assert.Equal(11, t326.Tail.Count);
        var t406 = tails.Single(t => t.BodyJid == "EXTRUDE(406)");
        Assert.Equal("Resize Face(407)", t406.SeedBefore);
        Assert.Equal(12, t406.Tail.Count);
        Assert.All(tails.SelectMany(t => t.Tail), j => Assert.Matches(@"^(EXTRUDE|BLEND|CHAMFER|SUBTRACT|UNITE|INTERSECT|OFFSET_REGION|Resize Face|DRAFT)\(", j));
    }

    [Fact]
    public void Tail_stops_at_the_first_unsupported_feature()
    {
        var ins = Inspection();
        // make the last feature of EXTRUDE(452)'s tail (EXTRUDE(455)) a REPLACE_FACE: the body has no tail left
        foreach (var f in ins["features"]!["items"]!.AsArray())
            if ((string?)f!["journalId"] == "EXTRUDE(455)") f["type"] = "REPLACE_FACE";
        var tails = ReplayPlanner.PlanTails(ins);
        Assert.DoesNotContain(tails, t => t.BodyJid == "EXTRUDE(452)");
        Assert.Equal(8, tails.Count);
    }

    [Fact]
    public void Extractor_plan_lists_refs_then_the_seed_per_body()
    {
        var plan = ReplayPlanner.ExtractorPlan(ReplayPlanner.PlanTails(Inspection())).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(42 + 9, plan.Length);
        Assert.Equal("REF\tBLEND(323)", plan[0]);
        Assert.Equal("SEED\tSPLIT BODY(142)3\tBLEND(323)", plan[1]);
        Assert.Equal("SEED\tSPLIT BODY(467)1\tEXTRUDE(478)", plan[^1]);
    }

    [Fact]
    public void All_nine_groups_of_the_real_part_are_scripted()
    {
        var s = Script();
        Assert.Equal(9, s.ScriptedGroups);
        Assert.Equal(42, s.ScriptedFeatures);
        Assert.Equal(9, s.Tsv.Split('\n').Count(l => l.StartsWith("GROUP\t")));
        Assert.Equal(9, s.Tsv.Split('\n').Count(l => l == "END"));
    }

    [Fact]
    public void Group_carries_manifest_index_seed_and_final_measurements()
    {
        var lines = Script().Tsv.Split('\n');
        int g = Array.IndexOf(lines, lines.First(l => l.StartsWith("GROUP\t") && l.EndsWith("\tEXTRUDE(326)")));
        Assert.Equal("GROUP\t6\tEXTRUDE(326)", lines[g]);
        Assert.StartsWith("SEED\t", lines[g + 1]);
        Assert.EndsWith("seed_003.x_t", lines[g + 1]);
        var expect = lines.Skip(g).First(l => l.StartsWith("EXPECT\t")).Split('\t');
        Assert.Equal(9, expect.Length);
        Assert.Equal(4553269.898076137, double.Parse(expect[1], System.Globalization.CultureInfo.InvariantCulture), 6);
    }

    [Fact]
    public void Booleans_use_replayed_extrude_bodies_or_exported_tool_seeds()
    {
        var tsv = Script().Tsv;
        // the 16 bodies of EXTRUDE(439) (a Create extrude in the same tail) are referenced through the feature
        Assert.Contains("BOOLEAN\tSUBTRACT(441)\tSubtract\tEXTRUDE(326)\tF:EXTRUDE(439)\n", tsv);
        // the pattern instances subtracted by SUBTRACT(297) exist before the tail and come as tool seeds
        Assert.Contains("TOOL\tPattern Geometry(296:38A)1\t", tsv);
        Assert.Contains("\tB:Pattern Geometry(296:38A)1", tsv);
    }

    [Fact]
    public void Extrude_line_keeps_formulas_offsets_and_direction()
    {
        var line = Script().Tsv.Split('\n').Single(l => l.StartsWith("EXTRUDE\tEXTRUDE(443)\t")).Split('\t');
        Assert.Equal(15, line.Length);
        Assert.Equal(new[] { "0", "0", "-1" }, line[2..5]);
        Assert.Equal("0", line[8]);
        Assert.Equal("34", line[9]);
        Assert.Equal("Subtract", line[10]);
        Assert.Equal("EXTRUDE(326)", line[11]);
        Assert.Equal("SingleOffset", line[12]);
        Assert.Equal("1", line[14]);
        Assert.Equal(12, Script().Tsv.Split('\n').Count(l => l.StartsWith("CURVE\tEXTRUDE(443)\tARC\t")));
    }

    [Fact]
    public void Blend_drops_stale_edge_references_but_keeps_live_edges()
    {
        // BLEND(277) holds 8 edge references, 4 to edges that later features replaced (no geometry)
        var b = Script().Tsv.Split('\n').Single(l => l.StartsWith("BLEND\tBLEND(277)\t")).Split('\t');
        Assert.Equal(4 + 4 * 9, b.Length);
    }

    [Fact]
    public void Draft_extrude_is_not_scripted_and_the_reason_is_given()
    {
        var f = Features();
        Ref(f, "EXTRUDE(443)")["detail"]!["draft"] = "SimpleFromProfile";
        var s = Script(f);
        var g = s.Groups.Single(x => x.BodyJid == "EXTRUDE(326)");
        Assert.False(g.Scripted);
        Assert.Contains("EXTRUDE(443): draft SimpleFromProfile not supported", g.Reason);
        Assert.Equal(8, s.ScriptedGroups);
        Assert.DoesNotContain("GROUP\t6\t", s.Tsv);
    }

    [Fact]
    public void Failed_seed_export_drops_the_group()
    {
        var f = Features();
        var seed = f["seeds"]!.AsArray().First(x => (string?)x!["body"] == "EXTRUDE(452)")!;
        seed["ok"] = false;
        seed["error"] = "rollback failed";
        var g = Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(452)");
        Assert.False(g.Scripted);
        Assert.Contains("rollback failed", g.Reason);
    }

    [Fact]
    public void Missing_tool_body_drops_the_group()
    {
        var f = Features();
        var seed = f["seeds"]!.AsArray().First(x => (string?)x!["body"] == "Geometry Instance(238:1A:1A)")!;
        foreach (var t in seed["toolSeeds"]!.AsArray()) t!["present"] = false;
        var g = Script(f).Groups.Single(x => x.BodyJid == "Geometry Instance(238:1A:1A)");
        Assert.False(g.Scripted);
        // OFFSET_REGION(275) offsets faces of the tool bodies EXTRUDE(272) and EXTRUDE(272)1, which now are not imported
        Assert.Contains("OFFSET_REGION(275): face on a body the replay does not have (EXTRUDE(272))", g.Reason);
    }

    [Fact]
    public void Edge_on_another_body_drops_the_group()
    {
        var f = Features();
        var edges = Ref(f, "CHAMFER(487)")["detail"]!["edges"]!.AsArray();
        edges.First(e => e!["p0"] is not null)!["body"] = "SOMETHING ELSE";
        var g = Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(406)");
        Assert.False(g.Scripted);
        Assert.Contains("edge on another body", g.Reason);
    }

    [Fact]
    public void Expression_with_a_line_break_is_refused_not_written()
    {
        var f = Features();
        Ref(f, "EXTRUDE(477)")["detail"]!["end"]!["rhs"] = "8.5\nEXTRA";
        var s = Script(f);
        Assert.False(s.Groups.Single(x => x.BodyJid == "Geometry Instance(459:1A:1A)").Scripted);
        Assert.DoesNotContain("EXTRA", s.Tsv);
    }

    [Fact]
    public void Spline_section_is_not_scripted()
    {
        var f = Features();
        var o = Ref(f, "EXTRUDE(455)")["detail"]!["section"]!["outputs"]!.AsArray()[0]!;
        o["spec"] = null;
        o["class"] = "Spline";
        var g = Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(452)");
        Assert.False(g.Scripted);
        Assert.Contains("section curve Spline not supported", g.Reason);
    }

    // ------------------------------------------------------------------ Phase 5: offset region, resize face, draft

    static string[] Op(string tsv, string kind, string fid) => tsv.Split('\n').Single(l => l.StartsWith(kind + "\t" + fid + "\t")).Split('\t');

    [Fact]
    public void Offset_region_on_tool_bodies_carries_its_faces_by_position()
    {
        var o = Op(Script().Tsv, "OFFSET_REGION", "OFFSET_REGION(275)");
        Assert.Equal(6 + 2 * 14, o.Length);
        Assert.Equal(new[] { "1", "False", "Automatic", "True" }, o[2..6]);
        Assert.Equal("EXTRUDE(272)", o[6]);       // a tool body of SUBTRACT(276), imported as a tool seed
        Assert.Equal("22", o[7]);                 // planar
        Assert.Equal("EXTRUDE(272)1", o[20]);
        Assert.Equal(-143.92954891668307, double.Parse(o[15], System.Globalization.CultureInfo.InvariantCulture), 9);   // point y
    }

    [Fact]
    public void Resize_face_keeps_the_diameter_formula_and_every_face()
    {
        var tsv = Script().Tsv;
        var r = Op(tsv, "RESIZE_FACE", "Resize Face(407)");
        Assert.Equal("25.4", r[2]);
        Assert.Equal("0", r[3]);
        Assert.Equal(5 + 4 * 14, r.Length);
        Assert.All(new[] { 5, 19, 33, 47 }, k => Assert.Equal("EXTRUDE(406)", r[k]));
        Assert.Equal(5, tsv.Split('\n').Count(l => l.StartsWith("RESIZE_FACE\t")));
        Assert.Equal(3, tsv.Split('\n').Count(l => l.StartsWith("OFFSET_REGION\t")));
    }

    [Fact]
    public void Edge_draft_writes_one_line_per_edge_set()
    {
        var d = Op(Script().Tsv, "DRAFT", "DRAFT(404)");
        Assert.Equal(17 + 9, d.Length);
        Assert.Equal(new[] { "EXTRUDE(375)", "Edge", "Isocline", "StationaryFace" }, d[2..6]);
        Assert.Equal(new[] { "0", "0", "1" }, d[6..9]);
        Assert.Equal(new[] { "False", "True", "False", "5", "False" }, d[12..17]);
    }

    [Fact]
    public void Face_relation_recognition_drops_the_group()
    {
        var f = Features();
        Ref(f, "Resize Face(476)")["detail"]!["recognition"]!["coaxial"] = true;
        var g = Script(f).Groups.Single(x => x.BodyJid == "Geometry Instance(459:1A:1A)");
        Assert.False(g.Scripted);
        Assert.Contains("Resize Face(476): face relation 'coaxial' is on", g.Reason);
    }

    [Fact]
    public void Face_on_an_unknown_body_or_a_datum_drops_the_group()
    {
        var f = Features();
        Ref(f, "OFFSET_REGION(409)")["detail"]!["faces"]!.AsArray()[1]!["body"] = "SOMETHING ELSE";
        var g = Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(406)");
        Assert.False(g.Scripted);
        Assert.Contains("face on a body the replay does not have (SOMETHING ELSE)", g.Reason);

        f = Features();
        Ref(f, "Resize Face(384)")["detail"]!["faces"]!.AsArray()[0] = new JsonObject { ["class"] = "DatumPlane" };
        g = Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(375)");
        Assert.False(g.Scripted);
        Assert.Contains("reference DatumPlane is not a face", g.Reason);
    }

    [Fact]
    public void Face_draft_and_two_sided_draft_are_not_scripted()
    {
        var f = Features();
        Ref(f, "DRAFT(404)")["detail"]!["type"] = "Face";
        Assert.Contains("draft type Face not supported", Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(375)").Reason);
        f = Features();
        Ref(f, "DRAFT(404)")["detail"]!["bothSides"] = true;
        Assert.Contains("two-sided draft not supported", Script(f).Groups.Single(x => x.BodyJid == "EXTRUDE(375)").Reason);
    }
}
