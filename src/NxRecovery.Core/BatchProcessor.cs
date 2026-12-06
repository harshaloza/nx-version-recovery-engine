using System.Globalization;
using System.Text;
using NxRecovery.Contracts;
using static NxRecovery.Core.ReportWriter;

namespace NxRecovery.Core;

/// <summary>Phase 6: where the parts of a batch come from.</summary>
public static class BatchInputs
{
    /// <summary>Every *.prt in a folder (optionally its subfolders), in a stable order. Nothing in the folder is changed.</summary>
    public static List<BatchItem> FromFolder(string folder, bool recursive)
    {
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("folder not found: " + folder);
        var files = Directory.EnumerateFiles(folder, "*.prt", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        return files.Select((f, i) => new BatchItem { Index = i + 1, SourcePath = f }).ToList();
    }

    /// <summary>
    /// A list file: one part per line, "source" or "source TAB reference" (the original NX 10 part used only to validate).
    /// Blank lines and lines starting with # are ignored; relative paths are relative to the list file.
    /// </summary>
    public static List<BatchItem> FromList(string listFile)
    {
        listFile = Path.GetFullPath(listFile);
        string dir = Path.GetDirectoryName(listFile)!;
        var items = new List<BatchItem>();
        int n = 0;
        foreach (var raw in File.ReadAllLines(listFile))
        {
            n++;
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var f = line.Split('\t');
            if (f.Length > 2) throw new FormatException($"{Path.GetFileName(listFile)} line {n}: expected 'source' or 'source<TAB>reference'");
            string Abs(string p) => Path.GetFullPath(Path.IsPathRooted(p.Trim().Trim('"')) ? p.Trim().Trim('"') : Path.Combine(dir, p.Trim().Trim('"')));
            items.Add(new BatchItem { Index = items.Count + 1, SourcePath = Abs(f[0]), ReferencePath = f.Length == 2 && f[1].Trim().Length > 0 ? Abs(f[1]) : null });
        }
        return items;
    }

    public static List<BatchItem> FromSuite(RegressionSuite suite, string suiteFile)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(suiteFile))!;
        string Abs(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(dir, p));
        return suite.Cases.Select((c, i) => new BatchItem
        {
            Index = i + 1, SourcePath = Abs(c.Source), ReferencePath = c.Reference is { Length: > 0 } r ? Abs(r) : null, Case = c
        }).ToList();
    }
}

/// <summary>Phase 6: compares a job's result with what a regression case expects.</summary>
public static class RegressionCheck
{
    static int Rank(Verdict v) => v switch { Verdict.Failed => 0, Verdict.GeometryRecoveredWithWarnings => 1, Verdict.GeometryRecovered => 2, _ => -1 };

