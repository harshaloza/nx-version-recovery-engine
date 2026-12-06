using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

public sealed record RecoverySettings
{
    public string JobsRoot { get; init; } = DefaultJobsRoot;

    /// <summary>The project's jobs folder on the development PC; on any other PC, Documents\NxRecovery\jobs.
    /// Both the CLI (--jobs-root) and the desktop app (Jobs folder) can choose another.</summary>
    public static string DefaultJobsRoot => Directory.Exists(@"D:\NX CONVERTER\jobs")
        ? @"D:\NX CONVERTER\jobs"
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "NxRecovery", "jobs");
    public string? Nx10BaseOverride { get; init; }
    public string? Nx12BaseOverride { get; init; }
    /// <summary>Folder holding nx12\*.cs and nx10\*.cs (copied next to the executable at build time).</summary>
    public string JournalsRoot { get; init; } = Path.Combine(AppContext.BaseDirectory, "journals");
    public int InspectTimeoutSec { get; init; } = 2400;
    public int RebuildTimeoutSec { get; init; } = 2400;
    public int VerifyTimeoutSec { get; init; } = 1200;
    public Tolerances Tolerances { get; init; } = new();
    /// <summary>Run the NX 10 open test on the input first; if it opens, no recovery is attempted.</summary>
    public bool Precheck { get; init; } = true;
    /// <summary>Phase 4: after the geometry part passes, also try the hybrid part (seeded tail replay).</summary>
    public bool HybridReplay { get; init; } = true;
}

/// <summary>
/// One recovery job, end to end:
/// Intake (hash + verified read-only copy) -> NX 10 precheck -> NX 12 inspect + Parasolid v27 export
/// -> NX 10 rebuild + save -> NX 10 fresh-process verify -> optional NX 10 reference verify
/// -> geometry and property comparison -> [Phase 4: feature extraction -> hybrid rebuild -> verify -> compare]
/// -> original-file integrity -> report.
/// The original file is only ever opened for reading (hashing and one copy). Every NX process works
/// on its own copy inside the job folder. Nothing is deleted: failed attempts stay in the job folder.
/// </summary>
public sealed partial class RecoveryPipeline
{
    readonly RecoverySettings _settings;
    readonly IReadOnlyDictionary<NxVersion, NxInstallation> _nx;
    readonly JobStore? _store;
    readonly NxBatchRunner _runner = new();
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public event Action<StepRecord>? StepChanged;
    public event Action<LogEntry>? Logged;
    public event Action<JobSpec>? JobCreated;

    public RecoveryPipeline(RecoverySettings settings, IReadOnlyDictionary<NxVersion, NxInstallation> installations, JobStore? store)
    {
        _settings = settings; _nx = installations; _store = store;
    }

    public static string ToolVersion =>
        typeof(RecoveryPipeline).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0";

    sealed class Ctx
    {
        public required JobSpec Spec;
        public required JobResult Result;
        public required OperationLog Log;
        public FileFingerprint? Source, Reference;
        public string? InputCopy, ReferenceCopy;
        public JsonNode? Inspection;
        public PartSnapshot? SourceSnap, RecoveredSnap, ReferenceSnap;
        public string? Manifest;
        public readonly List<GeometryComparison> Geometry = new();
        public PropertyComparison? Properties;
        public ReplayScript? Script;
        public string? ReplayFile, HybridDraft;
        public PartSnapshot? HybridSnap;
        public readonly List<(string, string, string)> History = new();
        public readonly List<(string, string)> Content = new();
        public bool Stop;
    }

