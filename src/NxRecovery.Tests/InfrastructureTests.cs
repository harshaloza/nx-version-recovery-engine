using NxRecovery.Contracts;
using NxRecovery.Core;

namespace NxRecovery.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nxrec-test-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path, true); } catch { /* temp folder */ }
    }
}

public class FileIntegrityTests
{
    [Fact]
    public void Classifies_container_signatures()
    {
        Assert.Equal(PartContainer.OleCompound, FileIntegrity.Classify(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }));
        Assert.Equal(PartContainer.SplmContainer, FileIntegrity.Classify("SPLMSSTR"u8));
        Assert.Equal(PartContainer.Unknown, FileIntegrity.Classify("PK\x03\x04abcd"u8));
        Assert.Equal(PartContainer.Unknown, FileIntegrity.Classify(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Verified_copy_is_identical_read_only_and_never_overwrites()
    {
        using var t = new TempDir();
        string src = Path.Combine(t.Path, "a.prt");
        File.WriteAllBytes(src, "SPLMSSTR"u8.ToArray().Concat(Enumerable.Range(0, 100_000).Select(i => (byte)i)).ToArray());
        var fp = FileIntegrity.Fingerprint(src);
        Assert.Equal(PartContainer.SplmContainer, fp.Container);

        string dst = Path.Combine(t.Path, "job", "input", "source.prt");
        Assert.Equal(fp.Sha256, FileIntegrity.VerifiedCopy(src, dst, fp.Sha256));
        Assert.True(File.GetAttributes(dst).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(src).HasFlag(FileAttributes.ReadOnly));   // original attributes untouched
        Assert.Throws<IOException>(() => FileIntegrity.VerifiedCopy(src, dst, fp.Sha256));
        Assert.Equal(fp.Sha256, FileIntegrity.Sha256(src));
    }

    [Fact]
    public void Verified_copy_rejects_wrong_hash()
    {
        using var t = new TempDir();
        string src = Path.Combine(t.Path, "a.prt");
        File.WriteAllText(src, "SPLMSSTR data");
        Assert.Throws<IOException>(() => FileIntegrity.VerifiedCopy(src, Path.Combine(t.Path, "b.prt"), new string('0', 64)));
    }
}

public class JobStoreAndContractTests
{
    [Fact]
    public void Job_store_round_trips_jobs_and_steps()
    {
        using var t = new TempDir();
        var store = new JobStore(Path.Combine(t.Path, "recovery.db"));
        var spec = new JobSpec { JobId = "j1", CreatedUtc = DateTimeOffset.UtcNow, SourcePath = @"C:\x\a.prt", JobDirectory = @"C:\jobs\j1" };
        var res = new JobResult { JobId = "j1", Verdict = Verdict.GeometryRecovered, Summary = "ok", OutputPart = @"C:\jobs\j1\output\a_NX10.prt", EndedUtc = DateTimeOffset.UtcNow };
        store.UpsertJob(spec, res, "ABC");
        res.Verdict = Verdict.GeometryRecoveredWithWarnings;
        store.UpsertJob(spec, res, "ABC");
        store.UpsertStep("j1", new StepRecord { Name = StepName.Intake, Status = StepStatus.Succeeded, StartedUtc = DateTimeOffset.UtcNow, EndedUtc = DateTimeOffset.UtcNow });
        var rows = store.RecentJobs();
        var row = Assert.Single(rows);
        Assert.Equal("GeometryRecoveredWithWarnings", row.Verdict);
        Assert.Equal(@"C:\jobs\j1\output\a_NX10.prt", row.OutputPart);
    }

    [Fact]
    public void Job_result_never_claims_parametric_and_serialises_enums_as_text()
    {
        using var t = new TempDir();
        var r = new JobResult { JobId = "j", Verdict = Verdict.GeometryRecovered };
        r.Steps.Add(new StepRecord { Name = StepName.Nx10Rebuild, Status = StepStatus.Warning });
        string f = Path.Combine(t.Path, "result.json");
        ContractJson.Write(f, r);
        string json = File.ReadAllText(f);
        Assert.Contains("\"verdict\": \"GeometryRecovered\"", json);
        Assert.Contains("\"recoveryScope\": \"Geometry\"", json);
        Assert.Contains("\"parametricRecovered\": false", json);
        Assert.Contains("\"Nx10Rebuild\"", json);
        var back = ContractJson.Read<JobResult>(f);
        Assert.Equal(Verdict.GeometryRecovered, back.Verdict);
        Assert.False(back.ParametricRecovered);
        Assert.False(File.Exists(f + ".tmp"));
    }
}

public class ReportTests
{
    [Fact]
    public void Report_states_geometry_scope_and_escapes_html()
    {
        using var t = new TempDir();
        var spec = new JobSpec { JobId = "j", SourcePath = @"C:\in\<odd> & name.prt", JobDirectory = t.Path, ToolVersion = "test" };
        var res = new JobResult { JobId = "j", Verdict = Verdict.GeometryRecovered, Summary = "Geometry recovered.", SourceUnchanged = true, StartedUtc = DateTimeOffset.UtcNow };
        res.NotRecovered.Add(new MissingItem("Feature history", "Not carried.", 690));
        var (md, html) = ReportWriter.Write(new ReportInput { Spec = spec, Result = res }, Path.Combine(t.Path, "report"));
        string m = File.ReadAllText(md), h = File.ReadAllText(html);
        Assert.Contains("Geometry recovered (not parametric)", m);
        Assert.Contains("| Parametric recovery | No.", m);
        Assert.Contains("| Feature history | 690 |", m);
        Assert.Contains("&lt;odd&gt; &amp; name.prt", h);
        Assert.DoesNotContain("<odd>", h);
    }

    [Fact]
    public void Accepted_hybrid_is_reported_as_partial_never_as_parametric()
    {
        using var t = new TempDir();
        var spec = new JobSpec { JobId = "j", SourcePath = @"C:\in\a.prt", JobDirectory = t.Path, ToolVersion = "test" };
        var res = new JobResult { JobId = "j", Verdict = Verdict.GeometryRecovered, Summary = "Geometry recovered.", SourceUnchanged = true, StartedUtc = DateTimeOffset.UtcNow };
        res.Hybrid = new HybridResult
        {
            Accepted = true, Status = "accepted", OutputPart = @"C:\out\a_NX10_hybrid.prt", SourceFeatures = 690, LiveBodies = 16,
            BodiesWithFeatures = 8, FeaturesRecreated = 24, SketchesCreated = 15
        };
        res.Hybrid.Groups.Add(new HybridGroup { SourceBody = "EXTRUDE(326)", Features = { "BLEND(433)" }, Scripted = true, Kept = true, FeaturesCreated = 1, Reason = "matches" });
        res.Hybrid.Groups.Add(new HybridGroup { SourceBody = "X(1)", Features = { "BLEND(2)" }, Scripted = true, Kept = false, Reason = "NX 10 result not kept" });
        var (md, _) = ReportWriter.Write(new ReportInput { Spec = spec, Result = res }, Path.Combine(t.Path, "report"));
        string m = File.ReadAllText(md);
        Assert.Contains("| Parametric recovery | No.", m);
        Assert.Contains("24 of 690 source features re-created", m);
        Assert.Contains("this is not full parametric recovery", m);
        Assert.Contains("| X(1) | BLEND(2) | FAIL: final geometry imported |", m);
        Assert.Contains(@"| Hybrid part (Phase 4) | C:\out\a_NX10_hybrid.prt |", m);

        string f = Path.Combine(t.Path, "result.json");
        ContractJson.Write(f, res);
        var back = ContractJson.Read<JobResult>(f);
        Assert.False(back.ParametricRecovered);
        Assert.Equal("Geometry", back.RecoveryScope);
        Assert.Equal(24, back.Hybrid!.FeaturesRecreated);
    }
}
