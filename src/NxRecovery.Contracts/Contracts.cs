using System.Text.Json;
using System.Text.Json.Serialization;

namespace NxRecovery.Contracts;

// JSON job contracts. Every job writes job.json (JobSpec) and result.json (JobResult);
// every NX process writes adapter_job.json (AdapterJob) and adapter_result.json (AdapterResult).

public sealed record Tolerances
{
    public double RelVolume { get; init; } = 1e-6;
    public double RelArea { get; init; } = 1e-6;
    public double BboxMm { get; init; } = 1e-4;
    public double CurveLengthRel { get; init; } = 1e-6;
    public double CurvePositionMm { get; init; } = 1e-4;
}

public sealed record JobSpec
{
    public const int CurrentSchema = 1;
    public int Schema { get; init; } = CurrentSchema;
    public string JobId { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    /// <summary>The NX 12-saved part to recover. Never modified; only a verified copy is opened.</summary>
    public string SourcePath { get; init; } = "";
    /// <summary>Optional: the original NX 10 part, used only as a validation reference.</summary>
    public string? ReferenceNx10Path { get; init; }
    public Tolerances Tolerances { get; init; } = new();
    public string JobDirectory { get; init; } = "";
    public string Machine { get; init; } = Environment.MachineName;
    public string ToolVersion { get; init; } = "";
}

public enum NxVersion { Nx10 = 10, Nx12 = 12 }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StepName
{
    Intake, Nx10Precheck, Nx12InspectExport, Nx10Rebuild, Nx10Verify,
    ReferenceVerify, CompareGeometry,
    // Phase 6: only when a body fails on volume or area alone, and an NX 10 reference was given
    ControlMeasure,
    CompareProperties,
    // Phase 4 (optional, never fails the job): seeded tail replay into a second, hybrid NX 10 part
    FeatureExtract, HybridRebuild, HybridVerify, HybridCompare,
    SourceIntegrity, Report
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StepStatus { Pending, Running, Succeeded, Warning, Failed, Skipped }

public sealed record StepRecord
{
    public StepName Name { get; init; }
    public StepStatus Status { get; set; } = StepStatus.Pending;
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public string Message { get; set; } = "";
    public List<string> Artifacts { get; init; } = new();
    public double? Seconds => StartedUtc is { } s && EndedUtc is { } e ? (e - s).TotalSeconds : null;
}

/// <summary>Request for one isolated NX batch process.</summary>
public sealed record AdapterJob
{
    public NxVersion Nx { get; init; }
    public string Journal { get; init; } = "";
    public IReadOnlyList<string> Args { get; init; } = Array.Empty<string>();
    public string WorkDirectory { get; init; } = "";
    public int TimeoutSec { get; init; } = 1800;
    /// <summary>The JSON file the journal is expected to write.</summary>
    public string ExpectedResultJson { get; init; } = "";
}

public sealed record AdapterResult
{
    public NxVersion Nx { get; init; }
    public string Executable { get; init; } = "";
    public int ExitCode { get; init; }
    public bool TimedOut { get; init; }
    public bool Cancelled { get; init; }
    public double Seconds { get; init; }
    /// <summary>Seconds the journal reported for its own work (when it reports it); the rest is NX startup.</summary>
    public double? JournalSeconds { get; init; }
    public bool CompileFailed { get; init; }
    public string StdoutPath { get; init; } = "";
    public string StderrPath { get; init; } = "";
    public bool ResultJsonWritten { get; init; }
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Verdict
{
    /// <summary>All geometry acceptance criteria passed. Geometry only: never parametric.</summary>
    GeometryRecovered,
    /// <summary>Geometry acceptance criteria passed, but some non-geometric data differs or was not carried.</summary>
    GeometryRecoveredWithWarnings,
    /// <summary>The input already opens in NX 10; nothing to recover.</summary>
    NoRecoveryNeeded,
    Failed
}

public sealed record GeometrySummary
{
    public string Against { get; init; } = "";
    public bool Pass { get; init; }
    public int SourceBodies { get; init; }
    public int RecoveredBodies { get; init; }
    public int ExcludedNonLiveSource { get; init; }
    public double SourceVolumeMm3 { get; init; }
    public double RecoveredVolumeMm3 { get; init; }
    public double SourceAreaMm2 { get; init; }
    public double RecoveredAreaMm2 { get; init; }
    public double? MaxRelVolumeDiff { get; init; }
    public double? MaxRelAreaDiff { get; init; }
    public double? MaxBboxDiffMm { get; init; }
    public List<string> Failures { get; init; } = new();
    /// <summary>Bodies that failed on volume or area alone and passed only on the control measurement (see
    /// <see cref="ControlMeasurement"/>). The Max* values above are still the direct, uncorrected differences.</summary>
    public List<string> PassedOnControl { get; init; } = new();
}

/// <summary>
/// Phase 6 control measurement for one recovered body that failed acceptance on volume or area alone: the body of the
/// original NX 10 part and the recovered body, each exported by NX 10 from its own part and imported into one empty part,
/// measured the same way. NX measures a body inside its own part slightly differently from the same body after a
/// Parasolid transfer, so this shows whether the difference comes from the recovery or from measuring.
/// </summary>
public sealed record ControlMeasurement
{
    public int RecoveredIndex { get; init; }
    public int ReferenceIndex { get; init; }
    public string ReferenceBody { get; init; } = "";
    /// <summary>The failure of the direct comparison (e.g. "volume rel diff 1.26E-05").</summary>
    public string DirectFailure { get; init; } = "";
    public double? ReferenceInPartVolumeMm3 { get; init; }
    public double? RecoveredInPartVolumeMm3 { get; init; }
    public double? ReferenceVolumeMm3 { get; init; }
    public double? RecoveredVolumeMm3 { get; init; }
    public double? ReferenceAreaMm2 { get; init; }
    public double? RecoveredAreaMm2 { get; init; }
    public int? ReferenceFaces { get; init; }
    public int? RecoveredFaces { get; init; }
    public int? ReferenceEdges { get; init; }
    public int? RecoveredEdges { get; init; }
    public bool SameFaceTypes { get; init; }
    public double? RelVolume { get; init; }
    public double? RelArea { get; init; }
    public bool Pass { get; init; }
    public string Note { get; init; } = "";
}

public sealed record PropertySummary
{
    public bool Pass { get; init; }
    public int BodiesCompared { get; init; }
    public int BodiesPass { get; init; }
    public int CurvesSource { get; init; }
    public int CurvesPass { get; init; }
    public int CurvesExtra { get; init; }
    public int PartAttributeIssues { get; init; }
    public int LayerStateMismatches { get; init; }
    public bool WorkLayerMatch { get; init; }
    public int CategoryIssues { get; init; }
    public List<string> RenamedAttributes { get; init; } = new();
    public List<string> Issues { get; init; } = new();
}

public sealed record MissingItem(string Category, string Detail, int Count);

public sealed record JobResult
{
    public int Schema { get; init; } = 1;
    public string JobId { get; init; } = "";
    public Verdict Verdict { get; set; } = Verdict.Failed;
    /// <summary>Scope of the primary output part: always "Geometry".</summary>
    public string RecoveryScope { get; init; } = "Geometry";
    /// <summary>Full parametric recovery (the complete feature history, sketches, expressions and dependencies).
    /// Not performed and never claimed. Partial feature recovery is reported separately in <see cref="Hybrid"/>.</summary>
    public bool ParametricRecovered { get; init; } = false;
    /// <summary>Phase 4: the optional hybrid part (exact geometry plus re-created NX 10 features for the last features of
    /// some bodies). Null when not attempted.</summary>
    public HybridResult? Hybrid { get; set; }
    public string Summary { get; set; } = "";
    public string? OutputPart { get; set; }
    public string? ReportMarkdown { get; set; }
    public string? ReportHtml { get; set; }
    public string SourceSha256 { get; set; } = "";
    public bool SourceUnchanged { get; set; }
    public string SourceContainer { get; set; } = "";
    public string? SourceLastSavedBy { get; set; }
    public List<GeometrySummary> Geometry { get; init; } = new();
    public PropertySummary? Properties { get; set; }
    /// <summary>Phase 6: control measurements, made only for bodies that failed on volume or area alone.</summary>
    public List<ControlMeasurement> ControlMeasurements { get; init; } = new();
    public List<MissingItem> NotRecovered { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public List<StepRecord> Steps { get; init; } = new();
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
}

/// <summary>One live body in the hybrid part.</summary>
public sealed record HybridGroup
{
    public string SourceBody { get; init; } = "";
    /// <summary>Source features (journal ids) planned for re-creation, in timeline order.</summary>
    public List<string> Features { get; init; } = new();
    /// <summary>The features passed the planner's checks and were sent to NX 10.</summary>
    public bool Scripted { get; set; }
    /// <summary>NX 10 re-created them and the body matched the source; otherwise the final body was imported.</summary>
    public bool Kept { get; set; }
    public int FeaturesCreated { get; set; }
    public int SketchesCreated { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>
/// Phase 4 hybrid part. Every body is either rebuilt from its exact state before its last features (a "seed") plus those
/// features re-created as real NX 10 features, or imported as final geometry. The part is accepted only if it passes the
/// same geometry and property comparison as the primary part. Earlier history is not carried: this is partial feature
/// recovery, never full parametric recovery.
/// </summary>
public sealed record HybridResult
{
    public bool Accepted { get; set; }
    public string Status { get; set; } = "";
    /// <summary>The accepted hybrid part (in output/); null when not accepted.</summary>
    public string? OutputPart { get; set; }
    public int SourceFeatures { get; set; }
    public int LiveBodies { get; set; }
    public int BodiesWithFeatures { get; set; }
    public int FeaturesRecreated { get; set; }
    public int SketchesCreated { get; set; }
    /// <summary>Feature types in the hybrid part as a fresh NX 10 process lists them after opening the saved file.</summary>
    public Dictionary<string, int> Nx10FeatureTypes { get; init; } = new();
    public List<HybridGroup> Groups { get; init; } = new();
    public List<GeometrySummary> Geometry { get; init; } = new();
    public PropertySummary? Properties { get; set; }
}

// ---------------------------------------------------------------- Phase 6: batches and regression

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BatchItemStatus
{
    Pending,
    /// <summary>A recovery job ran (its verdict says how it went).</summary>
    Done,
    /// <summary>Not run: the same file (SHA-256) was already recovered in an earlier job, or earlier in this batch.</summary>
    Skipped,
    /// <summary>The job could not be started or crashed (file vanished, unreadable, ...).</summary>
    Error,
    /// <summary>The batch was cancelled before this item ran.</summary>
    NotRun
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RegressionStatus { Pass, Improved, Regression, Error }

/// <summary>What a regression case must reproduce. Null fields are not checked.</summary>
public sealed record RegressionExpectation
{
    public Verdict Verdict { get; init; }
    public int? SourceBodies { get; init; }
    public int? RecoveredBodies { get; init; }
    /// <summary>Every geometry comparison of the job must pass (true) or the check is not made (null).</summary>
    public bool? GeometryPass { get; init; }
    public bool? PropertiesPass { get; init; }
    public bool? HybridAccepted { get; init; }
    /// <summary>Fewer re-created hybrid features is a regression; more is reported as an improvement.</summary>
    public int? MinHybridFeatures { get; init; }
}

public sealed record RegressionCase
{
    public string Name { get; init; } = "";
    public string Source { get; init; } = "";
    public string? Reference { get; init; }
    /// <summary>SHA-256 of the source: a different file under the same name is an error, never a pass.</summary>
    public string Sha256 { get; init; } = "";
    public RegressionExpectation Expect { get; init; } = new();
    /// <summary>Where the expectation came from (job id, date), for the report.</summary>
    public string? Baseline { get; init; }
}

public sealed record RegressionSuite
{
    public int Schema { get; init; } = 1;
    public string Name { get; init; } = "";
    public List<RegressionCase> Cases { get; init; } = new();
}

public sealed record RegressionOutcome
{
    public RegressionStatus Status { get; init; }
    /// <summary>One line per check: what was expected and what the job gave.</summary>
    public List<string> Checks { get; init; } = new();
    public List<string> Regressions { get; init; } = new();
    public List<string> Improvements { get; init; } = new();
}

public sealed record BatchItem
{
    public int Index { get; init; }
    public string SourcePath { get; init; } = "";
    public string? ReferencePath { get; init; }
    /// <summary>Regression runs: the case this item checks.</summary>
    public RegressionCase? Case { get; init; }
    public BatchItemStatus Status { get; set; } = BatchItemStatus.Pending;
    public string SourceSha256 { get; set; } = "";
    public long SourceBytes { get; set; }
    public string? JobId { get; set; }
    public string? JobDirectory { get; set; }
    public Verdict? Verdict { get; set; }
    public string Summary { get; set; } = "";
    public string? OutputPart { get; set; }
    public string? ReportHtml { get; set; }
    public bool? HybridAccepted { get; set; }
    public string? HybridPart { get; set; }
    public int HybridFeatures { get; set; }
    public bool? SourceUnchanged { get; set; }
    public int Warnings { get; set; }
    public double? Seconds { get; set; }
    public string? Error { get; set; }
    /// <summary>Skipped: the job that already recovered this file.</summary>
    public string? SkippedBecause { get; set; }
    public RegressionOutcome? Regression { get; set; }
}

public sealed record BatchResult
{
    public int Schema { get; init; } = 1;
    public string BatchId { get; init; } = "";
    /// <summary>"batch" or "regression".</summary>
    public string Kind { get; init; } = "batch";
    public string Input { get; init; } = "";
    public string Directory { get; init; } = "";
    public string ToolVersion { get; init; } = "";
    public string Machine { get; init; } = Environment.MachineName;
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? EndedUtc { get; set; }
    public bool Cancelled { get; set; }
    /// <summary>Batch scope is the same as a job's: geometry recovery; hybrid parts are partial feature recovery.</summary>
    public string RecoveryScope { get; init; } = "Geometry";
    public bool ParametricRecovered { get; init; } = false;
    public List<BatchItem> Items { get; init; } = new();
}

public static class ContractJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void Write<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, overwrite: true);
    }

    public static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException("empty contract file: " + path);
}
