using NxRecovery.Contracts;
using NxRecovery.Core;

namespace NxRecovery.Tests;

/// <summary>
/// The C# comparators, run on real NX outputs from Phase 1, must reach the same results as the
/// Phase 1 PowerShell comparators (which were checked by hand), and must fail when data is wrong.
/// </summary>
public class ComparisonTests
{
    static string Fx(params string[] p) => Path.Combine(new[] { AppContext.BaseDirectory, "Fixtures" }.Concat(p).ToArray());
    static readonly Tolerances Tol = new();

    static PartSnapshot RealSource => PartSnapshot.Load(Fx("real", "inspection.json"));
    static PartSnapshot RealRecovered => PartSnapshot.Load(Fx("real", "recovered_verify.json"));
    static PartSnapshot RealReference => PartSnapshot.Load(Fx("real", "reference_nx10_open.json"));
    static PartSnapshot SynSource => PartSnapshot.Load(Fx("synthetic", "inspection.json"));
    static PartSnapshot SynRecovered => PartSnapshot.Load(Fx("synthetic", "recovered_verify.json"));

    [Fact]
    public void Snapshot_parses_all_three_json_shapes()
    {
        Assert.Equal("inspection", RealSource.Kind);
        Assert.Equal(40, RealSource.Bodies.Count);
        Assert.Equal(16, RealSource.LiveBodies.Count());
        Assert.Equal(8, RealSource.Curves.Count);
        Assert.Equal(256, RealSource.Layers!.States.Count);
        Assert.Equal(6, RealSource.Layers.Categories.Count);
        Assert.Equal("verify", RealRecovered.Kind);
        Assert.Equal(16, RealRecovered.LiveBodies.Count());
        Assert.Equal("verify", RealReference.Kind);
        Assert.Equal(16, RealReference.LiveBodies.Count());   // the true NX 10 original also has 24 non-live bodies
        Assert.Equal(40, RealReference.Bodies.Count);
    }

    [Fact]
    public void Failed_nx10_open_of_nx12_file_is_recognised()
    {
        var s = PartSnapshot.Load(Fx("real", "nx10_open_nx12saved_failed.json"));
        Assert.Equal("failed", s.Status);
        Assert.Empty(s.Bodies);
        Assert.Equal(640150, PartSnapshot.Int(s.Raw!["errorCode"]));
    }

    [Fact]
    public void Real_geometry_passes_against_nx12_source_like_phase1()
    {
        var g = GeometryComparer.Compare(RealSource, RealRecovered, Tol, "nx12");
        Assert.True(g.Summary.Pass, string.Join("\n", g.Summary.Failures));
        Assert.Equal(16, g.Summary.SourceBodies);
        Assert.Equal(16, g.Summary.RecoveredBodies);
        Assert.Equal(24, g.Summary.ExcludedNonLiveSource);
        Assert.All(g.Pairs, p => Assert.True(p.Pass));
        // Phase 1 PowerShell totals
        Assert.Equal(31193405.370835572, g.Summary.SourceVolumeMm3, 6);
        Assert.Equal(31193405.370810442, g.Summary.RecoveredVolumeMm3, 6);
        Assert.Equal(3758210.7906875424, g.Summary.SourceAreaMm2, 6);
        Assert.True(g.Summary.MaxRelVolumeDiff < 1e-9);
        Assert.True(g.Summary.MaxBboxDiffMm < 1e-6);
    }

    [Fact]
    public void Real_geometry_passes_against_true_nx10_original()
    {
        var g = GeometryComparer.Compare(RealReference, RealRecovered, Tol, "nx10 original");
        Assert.True(g.Summary.Pass, string.Join("\n", g.Summary.Failures));
        Assert.Equal(16, g.Summary.SourceBodies);
        Assert.Equal(31193405.370835576, g.Summary.SourceVolumeMm3, 6);
    }

    [Fact]
    public void Body_matching_does_not_depend_on_order()
    {
        var shuffled = RealRecovered with { Bodies = RealRecovered.Bodies.Reverse().ToList() };
        var g = GeometryComparer.Compare(RealSource, shuffled, Tol, "nx12");
        Assert.True(g.Summary.Pass);
    }

    [Fact]
    public void Geometry_fails_when_a_body_is_missing()
    {
        var fewer = RealRecovered with { Bodies = RealRecovered.Bodies.Skip(1).ToList() };
        var g = GeometryComparer.Compare(RealSource, fewer, Tol, "nx12");
        Assert.False(g.Summary.Pass);
        Assert.Contains(g.Summary.Failures, f => f.Contains("body count 16 -> 15"));
    }

    [Fact]
    public void Geometry_fails_on_volume_change_beyond_tolerance()
    {
        var b = RealRecovered.Bodies.ToList();
        int k = b.FindIndex(x => x.Live);
        b[k] = b[k] with { VolumeMm3 = b[k].VolumeMm3 * (1 + 1e-5) };
        var g = GeometryComparer.Compare(RealSource, RealRecovered with { Bodies = b }, Tol, "nx12");
        Assert.False(g.Summary.Pass);
        Assert.Contains(g.Summary.Failures, f => f.Contains("volume rel diff"));
    }

