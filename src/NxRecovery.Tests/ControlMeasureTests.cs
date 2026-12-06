using System.Text.Json.Nodes;
using NxRecovery.Contracts;
using NxRecovery.Core;

namespace NxRecovery.Tests;

/// <summary>Phase 6 control measurement: which failures it may decide, and how NX 10's control.json is judged.
/// The numbers are DABO body 2's (2026-12-06).</summary>
public class ControlMeasureTests
{
    static readonly Tolerances Tol = new();
    static readonly double[] Box = { -119.416, -119.416, -88.55, 119.416, 119.416, 0 };

    static BodyRecord B(int i, double vol, double area, double[]? box = null, bool solid = true) => new()
    {
        Index = i, JournalId = "UNPARAMETERIZED_FEATURE(" + i + ")", Live = true, Solid = solid, Sheet = !solid,
        VolumeMm3 = solid ? vol : null, AreaMm2 = area, BboxMm = box ?? Box
    };

    static PartSnapshot Snap(params BodyRecord[] b) => new() { Kind = "verify", Status = "ok", Bodies = b };

    // body 2 of DABO: in-part 108698.5378 (original) vs 108697.1665 (recovered); body 1 identical
    static GeometryComparison Dabo(double recoveredVol = 108697.16649557, double[]? recBox = null) => GeometryComparer.Compare(
        Snap(B(1, 1000, 600, new double[] { 0, 0, 0, 10, 10, 10 }), B(2, 108698.53779, 187086.4579)),
        Snap(B(1, 1000, 600, new double[] { 0, 0, 0, 10, 10, 10 }), B(2, recoveredVol, 187086.4579, recBox)), Tol, "NX 10 reference");

    static ControlMeasurement Passing(int rec = 2) => new() { RecoveredIndex = rec, Pass = true, Note = "both 108697.1665 mm³" };

    [Fact]
    public void A_volume_only_failure_passes_with_a_passing_control_and_is_listed()
    {
        var g = Dabo();
        Assert.False(g.Summary.Pass);
        Assert.True(GeometryComparer.OnlyMeasureFailures(g, Tol));
        var a = GeometryComparer.ApplyControl(g, b => b.Index == 2 ? Passing() : null, Tol);
        Assert.True(a.Summary.Pass);
        Assert.Single(a.Summary.PassedOnControl);
        Assert.Contains("volume rel diff 1.26E-05 directly", a.Summary.PassedOnControl[0]);
        Assert.Equal(g.Summary.MaxRelVolumeDiff, a.Summary.MaxRelVolumeDiff);   // the direct difference is still reported
        Assert.StartsWith("passed on the control measurement", a.Pairs.Single(p => p.Source.Index == 2).Reason);
    }

    [Fact]
    public void A_failing_or_missing_control_changes_nothing()
    {
        var g = Dabo();
        Assert.Same(g, GeometryComparer.ApplyControl(g, _ => null, Tol));
        Assert.Same(g, GeometryComparer.ApplyControl(g, _ => Passing() with { Pass = false }, Tol));
    }

    [Fact]
    public void Other_failures_are_never_decided_by_a_control()
    {
        // bounding box off by 0.01 mm as well: not a measuring difference
        var g = Dabo(recBox: new[] { -119.426, -119.416, -88.55, 119.416, 119.416, 0 });
        Assert.False(GeometryComparer.OnlyMeasureFailures(g, Tol));
        Assert.Same(g, GeometryComparer.ApplyControl(g, _ => Passing(), Tol));

        // a missing body
        var missing = GeometryComparer.Compare(Snap(B(1, 10, 10), B(2, 20, 20, new double[] { 5, 5, 5, 9, 9, 9 })), Snap(B(1, 10.1, 10)), Tol, "x");
        Assert.False(GeometryComparer.OnlyMeasureFailures(missing, Tol));
        Assert.False(GeometryComparer.ApplyControl(missing, _ => Passing(1), Tol).Summary.Pass);
    }

    static JsonNode Json(double origVol, double recVol, int recFaces = 1858, string recTypes = "{\"23\": 1360, \"43\": 498}", string? recExportError = null) => JsonNode.Parse("""
        {"journal": "Nx10ControlMeasure 1.0", "bodies": [{"recoveredIndex": 2, "referenceIndex": 2,
          "referenceExport": {"ok": true}, "recoveredExport": RECEXPORT,
          "original": {"solid": true, "volume_mm3": ORIGVOL, "area_mm2": 187086.45785304, "faces": 1858, "edges": 3775, "faceTypes": {"23": 1360, "43": 498}},
          "recovered": {"solid": true, "volume_mm3": RECVOL, "area_mm2": 187086.45785304, "faces": RECFACES, "edges": 3775, "faceTypes": RECTYPES}}],
         "status": "ok"}
        """.Replace("RECEXPORT", recExportError is null ? "{\"ok\": true}" : "{\"ok\": false, \"error\": \"" + recExportError + "\"}")
           .Replace("ORIGVOL", origVol.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
           .Replace("RECVOL", recVol.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
           .Replace("RECFACES", recFaces.ToString()).Replace("RECTYPES", recTypes))!;

    static IReadOnlyList<(BodyPair, string)> Jobs() => new[] { (Dabo().Pairs.Single(p => p.Source.Index == 2), "volume rel diff 1.26E-05") };

    [Fact]
    public void Control_json_with_identical_bodies_passes()
    {
        var m = RecoveryPipeline.Evaluate(Json(108697.16649557, 108697.16649557), Jobs(), Tol).Single();
        Assert.True(m.Pass, m.Note);
        Assert.Equal(108698.53779, m.ReferenceInPartVolumeMm3);
        Assert.Equal(0, m.RelVolume);
        Assert.Contains("1858 faces and 3775 edges", m.Note);
        Assert.Contains("original NX 10 body UNPARAMETERIZED_FEATURE(2) #2 and", m.Note);
        var unnamed = (Jobs()[0].Item1 with { Source = Jobs()[0].Item1.Source with { JournalId = "" } }, "x");
        var u = RecoveryPipeline.Evaluate(Json(1, 1), new[] { unnamed }, Tol).Single();
        Assert.Equal("#2", u.ReferenceBody);
        Assert.Contains("original NX 10 body #2 and", u.Note);   // NX 10 verify snapshots have no feature names
    }

    [Fact]
    public void Control_json_fails_on_volume_topology_types_or_a_missing_export()
    {
        Assert.Contains("volume still differs", RecoveryPipeline.Evaluate(Json(108698.5, 108697.1), Jobs(), Tol).Single().Note);
        Assert.Contains("faces/edges", RecoveryPipeline.Evaluate(Json(1, 1, recFaces: 1857), Jobs(), Tol).Single().Note);
        Assert.Contains("face types differ", RecoveryPipeline.Evaluate(Json(1, 1, recTypes: "{\"23\": 1361, \"43\": 497}"), Jobs(), Tol).Single().Note);
        var e = RecoveryPipeline.Evaluate(Json(1, 1, recExportError: "bounding box differs"), Jobs(), Tol).Single();
        Assert.False(e.Pass);
        Assert.Contains("recovered body not exported: bounding box differs", e.Note);
        Assert.False(RecoveryPipeline.Evaluate(JsonNode.Parse("{\"bodies\": [], \"status\": \"error\"}")!, Jobs(), Tol).Single().Pass);
    }
}
