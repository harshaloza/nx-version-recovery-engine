using NxRecovery.Contracts;
using NxRecovery.Core;
using Xunit;

namespace NxRecovery.Tests;

/// <summary>Phase 6: batch inputs, skip rules, regression checks, interrupted jobs and the batch report. None of these
/// start NX: every item here either fails before its job starts or is skipped.</summary>
public class BatchTests
{
    static JobResult Recovered(int bodies = 16, int hybridFeatures = 39) => new()
    {
        JobId = "j", Verdict = Verdict.GeometryRecovered, SourceUnchanged = true, StartedUtc = DateTimeOffset.UtcNow, EndedUtc = DateTimeOffset.UtcNow,
        Geometry =
        {
            new GeometrySummary { Against = "NX 12 source (as read by NX 12)", Pass = true, SourceBodies = 16, RecoveredBodies = bodies },
            new GeometrySummary { Against = "NX 10 reference (original NX 10 file, as read by NX 10)", Pass = true, SourceBodies = 16, RecoveredBodies = bodies }
        },
        Properties = new PropertySummary { Pass = true },
        Hybrid = new HybridResult { Accepted = hybridFeatures > 0, FeaturesRecreated = hybridFeatures }
    };

    static RegressionCase Case() => new()
    {
        Name = "real", Source = "a.prt", Sha256 = "AB",
        Expect = new RegressionExpectation
        {
            Verdict = Verdict.GeometryRecovered, GeometryPass = true, SourceBodies = 16, RecoveredBodies = 16, PropertiesPass = true,
            HybridAccepted = true, MinHybridFeatures = 39
        }
    };

    [Fact]
    public void Same_result_passes_every_check()
    {
        var o = RegressionCheck.Evaluate(Case(), Recovered());
        Assert.Equal(RegressionStatus.Pass, o.Status);
        Assert.Empty(o.Regressions);
        Assert.Contains("ok: 39 hybrid features", o.Checks);
        Assert.Contains("ok: original file unchanged", o.Checks);
    }

    [Fact]
    public void Fewer_hybrid_features_or_a_lost_body_is_a_regression()
    {
        var o = RegressionCheck.Evaluate(Case(), Recovered(hybridFeatures: 24));
        Assert.Equal(RegressionStatus.Regression, o.Status);
        Assert.Contains("at least 39 hybrid features expected, got 24", o.Regressions);

        var r = Recovered(bodies: 15);
        r.Verdict = Verdict.Failed;
        r.Geometry[0] = r.Geometry[0] with { Pass = false, Failures = new List<string> { "body 7 missing" } };
        o = RegressionCheck.Evaluate(Case(), r);
        Assert.Contains("verdict GeometryRecovered expected, got Failed", o.Regressions);
        Assert.Contains("16 recovered bodies expected, got 15", o.Regressions);
        Assert.Contains(o.Regressions, x => x.StartsWith("geometry FAIL: body 7 missing"));
    }

    [Fact]
    public void More_hybrid_features_is_an_improvement_not_a_failure()
    {
        var c = Case() with { Expect = Case().Expect with { MinHybridFeatures = 24 } };
        var o = RegressionCheck.Evaluate(c, Recovered());
        Assert.Equal(RegressionStatus.Improved, o.Status);
        Assert.Contains("hybrid features 24 -> 39", o.Improvements);
    }

    [Fact]
    public void A_changed_original_is_always_a_regression()
    {
        var r = Recovered();
        r.SourceUnchanged = false;
        var o = RegressionCheck.Evaluate(new RegressionCase { Expect = new RegressionExpectation { Verdict = Verdict.GeometryRecovered } }, r);
        Assert.Equal(RegressionStatus.Regression, o.Status);
        Assert.Contains("original file not proven unchanged", o.Regressions);
    }

    [Fact]
    public void No_recovery_needed_must_stay_no_recovery_needed()
    {
        var c = new RegressionCase { Expect = new RegressionExpectation { Verdict = Verdict.NoRecoveryNeeded } };
        var r = Recovered();   // a geometry recovery where none was expected (precheck no longer recognises the NX 10 file)
        Assert.Equal(RegressionStatus.Regression, RegressionCheck.Evaluate(c, r).Status);
    }

