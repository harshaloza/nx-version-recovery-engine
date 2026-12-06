using Microsoft.Data.Sqlite;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

public sealed record JobRow(string JobId, DateTimeOffset CreatedUtc, string SourcePath, string SourceSha256, string? ReferencePath,
    string JobDirectory, string Verdict, string Summary, string? OutputPart, string? ReportHtml, DateTimeOffset? EndedUtc);

/// <summary>job.lock in a job folder: held open (exclusively) by the process running the job, for as long as it runs.</summary>
public static class JobLock
{
    public const string FileName = "job.lock";

    public static FileStream Acquire(string jobDirectory)
    {
        var fs = new FileStream(Path.Combine(jobDirectory, FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        fs.SetLength(0);
        var w = System.Text.Encoding.UTF8.GetBytes($"pid {Environment.ProcessId} on {Environment.MachineName} since {DateTimeOffset.UtcNow:o}\n");
        fs.Write(w); fs.Flush();
        return fs;
    }

    /// <summary>True while another process holds the job's lock. A missing lock means no live process (older jobs had none).</summary>
    public static bool IsHeld(string jobDirectory)
    {
        string p = Path.Combine(jobDirectory, FileName);
        if (!File.Exists(p)) return false;
        try { using var fs = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }
}

/// <summary>SQLite job history (jobs + steps). The job folder and its JSON files remain the full record.</summary>
public sealed class JobStore
{
    readonly string _cs;
    public string DatabasePath { get; }

    public JobStore(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS jobs(
              job_id TEXT PRIMARY KEY, created_utc TEXT NOT NULL, source_path TEXT NOT NULL, source_sha256 TEXT NOT NULL,
              reference_path TEXT, job_dir TEXT NOT NULL, verdict TEXT NOT NULL, summary TEXT NOT NULL,
              output_part TEXT, report_html TEXT, ended_utc TEXT);
            CREATE TABLE IF NOT EXISTS steps(
              job_id TEXT NOT NULL, name TEXT NOT NULL, status TEXT NOT NULL, started_utc TEXT, ended_utc TEXT,
              seconds REAL, message TEXT, PRIMARY KEY(job_id, name));
            CREATE INDEX IF NOT EXISTS ix_jobs_created ON jobs(created_utc);
            """);
    }

    SqliteConnection Open() { var c = new SqliteConnection(_cs); c.Open(); return c; }

    static void Exec(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void UpsertJob(JobSpec spec, JobResult result, string sourceSha)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO jobs(job_id, created_utc, source_path, source_sha256, reference_path, job_dir, verdict, summary, output_part, report_html, ended_utc)
            VALUES($id,$cr,$sp,$sh,$rp,$jd,$v,$su,$op,$rh,$en)
            ON CONFLICT(job_id) DO UPDATE SET verdict=$v, summary=$su, output_part=$op, report_html=$rh, ended_utc=$en, source_sha256=$sh;
            """,
            ("$id", spec.JobId), ("$cr", spec.CreatedUtc.ToString("o")), ("$sp", spec.SourcePath), ("$sh", sourceSha),
            ("$rp", spec.ReferenceNx10Path), ("$jd", spec.JobDirectory), ("$v", result.Verdict.ToString()), ("$su", result.Summary),
            ("$op", result.OutputPart), ("$rh", result.ReportHtml), ("$en", result.EndedUtc?.ToString("o")));
    }

    public void UpsertStep(string jobId, StepRecord s)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO steps(job_id, name, status, started_utc, ended_utc, seconds, message) VALUES($j,$n,$st,$s,$e,$sec,$m)
            ON CONFLICT(job_id, name) DO UPDATE SET status=$st, started_utc=$s, ended_utc=$e, seconds=$sec, message=$m;
            """,
            ("$j", jobId), ("$n", s.Name.ToString()), ("$st", s.Status.ToString()), ("$s", s.StartedUtc?.ToString("o")),
            ("$e", s.EndedUtc?.ToString("o")), ("$sec", s.Seconds), ("$m", s.Message));
    }

    public const string InterruptedVerdict = "Interrupted";

    public const string RunningVerdict = "Running";

    /// <summary>Newest first. A job still running (no end time, its job.lock held) shows as Running, not as its placeholder verdict.</summary>
    public IReadOnlyList<JobRow> RecentJobs(int limit = 200) =>
        Query("SELECT job_id, created_utc, source_path, source_sha256, reference_path, job_dir, verdict, summary, output_part, report_html, ended_utc FROM jobs ORDER BY created_utc DESC LIMIT $l",
              ("$l", limit))
        .Select(j => j.EndedUtc is null && j.Verdict != InterruptedVerdict && JobLock.IsHeld(j.JobDirectory)
            ? j with { Verdict = RunningVerdict, Summary = "Running." } : j)
        .ToList();

    /// <summary>Finished jobs of the same file (by SHA-256) that recovered it or found no recovery needed, newest first.</summary>
    public IReadOnlyList<JobRow> SuccessfulJobsFor(string sha256) =>
        Query("""
            SELECT job_id, created_utc, source_path, source_sha256, reference_path, job_dir, verdict, summary, output_part, report_html, ended_utc FROM jobs
            WHERE source_sha256 = $s AND ended_utc IS NOT NULL AND verdict IN ('GeometryRecovered', 'GeometryRecoveredWithWarnings', 'NoRecoveryNeeded')
            ORDER BY created_utc DESC
            """, ("$s", sha256));

    /// <summary>
    /// Jobs that never finished (no end time) and whose process is gone are marked Interrupted. A running job holds
    /// job.lock in its folder open; a job folder whose lock can be opened (or that has none) belongs to no live process.
    /// Only the history row changes: the job folder keeps everything that was written. Returns the job ids marked.
    /// </summary>
    public IReadOnlyList<string> MarkInterrupted()
    {
        var open = Query("SELECT job_id, created_utc, source_path, source_sha256, reference_path, job_dir, verdict, summary, output_part, report_html, ended_utc FROM jobs WHERE ended_utc IS NULL AND verdict <> $v",
                         ("$v", InterruptedVerdict));
        var marked = new List<string>();
        foreach (var j in open)
        {
            if (JobLock.IsHeld(j.JobDirectory)) continue;
            using var c = Open();
            Exec(c, "UPDATE jobs SET verdict = $v, summary = $s WHERE job_id = $id AND ended_utc IS NULL",
                 ("$v", InterruptedVerdict), ("$id", j.JobId),
                 ("$s", "Interrupted: the job did not finish (its process ended before the report was written). The job folder keeps everything written so far; nothing in it was delivered."));
            marked.Add(j.JobId);
        }
        return marked;
    }

    IReadOnlyList<JobRow> Query(string sql, params (string, object)[] ps)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<JobRow>();
        while (r.Read())
            list.Add(new JobRow(r.GetString(0), DateTimeOffset.Parse(r.GetString(1)), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetString(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
                r.IsDBNull(10) ? null : DateTimeOffset.Parse(r.GetString(10))));
        return list;
    }
}
