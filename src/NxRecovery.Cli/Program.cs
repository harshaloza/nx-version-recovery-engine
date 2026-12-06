using System.Globalization;
using NxRecovery.Contracts;
using NxRecovery.Core;

// nxrecover: command-line front end of the NX version recovery engine.
//   nxrecover env      [--nx10 <base>] [--nx12 <base>]
//   nxrecover recover  <nx12-saved.prt> [--reference <original nx10.prt>] [--jobs-root <dir>] [--no-precheck] [--nx10 <base>] [--nx12 <base>]
//   nxrecover history  [--jobs-root <dir>] [--limit N]
//   nxrecover batch    <folder | list.tsv> [--recursive] [--force] [--jobs-root <dir>] [--no-precheck] [--no-hybrid]
//   nxrecover regress  <suite.json> [--jobs-root <dir>]
//   nxrecover regress-baseline <job folder>... --out <suite.json> [--name <suite name>]
// Exit codes (recover): 0 geometry recovered / no recovery needed, 2 recovered with warnings, 1 failed, 64 usage error.

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help") return Usage();
var opts = ParseOptions(args.Skip(1).ToArray(), out var positional);
string jobsRoot = opts.GetValueOrDefault("jobs-root") ?? new RecoverySettings().JobsRoot;

switch (args[0])
{
    case "env": return Env();
    case "recover": return await Recover();
    case "history": return History();
    case "batch": return await Batch(false);
    case "regress": return await Batch(true);
    case "regress-baseline": return Baseline();
    case "replay-plan": return ReplayPlan();
    case "replay-script": return ReplayScriptCmd();
    case "compare": return CompareCmd();
    default: return Usage();
}

// Phase 4 diagnostics: run the replay planner / script writer on existing job data. Never overwrite.
int ReplayPlan()
{
    if (positional.Count != 2) return Usage();
    if (File.Exists(positional[1])) { Console.Error.WriteLine("output exists: " + positional[1]); return 1; }
    var ins = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(positional[0]))!;
    var tails = ReplayPlanner.PlanTails(ins);
    File.WriteAllText(positional[1], ReplayPlanner.ExtractorPlan(tails));
    foreach (var t in tails) Console.WriteLine($"{t.BodyJid,-32} tail {t.Tail.Count,2}: {string.Join(", ", t.Tail)}");
    Console.WriteLine($"{tails.Count} bodies, {tails.Sum(t => t.Tail.Count)} tail features -> {positional[1]}");
    return 0;
}

// Diagnostics: the pipeline's geometry and property comparison of a recovered part's verify json against a source snapshot.
int CompareCmd()
{
    if (positional.Count != 2) return Usage();
    var src = PartSnapshot.Load(positional[0]);
    var rec = PartSnapshot.Load(positional[1]);
    var tol = new Tolerances();
    var g = GeometryComparer.Compare(src, rec, tol, "source");
    var pr = PropertyComparer.Compare(src, rec, g, tol);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(g.Summary, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    foreach (var bp in g.Pairs.Where(x => !x.Pass)) Console.WriteLine($"  FAIL {bp.Source.JournalId}: {bp.Reason}");
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(pr.Summary, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    foreach (var r in pr.Rows.Where(x => !x.Pass)) Console.WriteLine($"  FAIL {r.Kind} {r.Source}: {string.Join("; ", r.Issues)}");
    return g.Summary.Pass && pr.Summary.Pass ? 0 : 1;
}

int ReplayScriptCmd()
{
    if (positional.Count != 4) return Usage();
    if (File.Exists(positional[3])) { Console.Error.WriteLine("output exists: " + positional[3]); return 1; }
    var ins = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(positional[0]))!;
    var feats = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(positional[1]))!;
    var tails = ReplayPlanner.PlanTails(ins);
    var script = ReplayPlanner.WriteScript(tails, feats, ins, File.ReadAllText(positional[2]));
    File.WriteAllText(positional[3], script.Tsv);
    foreach (var g in script.Groups) Console.WriteLine($"{(g.Scripted ? "SCRIPTED" : "skipped "),-9} {g.BodyJid,-32} [{g.ManifestIndex,2}] {g.Tail.Count,2} features  {g.Reason}");
    Console.WriteLine($"{script.ScriptedGroups} groups, {script.ScriptedFeatures} features scripted -> {positional[3]}");
    return 0;
}