    public static RegressionOutcome Evaluate(RegressionCase c, JobResult r)
    {
        var o = new RegressionOutcome();
        var e = c.Expect;
        void Ok(string s) => o.Checks.Add("ok: " + s);
        void Bad(string s) { o.Checks.Add("REGRESSION: " + s); o.Regressions.Add(s); }
        void Better(string s) { o.Checks.Add("IMPROVED: " + s); o.Improvements.Add(s); }

        // safety checks are made for every case, whatever it expects
        if (r.SourceUnchanged) Ok("original file unchanged"); else Bad("original file not proven unchanged");
        if (r.ParametricRecovered || r.RecoveryScope != "Geometry") Bad("result claims a scope other than geometry");

        if (r.Verdict == e.Verdict) Ok("verdict " + r.Verdict);
        else if (Rank(r.Verdict) > Rank(e.Verdict) && Rank(e.Verdict) >= 0) Better($"verdict {e.Verdict} -> {r.Verdict}");
        else Bad($"verdict {e.Verdict} expected, got {r.Verdict}");

        var primary = r.Geometry.FirstOrDefault(g => g.Against.StartsWith("NX 12", StringComparison.Ordinal)) ?? r.Geometry.FirstOrDefault();
        if (e.GeometryPass is { } gp)
        {
            bool got = r.Geometry.Count > 0 && r.Geometry.All(g => g.Pass);
            if (got == gp) Ok($"geometry {(got ? "PASS" : "not passing")} ({r.Geometry.Count} comparisons)");
            else if (got) Better("geometry now passes");
            else Bad("geometry " + (r.Geometry.Count == 0 ? "not compared" : "FAIL: " + string.Join("; ", r.Geometry.Where(g => !g.Pass).SelectMany(g => g.Failures).Take(3))));
        }
        if (e.SourceBodies is { } sb)
        {
            if (primary?.SourceBodies == sb) Ok($"{sb} source bodies"); else Bad($"{sb} source bodies expected, got {primary?.SourceBodies.ToString() ?? "none"}");
        }
        if (e.RecoveredBodies is { } rb)
        {
            if (primary?.RecoveredBodies == rb) Ok($"{rb} recovered bodies"); else Bad($"{rb} recovered bodies expected, got {primary?.RecoveredBodies.ToString() ?? "none"}");
        }
        if (e.PropertiesPass is { } pp)
        {
            bool? got = r.Properties?.Pass;
            if (got == pp) Ok($"properties {(pp ? "PASS" : "differ")}");
            else if (got == true) Better("properties now pass");
            else Bad($"properties {(got is null ? "not compared" : "differ")}");
        }
        if (e.HybridAccepted is { } ha)
        {
            bool got = r.Hybrid?.Accepted == true;
            if (got == ha) Ok($"hybrid part {(got ? "accepted" : "not accepted")}");
            else if (got) Better("hybrid part now accepted");
            else Bad("hybrid part not accepted" + (r.Hybrid is { } h ? ": " + h.Status : " (not attempted)"));
        }
        if (e.MinHybridFeatures is { } mf)
        {
            int got = r.Hybrid?.Accepted == true ? r.Hybrid.FeaturesRecreated : 0;
            if (got == mf) Ok($"{got} hybrid features");
            else if (got > mf) Better($"hybrid features {mf} -> {got}");
            else Bad($"at least {mf} hybrid features expected, got {got}");
        }
        return o with
        {
            Status = o.Regressions.Count > 0 ? RegressionStatus.Regression : o.Improvements.Count > 0 ? RegressionStatus.Improved : RegressionStatus.Pass
        };
    }

    /// <summary>A regression case whose expectation is what a finished job produced (the baseline).</summary>
    public static RegressionCase CaseFromJob(string jobDirectory, string? name = null)
    {
        var spec = ContractJson.Read<JobSpec>(Path.Combine(jobDirectory, "job.json"));
        var r = ContractJson.Read<JobResult>(Path.Combine(jobDirectory, "result.json"));
        if (r.EndedUtc is null) throw new InvalidDataException("job did not finish: " + jobDirectory);
        var primary = r.Geometry.FirstOrDefault(g => g.Against.StartsWith("NX 12", StringComparison.Ordinal)) ?? r.Geometry.FirstOrDefault();
        return new RegressionCase
        {
            Name = name ?? Path.GetFileNameWithoutExtension(spec.SourcePath),
            Source = spec.SourcePath,
            Reference = spec.ReferenceNx10Path,
            Sha256 = r.SourceSha256,
            Baseline = $"job {r.JobId} (tool {spec.ToolVersion})",
            Expect = new RegressionExpectation
            {
                Verdict = r.Verdict,
                GeometryPass = r.Geometry.Count > 0 ? r.Geometry.All(g => g.Pass) : null,
                SourceBodies = primary?.SourceBodies,
                RecoveredBodies = primary?.RecoveredBodies,
                PropertiesPass = r.Properties?.Pass,
                HybridAccepted = r.Hybrid is null ? null : r.Hybrid.Accepted,
                MinHybridFeatures = r.Hybrid?.Accepted == true ? r.Hybrid.FeaturesRecreated : null
            }
        };
    }
}

/// <summary>
/// Phase 6: runs recovery jobs for many parts, one after the other (each NX process needs a licence and the machine's
/// memory). Every part gets its own ordinary job (same steps, same safety rules); a part that fails never stops the batch.
/// The batch folder (jobs root\batches\id) holds batch.json, batch_summary.csv and batch_report.md/.html, rewritten after
/// every part, so an interrupted batch still documents everything that finished.
/// </summary>
public sealed class BatchProcessor
{
    readonly RecoverySettings _settings;
    readonly IReadOnlyDictionary<NxVersion, NxInstallation> _nx;
    readonly JobStore _store;