    public async Task<JobResult> RunAsync(string sourcePath, string? referencePath, CancellationToken ct = default)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        if (referencePath is { Length: > 0 }) referencePath = Path.GetFullPath(referencePath); else referencePath = null;
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("source part not found", sourcePath);
        if (referencePath is not null && !File.Exists(referencePath)) throw new FileNotFoundException("reference part not found", referencePath);
        if (referencePath is not null && string.Equals(referencePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("the reference must be a different file from the source");

        var now = DateTimeOffset.UtcNow;
        string name = Regex.Replace(Path.GetFileNameWithoutExtension(sourcePath), @"[^A-Za-z0-9_.-]+", "_").Trim('_');
        if (name.Length > 40) name = name[..40];
        string jobId = $"{now.ToLocalTime():yyyyMMdd-HHmmss}-{name}-{Convert.ToHexString(Guid.NewGuid().ToByteArray(), 0, 2)}";
        string jobDir = Path.Combine(_settings.JobsRoot, jobId);
        Directory.CreateDirectory(jobDir);
        using var jobLock = JobLock.Acquire(jobDir);   // held until the job ends: tells "running" from "interrupted"

        var spec = new JobSpec
        {
            JobId = jobId, CreatedUtc = now, SourcePath = sourcePath, ReferenceNx10Path = referencePath,
            Tolerances = _settings.Tolerances, JobDirectory = jobDir, ToolVersion = ToolVersion
        };
        ContractJson.Write(Path.Combine(jobDir, "job.json"), spec);

        var result = new JobResult { JobId = jobId, StartedUtc = now };
        foreach (StepName s in Enum.GetValues<StepName>()) result.Steps.Add(new StepRecord { Name = s });

        using var log = new OperationLog(Path.Combine(jobDir, "logs", "operations.jsonl"));
        log.Written += e => Logged?.Invoke(e);
        var c = new Ctx { Spec = spec, Result = result, Log = log };
        log.Info("Job", $"job {jobId} created", new Dictionary<string, object?> { ["source"] = sourcePath, ["reference"] = referencePath, ["jobDir"] = jobDir, ["tool"] = ToolVersion });
        foreach (var n in _nx.Values) log.Info("Job", $"NX {(int)n.Version}: {n.BaseDir}", new Dictionary<string, object?> { ["runJournal"] = n.RunJournal, ["parasolid"] = n.ParasolidKernel, ["nxopen"] = n.NxOpenVersion, ["usable"] = n.IsUsable });
        JobCreated?.Invoke(spec);
        Save(c);

        try
        {
            await Step(c, StepName.Intake, () => Task.FromResult(Intake(c)));
            if (!c.Stop && _settings.Precheck) await Step(c, StepName.Nx10Precheck, () => Precheck(c, ct)); else if (!c.Stop) Skip(c, StepName.Nx10Precheck, "disabled in settings");
            if (!c.Stop) await Step(c, StepName.Nx12InspectExport, () => Inspect(c, ct));
            if (!c.Stop) await Step(c, StepName.Nx10Rebuild, () => Rebuild(c, ct));
            if (!c.Stop) await Step(c, StepName.Nx10Verify, () => Verify(c, ct));
            if (!c.Stop)
            {
                if (c.ReferenceCopy is not null) await Step(c, StepName.ReferenceVerify, () => ReferenceVerify(c, ct));
                else Skip(c, StepName.ReferenceVerify, "no NX 10 reference given");
            }
            if (!c.Stop) await Step(c, StepName.CompareGeometry, () => Task.FromResult(CompareGeometry(c)));
            if (!c.Stop) await Step(c, StepName.ControlMeasure, async () =>
            {
                // never worse than without it: a problem here leaves the direct (failing) result as it is
                try { return await ControlMeasure(c, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { c.Log.Error("ControlMeasure", ex.ToString()); return (StepStatus.Warning, ex.Message + " (the direct comparison result stands)"); }
            });
            if (!c.Stop) await Step(c, StepName.CompareProperties, () => Task.FromResult(CompareProperties(c)));
            if (!c.Stop) await HybridSteps(c, ct);
        }
        catch (OperationCanceledException)
        {
            log.Error("Job", "cancelled by user");
            result.Warnings.Add("Job cancelled by the user.");
            c.Stop = true; result.Verdict = Verdict.Failed;
        }
        finally
        {
            foreach (var s in result.Steps.Where(s => s.Status is StepStatus.Pending or StepStatus.Running))
                if (s.Name is not (StepName.SourceIntegrity or StepName.Report)) Skip(c, s.Name, s.Status == StepStatus.Running ? "interrupted" : "not reached");
            await Step(c, StepName.SourceIntegrity, () => Task.FromResult(SourceIntegrity(c)));
            Decide(c);
            await Step(c, StepName.Report, () => Task.FromResult(Report(c)));
            result.EndedUtc = DateTimeOffset.UtcNow;
            Save(c);
            // rewrite the report once more so the final timings/report step appear in it
            Report(c);
            Save(c);
            log.Info("Job", $"verdict {result.Verdict}: {result.Summary}");
        }
        return result;
    }

    // ------------------------------------------------------------------ steps

    async Task Step(Ctx c, StepName name, Func<Task<(StepStatus, string)>> body)
    {
        var s = c.Result.Steps.First(x => x.Name == name);
        s.Status = StepStatus.Running; s.StartedUtc = DateTimeOffset.UtcNow; s.Message = "";
        Changed(c, s);
        c.Log.Info(name.ToString(), "step started");
        try
        {
            var (st, msg) = await body();
            s.Status = st; s.Message = msg;
        }
        catch (OperationCanceledException)
        {
            s.Status = StepStatus.Failed; s.Message = "cancelled"; s.EndedUtc = DateTimeOffset.UtcNow; Changed(c, s);
            throw;
        }
        catch (Exception ex)
        {
            s.Status = StepStatus.Failed; s.Message = ex.Message;
            c.Log.Error(name.ToString(), ex.ToString());
            c.Stop = true;
        }
        s.EndedUtc = DateTimeOffset.UtcNow;
        if (s.Status == StepStatus.Failed) c.Stop = true;
        c.Log.Write(s.Status == StepStatus.Failed ? LogLevel.Error : s.Status == StepStatus.Warning ? LogLevel.Warning : LogLevel.Info,
            name.ToString(), $"step {s.Status}: {s.Message}", new Dictionary<string, object?> { ["seconds"] = s.Seconds });
        Changed(c, s);
    }

    void Skip(Ctx c, StepName name, string why)
    {
        var s = c.Result.Steps.First(x => x.Name == name);
        s.Status = StepStatus.Skipped; s.Message = why;
        c.Log.Info(name.ToString(), "step skipped: " + why);
        Changed(c, s);
    }

    void Changed(Ctx c, StepRecord s)
    {
        try { _store?.UpsertStep(c.Spec.JobId, s); } catch (Exception ex) { c.Log.Warn("Job", "job store: " + ex.Message); }
        StepChanged?.Invoke(s);
    }

    void Save(Ctx c)
    {
        ContractJson.Write(Path.Combine(c.Spec.JobDirectory, "result.json"), c.Result);
        try { _store?.UpsertJob(c.Spec, c.Result, c.Result.SourceSha256); } catch (Exception ex) { c.Log.Warn("Job", "job store: " + ex.Message); }
    }

    (StepStatus, string) Intake(Ctx c)
    {
        var src = FileIntegrity.Fingerprint(c.Spec.SourcePath);
        c.Source = src;
        c.Result.SourceSha256 = src.Sha256;
        c.Result.SourceContainer = src.Container switch
        {
            PartContainer.SplmContainer => "SPLMSSTR container (written by NX 11 or later)",
            PartContainer.OleCompound => "OLE compound file (written by NX 10 or earlier)",
            _ => "unknown"
        };
        c.Log.Info("Intake", "original fingerprinted (read-only)", new Dictionary<string, object?> { ["sha256"] = src.Sha256, ["bytes"] = src.Bytes, ["container"] = src.Container.ToString(), ["first8"] = src.First8Hex, ["lastWriteUtc"] = src.LastWriteUtc });
        c.InputCopy = Path.Combine(c.Spec.JobDirectory, "input", "source.prt");
        FileIntegrity.VerifiedCopy(c.Spec.SourcePath, c.InputCopy, src.Sha256);
        c.Log.Info("Intake", "verified read-only copy made", new Dictionary<string, object?> { ["copy"] = c.InputCopy });

        if (c.Spec.ReferenceNx10Path is { } rp)
        {
            var rf = FileIntegrity.Fingerprint(rp);
            c.Reference = rf;
            c.ReferenceCopy = Path.Combine(c.Spec.JobDirectory, "input", "reference_nx10.prt");
            FileIntegrity.VerifiedCopy(rp, c.ReferenceCopy, rf.Sha256);
            c.Log.Info("Intake", "NX 10 reference fingerprinted and copied", new Dictionary<string, object?> { ["sha256"] = rf.Sha256, ["bytes"] = rf.Bytes, ["container"] = rf.Container.ToString() });
            if (rf.Container != PartContainer.OleCompound)
                c.Result.Warnings.Add($"The reference file does not have the NX 10 (OLE) container signature ({rf.First8Hex}); it may not be an NX 10 part.");
        }

        foreach (var v in new[] { NxVersion.Nx10, NxVersion.Nx12 })
            if (!_nx.TryGetValue(v, out var n) || !n.IsUsable)
                return Done(StepStatus.Failed, $"NX {(int)v} installation not found or not usable");

        string msg = $"{src.Bytes:N0} bytes, {src.Container}";
        if (src.Container == PartContainer.OleCompound)
        {
            c.Result.Warnings.Add("The source has the NX 10-era OLE container; it was probably not saved by NX 11 or later. The NX 10 precheck decides.");
            return Done(StepStatus.Warning, msg + " (OLE container: probably not an NX 12 save)");
        }
        if (src.Container == PartContainer.Unknown)
            return Done(StepStatus.Failed, $"not an NX part file (first bytes {src.First8Hex})");
        return Done(StepStatus.Succeeded, msg);
    }

    async Task<(StepStatus, string)> Precheck(Ctx c, CancellationToken ct)
    {
        string dir = Path.Combine(c.Spec.JobDirectory, "precheck");
        string work = WorkCopy(c, c.InputCopy!, Path.Combine(dir, "nx10_open_test.prt"));
        string json = Path.Combine(dir, "nx10_open.json");
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10Verify.cs", new[] { work, json }, dir, json, _settings.VerifyTimeoutSec, "Nx10Precheck", ct);
        ReleaseWorkCopy(c, work, c.Source!.Sha256);
        if (!r.ResultJsonWritten) return (StepStatus.Warning, "NX 10 open test produced no result; continuing with recovery. " + AdapterProblem(r));
        var n = JsonNode.Parse(await File.ReadAllTextAsync(json, ct))!;
        bool opened = PartSnapshot.Bool(n["opened"]) ?? false;
        if (opened && PartSnapshot.Str(n["status"]) == "ok")
        {
            c.Stop = true;
            c.Result.Verdict = Verdict.NoRecoveryNeeded;
            return (StepStatus.Succeeded, "the part opens in NX 10 as it is: no recovery needed");
        }
        string why = n["errorCode"] is JsonValue ? $"error {n["errorCode"]}: {PartSnapshot.Str(n["message"])}" : PartSnapshot.Str(n["message"]) + PartSnapshot.Str(n["error"]);
        if (opened) return (StepStatus.Warning, "NX 10 opened the part but could not measure it (" + why + "); continuing with recovery");
        return (StepStatus.Succeeded, "NX 10 cannot open the part (" + why.Trim() + "): recovery needed");
    }

    async Task<(StepStatus, string)> Inspect(Ctx c, CancellationToken ct)
    {
        string dir = Path.Combine(c.Spec.JobDirectory, "nx12");
        string work = WorkCopy(c, c.InputCopy!, Path.Combine(dir, "work", "source_nx12.prt"));
        string h0 = FileIntegrity.Sha256(work);
        string json = Path.Combine(dir, "inspection.json");
        var r = await Run(c, NxVersion.Nx12, "nx12", "Nx12Inspect.cs", new[] { work, dir, "export" }, dir, json, _settings.InspectTimeoutSec, "Nx12InspectExport", ct);
        bool same = ReleaseWorkCopy(c, work, h0);
        c.Log.Info("Nx12InspectExport", "working copy unchanged by NX 12: " + same);
        if (!same) c.Result.Warnings.Add("NX 12 changed its working copy during inspection (the original and the job's input copy are unaffected).");
        if (!r.ResultJsonWritten) return (StepStatus.Failed, "NX 12 inspection produced no inspection.json. " + AdapterProblem(r));

        var n = JsonNode.Parse(await File.ReadAllTextAsync(json, ct))!;
        c.Inspection = n;
        if (PartSnapshot.Str(n["status"]) != "ok") return (StepStatus.Failed, "NX 12 inspection failed: " + PartSnapshot.Str(n["error"]) + PartSnapshot.Str(n["message"]));
        c.SourceSnap = PartSnapshot.Parse(n);

        if (n["saveHistory"] is JsonArray hist)
        {
            foreach (var h in hist.OfType<JsonObject>())
                c.History.Add((PartSnapshot.Str(h["program"]), PartSnapshot.Str(h["utc"]), PartSnapshot.Str(h["note"])));
            var lastSave = hist.OfType<JsonObject>().FirstOrDefault(h => PartSnapshot.Str(h["note"]) == "save");
            if (lastSave is not null) c.Result.SourceLastSavedBy = $"{PartSnapshot.Str(lastSave["program"])} at {PartSnapshot.Str(lastSave["utc"])}";
        }
        CollectContent(c, n);

        var ex = n["export"];
        c.Manifest = PartSnapshot.Str(ex?["manifest"]);
        if (ex is null || c.Manifest.Length == 0 || !File.Exists(c.Manifest)) return (StepStatus.Failed, "the NX 12 inspector wrote no export manifest");
        int bReq = PartSnapshot.Int(ex["bodiesRequested"]) ?? 0, bOk = PartSnapshot.Int(ex["bodiesExported"]) ?? 0;
        int cReq = PartSnapshot.Int(ex["curvesRequested"]) ?? 0, cOk = PartSnapshot.Int(ex["curvesExported"]) ?? 0;
        int psv = PartSnapshot.Int(ex["parasolidVersion"]) ?? 0;
        string msg = $"{c.SourceSnap.LiveBodies.Count()} live bodies, Parasolid v{psv / 10.0:0.0} export: bodies {bOk}/{bReq}, curves {cOk}/{cReq}; last saved by {c.Result.SourceLastSavedBy ?? "?"}";
        if (bReq == 0) return (StepStatus.Failed, msg + ": nothing to recover");
        if (bOk < bReq)
        {
            if (ex["bodies"] is JsonArray eb)
                foreach (var e in eb.OfType<JsonObject>().Where(e => PartSnapshot.Bool(e["result"]?["ok"]) != true))
                    c.Result.NotRecovered.Add(new MissingItem("Body (export failed)", $"{PartSnapshot.Str(e["journalId"])}: {PartSnapshot.Str(e["result"]?["error"])}{PartSnapshot.Str(e["result"]?["unexportedReason"])}", 1));
            return (StepStatus.Warning, msg);
        }
        if (cOk < cReq && ex["curves"] is JsonArray ec)
            foreach (var e in ec.OfType<JsonObject>().Where(e => PartSnapshot.Bool(e["result"]?["ok"]) != true))
                c.Result.NotRecovered.Add(new MissingItem("Curve (export failed)", $"{PartSnapshot.Str(e["journalId"])}: {PartSnapshot.Str(e["result"]?["error"])}", 1));
        if (!(c.Result.SourceLastSavedBy ?? "").Contains("NX 1", StringComparison.Ordinal) || (c.Result.SourceLastSavedBy ?? "").StartsWith("NX 10", StringComparison.Ordinal))
            c.Result.Warnings.Add("The save history does not show a save by NX 11 or later as the most recent entry: " + (c.Result.SourceLastSavedBy ?? "unknown"));
        return (cOk < cReq ? StepStatus.Warning : StepStatus.Succeeded, msg);
    }

    async Task<(StepStatus, string)> Rebuild(Ctx c, CancellationToken ct)
    {
        string dir = Path.Combine(c.Spec.JobDirectory, "nx10_rebuild");
        string outDir = Directory.CreateDirectory(Path.Combine(c.Spec.JobDirectory, "output")).FullName;
        string baseName = Path.GetFileNameWithoutExtension(c.Spec.SourcePath);
        string prt = Path.Combine(outDir, baseName + "_NX10.prt");
        if (File.Exists(prt)) return (StepStatus.Failed, "output already exists: " + prt);
        string json = Path.Combine(dir, "rebuild.json");
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10Rebuild.cs", new[] { c.Manifest!, prt, json }, dir, json, _settings.RebuildTimeoutSec, "Nx10Rebuild", ct);
        if (!r.ResultJsonWritten) return (StepStatus.Failed, "NX 10 rebuild produced no rebuild.json. " + AdapterProblem(r));
        var n = JsonNode.Parse(await File.ReadAllTextAsync(json, ct))!;
        string status = PartSnapshot.Str(n["status"]);
        if (n["objects"] is JsonArray objs)
            foreach (var o in objs.OfType<JsonObject>())
            {
                int imported = PartSnapshot.Int(o["imported"]) ?? 0;
                var notes = (o["notes"] as JsonArray)?.Select(x => PartSnapshot.Str(x)).Where(x => x.Length > 0).ToList() ?? new();
                string id = PartSnapshot.Str(o["sourceJournalId"]);
                if (imported == 0)
                    c.Result.NotRecovered.Add(new MissingItem(PartSnapshot.Str(o["kind"]) == "CURVE" ? "Curve (not recreated)" : "Body (not imported)", $"{id}: {string.Join("; ", notes)}", 1));
                else if (notes.Count > 0)
                    c.Result.Warnings.Add($"{PartSnapshot.Str(o["kind"])} {id}: {string.Join("; ", notes)}");
            }
        if (n["partNotes"] is JsonArray pn && pn.Count > 0)
        {
            // Informational: system-owned attributes NX manages itself, defaults NX 10 already has. The property
            // comparison checks every copyable attribute, layer and category independently.
            var notes = pn.Select(x => PartSnapshot.Str(x)).Where(x => x.Length > 0).ToList();
            foreach (var x in notes) c.Log.Info("Nx10Rebuild", "rebuild note: " + x);
            c.Result.NotRecovered.Add(new MissingItem("Info: rebuild notes", string.Join("; ", notes), notes.Count));
        }
        if (status != "ok" || !File.Exists(prt))
            return (StepStatus.Failed, $"NX 10 rebuild status '{status}': {PartSnapshot.Str(n["error"])}");

        c.Result.OutputPart = prt;
        int bReq = PartSnapshot.Int(n["bodies"]?["requested"]) ?? 0, bOk = PartSnapshot.Int(n["bodies"]?["imported"]) ?? 0;
        int cReq = PartSnapshot.Int(n["curves"]?["requested"]) ?? 0, cOk = PartSnapshot.Int(n["curves"]?["imported"]) ?? 0;
        int rb = PartSnapshot.Int(n["reopen"]?["bodies"]) ?? -1, rc = PartSnapshot.Int(n["reopen"]?["curves"]) ?? -1;
        bool reopenFailed = PartSnapshot.Bool(n["reopen"]?["loadFailed"]) ?? true;
        string msg = $"bodies {bOk}/{bReq}, curves {cOk}/{cReq}; saved {new FileInfo(prt).Length:N0} bytes; NX 10 reopen: {(reopenFailed ? "FAILED" : $"{rb} bodies, {rc} curves")}";
        c.Log.Info("Nx10Rebuild", "output part written", new Dictionary<string, object?> { ["output"] = prt, ["sha256"] = FileIntegrity.Sha256(prt) });
        if (reopenFailed) return (StepStatus.Failed, msg);
        return (bOk < bReq || cOk < cReq ? StepStatus.Warning : StepStatus.Succeeded, msg);
    }

    async Task<(StepStatus, string)> Verify(Ctx c, CancellationToken ct)
    {
        string dir = Path.Combine(c.Spec.JobDirectory, "verify");
        string json = Path.Combine(dir, "nx10_fresh_open.json");
        string h0 = FileIntegrity.Sha256(c.Result.OutputPart!);
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10Verify.cs", new[] { c.Result.OutputPart!, json }, dir, json, _settings.VerifyTimeoutSec, "Nx10Verify", ct);
        bool same = FileIntegrity.Sha256(c.Result.OutputPart!) == h0;
        c.Log.Info("Nx10Verify", "output part unchanged by the verification open: " + same);
        if (!r.ResultJsonWritten) return (StepStatus.Failed, "NX 10 verification produced no result. " + AdapterProblem(r));
        var snap = PartSnapshot.Load(json);
        if (snap.Status != "ok" || PartSnapshot.Bool(snap.Raw?["opened"]) != true)
            return (StepStatus.Failed, "a fresh NX 10 process could not open or measure the recovered part: " + PartSnapshot.Str(snap.Raw?["message"]) + PartSnapshot.Str(snap.Raw?["error"]));
        c.RecoveredSnap = snap;
        bool lf = PartSnapshot.Bool(snap.Raw?["loadFailed"]) ?? false;
        string msg = $"fresh NX 10 process opened it: {snap.LiveBodies.Count()} measured bodies, {snap.Curves.Count} curves, units {snap.Units}";
        return (lf ? StepStatus.Warning : StepStatus.Succeeded, msg + (lf ? " (load status reported failures)" : ""));
    }

    async Task<(StepStatus, string)> ReferenceVerify(Ctx c, CancellationToken ct)
    {
        string dir = Path.Combine(c.Spec.JobDirectory, "reference");
        string work = WorkCopy(c, c.ReferenceCopy!, Path.Combine(dir, "reference_nx10_work.prt"));
        string json = Path.Combine(dir, "nx10_open.json");
        var r = await Run(c, NxVersion.Nx10, "nx10", "Nx10Verify.cs", new[] { work, json }, dir, json, _settings.VerifyTimeoutSec, "ReferenceVerify", ct);
        ReleaseWorkCopy(c, work, c.Reference!.Sha256);
        if (!r.ResultJsonWritten) return (StepStatus.Warning, "NX 10 produced no result for the reference. " + AdapterProblem(r));
        var snap = PartSnapshot.Load(json);
        if (snap.Status != "ok") return (StepStatus.Warning, "NX 10 could not open/measure the reference: " + PartSnapshot.Str(snap.Raw?["message"]) + PartSnapshot.Str(snap.Raw?["error"]));
        c.ReferenceSnap = snap;
        return (StepStatus.Succeeded, $"reference opened in NX 10: {snap.LiveBodies.Count()} measured bodies ({snap.Bodies.Count} total)");
    }

    (StepStatus, string) CompareGeometry(Ctx c)
    {
        string dir = Directory.CreateDirectory(Path.Combine(c.Spec.JobDirectory, "compare")).FullName;
        var g1 = GeometryComparer.Compare(c.SourceSnap!, c.RecoveredSnap!, c.Spec.Tolerances, "NX 12 source (as read by NX 12)");
        c.Geometry.Add(g1); c.Result.Geometry.Add(g1.Summary);
        ContractJson.Write(Path.Combine(dir, "geometry_vs_nx12_source.json"), g1);
        string msg = $"vs NX 12 source: {(g1.Summary.Pass ? "PASS" : "FAIL")} ({g1.Summary.SourceBodies} -> {g1.Summary.RecoveredBodies} bodies, max vol {g1.Summary.MaxRelVolumeDiff:G2}, max bbox {g1.Summary.MaxBboxDiffMm:G2} mm)";
        bool pass = g1.Summary.Pass;
        if (c.ReferenceSnap is not null)
        {
            var g2 = GeometryComparer.Compare(c.ReferenceSnap, c.RecoveredSnap!, c.Spec.Tolerances, "NX 10 reference (original NX 10 file, as read by NX 10)");
            c.Geometry.Add(g2); c.Result.Geometry.Add(g2.Summary);
            ContractJson.Write(Path.Combine(dir, "geometry_vs_nx10_reference.json"), g2);
            msg += $"; vs NX 10 reference: {(g2.Summary.Pass ? "PASS" : "FAIL")} ({g2.Summary.SourceBodies} -> {g2.Summary.RecoveredBodies} bodies)";
            pass &= g2.Summary.Pass;
        }
        // Geometry failure is the job's failure, but the remaining comparisons and the report still run.
        return (pass ? StepStatus.Succeeded : StepStatus.Warning, msg);
    }

    (StepStatus, string) CompareProperties(Ctx c)
    {
        var pc = PropertyComparer.Compare(c.SourceSnap!, c.RecoveredSnap!, c.Geometry[0], c.Spec.Tolerances);
        c.Properties = pc; c.Result.Properties = pc.Summary;
        ContractJson.Write(Path.Combine(c.Spec.JobDirectory, "compare", "properties.json"), pc);
        var s = pc.Summary;
        string msg = $"bodies {s.BodiesPass}/{s.BodiesCompared}, curves {s.CurvesPass}/{s.CurvesSource}, part attribute issues {s.PartAttributeIssues}, layer state mismatches {s.LayerStateMismatches}, category issues {s.CategoryIssues}" +
                     (s.RenamedAttributes.Count > 0 ? $", {s.RenamedAttributes.Count} NX 10 reserved-title renames" : "");
        return (s.Pass ? StepStatus.Succeeded : StepStatus.Warning, msg);
    }

    (StepStatus, string) SourceIntegrity(Ctx c)
    {
        if (c.Source is null) return (StepStatus.Skipped, "the original was never read");
        string h = FileIntegrity.Sha256(c.Spec.SourcePath);
        c.Result.SourceUnchanged = string.Equals(h, c.Source.Sha256, StringComparison.OrdinalIgnoreCase);
        string msg = c.Result.SourceUnchanged ? $"original unchanged (SHA-256 {h[..16]}…)" : $"ORIGINAL CHANGED: {c.Source.Sha256} -> {h}";
        if (c.Reference is not null)
        {
            string rh = FileIntegrity.Sha256(c.Spec.ReferenceNx10Path!);
            bool rs = string.Equals(rh, c.Reference.Sha256, StringComparison.OrdinalIgnoreCase);
            msg += rs ? "; reference unchanged" : "; REFERENCE CHANGED";
            if (!rs) c.Result.Warnings.Add($"The NX 10 reference file changed during the job: {c.Reference.Sha256} -> {rh}");
            c.Result.SourceUnchanged &= rs;
        }
        if (c.InputCopy is not null && File.Exists(c.InputCopy) && !string.Equals(FileIntegrity.Sha256(c.InputCopy), c.Source.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            c.Result.Warnings.Add("The job's read-only input copy changed during the job.");
            msg += "; input copy changed";
        }
        if (!c.Result.SourceUnchanged) c.Result.Warnings.Add("The original file's hash changed during the job. Nothing in this tool writes to it; check for other programs using the file.");
        return (c.Result.SourceUnchanged ? StepStatus.Succeeded : StepStatus.Failed, msg);
    }

    (StepStatus, string) Report(Ctx c)
    {
        var (md, html) = ReportWriter.Write(new ReportInput
        {
            Spec = c.Spec, Result = c.Result, Source = c.Source, Reference = c.Reference, Installations = _nx,
            GeometryComparisons = c.Geometry, Properties = c.Properties, SaveHistory = c.History, SourceContent = c.Content
        }, Path.Combine(c.Spec.JobDirectory, "report"));
        c.Result.ReportMarkdown = md; c.Result.ReportHtml = html;
        return (StepStatus.Succeeded, Path.GetFileName(html));
    }

    // ------------------------------------------------------------------ verdict

    void Decide(Ctx c)
    {
        var r = c.Result;
        AddNotRecovered(c);
        if (r.Verdict == Verdict.NoRecoveryNeeded && r.Steps.First(s => s.Name == StepName.Nx10Precheck).Status == StepStatus.Succeeded)
        {
            r.Summary = "The file opens in NX 10 as it is. No recovery was attempted and no output was written.";
            if (!r.SourceUnchanged) { r.Verdict = Verdict.Failed; r.Summary += " The original's hash changed during the job."; }
            return;
        }
        var failed = r.Steps.Where(s => s.Status == StepStatus.Failed).ToList();
        bool geomPass = r.Geometry.Count > 0 && r.Geometry.All(g => g.Pass);
        if (failed.Count > 0 || !geomPass || r.OutputPart is null || !r.SourceUnchanged)
        {
            r.Verdict = Verdict.Failed;
            var why = new List<string>();
            foreach (var f in failed) why.Add($"{f.Name}: {f.Message}");
            foreach (var g in r.Geometry.Where(g => !g.Pass)) why.Add($"geometry vs {g.Against} failed ({string.Join("; ", g.Failures.Take(3))})");
            if (r.Geometry.Count == 0 && failed.Count == 0) why.Add("geometry was not compared");
            r.Summary = "Recovery failed. " + string.Join(" | ", why) +
                        (r.OutputPart is not null ? " The rebuilt part is kept in the job folder for diagnosis but has not passed acceptance." : "");
            return;
        }
        var warn = new List<string>();
        if (r.Properties is { Pass: false }) warn.Add("some names/layers/colours/attributes/curves differ");
        if (r.NotRecovered.Any(m => m.Category.StartsWith("Body") || m.Category.StartsWith("Curve"))) warn.Add("some objects were not carried");
        if (r.Steps.Any(s => s.Status == StepStatus.Warning && s.Name is StepName.Nx10Rebuild or StepName.Nx10Verify or StepName.Nx12InspectExport)) warn.Add("a step reported warnings");
        int onControl = r.ControlMeasurements.Count(m => m.Pass);
        if (r.Geometry.Any(g => g.PassedOnControl.Count > 0))
            warn.Add($"{onControl} {(onControl == 1 ? "body" : "bodies")} passed the volume/area check only on the control measurement " +
                     "(measured the same way as the original NX 10 body, after the same NX 10 transfer)");
        r.Verdict = warn.Count == 0 ? Verdict.GeometryRecovered : Verdict.GeometryRecoveredWithWarnings;
        var g0 = r.Geometry[0];
        r.Summary = $"Geometry recovered into an NX 10 part: {g0.RecoveredBodies}/{g0.SourceBodies} bodies within tolerance{(onControl > 0 ? $" ({onControl} on the control measurement)" : "")}" +
                    (r.Geometry.Count > 1 ? " against both the NX 12 source and the original NX 10 file" : " against the NX 12 source") +
                    (r.Properties is { } p ? $"; {p.CurvesPass}/{p.CurvesSource} free curves; names, layers, colours and attributes {(p.Pass ? "match" : "have differences")}" : "") +
                    ". This part is geometry only: feature history, expressions, sketches and datums are not carried (not parametric)." +
                    (r.Hybrid is { Accepted: true } h
                        ? $" A second, hybrid NX 10 part was also accepted: {h.BodiesWithFeatures} of {h.LiveBodies} live bodies carry {h.FeaturesRecreated} re-created NX 10 features " +
                          $"(on {h.SketchesCreated} new sketches) on top of their exact earlier geometry; the rest of the history ({h.SourceFeatures} source features) is not carried, so this is partial feature recovery, not parametric recovery."
                        : "") +
                    (warn.Count > 0 ? " Warnings: " + string.Join("; ", warn) + "." : "");
    }

    void AddNotRecovered(Ctx c)
    {
        var n = c.Inspection;
        if (n is null) return;
        var list = c.Result.NotRecovered;
        void Add(string cat, int? count, string detail) { if (count is > 0) list.Add(new MissingItem(cat, detail, count.Value)); }
        Add("Feature history", PartSnapshot.Int(n["features"]?["featureCount"]), "Features are not carried in the geometry part; the bodies arrive as unparameterised (dumb) solids/sheets. Types: " + Histogram(n["features"]?["typeHistogram"]) +
            (c.Result.Hybrid is { Accepted: true } h ? $". The hybrid part re-creates {h.FeaturesRecreated} of them (the last features of {h.BodiesWithFeatures} bodies); all earlier history is not carried." : ""));
        Add("Expressions", PartSnapshot.Int(n["expressions"]?["count"]), "Not carried (they drive features that are not carried).");
        Add("Sketches", PartSnapshot.Int(n["sketches"]?["count"]), $"Not carried, including {PartSnapshot.Int(n["curves"]?["sketchMemberCount"]) ?? 0} sketch curves." +
            (c.Result.Hybrid is { Accepted: true } hs ? $" The hybrid part has {hs.SketchesCreated} new sketches holding the exact profiles of its re-created extrudes, without dimensions or constraints." : ""));
        Add("Datums", PartSnapshot.Int(n["datums"]?["count"]), "Datum planes/axes/CSYS are not carried.");
        Add("Points", PartSnapshot.Int(n["points"]?["count"]), "Points are not carried." + PointLayers(n["points"]?["items"]));
        Add("Drawing sheets", PartSnapshot.Int(n["drawingSheets"]?["count"]), "Drawings are not carried.");
        Add("PMI", PartSnapshot.Int(n["pmi"]?["count"]), "PMI is not carried.");
        Add("Convergent bodies", PartSnapshot.Int(n["bodies"]?["convergentCount"]), "Convergent (facet) bodies are not supported by the Parasolid v27 route.");
        int line = PartSnapshot.Int(n["features"]?["typeHistogram"]?["LINE"]) ?? 0, arc = PartSnapshot.Int(n["features"]?["typeHistogram"]?["ARC"]) ?? 0;
        if (line + arc > 0) list.Add(new MissingItem("Associativity", "Associative line/arc features are recreated as non-associative curves (same geometry, no feature).", line + arc));
        if (n["export"]?["skippedNonLiveBodies"] is JsonArray sk && sk.Count > 0)
            list.Add(new MissingItem("Info: non-live bodies", "Bodies consumed by later features (e.g. Split/Delete Body) have no geometry of their own in the model and are not exported: " +
                string.Join(", ", sk.Take(8).Select(x => PartSnapshot.Str(x))) + (sk.Count > 8 ? ", …" : ""), sk.Count));
    }

    static string Histogram(JsonNode? h) => h is JsonObject o
        ? string.Join(", ", o.OrderByDescending(kv => PartSnapshot.Int(kv.Value) ?? 0).Take(10).Select(kv => $"{kv.Key} {PartSnapshot.Int(kv.Value)}")) + (o.Count > 10 ? ", …" : "")
        : "";

    static string PointLayers(JsonNode? items) => items is JsonArray a && a.Count > 0
        ? " By layer: " + string.Join(", ", a.OfType<JsonObject>().GroupBy(p => PartSnapshot.Int(p["layer"]) ?? 0).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}")) + "."
        : "";

    void CollectContent(Ctx c, JsonNode n)
    {
        void Add(string k, JsonNode? v) { if (v is JsonValue) c.Content.Add((k, PartSnapshot.Num(v) is { } d ? d.ToString(Inv) : PartSnapshot.Str(v))); }
        Add("Units", n["units"]);
        Add("Bodies (all)", n["bodies"]?["bodyCount"]); Add("Bodies (live)", n["bodies"]?["liveCount"]);
        Add("Solid bodies", n["bodies"]?["solidCount"]); Add("Sheet bodies", n["bodies"]?["sheetCount"]);
        Add("Features", n["features"]?["featureCount"]); Add("Suppressed features", n["features"]?["suppressedCount"]);
        Add("Features with errors", n["features"]?["withErrors"]);
        Add("Expressions", n["expressions"]?["count"]); Add("Sketches", n["sketches"]?["count"]);
        Add("Free curves", n["curves"]?["freeCount"]); Add("Sketch curves", n["curves"]?["sketchMemberCount"]);
        Add("Datums", n["datums"]?["count"]); Add("Points", n["points"]?["count"]);
        Add("Drawing sheets", n["drawingSheets"]?["count"]); Add("PMI", n["pmi"]?["count"]);
        if (n["saveHistory"] is JsonArray h) c.Content.Add(("Save history entries", h.Count.ToString(Inv)));
        Add("NX 12 inspection seconds", n["totalSeconds"]);
    }

    // ------------------------------------------------------------------ helpers

    async Task<AdapterResult> Run(Ctx c, NxVersion v, string folder, string journal, string[] args, string workDir, string expectedJson, int timeout, string step, CancellationToken ct)
    {
        string j = Path.Combine(_settings.JournalsRoot, folder, journal);
        var job = new AdapterJob { Nx = v, Journal = j, Args = args, WorkDirectory = workDir, TimeoutSec = timeout, ExpectedResultJson = expectedJson };
        var r = await _runner.RunAsync(_nx[v], job, c.Log, step, ct);
        ct.ThrowIfCancellationRequested();
        return r;
    }

    static string AdapterProblem(AdapterResult r) =>
        (r.TimedOut ? "The NX process timed out and was stopped. " : "") + (r.CompileFailed ? "The journal failed to compile. " : "") +
        $"Exit code {r.ExitCode}; see {Path.GetFileName(r.StdoutPath)} / {Path.GetFileName(r.StderrPath)}.";

    /// <summary>Writable working copy for one NX process, proven identical to the job input.</summary>
    static string WorkCopy(Ctx c, string from, string to)
    {
        if (File.Exists(to)) throw new IOException("working copy already exists: " + to);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to);
        File.SetAttributes(to, File.GetAttributes(to) & ~FileAttributes.ReadOnly);
        string expected = from == c.InputCopy ? c.Source!.Sha256 : c.Reference!.Sha256;
        string h = FileIntegrity.Sha256(to);
        if (!string.Equals(h, expected, StringComparison.OrdinalIgnoreCase)) throw new IOException($"working copy {to} does not match the original ({h})");
        c.Log.Info("Job", "working copy made", new Dictionary<string, object?> { ["copy"] = to, ["sha256"] = h });
        return to;
    }

    /// <summary>
    /// A working copy that is still byte-identical to the job's input copy carries no information, so it is
    /// removed to save space (a recovery job would otherwise keep several copies of a large part). A working
    /// copy that NX changed is kept for diagnosis. Only files this job created are ever removed.
    /// </summary>
    static bool ReleaseWorkCopy(Ctx c, string work, string expectedSha)
    {
        if (!File.Exists(work)) return false;
        string h = FileIntegrity.Sha256(work);
        bool same = string.Equals(h, expectedSha, StringComparison.OrdinalIgnoreCase);
        if (same && work.StartsWith(c.Spec.JobDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(work);
            c.Log.Info("Job", "working copy released (identical to the input copy)", new Dictionary<string, object?> { ["copy"] = work, ["sha256"] = h });
        }
        else c.Log.Warn("Job", "working copy kept: it differs from the input copy", new Dictionary<string, object?> { ["copy"] = work, ["sha256"] = h, ["expected"] = expectedSha });
        return same;
    }

    static (StepStatus, string) Done(StepStatus s, string m) => (s, m);
}