int Env()
{
    Console.WriteLine($"nxrecover {RecoveryPipeline.ToolVersion}");
    var nx = NxInstallations.Detect(opts.GetValueOrDefault("nx10"), opts.GetValueOrDefault("nx12"));
    foreach (var v in new[] { NxVersion.Nx10, NxVersion.Nx12 })
    {
        if (!nx.TryGetValue(v, out var n)) { Console.WriteLine($"NX {(int)v}: NOT FOUND"); continue; }
        Console.WriteLine($"NX {(int)v}: {n.DisplayName} {n.DisplayVersion}");
        Console.WriteLine($"   base        {n.BaseDir}");
        Console.WriteLine($"   run_journal {n.RunJournal} {(File.Exists(n.RunJournal) ? "" : "(MISSING)")}");
        Console.WriteLine($"   managed     {n.ManagedDir}");
        Console.WriteLine($"   parasolid   {n.ParasolidKernel ?? "?"}   NXOpen {n.NxOpenVersion ?? "?"}   usable: {n.IsUsable}");
    }
    Console.WriteLine($"SPLM_LICENSE_SERVER = {Environment.GetEnvironmentVariable("SPLM_LICENSE_SERVER") ?? "(not set)"}");
    var s = new RecoverySettings();
    foreach (var j in new[] { @"nx12\Nx12Inspect.cs", @"nx12\Nx12Features.cs", @"nx10\Nx10Rebuild.cs", @"nx10\Nx10Verify.cs", @"nx10\Nx10ControlMeasure.cs" })
        Console.WriteLine($"journal {j}: {(File.Exists(Path.Combine(s.JournalsRoot, j)) ? "ok" : "MISSING")}");
    Console.WriteLine($"jobs root: {jobsRoot}");
    return nx.Count == 2 && nx.Values.All(n => n.IsUsable) ? 0 : 1;
}

async Task<int> Recover()
{
    if (positional.Count != 1) return Usage();
    var nx = NxInstallations.Detect(opts.GetValueOrDefault("nx10"), opts.GetValueOrDefault("nx12"));
    var settings = new RecoverySettings { JobsRoot = jobsRoot, Precheck = !opts.ContainsKey("no-precheck"), HybridReplay = !opts.ContainsKey("no-hybrid") };
    var store = new JobStore(Path.Combine(jobsRoot, "recovery.db"));
    var p = new RecoveryPipeline(settings, nx, store);
    Attach(p);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("cancelling (the running NX process will be stopped)..."); cts.Cancel(); };

    JobResult r;
    try { r = await p.RunAsync(positional[0], opts.GetValueOrDefault("reference"), cts.Token); }
    catch (Exception ex) when (ex is FileNotFoundException or ArgumentException) { Console.Error.WriteLine(ex.Message); return 64; }

    Console.WriteLine();
    Console.WriteLine($"VERDICT: {ReportWriter.VerdictText(r.Verdict)}");
    Console.WriteLine(r.Summary);
    foreach (var g in r.Geometry)
        Console.WriteLine($"  geometry vs {g.Against}: {(g.Pass ? "PASS" : "FAIL")}  bodies {g.SourceBodies}->{g.RecoveredBodies}  volume {g.SourceVolumeMm3:N3} -> {g.RecoveredVolumeMm3:N3} mm3  max rel vol {g.MaxRelVolumeDiff:G3}  max bbox {g.MaxBboxDiffMm:G3} mm");
    if (r.Properties is { } pr)
        Console.WriteLine($"  properties: {(pr.Pass ? "PASS" : "DIFFERENCES")}  bodies {pr.BodiesPass}/{pr.BodiesCompared}  curves {pr.CurvesPass}/{pr.CurvesSource}  layer mismatches {pr.LayerStateMismatches}  renamed attrs {pr.RenamedAttributes.Count}");
    foreach (var m in r.NotRecovered) Console.WriteLine($"  not recovered: {m.Category} ({m.Count})");
    foreach (var w in r.Warnings) Console.WriteLine($"  warning: {w}");
    Console.WriteLine($"  original unchanged: {r.SourceUnchanged}");
    if (r.OutputPart is not null) Console.WriteLine($"  output: {r.OutputPart}");
    if (r.Hybrid is { } hy)
        Console.WriteLine(hy.Accepted
            ? $"  hybrid output (partial feature recovery, {hy.FeaturesRecreated} of {hy.SourceFeatures} features on {hy.BodiesWithFeatures}/{hy.LiveBodies} bodies): {hy.OutputPart}"
            : $"  hybrid part: {hy.Status}");
    if (r.ReportHtml is not null) Console.WriteLine($"  report: {r.ReportHtml}");
    return r.Verdict switch { Verdict.GeometryRecovered or Verdict.NoRecoveryNeeded => 0, Verdict.GeometryRecoveredWithWarnings => 2, _ => 1 };
}