    [Fact]
    public void A_known_failure_that_fails_the_same_way_passes_but_is_labelled_as_a_failure()
    {
        var r = Recovered();
        r.Verdict = Verdict.Failed;
        r.Hybrid = null;
        r.Geometry[0] = r.Geometry[0] with { Pass = false, Failures = new List<string> { "#2: volume rel diff 1.26E-05" } };
        var c = new RegressionCase
        {
            Name = "DABO (NX 12 save)",
            Expect = new RegressionExpectation { Verdict = Verdict.Failed, GeometryPass = false, SourceBodies = 16, RecoveredBodies = 16, PropertiesPass = true }
        };
        var o = RegressionCheck.Evaluate(c, r);
        Assert.Equal(RegressionStatus.Pass, o.Status);
        var item = new BatchItem { Index = 1, SourcePath = "a.prt", Case = c, Regression = o, Status = BatchItemStatus.Done, Verdict = Verdict.Failed };
        Assert.Equal("PASS (known failure, unchanged)", BatchReport.RegressionText(item));
        Assert.Equal("PASS", BatchReport.RegressionText(item with { Case = Case() }));

        // the same case recovering is an improvement, never a silent pass
        Assert.Equal(RegressionStatus.Improved, RegressionCheck.Evaluate(c, Recovered()).Status);
    }

    [Fact]
    public void Baseline_case_is_made_from_a_finished_job()
    {
        using var t = new TempDir();
        var spec = new JobSpec { JobId = "j1", SourcePath = @"C:\in\a.prt", ReferenceNx10Path = @"C:\in\b.prt", ToolVersion = "0.6.0" };
        var r = Recovered();
        r = r with { JobId = "j1" };
        r.SourceSha256 = "ABCDEF";
        ContractJson.Write(Path.Combine(t.Path, "job.json"), spec);
        ContractJson.Write(Path.Combine(t.Path, "result.json"), r);
        var c = RegressionCheck.CaseFromJob(t.Path);
        Assert.Equal("a", c.Name);
        Assert.Equal(@"C:\in\b.prt", c.Reference);
        Assert.Equal("ABCDEF", c.Sha256);
        Assert.Equal(39, c.Expect.MinHybridFeatures);
        Assert.Equal(16, c.Expect.RecoveredBodies);
        Assert.Equal("job j1 (tool 0.6.0)", c.Baseline);
        Assert.Equal(RegressionStatus.Pass, RegressionCheck.Evaluate(c, r).Status);

        r.EndedUtc = null;
        ContractJson.Write(Path.Combine(t.Path, "result.json"), r);
        Assert.Throws<InvalidDataException>(() => RegressionCheck.CaseFromJob(t.Path));
    }

    [Fact]
    public void Folder_input_takes_prt_files_in_a_stable_order_and_list_input_resolves_paths()
    {
        using var t = new TempDir();
        foreach (var n in new[] { "b.prt", "A.prt", "notes.txt" }) File.WriteAllText(Path.Combine(t.Path, n), "x");
        Directory.CreateDirectory(Path.Combine(t.Path, "sub"));
        File.WriteAllText(Path.Combine(t.Path, "sub", "c.prt"), "x");
        Assert.Equal(new[] { "A.prt", "b.prt" }, BatchInputs.FromFolder(t.Path, false).Select(i => Path.GetFileName(i.SourcePath)));
        Assert.Equal(3, BatchInputs.FromFolder(t.Path, true).Count);

        string list = Path.Combine(t.Path, "parts.tsv");
        File.WriteAllLines(list, new[] { "# parts to recover", "", "b.prt\tsub\\c.prt", "\"A.prt\"" });
        var items = BatchInputs.FromList(list);
        Assert.Equal(2, items.Count);
        Assert.Equal(Path.Combine(t.Path, "b.prt"), items[0].SourcePath);
        Assert.Equal(Path.Combine(t.Path, "sub", "c.prt"), items[0].ReferencePath);
        Assert.Null(items[1].ReferencePath);
        Assert.Equal(2, items[1].Index);

        File.WriteAllLines(list, new[] { "a\tb\tc" });
        Assert.Throws<FormatException>(() => BatchInputs.FromList(list));
    }

