using System.Text.Json.Nodes;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

// Phase 4: seeded tail replay into a second, hybrid NX 10 part. These steps run only after the primary (geometry) part
// has passed; any problem in them is a warning that leaves the primary part and the verdict untouched. The hybrid part
// is copied to output/ only if it passes the same geometry and property comparison as the primary part.
public sealed partial class RecoveryPipeline
{
    static readonly string[] ReplayFeatureTypes = { "EXTRUDE", "BLEND", "CHAMFER", "UNITE", "SUBTRACT", "INTERSECT", "OFFSET_REGION", "Resize Face", "DRAFT" };

    async Task HybridSteps(Ctx c, CancellationToken ct)
    {
        var hybrid = new[] { StepName.FeatureExtract, StepName.HybridRebuild, StepName.HybridVerify, StepName.HybridCompare };
        void SkipAll(string why) { foreach (var s in hybrid) Skip(c, s, why); }
        if (!_settings.HybridReplay) { SkipAll("disabled in settings"); return; }
        if (!(c.Geometry.Count > 0 && c.Geometry.All(g => g.Summary.Pass))) { SkipAll("the primary geometry part did not pass"); return; }

        var h = c.Result.Hybrid = new HybridResult
        {
            Status = "attempted",
            SourceFeatures = PartSnapshot.Int(c.Inspection?["features"]?["featureCount"]) ?? 0,
            LiveBodies = c.SourceSnap!.LiveBodies.Count()
        };
        await Soft(c, StepName.FeatureExtract, () => FeatureExtract(c, ct));
        if (c.Script is { ScriptedGroups: > 0 }) await Soft(c, StepName.HybridRebuild, () => HybridRebuild(c, ct));
        else Skip(c, StepName.HybridRebuild, "no body has features the replay can re-create");
        if (c.HybridDraft is not null) await Soft(c, StepName.HybridVerify, () => HybridVerify(c, ct));
        else Skip(c, StepName.HybridVerify, "no hybrid part");
        if (c.HybridSnap is not null) await Soft(c, StepName.HybridCompare, () => Task.FromResult(HybridCompare(c)));
        else Skip(c, StepName.HybridCompare, "no hybrid part was verified");

        if (!h.Accepted && h.Status == "attempted")
            h.Status = "not produced: " + string.Join("; ", c.Result.Steps.Where(s => hybrid.Contains(s.Name) && s.Status is StepStatus.Warning or StepStatus.Skipped)
                                                                   .Select(s => $"{s.Name}: {s.Message}").Take(2));
    }

    /// <summary>Runs a hybrid step; a failure or exception becomes a warning (the primary part is unaffected).</summary>
    Task Soft(Ctx c, StepName name, Func<Task<(StepStatus, string)>> body) => Step(c, name, async () =>
    {
        try
        {
            var (s, m) = await body();
            return (s == StepStatus.Failed ? StepStatus.Warning : s, m);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            c.Log.Error(name.ToString(), ex.ToString());
            return (StepStatus.Warning, $"{ex.Message} (hybrid step only; the primary part is unaffected)");
        }
    });