void Attach(RecoveryPipeline p)
{
    p.JobCreated += j => { lock (Gate) Console.WriteLine($"job {j.JobId}\n    {j.JobDirectory}"); };
    p.StepChanged += s =>
    {
        if (s.Status == StepStatus.Pending) return;
        lock (Gate)
        {
            var c = Console.ForegroundColor;
            Console.ForegroundColor = s.Status switch
            {
                StepStatus.Succeeded => ConsoleColor.Green, StepStatus.Warning => ConsoleColor.Yellow, StepStatus.Failed => ConsoleColor.Red,
                StepStatus.Running => ConsoleColor.Cyan, _ => ConsoleColor.DarkGray
            };
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s.Name,-18} {s.Status,-9} {(s.Seconds is { } sec ? $"{sec,6:0.0}s " : "        ")}{s.Message}");
            Console.ForegroundColor = c;
        }
    };
    p.Logged += e =>
    {
        if (e.Level == NxRecovery.Core.LogLevel.Info && !opts.ContainsKey("verbose")) return;
        lock (Gate) Console.WriteLine($"           {e.Level,-7} {e.Step}: {e.Message}");
    };
}

// Phase 6: a folder or list of parts (batch), or a regression suite (regress), one job per part, one after the other.
async Task<int> Batch(bool regression)
{
    if (positional.Count != 1) return Usage();
    string input = Path.GetFullPath(positional[0]);
    List<BatchItem> items;
    RegressionSuite? suite = null;
    try
    {
        if (regression)
        {
            suite = ContractJson.Read<RegressionSuite>(input);
            items = BatchInputs.FromSuite(suite, input);
        }
        else items = Directory.Exists(input) ? BatchInputs.FromFolder(input, opts.ContainsKey("recursive")) : BatchInputs.FromList(input);
    }
    catch (Exception ex) when (ex is IOException or FormatException or System.Text.Json.JsonException or InvalidDataException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(ex.Message); return 64;
    }
    if (items.Count == 0) { Console.Error.WriteLine("no parts found in " + input); return 64; }

    var nx = NxInstallations.Detect(opts.GetValueOrDefault("nx10"), opts.GetValueOrDefault("nx12"));
    // a regression run always uses the full default pipeline, so its results are comparable with the baseline
    var settings = regression
        ? new RecoverySettings { JobsRoot = jobsRoot }
        : new RecoverySettings { JobsRoot = jobsRoot, Precheck = !opts.ContainsKey("no-precheck"), HybridReplay = !opts.ContainsKey("no-hybrid") };
    var store = new JobStore(Path.Combine(jobsRoot, "recovery.db"));
    var bp = new BatchProcessor(settings, nx, store);
    bp.BatchCreated += b => { lock (Gate) Console.WriteLine($"{b.Kind} {b.BatchId}: {b.Items.Count} parts\n    {b.Directory}"); };
    bp.ItemStarted += it => { lock (Gate) Console.WriteLine($"\n=== {it.Index}/{items.Count}  {(it.Case is { } c ? c.Name + ": " : "")}{it.SourcePath}"); };
    bp.PipelineCreated += (_, p) => Attach(p);
    bp.ItemFinished += it =>
    {
        lock (Gate)
        {
            Console.WriteLine($"=== {it.Index}/{items.Count}  {BatchReport.ResultText(it)}{(it.Seconds is { } s ? $"  ({s:0} s)" : "")}");
            if (it.Regression is { } o) foreach (var c in o.Checks.Where(c => !c.StartsWith("ok:"))) Console.WriteLine("      " + c);
        }
    };
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("cancelling: the running part's NX process is stopped, the remaining parts are not run..."); cts.Cancel(); };
    var r = await bp.RunAsync(regression ? "regression" : "batch", input, items, opts.ContainsKey("force"), cts.Token);

    Console.WriteLine();
    foreach (var it in r.Items)
        Console.WriteLine($"{it.Index,3}  {(it.Regression is not null ? BatchReport.RegressionText(it).PadRight(33) : "")}{BatchReport.ResultText(it)}  {it.Case?.Name ?? Path.GetFileName(it.SourcePath)}");
    Console.WriteLine($"report: {Path.Combine(r.Directory, "batch_report.html")}");
    Console.WriteLine($"csv:    {Path.Combine(r.Directory, "batch_summary.csv")}");
    if (regression)
        return r.Items.All(i => i.Regression?.Status is RegressionStatus.Pass or RegressionStatus.Improved) && !r.Cancelled ? 0 : 1;
    if (r.Cancelled || r.Items.Any(i => i.Status == BatchItemStatus.Error || i.Verdict == Verdict.Failed)) return 1;
    return r.Items.Any(i => i.Verdict == Verdict.GeometryRecoveredWithWarnings) ? 2 : 0;
}

