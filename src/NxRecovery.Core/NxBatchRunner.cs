using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

/// <summary>
/// Runs one NX journal in batch (run_journal.exe) for ONE NX version, in its own process with a
/// clean environment: every inherited UGII_/UGS_/NX_ variable and every other NX folder on PATH
/// is removed, and only this version's variables are set. User dir and temp dir are private to
/// the run. Writes adapter_job / adapter_result contracts plus stdout/stderr next to the run.
/// Never touches the NX installation.
/// </summary>
public sealed class NxBatchRunner
{
    static readonly Regex NxVar = new(@"^(UGII_|UGS_|NX_|UGOPEN)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<AdapterResult> RunAsync(NxInstallation nx, AdapterJob job, OperationLog log, string step, CancellationToken ct)
    {
        if (!File.Exists(nx.RunJournal)) throw new FileNotFoundException("run_journal.exe not found for " + nx.Version, nx.RunJournal);
        if (!File.Exists(job.Journal)) throw new FileNotFoundException("journal not found", job.Journal);
        Directory.CreateDirectory(job.WorkDirectory);
        string tag = $"nx{(int)nx.Version}-{Path.GetFileNameWithoutExtension(job.Journal)}";
        ContractJson.Write(Path.Combine(job.WorkDirectory, tag + ".adapter_job.json"), job);

        string userDir = Directory.CreateDirectory(Path.Combine(job.WorkDirectory, $"ugii_user_nx{(int)nx.Version}")).FullName;
        string tmpDir = Directory.CreateDirectory(Path.Combine(job.WorkDirectory, $"ugii_tmp_nx{(int)nx.Version}")).FullName;

        var psi = new ProcessStartInfo(nx.RunJournal)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = job.WorkDirectory
        };
        psi.ArgumentList.Add(job.Journal);
        if (job.Args.Count > 0) { psi.ArgumentList.Add("-args"); foreach (var a in job.Args) psi.ArgumentList.Add(a); }

        foreach (var k in psi.Environment.Keys.ToList()) if (NxVar.IsMatch(k)) psi.Environment.Remove(k);
        psi.Environment["UGII_BASE_DIR"] = nx.BaseDir;
        psi.Environment["UGII_ROOT_DIR"] = Path.Combine(nx.BaseDir, "UGII") + "\\";
        psi.Environment["UGII_USER_DIR"] = userDir;
        psi.Environment["UGII_LANG"] = "english";
        psi.Environment["UGII_TMP_DIR"] = tmpDir;
        psi.Environment["TMP"] = tmpDir;
        psi.Environment["TEMP"] = tmpDir;
        string path = psi.Environment.TryGetValue("PATH", out var p) ? p ?? "" : "";
        var cleanPath = path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s.IndexOf(@"\Siemens\NX ", StringComparison.OrdinalIgnoreCase) < 0);
        psi.Environment["PATH"] = string.Join(';', new[] { nx.BinDir, Path.Combine(nx.BaseDir, "UGII") }.Concat(cleanPath));

        var envSnapshot = psi.Environment
            .Where(kv => NxVar.IsMatch(kv.Key) || kv.Key is "TMP" or "TEMP")
            .ToDictionary(kv => kv.Key, kv => kv.Value ?? "");

        log.Info(step, $"start NX {(int)nx.Version} batch: {Path.GetFileName(job.Journal)}",
            new Dictionary<string, object?> { ["exe"] = nx.RunJournal, ["args"] = job.Args, ["timeoutSec"] = job.TimeoutSec });

        string stdoutPath = Path.Combine(job.WorkDirectory, tag + ".stdout.log");
        string stderrPath = Path.Combine(job.WorkDirectory, tag + ".stderr.log");
        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("could not start " + nx.RunJournal);
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();

        bool timedOut = false, cancelled = false;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(job.TimeoutSec)))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
        {
            try { await proc.WaitForExitAsync(linked.Token); }
            catch (OperationCanceledException)
            {
                timedOut = timeout.IsCancellationRequested && !ct.IsCancellationRequested;
                cancelled = ct.IsCancellationRequested;
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                await proc.WaitForExitAsync(CancellationToken.None);
            }
        }
        sw.Stop();
        string stdout = await outTask, stderr = await errTask;
        await File.WriteAllTextAsync(stdoutPath, stdout, CancellationToken.None);
        await File.WriteAllTextAsync(stderrPath, stderr, CancellationToken.None);

        bool compileFailed = stdout.Contains("Compilation failed") || stderr.Contains("Compilation failed");
        bool written = job.ExpectedResultJson.Length > 0 && File.Exists(job.ExpectedResultJson);
        double? journalSeconds = written ? TryJournalSeconds(job.ExpectedResultJson) : null;

        var result = new AdapterResult
        {
            Nx = nx.Version, Executable = nx.RunJournal, ExitCode = proc.ExitCode, TimedOut = timedOut, Cancelled = cancelled,
            Seconds = Math.Round(sw.Elapsed.TotalSeconds, 2), JournalSeconds = journalSeconds, CompileFailed = compileFailed,
            StdoutPath = stdoutPath, StderrPath = stderrPath, ResultJsonWritten = written, Environment = envSnapshot
        };
        ContractJson.Write(Path.Combine(job.WorkDirectory, tag + ".adapter_result.json"), result);

        var level = (result.ExitCode != 0 || timedOut || compileFailed || !written) ? LogLevel.Warning : LogLevel.Info;
        log.Write(level, step, $"end NX {(int)nx.Version} batch: exit={result.ExitCode} {result.Seconds}s" +
            (journalSeconds is { } js ? $" (journal {js:0.0}s, startup ~{result.Seconds - js:0.0}s)" : "") +
            (timedOut ? " TIMED OUT" : "") + (cancelled ? " CANCELLED" : "") + (compileFailed ? " COMPILE FAILED" : "") +
            (written ? "" : " (no result json)"));
        if (compileFailed) log.Error(step, "journal compile output: " + stdout.Trim());
        return result;
    }

    static double? TryJournalSeconds(string jsonPath)
    {
        try
        {
            var n = JsonNode.Parse(File.ReadAllText(jsonPath));
            return n?["totalSeconds"]?.GetValue<double>();
        }
        catch { return null; }
    }
}
