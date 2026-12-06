using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using NxRecovery.Contracts;
using NxRecovery.Core;

namespace NxRecovery.Desktop;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class StepRow : Observable
{
    public StepName Name { get; init; }
    public string Title { get; init; } = "";
    StepStatus _status; string _message = ""; string _seconds = "";
    public StepStatus Status { get => _status; set => Set(ref _status, value); }
    public string Message { get => _message; set => Set(ref _message, value); }
    public string Seconds { get => _seconds; set => Set(ref _seconds, value); }
}

/// <summary>Phase 6: one part of a batch, as the Batch tab shows it.</summary>
public sealed class BatchRow : Observable
{
    public int Index { get; init; }
    public string Part { get; init; } = "";
    public string? Reference { get; init; }
    string _result = "waiting", _hybrid = "", _time = "", _kind = "pending";
    public string Result { get => _result; set => Set(ref _result, value); }
    public string Hybrid { get => _hybrid; set => Set(ref _hybrid, value); }
    public string Time { get => _time; set => Set(ref _time, value); }
    /// <summary>pending | running | ok | warn | fail | skip: drives the row colour.</summary>
    public string Kind { get => _kind; set => Set(ref _kind, value); }
    public string? ReportHtml { get; set; }
    public string? JobDirectory { get; set; }
}

public sealed record LogLine(string Time, string Level, string Step, string Message);
public sealed record NamedValue(string Name, string Value);

public sealed class MainViewModel : Observable
{
    readonly Dispatcher _ui = Application.Current.Dispatcher;
    CancellationTokenSource? _cts;