    [Fact]
    public void Geometry_fails_on_small_bbox_shift_beyond_tolerance()
    {
        var b = RealRecovered.Bodies.ToList();
        int k = b.FindIndex(x => x.Live);
        var bb = (double[])b[k].BboxMm!.Clone(); bb[0] += 0.001; bb[3] += 0.001;   // 1 micron
        b[k] = b[k] with { BboxMm = bb };
        var g = GeometryComparer.Compare(RealSource, RealRecovered with { Bodies = b }, Tol, "nx12");
        Assert.False(g.Summary.Pass);
    }

    [Fact]
    public void Real_properties_pass_like_phase1()
    {
        var g = GeometryComparer.Compare(RealSource, RealRecovered, Tol, "nx12");
        var p = PropertyComparer.Compare(RealSource, RealRecovered, g, Tol);
        Assert.True(p.Summary.Pass, string.Join("\n", p.Summary.Issues));
        Assert.Equal(16, p.Summary.BodiesPass);
        Assert.Equal(8, p.Summary.CurvesPass);
        Assert.Equal(0, p.Summary.CurvesExtra);
        Assert.Equal(0, p.Summary.LayerStateMismatches);
        Assert.True(p.Summary.WorkLayerMatch);
        Assert.Empty(p.Summary.RenamedAttributes);
    }

    [Fact]
    public void Synthetic_properties_pass_with_material_alias_listed()
    {
        var g = GeometryComparer.Compare(SynSource, SynRecovered, Tol, "nx12");
        Assert.True(g.Summary.Pass);
        var p = PropertyComparer.Compare(SynSource, SynRecovered, g, Tol);
        Assert.True(p.Summary.Pass, string.Join("\n", p.Summary.Issues));
        Assert.Equal(3, p.Summary.CurvesPass);
        Assert.Single(p.Summary.RenamedAttributes);
        Assert.StartsWith("MATERIAL[0] -> NX_Material[0]", p.Summary.RenamedAttributes[0]);
    }

    [Fact]
    public void Properties_fail_on_changed_layer_and_colour()
    {
        var source = RealSource; var recovered = RealRecovered;   // load once: records are compared by reference below
        var g = GeometryComparer.Compare(source, recovered, Tol, "nx12");
        var target = g.Pairs[0].Recovered!;
        var bodies = recovered.Bodies.Select(b => ReferenceEquals(b, target) ? b with { Layer = b.Layer + 1, Color = b.Color + 1 } : b).ToList();
        Assert.Equal(1, bodies.Count(b => !recovered.Bodies.Contains(b)));
        var rec = recovered with { Bodies = bodies };
        var g2 = GeometryComparer.Compare(source, rec, Tol, "nx12");
        Assert.True(g2.Summary.Pass);   // geometry unaffected
        var p = PropertyComparer.Compare(source, rec, g2, Tol);
        Assert.False(p.Summary.Pass);
        Assert.Contains(p.Summary.Issues, i => i.Contains("layer"));
        Assert.Contains(p.Summary.Issues, i => i.Contains("color"));
    }

    [Fact]
    public void Material_alias_is_rejected_when_the_value_differs()
    {
        var src = new List<AttrRecord> { new("MATERIAL", "", "String", "Steel", "", false, 0, false, false) };
        var rec = new List<AttrRecord> { new("NX_Material", "", "String", "Aluminium", "", false, 0, true, false) };
        var renamed = new List<string>();
        var d = PropertyComparer.DiffAttrs(src, rec, renamed);
        Assert.Empty(renamed);
        Assert.Contains("attribute MATERIAL[0] missing", d);
    }

    [Fact]
    public void Attributes_detect_change_missing_and_extra()
    {
        var src = new List<AttrRecord> { new("A", "", "String", "1", "", false, 0, false, false), new("B", "", "Real", "2.5", "", false, 0, false, false) };
        var rec = new List<AttrRecord> { new("A", "", "String", "x", "", false, 0, false, false), new("C", "", "Integer", "3", "", false, 0, false, false) };
        var d = PropertyComparer.DiffAttrs(src, rec, new List<string>());
        Assert.Contains(d, x => x.StartsWith("attribute A[0] changed"));
        Assert.Contains("attribute B[0] missing", d);
        Assert.Contains("attribute C[0] extra", d);
    }

    [Fact]
    public void System_and_inherited_attributes_are_not_compared()
    {
        var src = new List<AttrRecord> { new("NX_X", "", "String", "1", "", false, 0, true, false), new("P", "", "String", "1", "", false, 0, false, true) };
        Assert.Empty(PropertyComparer.DiffAttrs(src, new List<AttrRecord>(), new List<string>()));
    }
}