// Phase 6: a regression suite whose expectations are the results of finished jobs (the baseline). Never overwrites.
int Baseline()
{
    string? output = opts.GetValueOrDefault("out");
    if (positional.Count == 0 || output is null) return Usage();
    output = Path.GetFullPath(output);
    if (File.Exists(output)) { Console.Error.WriteLine("output exists: " + output); return 1; }
    var suite = new RegressionSuite { Name = opts.GetValueOrDefault("name") ?? Path.GetFileNameWithoutExtension(output) };
    foreach (var d in positional)
    {
        var c = RegressionCheck.CaseFromJob(Path.GetFullPath(d));
        if (suite.Cases.Any(x => x.Name == c.Name)) c = c with { Name = c.Name + "_" + (suite.Cases.Count + 1) };
        suite.Cases.Add(c);
        Console.WriteLine($"{c.Name}: {c.Expect.Verdict}, bodies {c.Expect.SourceBodies?.ToString() ?? "-"}, hybrid {(c.Expect.HybridAccepted switch { null => "-", false => "not accepted", true => c.Expect.MinHybridFeatures + " features" })}  [{c.Baseline}]");
    }
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    ContractJson.Write(output, suite);
    Console.WriteLine($"{suite.Cases.Count} cases -> {output}");
    return 0;
}

int History()
{
    string db = Path.Combine(jobsRoot, "recovery.db");
    if (!File.Exists(db)) { Console.WriteLine("no jobs yet: " + db); return 0; }
    int limit = int.TryParse(opts.GetValueOrDefault("limit"), out var l) ? l : 50;
    var store = new JobStore(db);
    foreach (var id in store.MarkInterrupted()) Console.WriteLine($"marked interrupted (process gone, job never finished): {id}");
    foreach (var j in store.RecentJobs(limit))
        Console.WriteLine($"{j.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {j.Verdict,-30} {Path.GetFileName(j.SourcePath)}\n    {j.JobDirectory}");
    return 0;
}

static Dictionary<string, string?> ParseOptions(string[] a, out List<string> positional)
{
    var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    positional = new List<string>();
    var flags = new HashSet<string> { "no-precheck", "no-hybrid", "verbose", "recursive", "force" };
    for (int i = 0; i < a.Length; i++)
    {
        if (a[i].StartsWith("--"))
        {
            string k = a[i][2..];
            if (flags.Contains(k)) d[k] = "true";
            else d[k] = i + 1 < a.Length ? a[++i] : null;
        }
        else positional.Add(a[i]);
    }
    return d;
}

static int Usage()
{
    Console.WriteLine("""
        nxrecover - recovers the geometry of NX 10 parts that were saved in NX 12, into genuine NX 10 parts.
        The main output is geometry only: feature history, expressions and sketches are not carried.
        A second, hybrid part re-creates the last features of each body where NX 10 reproduces them exactly
        (partial feature recovery, accepted only if it passes the same comparison; never full parametric recovery).

          nxrecover env      [--nx10 <base dir>] [--nx12 <base dir>]
          nxrecover recover  <nx12-saved.prt> [--reference <original nx10.prt>] [--jobs-root <dir>] [--no-precheck] [--no-hybrid] [--verbose]
          nxrecover history  [--jobs-root <dir>] [--limit N]
          nxrecover batch    <folder | list.tsv> [--recursive] [--force] [--jobs-root <dir>] [--no-precheck] [--no-hybrid]
                             one job per part, one after the other; parts this tool version already recovered are skipped
                             unless --force; list.tsv lines: source[<TAB>reference]. Writes batch.json, batch_summary.csv
                             and batch_report.html under <jobs root>\batches.
          nxrecover regress  <suite.json> [--jobs-root <dir>]       re-runs every case, compares with its baseline
          nxrecover regress-baseline <job folder>... --out <suite.json> [--name <name>]
          nxrecover replay-plan   <inspection.json> <out plan.tsv>                                    (Phase 4 diagnostics)
          nxrecover compare       <source inspection.json> <recovered verify.json>                     (diagnostics)
          nxrecover replay-script <inspection.json> <features.json> <manifest.tsv> <out replay.tsv>   (Phase 4 diagnostics)

        The input file is only read (hashed and copied); all work happens on copies inside the job folder.
        Exit codes for recover and batch: 0 recovered / no recovery needed / skipped, 2 recovered with warnings, 1 failed, 64 usage.
        Exit codes for regress: 0 every case passed (or improved), 1 a regression, an error or a cancelled run.
        """);
    return 64;
}

partial class Program { static readonly object Gate = new(); }