    async Task<(StepStatus, string)> FeatureExtract(Ctx c, CancellationToken ct)
    {
        var h = c.Result.Hybrid!;
        var tails = ReplayPlanner.PlanTails(c.Inspection!);
        foreach (var t in tails) h.Groups.Add(new HybridGroup { SourceBody = t.BodyJid, Features = t.Tail.ToList(), Reason = "planned" });
        if (tails.Count == 0) return (StepStatus.Skipped, "no live body ends in features the replay supports (" + string.Join(", ", ReplayPlanner.SupportedTypes) + ")");

        string dir = Directory.CreateDirectory(Path.Combine(c.Spec.JobDirectory, "features")).FullName;
        string plan = Path.Combine(dir, "plan.tsv");
        await File.WriteAllTextAsync(plan, ReplayPlanner.ExtractorPlan(tails), ct);
        string work = WorkCopy(c, c.InputCopy!, Path.Combine(dir, "work", "source_nx12.prt"));
        string h0 = FileIntegrity.Sha256(work);
        string json = Path.Combine(dir, "features.json");
        var r = await Run(c, NxVersion.Nx12, "nx12", "Nx12Features.cs", new[] { work, dir, plan }, dir, json, _settings.InspectTimeoutSec, "FeatureExtract", ct);
        bool same = ReleaseWorkCopy(c, work, h0);
        c.Log.Info("FeatureExtract", "working copy unchanged by NX 12: " + same);
        if (!r.ResultJsonWritten) return (StepStatus.Warning, "the NX 12 feature extractor produced no features.json. " + AdapterProblem(r));
        var feats = JsonNode.Parse(await File.ReadAllTextAsync(json, ct))!;
        if (PartSnapshot.Str(feats["status"]) != "ok") return (StepStatus.Warning, "NX 12 feature extraction failed: " + PartSnapshot.Str(feats["error"]));

        var script = ReplayPlanner.WriteScript(tails, feats, c.Inspection!, await File.ReadAllTextAsync(c.Manifest!, ct));
        c.Script = script;
        c.ReplayFile = Path.Combine(dir, "replay.tsv");
        await File.WriteAllTextAsync(c.ReplayFile, script.Tsv, ct);
        ContractJson.Write(Path.Combine(dir, "replay_groups.json"), script.Groups);
        foreach (var d in script.Groups)
        {
            var g = h.Groups.First(x => x.SourceBody == d.BodyJid);
            g.Scripted = d.Scripted;
            g.Reason = d.Scripted ? "sent to NX 10" : "not sent: " + d.Reason;
        }
        var seeds = feats["seeds"] as JsonArray ?? new JsonArray();
        int seedsOk = seeds.Count(s => PartSnapshot.Bool(s?["ok"]) == true);
        string msg = $"{tails.Count} of {h.LiveBodies} live bodies end in supported features ({tails.Sum(t => t.Tail.Count)} features); seeds {seedsOk}/{seeds.Count}; " +
                     $"{script.ScriptedGroups} bodies ({script.ScriptedFeatures} features) scripted for NX 10";
        return (script.ScriptedGroups == tails.Count ? StepStatus.Succeeded : StepStatus.Warning, msg);
    }

