using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

/// <summary>
/// Phase 6 control measurement. A body can fail acceptance on volume or area alone because NX measures a body inside
/// its own part slightly differently from the same body after a Parasolid transfer, even NX 10's own transfer of the
/// original body (DABO, 2026-12-06: 1.26e-5 in volume, every face identical). Such a body is measured once more: the body
/// of the original NX 10 part and the recovered body, each exported by NX 10 from its own part and imported into one empty
/// part. It passes only if both then agree within the normal tolerances and have the same faces, edges and face types.
/// The control needs the original NX 10 file: without it, or for any other kind of failure, the strict result stands.
/// A job passed this way is "recovered with warnings", and the report says which bodies and gives both measurements.
/// </summary>
public sealed partial class RecoveryPipeline
{
    async Task<(StepStatus, string)> ControlMeasure(Ctx c, CancellationToken ct)
    {
        var tol = c.Spec.Tolerances;
        if (c.Geometry.Count == 0) return (StepStatus.Skipped, "geometry was not compared");
        if (c.Geometry.All(g => g.Summary.Pass)) return (StepStatus.Skipped, "not needed: geometry passed");
        if (!c.Geometry.All(g => g.Summary.Pass || GeometryComparer.OnlyMeasureFailures(g, tol)))
            return (StepStatus.Skipped, "not applicable: the geometry fails on more than volume or area");
        int refAt = c.Geometry.FindIndex(g => g.Summary.Against.StartsWith("NX 10 reference", StringComparison.Ordinal));
        if (refAt < 0 || c.ReferenceCopy is null)
            return (StepStatus.Skipped, "not possible: no original NX 10 file was given, and the control measurement needs its body");

        var failing = c.Geometry.SelectMany(g => g.Pairs).Where(p => GeometryComparer.FailsOnMeasureOnly(p, tol)).ToList();
        var lines = new List<string>();
        var jobs = new List<(BodyPair Ref, string Failure)>();
        foreach (var idx in failing.Select(p => p.Recovered!.Index).Distinct())
        {
            var rp = c.Geometry[refAt].Pairs.FirstOrDefault(p => p.Recovered?.Index == idx);
            if (rp is null || rp.Source.BboxMm is null || rp.Recovered!.BboxMm is null)
                return (StepStatus.Warning, $"recovered body #{idx} has no original NX 10 body to compare with; the failure stands");
            string why = string.Join("; ", failing.Where(p => p.Recovered!.Index == idx).Select(p => p.Reason).Distinct());
            jobs.Add((rp, why));
            lines.Add(string.Join('\t', idx.ToString(Inv), rp.Source.Index.ToString(Inv), Box(rp.Source.BboxMm), Box(rp.Recovered.BboxMm)));
        }

        string dir = Directory.CreateDirectory(Path.Combine(c.Spec.JobDirectory, "control")).FullName;
        string tsv = Path.Combine(dir, "requests.tsv");
        await File.WriteAllTextAsync(tsv, string.Join("\n", lines) + "\n", new UTF8Encoding(false), ct);
        string refWork = WorkCopy(c, c.ReferenceCopy, Path.Combine(dir, "work", "reference_nx10_work.prt"));
        string outSha = FileIntegrity.Sha256(c.Result.OutputPart!);
        string recWork = Path.Combine(dir, "work", "recovered_work.prt");
        File.Copy(c.Result.OutputPart!, recWork);
        File.SetAttributes(recWork, File.GetAttributes(recWork) & ~FileAttributes.ReadOnly);
        if (FileIntegrity.Sha256(recWork) != outSha) throw new IOException("working copy of the recovered part does not match it");
        c.Log.Info("ControlMeasure", "working copies made", new Dictionary<string, object?> { ["reference"] = refWork, ["recovered"] = recWork, ["bodies"] = jobs.Count });

        string json = Path.Combine(dir, "control.json");
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10ControlMeasure.cs", new[] { refWork, recWork, tsv, dir }, dir, json, _settings.VerifyTimeoutSec * 2, "ControlMeasure", ct);
        ReleaseWorkCopy(c, refWork, c.Reference!.Sha256);
        ReleaseWorkCopy(c, recWork, outSha);
        if (FileIntegrity.Sha256(c.Result.OutputPart!) != outSha) return (StepStatus.Warning, "the recovered part changed during the control measurement; the failure stands");
        if (!r.ResultJsonWritten) return (StepStatus.Warning, "NX 10 produced no control measurement; the failure stands. " + AdapterProblem(r));
        var n = JsonNode.Parse(await File.ReadAllTextAsync(json, ct))!;

        var results = Evaluate(n, jobs, tol);
        c.Result.ControlMeasurements.AddRange(results);
        ContractJson.Write(Path.Combine(dir, "control_measurements.json"), results);
        if (PartSnapshot.Str(n["status"]) != "ok")
            return (StepStatus.Warning, "the NX 10 control measurement did not finish (" + PartSnapshot.Str(n["status"]) + "); the failure stands. " + PartSnapshot.Str(n["error"]).Split('\n')[0]);

        // apply to every comparison; the direct comparison files stay as they were, the result is written next to them
        string[] names = { "geometry_vs_nx12_source", "geometry_vs_nx10_reference" };
        for (int i = 0; i < c.Geometry.Count; i++)
        {
            var g = GeometryComparer.ApplyControl(c.Geometry[i], b => results.FirstOrDefault(m => m.RecoveredIndex == b.Index), tol);
            if (ReferenceEquals(g, c.Geometry[i])) continue;
            c.Geometry[i] = g; c.Result.Geometry[i] = g.Summary;
            ContractJson.Write(Path.Combine(c.Spec.JobDirectory, "compare", (i < names.Length ? names[i] : "geometry_" + i) + "_after_control.json"), g);
        }
        foreach (var m in results)
            c.Result.Warnings.Add($"Body #{m.RecoveredIndex} ({m.DirectFailure} in the direct comparison) " +
                                  (m.Pass ? "passed only on the control measurement: " : "did not pass the control measurement: ") + m.Note);

        int ok = results.Count(m => m.Pass);
        bool pass = c.Geometry.All(g => g.Summary.Pass);
        return (ok == results.Count && pass ? StepStatus.Succeeded : StepStatus.Warning,
                $"{ok} of {results.Count} bodies agree with the original NX 10 body after the same NX 10 transfer; geometry {(pass ? "now passes" : "still fails")}");
    }