    public event Action<BatchResult>? BatchCreated;
    public event Action<BatchItem>? ItemStarted;
    public event Action<BatchItem>? ItemFinished;
    /// <summary>Each part's pipeline, before it starts (subscribe to its step and log events).</summary>
    public event Action<BatchItem, RecoveryPipeline>? PipelineCreated;

    public BatchProcessor(RecoverySettings settings, IReadOnlyDictionary<NxVersion, NxInstallation> installations, JobStore store)
    {
        _settings = settings; _nx = installations; _store = store;
    }

    /// <param name="kind">"batch" or "regression" (regression never skips and checks each case).</param>
    /// <param name="force">Batch: also run parts that an earlier job of this tool version already recovered.</param>
    public async Task<BatchResult> RunAsync(string kind, string input, IReadOnlyList<BatchItem> items, bool force, CancellationToken ct = default)
    {
        bool regression = kind == "regression";
        var now = DateTimeOffset.UtcNow;
        string id = $"{now.ToLocalTime():yyyyMMdd-HHmmss}-{kind}-{Convert.ToHexString(Guid.NewGuid().ToByteArray(), 0, 2)}";
        string dir = Path.Combine(_settings.JobsRoot, "batches", id);
        Directory.CreateDirectory(dir);
        var batch = new BatchResult { BatchId = id, Kind = kind, Input = input, Directory = dir, ToolVersion = RecoveryPipeline.ToolVersion, StartedUtc = now };
        batch.Items.AddRange(items);
        try { _store.MarkInterrupted(); } catch { /* history housekeeping only */ }
        BatchCreated?.Invoke(batch);
        BatchReport.Write(batch);

        foreach (var it in batch.Items)
        {
            if (ct.IsCancellationRequested) { it.Status = BatchItemStatus.NotRun; it.Summary = "batch cancelled before this part"; continue; }
            ItemStarted?.Invoke(it);
            try { await RunItem(batch, it, regression, force, ct); }
            catch (Exception ex)
            {
                it.Status = BatchItemStatus.Error; it.Error = ex.Message; it.Summary = "could not run: " + ex.Message;
                if (regression) it.Regression = new RegressionOutcome { Status = RegressionStatus.Error, Checks = { "ERROR: " + ex.Message } };
            }
            if (ct.IsCancellationRequested) batch.Cancelled = true;
            ItemFinished?.Invoke(it);
            BatchReport.Write(batch);
        }
        batch.Cancelled = ct.IsCancellationRequested;
        batch.EndedUtc = DateTimeOffset.UtcNow;
        BatchReport.Write(batch);
        return batch;
    }