    [Fact]
    public async Task Missing_part_and_wrong_file_are_errors_and_already_recovered_parts_are_skipped()
    {
        using var t = new TempDir();
        string jobs = Path.Combine(t.Path, "jobs");
        var store = new JobStore(Path.Combine(jobs, "recovery.db"));
        string part = Path.Combine(t.Path, "a.prt");
        File.WriteAllText(part, "SPLMSSTR part bytes");
        string sha = FileIntegrity.Sha256(part);

        // an earlier finished job of this tool version recovered the same bytes, and its output still exists
        string jobDir = Path.Combine(jobs, "old");
        Directory.CreateDirectory(Path.Combine(jobDir, "output"));
        string output = Path.Combine(jobDir, "output", "a_NX10.prt");
        File.WriteAllText(output, "out");
        var spec = new JobSpec { JobId = "old", CreatedUtc = DateTimeOffset.UtcNow, SourcePath = part, JobDirectory = jobDir, ToolVersion = RecoveryPipeline.ToolVersion };
        ContractJson.Write(Path.Combine(jobDir, "job.json"), spec);
        store.UpsertJob(spec, new JobResult { JobId = "old", Verdict = Verdict.GeometryRecovered, OutputPart = output, EndedUtc = DateTimeOffset.UtcNow }, sha);

        var bp = new BatchProcessor(new RecoverySettings { JobsRoot = jobs }, new Dictionary<NxVersion, NxInstallation>(), store);
        var items = new List<BatchItem>
        {
            new() { Index = 1, SourcePath = part },
            new() { Index = 2, SourcePath = Path.Combine(t.Path, "gone.prt") }
        };
        var b = await bp.RunAsync("batch", t.Path, items, force: false);
        Assert.Equal(BatchItemStatus.Skipped, b.Items[0].Status);
        Assert.Equal("old", b.Items[0].SkippedBecause);
        Assert.Equal(output, b.Items[0].OutputPart);
        Assert.Equal(BatchItemStatus.Error, b.Items[1].Status);
        Assert.Contains("gone.prt", b.Items[1].Error);
        Assert.NotNull(b.EndedUtc);
        Assert.True(File.Exists(Path.Combine(b.Directory, "batch.json")));
        Assert.True(File.Exists(Path.Combine(b.Directory, "batch_report.html")));
        string csv = File.ReadAllText(Path.Combine(b.Directory, "batch_summary.csv"));
        Assert.StartsWith("\uFEFFindex,source,", csv);   // Excel-friendly UTF-8
        Assert.Contains(",Skipped,GeometryRecovered,", csv);
        string md = File.ReadAllText(Path.Combine(b.Directory, "batch_report.md"));
        Assert.Contains("Scope: every part is recovered as **geometry** (not parametric)", md);
        Assert.Contains("| Could not run | 1 |", md);
        Assert.Contains("Parts that need attention", md);

        // regression: the suite's SHA-256 does not match the file on disk -> error, the job never starts
        var c = new RegressionCase { Name = "real", Source = part, Sha256 = new string('0', 64) };
        var rb = await bp.RunAsync("regression", "suite.json", new List<BatchItem> { new() { Index = 1, SourcePath = part, Case = c } }, force: false);
        Assert.Equal(BatchItemStatus.Error, rb.Items[0].Status);
        Assert.Equal(RegressionStatus.Error, rb.Items[0].Regression!.Status);
        Assert.Contains("not the file the suite was made from", rb.Items[0].Error);
        Assert.Contains("**REGRESSION**", File.ReadAllText(Path.Combine(rb.Directory, "batch_report.md")));
    }

    [Fact]
    public void Unfinished_jobs_without_a_live_process_are_marked_interrupted()
    {
        using var t = new TempDir();
        var store = new JobStore(Path.Combine(t.Path, "recovery.db"));
        JobSpec Job(string id)
        {
            var d = Path.Combine(t.Path, id);
            Directory.CreateDirectory(d);
            return new JobSpec { JobId = id, CreatedUtc = DateTimeOffset.UtcNow, SourcePath = @"C:\a.prt", JobDirectory = d };
        }
        var crashed = Job("crashed"); var running = Job("running"); var done = Job("done");
        store.UpsertJob(crashed, new JobResult { JobId = "crashed" }, "S");
        store.UpsertJob(running, new JobResult { JobId = "running" }, "S");
        store.UpsertJob(done, new JobResult { JobId = "done", Verdict = Verdict.GeometryRecovered, EndedUtc = DateTimeOffset.UtcNow }, "S");
        using (JobLock.Acquire(running.JobDirectory))
        {
            Assert.True(JobLock.IsHeld(running.JobDirectory));
            Assert.Equal(new[] { "crashed" }, store.MarkInterrupted());
            Assert.Equal("Running", store.RecentJobs().Single(r => r.JobId == "running").Verdict);
        }
        var rows = store.RecentJobs().ToDictionary(r => r.JobId);
        Assert.Equal("Interrupted", rows["crashed"].Verdict);
        Assert.StartsWith("Interrupted: the job did not finish", rows["crashed"].Summary);
        Assert.Equal("Failed", rows["running"].Verdict);
        Assert.Equal("GeometryRecovered", rows["done"].Verdict);
        // once its process has gone, the formerly running job is marked too; nothing is marked twice
        Assert.Equal(new[] { "running" }, store.MarkInterrupted());
        Assert.Empty(store.MarkInterrupted());
    }

    [Fact]
    public void Csv_fields_are_quoted_when_needed()
    {
        Assert.Equal("plain", BatchReport.Csv("plain"));
        Assert.Equal("\"a,b\"", BatchReport.Csv("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", BatchReport.Csv("say \"hi\""));
    }
}