    public ObservableCollection<StepRow> Steps { get; } = new();
    public ObservableCollection<LogLine> Log { get; } = new();
    public ObservableCollection<NamedValue> Environment { get; } = new();
    public ObservableCollection<NamedValue> ResultRows { get; } = new();
    public ObservableCollection<MissingItem> NotRecovered { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<JobRow> History { get; } = new();
    public ObservableCollection<BatchRow> BatchRows { get; } = new();

    string _source = "", _reference = "", _jobsRoot = new RecoverySettings().JobsRoot;
    bool _precheck = true, _busy, _envOk;
    string _verdict = "", _summary = "", _verdictKind = "none", _status = "Ready.";
    string? _outputPart, _reportHtml, _jobDir;
    IReadOnlyDictionary<NxVersion, NxInstallation> _nx = new Dictionary<NxVersion, NxInstallation>();

    public string SourcePath { get => _source; set { if (Set(ref _source, value)) Raise(nameof(CanRun)); } }
    public string ReferencePath { get => _reference; set => Set(ref _reference, value); }
    public string JobsRoot { get => _jobsRoot; set { if (Set(ref _jobsRoot, value)) LoadHistory(); } }
    public bool Precheck { get => _precheck; set => Set(ref _precheck, value); }
    public bool Busy { get => _busy; set { if (Set(ref _busy, value)) { Raise(nameof(CanRun)); Raise(nameof(CanRunBatch)); Raise(nameof(Idle)); } } }
    public bool Idle => !Busy;
    public bool EnvironmentOk { get => _envOk; set { if (Set(ref _envOk, value)) { Raise(nameof(CanRun)); Raise(nameof(CanRunBatch)); } } }
    public bool CanRun => !Busy && EnvironmentOk && SourcePath.Length > 0;

    // Phase 6: batch of parts (a folder of *.prt, or a list file "source[TAB reference]")
    string _batchInput = "", _batchState = "No batch run in this session.";
    bool _batchRecursive, _batchForce;
    string? _batchReport, _batchDir;
    public string BatchInput { get => _batchInput; set { if (Set(ref _batchInput, value)) Raise(nameof(CanRunBatch)); } }
    public bool BatchRecursive { get => _batchRecursive; set => Set(ref _batchRecursive, value); }
    public bool BatchForce { get => _batchForce; set => Set(ref _batchForce, value); }
    public string BatchState { get => _batchState; set => Set(ref _batchState, value); }
    public string? BatchReport { get => _batchReport; set { if (Set(ref _batchReport, value)) Raise(nameof(HasBatchReport)); } }
    public string? BatchDirectory { get => _batchDir; set => Set(ref _batchDir, value); }
    public bool HasBatchReport => BatchReport is not null;
    public bool CanRunBatch => !Busy && EnvironmentOk && BatchInput.Trim().Length > 0;
    public string Verdict { get => _verdict; set => Set(ref _verdict, value); }
    /// <summary>none | ok | warn | fail | running: drives the banner colour.</summary>
    public string VerdictKind { get => _verdictKind; set => Set(ref _verdictKind, value); }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
    public string StatusText { get => _status; set => Set(ref _status, value); }
    public string? OutputPart { get => _outputPart; set { if (Set(ref _outputPart, value)) Raise(nameof(HasOutput)); } }
    public string? ReportHtml { get => _reportHtml; set { if (Set(ref _reportHtml, value)) Raise(nameof(HasReport)); } }
    public string? JobDirectory { get => _jobDir; set { if (Set(ref _jobDir, value)) Raise(nameof(HasJob)); } }
    public bool HasOutput => OutputPart is not null;
    public bool HasReport => ReportHtml is not null;
    public bool HasJob => JobDirectory is not null;

    static readonly Dictionary<StepName, string> Titles = new()
    {
        [StepName.Intake] = "Intake: hash original, verified read-only copy",
        [StepName.Nx10Precheck] = "NX 10 open test (is recovery needed?)",
        [StepName.Nx12InspectExport] = "NX 12: inspect + Parasolid v27.0 export",
        [StepName.Nx10Rebuild] = "NX 10: rebuild, apply properties, save, reopen",
        [StepName.Nx10Verify] = "NX 10: verify in a fresh process",
        [StepName.ReferenceVerify] = "NX 10: measure the original NX 10 reference",
        [StepName.CompareGeometry] = "Compare geometry (volume, area, bounding box)",
        [StepName.ControlMeasure] = "NX 10: control measurement (only if volume/area alone fails)",
        [StepName.CompareProperties] = "Compare names, layers, colours, attributes, curves",
        [StepName.FeatureExtract] = "NX 12: read replayable features, export seed bodies",
        [StepName.HybridRebuild] = "NX 10: hybrid part (re-create features on seed bodies)",
        [StepName.HybridVerify] = "NX 10: verify the hybrid part in a fresh process",
        [StepName.HybridCompare] = "Compare hybrid part (same geometry checks)",
        [StepName.SourceIntegrity] = "Original file unchanged (SHA-256)",
        [StepName.Report] = "Write report",
    };

    public MainViewModel()
    {
        ResetSteps();
    }

    void ResetSteps()
    {
        Steps.Clear();
        foreach (StepName s in Enum.GetValues<StepName>()) Steps.Add(new StepRow { Name = s, Title = Titles.GetValueOrDefault(s, s.ToString()), Status = StepStatus.Pending });
    }

    public void DetectEnvironment()
    {
        Environment.Clear();
        _nx = NxInstallations.Detect();
        bool ok = true;
        foreach (var v in new[] { NxVersion.Nx10, NxVersion.Nx12 })
        {
            if (_nx.TryGetValue(v, out var n))
            {
                Environment.Add(new NamedValue($"NX {(int)v}", $"{n.DisplayVersion}  ·  Parasolid {n.ParasolidKernel}  ·  {(n.IsUsable ? "ready" : "NOT USABLE")}  ·  {n.BaseDir}"));
                ok &= n.IsUsable;
            }
            else { Environment.Add(new NamedValue($"NX {(int)v}", "not found")); ok = false; }
        }
        var s = new RecoverySettings();
        bool journals = new[] { @"nx12\Nx12Inspect.cs", @"nx12\Nx12Features.cs", @"nx10\Nx10Rebuild.cs", @"nx10\Nx10Verify.cs", @"nx10\Nx10ControlMeasure.cs" }.All(j => File.Exists(Path.Combine(s.JournalsRoot, j)));
        Environment.Add(new NamedValue("Journals", journals ? "present" : "MISSING: " + s.JournalsRoot));
        Environment.Add(new NamedValue("Licence", System.Environment.GetEnvironmentVariable("SPLM_LICENSE_SERVER") ?? "SPLM_LICENSE_SERVER not set"));
        EnvironmentOk = ok && journals;
        StatusText = EnvironmentOk ? "NX 10 and NX 12 found. Choose an NX 12-saved part." : "NX 10 and NX 12 are both required.";
    }

    public void LoadHistory()
    {
        History.Clear();
        try
        {
            string db = Path.Combine(JobsRoot, "recovery.db");
            if (File.Exists(db))
            {
                var store = new JobStore(db);
                store.MarkInterrupted();   // jobs whose process ended without finishing (job.lock no longer held)
                foreach (var j in store.RecentJobs()) History.Add(j);
            }
        }
        catch (Exception ex) { StatusText = "Could not read job history: " + ex.Message; }
    }

    public async Task RunAsync()
    {
        if (!CanRun) return;
        Busy = true;
        ResetSteps(); Log.Clear(); ResultRows.Clear(); NotRecovered.Clear(); Warnings.Clear();
        OutputPart = null; ReportHtml = null; JobDirectory = null;
        Verdict = "Recovery running…"; VerdictKind = "running"; Summary = "The original file is only read. All work happens on copies in the job folder.";
        _cts = new CancellationTokenSource();
        try
        {
            var settings = new RecoverySettings { JobsRoot = JobsRoot, Precheck = Precheck };
            var store = new JobStore(Path.Combine(JobsRoot, "recovery.db"));
            var p = new RecoveryPipeline(settings, _nx, store);
            p.JobCreated += j => _ui.BeginInvoke(() => { JobDirectory = j.JobDirectory; StatusText = "Job " + j.JobId; });
            p.StepChanged += s => _ui.BeginInvoke(() => OnStep(s with { }));
            p.Logged += e => _ui.BeginInvoke(() =>
            {
                Log.Add(new LogLine(e.Utc.ToLocalTime().ToString("HH:mm:ss"), e.Level.ToString(), e.Step, e.Message));
            });
            string? reference = string.IsNullOrWhiteSpace(ReferencePath) ? null : ReferencePath.Trim();
            var r = await Task.Run(() => p.RunAsync(SourcePath.Trim(), reference, _cts.Token));
            ShowResult(r);
        }
        catch (Exception ex)
        {
            Verdict = "Could not start the job"; VerdictKind = "fail"; Summary = ex.Message;
        }
        finally
        {
            Busy = false; _cts.Dispose(); _cts = null;
            LoadHistory();
        }
    }

    void Attach(RecoveryPipeline p)
    {
        p.JobCreated += j => _ui.BeginInvoke(() => { JobDirectory = j.JobDirectory; StatusText = "Job " + j.JobId; });
        p.StepChanged += s => _ui.BeginInvoke(() => OnStep(s with { }));
        p.Logged += e => _ui.BeginInvoke(() =>
        {
            Log.Add(new LogLine(e.Utc.ToLocalTime().ToString("HH:mm:ss"), e.Level.ToString(), e.Step, e.Message));
        });
    }

    /// <summary>Phase 6: recovers every part of a folder or list, one job per part, one after the other. The Steps panel
    /// and the log follow the part that is running; the Batch tab lists every part.</summary>
    public async Task RunBatchAsync()
    {
        if (!CanRunBatch) return;
        string input = BatchInput.Trim();
        List<BatchItem> items;
        try { items = Directory.Exists(input) ? BatchInputs.FromFolder(input, BatchRecursive) : BatchInputs.FromList(input); }
        catch (Exception ex) { BatchState = "Cannot read the batch input: " + ex.Message; return; }
        if (items.Count == 0) { BatchState = "No .prt files found in " + input; return; }

        Busy = true;
        BatchRows.Clear(); ResetSteps(); Log.Clear(); ResultRows.Clear(); NotRecovered.Clear(); Warnings.Clear();
        OutputPart = null; ReportHtml = null; JobDirectory = null; BatchReport = null; BatchDirectory = null;
        foreach (var it in items) BatchRows.Add(new BatchRow { Index = it.Index, Part = it.SourcePath, Reference = it.ReferencePath });
        Verdict = $"Batch running: {items.Count} parts"; VerdictKind = "running";
        Summary = "Each part gets its own job; the originals are only read. A part that fails does not stop the batch.";
        _cts = new CancellationTokenSource();
        try
        {
            var settings = new RecoverySettings { JobsRoot = JobsRoot, Precheck = Precheck };
            var bp = new BatchProcessor(settings, _nx, new JobStore(Path.Combine(JobsRoot, "recovery.db")));
            bp.BatchCreated += b => _ui.BeginInvoke(() => { BatchDirectory = b.Directory; BatchReport = Path.Combine(b.Directory, "batch_report.html"); });
            bp.ItemStarted += it => _ui.BeginInvoke(() =>
            {
                ResetSteps(); Log.Clear();
                var row = BatchRows.First(r => r.Index == it.Index);
                row.Result = "running…"; row.Kind = "running";
                BatchState = $"Part {it.Index} of {items.Count}: {Path.GetFileName(it.SourcePath)}";
                Verdict = $"Batch running: part {it.Index} of {items.Count}";
            });
            bp.PipelineCreated += (_, p) => Attach(p);
            bp.ItemFinished += it =>
            {
                var copy = it with { };
                _ui.BeginInvoke(() =>
                {
                    var row = BatchRows.First(r => r.Index == copy.Index);
                    row.Result = Core.BatchReport.ResultText(copy);
                    row.Kind = row.Result.Split(':')[0] switch { "Succeeded" => "ok", "Warning" => "warn", "Skipped" => "skip", _ => "fail" };
                    row.Hybrid = copy.HybridAccepted == true ? copy.HybridFeatures + " features" : copy.HybridAccepted == false ? "not accepted" : "";
                    row.Time = copy.Seconds is { } sec ? sec.ToString("0") + " s" : "";
                    row.ReportHtml = copy.ReportHtml; row.JobDirectory = copy.JobDirectory;
                });
            };
            var r = await Task.Run(() => bp.RunAsync("batch", input, items, BatchForce, _cts.Token));
            ShowBatch(r);
        }
        catch (Exception ex)
        {
            Verdict = "The batch could not run"; VerdictKind = "fail"; Summary = ex.Message;
        }
        finally
        {
            Busy = false; _cts.Dispose(); _cts = null;
            LoadHistory();
        }
    }

    void ShowBatch(BatchResult b)
    {
        int ok = b.Items.Count(i => i.Verdict is Contracts.Verdict.GeometryRecovered or Contracts.Verdict.NoRecoveryNeeded && i.Status == BatchItemStatus.Done);
        int warn = b.Items.Count(i => i.Verdict == Contracts.Verdict.GeometryRecoveredWithWarnings && i.Status == BatchItemStatus.Done);
        int bad = b.Items.Count(i => i.Status == BatchItemStatus.Error || (i.Status == BatchItemStatus.Done && i.Verdict == Contracts.Verdict.Failed));
        int skipped = b.Items.Count(i => i.Status is BatchItemStatus.Skipped or BatchItemStatus.NotRun);
        Verdict = b.Cancelled ? "Batch cancelled" : bad > 0 ? $"Batch finished: {bad} of {b.Items.Count} parts failed" : $"Batch finished: {b.Items.Count} parts handled";
        VerdictKind = bad > 0 || b.Cancelled ? "fail" : warn > 0 ? "warn" : "ok";
        Summary = $"{ok} recovered or already NX 10, {warn} with warnings, {bad} failed, {skipped} skipped. Geometry recovery (not parametric); " +
                  $"{b.Items.Count(i => i.HybridAccepted == true)} hybrid parts accepted (partial feature recovery). See the batch report for every part.";
        ReportHtml = Path.Combine(b.Directory, "batch_report.html");
        JobDirectory = b.Directory;
        BatchState = $"Batch {b.BatchId}: {Summary}";
        StatusText = "Finished: " + Verdict;
    }

    public void Cancel()
    {
        if (_cts is null) return;
        StatusText = "Cancelling: the running NX process will be stopped…";
        _cts.Cancel();
    }

    void OnStep(StepRecord s)
    {
        var row = Steps.First(x => x.Name == s.Name);
        row.Status = s.Status; row.Message = s.Message;
        row.Seconds = s.Seconds is { } sec ? sec.ToString("0.0") + " s" : "";
        if (s.Status == StepStatus.Running) StatusText = (BatchRows.Any(r => r.Kind == "running") ? BatchState + "  ·  " : "") + row.Title + "…";
    }

    void ShowResult(JobResult r)
    {
        Verdict = ReportWriter.VerdictText(r.Verdict);
        VerdictKind = r.Verdict switch
        {
            Contracts.Verdict.GeometryRecovered or Contracts.Verdict.NoRecoveryNeeded => "ok",
            Contracts.Verdict.GeometryRecoveredWithWarnings => "warn",
            _ => "fail"
        };
        Summary = r.Summary;
        OutputPart = r.OutputPart; ReportHtml = r.ReportHtml;
        foreach (var g in r.Geometry)
            ResultRows.Add(new NamedValue("Geometry vs " + g.Against,
                $"{(g.Pass ? "PASS" : "FAIL")}  ·  bodies {g.SourceBodies} → {g.RecoveredBodies}  ·  volume {g.SourceVolumeMm3:N3} → {g.RecoveredVolumeMm3:N3} mm³  ·  max body diff: volume {g.MaxRelVolumeDiff:G2}, area {g.MaxRelAreaDiff:G2}, bbox {g.MaxBboxDiffMm:G2} mm"));
        if (r.Properties is { } p)
            ResultRows.Add(new NamedValue("Names, layers, colours, attributes",
                $"{(p.Pass ? "PASS" : "DIFFERENCES")}  ·  bodies {p.BodiesPass}/{p.BodiesCompared}  ·  curves {p.CurvesPass}/{p.CurvesSource}  ·  layer states {(p.LayerStateMismatches == 0 ? "identical" : p.LayerStateMismatches + " differ")}  ·  categories {(p.CategoryIssues == 0 ? "identical" : p.CategoryIssues + " issues")}" +
                (p.RenamedAttributes.Count > 0 ? $"  ·  {p.RenamedAttributes.Count} NX 10 reserved-title renames" : "")));
        ResultRows.Add(new NamedValue("Parametric recovery", "No: feature history, expressions, sketches and datums are not carried in the geometry part."));
        if (r.Hybrid is { } h)
            ResultRows.Add(new NamedValue("Hybrid part (partial features)", h.Accepted
                ? $"accepted: {h.FeaturesRecreated} of {h.SourceFeatures} features re-created on {h.BodiesWithFeatures}/{h.LiveBodies} bodies ({h.SketchesCreated} sketches); same geometry checks passed. {h.OutputPart}"
                : h.Status));
        ResultRows.Add(new NamedValue("Original file", r.SourceUnchanged ? "unchanged (SHA-256 identical before and after)" : "CHANGED: see warnings"));
        if (r.SourceLastSavedBy is not null) ResultRows.Add(new NamedValue("Source last saved by", r.SourceLastSavedBy));
        foreach (var m in r.NotRecovered) NotRecovered.Add(m);
        foreach (var w in r.Warnings) Warnings.Add(w);
        StatusText = "Finished: " + Verdict;
    }
}