    /// <summary>Reads Nx10ControlMeasure's control.json into one result per body (public for tests).</summary>
    internal static List<ControlMeasurement> Evaluate(JsonNode n, IReadOnlyList<(BodyPair Ref, string Failure)> jobs, Tolerances tol)
    {
        var list = new List<ControlMeasurement>();
        var bodies = (n["bodies"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new();
        foreach (var (rp, failure) in jobs)
        {
            int idx = rp.Recovered!.Index;
            var b = bodies.FirstOrDefault(x => PartSnapshot.Int(x["recoveredIndex"]) == idx);
            JsonNode? o = b?["original"], v = b?["recovered"];
            var problems = new List<string>();
            foreach (var (side, ex) in new[] { ("original", b?["referenceExport"]), ("recovered", b?["recoveredExport"]) })
                if (PartSnapshot.Bool(ex?["ok"]) != true) problems.Add($"{side} body not exported: {(ex is null ? "no result" : PartSnapshot.Str(ex["error"]))}");
            foreach (var (side, x) in new[] { ("original", o), ("recovered", v) })
                if (x is not JsonObject) { if (problems.Count == 0) problems.Add($"{side} body not measured"); }
                else if (PartSnapshot.Str(x["error"]) is { Length: > 0 } e) problems.Add($"{side} body: {e}");

            double? ov = PartSnapshot.Num(o?["volume_mm3"]), vv = PartSnapshot.Num(v?["volume_mm3"]);
            double? oa = PartSnapshot.Num(o?["area_mm2"]), va = PartSnapshot.Num(v?["area_mm2"]);
            int? of = PartSnapshot.Int(o?["faces"]), vf = PartSnapshot.Int(v?["faces"]), oe = PartSnapshot.Int(o?["edges"]), ve = PartSnapshot.Int(v?["edges"]);
            bool sameTypes = o?["faceTypes"] is JsonObject ot && v?["faceTypes"] is JsonObject vt && ot.ToJsonString() == vt.ToJsonString();
            double? rv = GeometryComparer.Rel(ov, vv), ra = GeometryComparer.Rel(oa, va);
            if (problems.Count == 0)
            {
                if ((ov is null) != (vv is null)) problems.Add("volume measured on one side only");
                if (rv > tol.RelVolume) problems.Add($"volume still differs by {rv:G3} relative");
                if (ra is null) problems.Add("area not measured");
                else if (ra > tol.RelArea) problems.Add($"area still differs by {ra:G3} relative");
                if (of != vf || oe != ve) problems.Add($"faces/edges {of}/{oe} vs {vf}/{ve}");
                if (!sameTypes) problems.Add("face types differ");
            }
            bool pass = problems.Count == 0;
            string note = pass
                ? $"original NX 10 body {Label(rp.Source)} and the recovered body, both exported by NX 10 and imported into one empty part, " +
                  $"measure volume {F(ov)} and {F(vv)} mm³ (rel {G(rv)}), area rel {G(ra)}; both have {of} faces and {oe} edges of the same types"
                : string.Join("; ", problems);
            list.Add(new ControlMeasurement
            {
                RecoveredIndex = idx, ReferenceIndex = rp.Source.Index, ReferenceBody = Label(rp.Source), DirectFailure = failure,
                ReferenceInPartVolumeMm3 = rp.Source.VolumeMm3, RecoveredInPartVolumeMm3 = rp.Recovered.VolumeMm3,
                ReferenceVolumeMm3 = ov, RecoveredVolumeMm3 = vv, ReferenceAreaMm2 = oa, RecoveredAreaMm2 = va,
                ReferenceFaces = of, RecoveredFaces = vf, ReferenceEdges = oe, RecoveredEdges = ve, SameFaceTypes = sameTypes,
                RelVolume = rv, RelArea = ra, Pass = pass, Note = note
            });
        }
        return list;
    }

    /// <summary>
    /// For the hybrid comparison: a hybrid body that measures exactly like a recovered body which passed the control
    /// measurement (volume, area and bounding box, to rounding) is the same imported body, so the control applies to it.
    /// A body with re-created features measures differently and gets no control.
    /// </summary>
    ControlMeasurement? ControlForHybridBody(Ctx c, BodyRecord hb)
    {
        foreach (var m in c.Result.ControlMeasurements.Where(m => m.Pass))
        {
            var pb = c.RecoveredSnap?.Bodies.FirstOrDefault(x => x.Index == m.RecoveredIndex);
            if (pb?.BboxMm is not { } pbb || hb.BboxMm is not { } hbb) continue;
            bool same = (GeometryComparer.Rel(pb.VolumeMm3, hb.VolumeMm3) ?? (pb.VolumeMm3 is null && hb.VolumeMm3 is null ? 0 : 1)) <= 1e-12
                        && (GeometryComparer.Rel(pb.AreaMm2, hb.AreaMm2) ?? 1) <= 1e-12
                        && Enumerable.Range(0, 6).All(k => Math.Abs(pbb[k] - hbb[k]) <= 1e-9);
            if (same) return m with { Note = m.Note + $"; this hybrid body measures exactly like recovered body #{m.RecoveredIndex}" };
        }
        return null;
    }

    static string Label(BodyRecord b) => b.JournalId.Length > 0 ? $"{b.JournalId} #{b.Index}" : $"#{b.Index}";
    static string Box(double[] b) => string.Join(",", b.Select(x => x.ToString("R", Inv)));
    static string F(double? v) => v is { } d ? d.ToString("F4", Inv) : "-";
    static string G(double? v) => v is { } d ? d.ToString("G3", Inv) : "-";
}