    async Task<(StepStatus, string)> HybridRebuild(Ctx c, CancellationToken ct)
    {
        var h = c.Result.Hybrid!;
        string dir = Path.Combine(c.Spec.JobDirectory, "hybrid");
        string prt = Path.Combine(dir, Path.GetFileNameWithoutExtension(c.Spec.SourcePath) + "_NX10_hybrid.prt");
        if (File.Exists(prt)) return (StepStatus.Warning, "hybrid part already exists: " + prt);
        string json = Path.Combine(dir, "rebuild.json");
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10Rebuild.cs", new[] { c.Manifest!, prt, json, c.ReplayFile! }, dir, json, _settings.RebuildTimeoutSec, "HybridRebuild", ct);
        if (!r.ResultJsonWritten) return (StepStatus.Warning, "the NX 10 hybrid rebuild produced no rebuild.json. " + AdapterProblem(r));
        var n = JsonNode.Parse(await File.ReadAllTextAsync(json, ct))!;
        if (PartSnapshot.Str(n["status"]) != "ok" || !File.Exists(prt)) return (StepStatus.Warning, "NX 10 hybrid rebuild failed: " + PartSnapshot.Str(n["error"]));
        foreach (var g in (n["replay"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var hg = h.Groups.FirstOrDefault(x => x.SourceBody == PartSnapshot.Str(g["sourceBody"]));
            if (hg is null) continue;
            hg.Kept = PartSnapshot.Bool(g["kept"]) == true;
            hg.FeaturesCreated = hg.Kept ? PartSnapshot.Int(g["featuresCreated"]) ?? 0 : 0;
            hg.SketchesCreated = hg.Kept ? PartSnapshot.Int(g["sketchesCreated"]) ?? 0 : 0;
            hg.Reason = hg.Kept ? "re-created in NX 10 and matches the source body" : "NX 10 result not kept (" + PartSnapshot.Str(g["reason"]) + "): final geometry imported instead";
            c.Log.Info("HybridRebuild", $"{hg.SourceBody}: {hg.Reason}", new Dictionary<string, object?> { ["log"] = g["log"]?.ToJsonString() });
        }
        h.BodiesWithFeatures = h.Groups.Count(g => g.Kept);
        h.FeaturesRecreated = h.Groups.Sum(g => g.FeaturesCreated);
        h.SketchesCreated = h.Groups.Sum(g => g.SketchesCreated);
        int bReq = PartSnapshot.Int(n["bodies"]?["requested"]) ?? 0, bOk = PartSnapshot.Int(n["bodies"]?["imported"]) ?? 0;
        bool reopenFailed = PartSnapshot.Bool(n["reopen"]?["loadFailed"]) ?? true;
        c.HybridDraft = prt;
        c.Log.Info("HybridRebuild", "hybrid part written", new Dictionary<string, object?> { ["part"] = prt, ["sha256"] = FileIntegrity.Sha256(prt) });
        string msg = $"{h.BodiesWithFeatures}/{c.Script!.ScriptedGroups} bodies kept their re-created features ({h.FeaturesRecreated} features, {h.SketchesCreated} sketches); " +
                     $"bodies {bOk}/{bReq}; NX 10 reopen {(reopenFailed ? "FAILED" : "ok")}";
        if (reopenFailed || bOk < bReq) { c.HybridDraft = null; return (StepStatus.Warning, msg); }
        return (h.BodiesWithFeatures == c.Script.ScriptedGroups ? StepStatus.Succeeded : StepStatus.Warning, msg);
    }

    async Task<(StepStatus, string)> HybridVerify(Ctx c, CancellationToken ct)
    {
        string dir = Path.Combine(c.Spec.JobDirectory, "hybrid_verify");
        string json = Path.Combine(dir, "nx10_fresh_open.json");
        string h0 = FileIntegrity.Sha256(c.HybridDraft!);
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10Verify.cs", new[] { c.HybridDraft!, json }, dir, json, _settings.VerifyTimeoutSec, "HybridVerify", ct);
        if (FileIntegrity.Sha256(c.HybridDraft!) != h0) return (StepStatus.Warning, "the verification open changed the hybrid part");
        if (!r.ResultJsonWritten) return (StepStatus.Warning, "NX 10 verification of the hybrid part produced no result. " + AdapterProblem(r));
        var snap = PartSnapshot.Load(json);
        if (snap.Status != "ok" || PartSnapshot.Bool(snap.Raw?["opened"]) != true)
            return (StepStatus.Warning, "a fresh NX 10 process could not open or measure the hybrid part: " + PartSnapshot.Str(snap.Raw?["message"]) + PartSnapshot.Str(snap.Raw?["error"]));
        c.HybridSnap = snap;
        var h = c.Result.Hybrid!;
        if (snap.Raw?["features"]?["byType"] is JsonObject bt)
            foreach (var kv in bt) h.Nx10FeatureTypes[kv.Key] = PartSnapshot.Int(kv.Value) ?? 0;
        int problems = (snap.Raw?["features"]?["problems"] as JsonArray)?.Count ?? 0;
        int sketches = PartSnapshot.Int(snap.Raw?["sketches"]?["count"]) ?? 0;
        string msg = $"fresh NX 10 process opened it: {snap.LiveBodies.Count()} bodies, {PartSnapshot.Int(snap.Raw?["features"]?["count"]) ?? 0} features, {sketches} sketches" +
                     (problems > 0 ? $", {problems} feature problems" : "");
        return (problems > 0 ? StepStatus.Warning : StepStatus.Succeeded, msg);
    }

    (StepStatus, string) HybridCompare(Ctx c)
    {
        var h = c.Result.Hybrid!;
        string dir = Directory.CreateDirectory(Path.Combine(c.Spec.JobDirectory, "compare")).FullName;
        var g1 = GeometryComparer.ApplyControl(GeometryComparer.Compare(c.SourceSnap!, c.HybridSnap!, c.Spec.Tolerances, "NX 12 source (as read by NX 12)"),
                                               b => ControlForHybridBody(c, b), c.Spec.Tolerances);
        h.Geometry.Add(g1.Summary);
        ContractJson.Write(Path.Combine(dir, "hybrid_geometry_vs_nx12_source.json"), g1);
        bool pass = g1.Summary.Pass;
        if (c.ReferenceSnap is not null)
        {
            var g2 = GeometryComparer.ApplyControl(GeometryComparer.Compare(c.ReferenceSnap, c.HybridSnap!, c.Spec.Tolerances, "NX 10 reference (original NX 10 file, as read by NX 10)"),
                                                   b => ControlForHybridBody(c, b), c.Spec.Tolerances);
            h.Geometry.Add(g2.Summary);
            ContractJson.Write(Path.Combine(dir, "hybrid_geometry_vs_nx10_reference.json"), g2);
            pass &= g2.Summary.Pass;
        }
        var pc = PropertyComparer.Compare(c.SourceSnap!, c.HybridSnap!, g1, c.Spec.Tolerances);
        h.Properties = pc.Summary;
        ContractJson.Write(Path.Combine(dir, "hybrid_properties.json"), pc);
        pass &= pc.Summary.Pass;

        // the re-created features must be in the saved part as NX 10 reads it
        int inPart = ReplayFeatureTypes.Sum(t => h.Nx10FeatureTypes.GetValueOrDefault(t));
        bool featuresPresent = inPart >= h.FeaturesRecreated;
        string msg = $"geometry {(pass ? "PASS" : "FAIL")} ({string.Join("; ", h.Geometry.Select(g => $"{g.RecoveredBodies}/{g.SourceBodies} bodies vs {g.Against.Split(' ')[0]} {g.Against.Split(' ')[1]}"))}), " +
                     $"properties {(pc.Summary.Pass ? "PASS" : "differ")}; {inPart} replayable-type features in the saved part (expected at least {h.FeaturesRecreated})";
        if (!pass || !featuresPresent || h.BodiesWithFeatures == 0)
        {
            h.Status = "not accepted: " + msg;
            return (StepStatus.Warning, "hybrid part NOT accepted (kept in hybrid/ for diagnosis): " + msg);
        }
        string outDir = Directory.CreateDirectory(Path.Combine(c.Spec.JobDirectory, "output")).FullName;
        string dst = Path.Combine(outDir, Path.GetFileName(c.HybridDraft!));
        if (File.Exists(dst)) return (StepStatus.Warning, "output already exists: " + dst);
        string sha = FileIntegrity.Sha256(c.HybridDraft!);
        File.Copy(c.HybridDraft!, dst);
        if (FileIntegrity.Sha256(dst) != sha) return (StepStatus.Warning, "copy of the hybrid part to output/ does not match");
        h.Accepted = true;
        h.OutputPart = dst;
        h.Status = $"accepted: {h.BodiesWithFeatures} of {h.LiveBodies} live bodies carry {h.FeaturesRecreated} re-created NX 10 features";
        c.Log.Info("HybridCompare", "hybrid part accepted and copied to output", new Dictionary<string, object?> { ["output"] = dst, ["sha256"] = sha });
        return (StepStatus.Succeeded, "hybrid part accepted: " + msg);
    }
}