    async Task RunItem(BatchResult batch, BatchItem it, bool regression, bool force, CancellationToken ct)
    {
        if (!File.Exists(it.SourcePath)) throw new FileNotFoundException("source part not found: " + it.SourcePath);
        if (it.ReferencePath is not null && !File.Exists(it.ReferencePath)) throw new FileNotFoundException("reference part not found: " + it.ReferencePath);
        it.SourceBytes = new FileInfo(it.SourcePath).Length;
        it.SourceSha256 = FileIntegrity.Sha256(it.SourcePath);

        if (regression && it.Case is { Sha256.Length: > 0 } c && !string.Equals(c.Sha256, it.SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"the source is not the file the suite was made from (SHA-256 {it.SourceSha256[..12]}…, suite {c.Sha256[..Math.Min(12, c.Sha256.Length)]}…)");

        if (!regression)
        {
            var twin = batch.Items.FirstOrDefault(x => x.Index < it.Index && x.Status == BatchItemStatus.Done && x.SourceSha256 == it.SourceSha256);
            if (twin is not null)
            {
                Skip(it, twin.JobId, $"same file as part {twin.Index} ({Path.GetFileName(twin.SourcePath)}) in this batch");
                return;
            }
            if (!force && PreviousRecovery(it.SourceSha256) is { } prev)
            {
                Skip(it, prev.JobId, prev.Verdict == nameof(Verdict.NoRecoveryNeeded)
                    ? $"this tool version already found it opens in NX 10 (job {prev.JobId})"
                    : $"already recovered by this tool version in job {prev.JobId}");
                it.Verdict = Enum.TryParse<Verdict>(prev.Verdict, out var v) ? v : null;
                it.OutputPart = prev.OutputPart; it.ReportHtml = prev.ReportHtml; it.JobDirectory = prev.JobDirectory;
                return;
            }
        }

        var p = new RecoveryPipeline(_settings, _nx, _store);
        p.JobCreated += j => { it.JobId = j.JobId; it.JobDirectory = j.JobDirectory; };
        PipelineCreated?.Invoke(it, p);
        var r = await p.RunAsync(it.SourcePath, it.ReferencePath, ct);
        it.Status = BatchItemStatus.Done;
        it.JobId = r.JobId;
        it.Verdict = r.Verdict;
        it.Summary = r.Summary;
        it.OutputPart = r.OutputPart;
        it.ReportHtml = r.ReportHtml;
        it.HybridAccepted = r.Hybrid?.Accepted;
        it.HybridPart = r.Hybrid?.Accepted == true ? r.Hybrid.OutputPart : null;
        it.HybridFeatures = r.Hybrid?.Accepted == true ? r.Hybrid.FeaturesRecreated : 0;
        it.SourceUnchanged = r.SourceUnchanged;
        it.Warnings = r.Warnings.Count;
        it.Seconds = r.EndedUtc is { } e ? (e - r.StartedUtc).TotalSeconds : null;
        if (regression && it.Case is not null) it.Regression = RegressionCheck.Evaluate(it.Case, r);
    }

    static void Skip(BatchItem it, string? jobId, string why)
    {
        it.Status = BatchItemStatus.Skipped; it.SkippedBecause = jobId; it.Summary = "skipped: " + why;
    }

    /// <summary>The newest finished job of this tool version that recovered the same bytes and whose output still exists.</summary>
    JobRow? PreviousRecovery(string sha)
    {
        foreach (var j in _store.SuccessfulJobsFor(sha))
        {
            if (j.Verdict != nameof(Verdict.NoRecoveryNeeded) && (j.OutputPart is null || !File.Exists(j.OutputPart))) continue;
            try
            {
                var spec = ContractJson.Read<JobSpec>(Path.Combine(j.JobDirectory, "job.json"));
                if (spec.ToolVersion == RecoveryPipeline.ToolVersion) return j;
            }
            catch { /* job folder moved or unreadable: not a usable previous recovery */ }
        }
        return null;
    }
}

/// <summary>Phase 6 production reporting: batch.json, batch_summary.csv and batch_report.md/.html.</summary>
public static class BatchReport
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The regression grade in words. A case whose baseline is a failed recovery says so, so that its PASS
    /// ("failed the same way as before") is not read as a recovery that worked.</summary>
    public static string RegressionText(BatchItem it) => it.Regression is not { } o ? "" : o.Status switch
    {
        RegressionStatus.Pass when it.Case?.Expect.Verdict == Verdict.Failed => "PASS (known failure, unchanged)",
        RegressionStatus.Pass => "PASS",
        RegressionStatus.Improved => "IMPROVED",
        RegressionStatus.Regression => "REGRESSION",
        _ => "ERROR"
    };

    public static string ResultText(BatchItem it) => it.Status switch
    {
        BatchItemStatus.Done => it.Verdict switch
        {
            Verdict.GeometryRecovered => "Succeeded: geometry recovered",
            Verdict.GeometryRecoveredWithWarnings => "Warning: geometry recovered with warnings",
            Verdict.NoRecoveryNeeded => "Succeeded: no recovery needed (opens in NX 10)",
            _ => "Failed: recovery failed"
        },
        BatchItemStatus.Skipped => "Skipped: " + it.Summary.Replace("skipped: ", ""),
        BatchItemStatus.Error => "Error: " + it.Error,
        BatchItemStatus.NotRun => "Skipped: not run (batch cancelled)",
        _ => "Pending"
    };

    public static void Write(BatchResult b)
    {
        ContractJson.Write(Path.Combine(b.Directory, "batch.json"), b);
        WriteCsv(b, Path.Combine(b.Directory, "batch_summary.csv"));
        ReportWriter.Render(Build(b), b.Directory, "batch_report", (b.Kind == "regression" ? "Regression report " : "Batch report ") + b.BatchId);
    }

    static void WriteCsv(BatchResult b, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("index,source,reference,source_sha256,bytes,status,verdict,regression,seconds,warnings,source_unchanged,hybrid_accepted,hybrid_features,job_id,output_part,hybrid_part,report,summary");
        foreach (var i in b.Items)
            sb.AppendLine(string.Join(",", new[]
            {
                i.Index.ToString(Inv), i.SourcePath, i.ReferencePath ?? "", i.SourceSha256, i.SourceBytes.ToString(Inv), i.Status.ToString(),
                i.Verdict?.ToString() ?? "", i.Regression?.Status.ToString() ?? "", i.Seconds?.ToString("0.0", Inv) ?? "", i.Warnings.ToString(Inv),
                i.SourceUnchanged?.ToString() ?? "", i.HybridAccepted?.ToString() ?? "", i.HybridFeatures.ToString(Inv), i.JobId ?? "",
                i.OutputPart ?? "", i.HybridPart ?? "", i.ReportHtml ?? "", i.Summary
            }.Select(Csv)));
        File.WriteAllText(path + ".tmp", sb.ToString(), new UTF8Encoding(true));   // BOM: Excel reads UTF-8 correctly
        File.Move(path + ".tmp", path, true);
    }

    public static string Csv(string s) =>
        s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 || s.StartsWith(' ') || s.EndsWith(' ') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    static List<Block> Build(BatchResult b)
    {
        bool reg = b.Kind == "regression";
        var done = b.Items.Where(i => i.Status == BatchItemStatus.Done).ToList();
        int Count(Verdict v) => done.Count(i => i.Verdict == v);
        var blocks = new List<Block>
        {
            new Heading(1, (reg ? "Regression report " : "Batch report ") + b.BatchId),
        };
        string state = b.EndedUtc is null ? $"running ({b.Items.Count(i => i.Status != BatchItemStatus.Pending)} of {b.Items.Count} parts done)"
                     : b.Cancelled ? "cancelled" : "finished";
        string headline;
        string css;
        if (reg)
        {
            int bad = b.Items.Count(i => i.Regression?.Status is RegressionStatus.Regression or RegressionStatus.Error || i.Status is BatchItemStatus.Error or BatchItemStatus.NotRun);
            headline = bad == 0 && b.EndedUtc is not null ? $"**PASS**: all {b.Items.Count} cases reproduce their baseline" : $"**{(b.EndedUtc is null ? "RUNNING" : "REGRESSION")}**: {bad} of {b.Items.Count} cases regressed, failed to run or were not run";
            css = bad == 0 && b.EndedUtc is not null ? "ok" : "fail";
        }
        else
        {
            int bad = Count(Verdict.Failed) + b.Items.Count(i => i.Status is BatchItemStatus.Error);
            headline = $"**{done.Count + b.Items.Count(i => i.Status == BatchItemStatus.Skipped) - bad} of {b.Items.Count} parts handled**, {bad} failed";
            css = bad == 0 ? "ok" : "fail";
        }
        blocks.Add(new Para(headline + $" (batch {state}).", css));
        blocks.Add(new Para("Scope: every part is recovered as **geometry** (not parametric). Hybrid parts carry some re-created NX 10 features " +
                            "on exact earlier geometry: partial feature recovery, never full parametric recovery. Original files are only read; " +
                            "each part has its own job folder with the full record."));

        var rows = new List<string[]>
        {
            new[] { "Parts", b.Items.Count.ToString(Inv) },
            new[] { "Geometry recovered", Count(Verdict.GeometryRecovered).ToString(Inv) },
            new[] { "Geometry recovered with warnings", Count(Verdict.GeometryRecoveredWithWarnings).ToString(Inv) },
            new[] { "No recovery needed (already NX 10)", Count(Verdict.NoRecoveryNeeded).ToString(Inv) },
            new[] { "Recovery failed", Count(Verdict.Failed).ToString(Inv) },
            new[] { "Skipped (already recovered / duplicate)", b.Items.Count(i => i.Status == BatchItemStatus.Skipped).ToString(Inv) },
            new[] { "Could not run", b.Items.Count(i => i.Status == BatchItemStatus.Error).ToString(Inv) },
            new[] { "Not run (cancelled)", b.Items.Count(i => i.Status == BatchItemStatus.NotRun).ToString(Inv) },
            new[] { "Hybrid parts accepted", $"{done.Count(i => i.HybridAccepted == true)} ({done.Sum(i => i.HybridFeatures)} re-created features in all)" },
            new[] { "Originals unchanged", done.Count == 0 ? "no jobs ran" : done.All(i => i.SourceUnchanged == true) ? $"yes, all {done.Count} (SHA-256 before and after)" : "**NO**: " + string.Join(", ", done.Where(i => i.SourceUnchanged != true).Select(i => "#" + i.Index)) },
            new[] { "Time", $"{done.Sum(i => i.Seconds ?? 0):0} s in jobs" + (b.EndedUtc is { } e ? $", {(e - b.StartedUtc).TotalSeconds:0} s in all" : "") },
            new[] { "Tool", $"nxrecover {b.ToolVersion} on {b.Machine}" },
            new[] { "Input", b.Input },
            new[] { "Started", b.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", Inv) }
        };
        if (reg)
            rows.Insert(1, new[] { "Regression", string.Join(", ", Enum.GetValues<RegressionStatus>().Select(s => $"{s} {b.Items.Count(i => i.Regression?.Status == s)}")) });
        blocks.Add(new Heading(2, "Summary"));
        blocks.Add(new Table(new[] { "Item", "Value" }, rows));

        blocks.Add(new Heading(2, reg ? "Cases" : "Parts"));
        var head = reg ? new[] { "#", "Case", "Regression", "Result", "Hybrid features", "Time", "Job" }
                       : new[] { "#", "Part", "Result", "Hybrid features", "Time", "Job / output" };
        var items = new List<string[]>();
        foreach (var i in b.Items)
        {
            string hybrid = i.HybridAccepted == true ? i.HybridFeatures.ToString(Inv) : i.HybridAccepted == false ? "not accepted" : "";
            string time = i.Seconds is { } s ? s.ToString("0", Inv) + " s" : "";
            string job = i.JobId is null ? "" : "`" + i.JobId + "`" + (i.OutputPart is { } op && !reg ? "\n" + Path.GetFileName(op) : "");
            string name = Path.GetFileName(i.SourcePath) + (i.ReferencePath is { } rp ? "\n(reference: " + Path.GetFileName(rp) + ")" : "");
            if (reg)
            {
                string rs = i.Regression is { } o ? o.Status switch
                {
                    RegressionStatus.Pass => RegressionText(i), RegressionStatus.Improved => "IMPROVED: " + string.Join("; ", o.Improvements),
                    RegressionStatus.Regression => "REGRESSION: " + string.Join("; ", o.Regressions), _ => "ERROR: " + string.Join("; ", o.Checks)
                } : i.Status == BatchItemStatus.Pending ? "" : "ERROR: not run";
                items.Add(new[] { i.Index.ToString(Inv), (i.Case?.Name ?? "") + "\n" + name, rs, ResultText(i), hybrid, time, job });
            }
            else items.Add(new[] { i.Index.ToString(Inv), name, ResultText(i), hybrid, time, job });
        }
        blocks.Add(new Table(head, items, reg ? new[] { 2, 3 } : new[] { 2 }));

        if (reg)
        {
            foreach (var i in b.Items.Where(x => x.Regression is not null))
            {
                blocks.Add(new Heading(3, $"{i.Index}. {i.Case?.Name}: {RegressionText(i)}"));
                var list = new List<string>(i.Regression!.Checks);
                if (i.Case?.Baseline is { } bl) list.Add("baseline: " + bl);
                blocks.Add(new Bullets(list));
            }
        }

        var failed = b.Items.Where(i => i.Status == BatchItemStatus.Error || i.Verdict == Verdict.Failed).ToList();
        if (failed.Count > 0)
        {
            blocks.Add(new Heading(2, "Parts that need attention"));
            blocks.Add(new Bullets(failed.Select(i => $"#{i.Index} {Path.GetFileName(i.SourcePath)}: {i.Error ?? i.Summary}" +
                                                       (i.ReportHtml is { } rh ? $" (report: `{rh}`)" : "")).ToList()));
        }
        blocks.Add(new Heading(2, "Files"));
        blocks.Add(new Bullets(new List<string>
        {
            "`batch.json`: every part with its job, verdict, outputs and checks (machine-readable)",
            "`batch_summary.csv`: one row per part (opens in Excel)",
            "Each part's own report: `<job folder>\\report\\recovery_report.html`",
            "Batch folder: `" + b.Directory + "`"
        }));
        return blocks;
    }
}
