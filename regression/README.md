# Regression corpus

| File | What it is |
|---|---|
| `corpus.tsv` | The parts, one per line: `source[TAB original NX 10 reference]`. Use it with `nxrecover batch`. |
| `suite.json` | The regression suite: each case's file is pinned by SHA-256, and its expected results come from a baseline job (tool 0.6.0). |
| `hashes_before.txt` | SHA-256 prefixes of the three originals before the Phase 6 runs. They were identical after every run. |
| `negative_control/suite_wrong_sha.json` | A case whose SHA-256 does not match the file. The run must fail (exit 1), never pass. |
| `*_console.log` | Console output of the Phase 6 runs. |
| `gui_batch_check.ps1`, `gui_check.tsv`, `gui_batch_check.log` | Drives a two-part batch through the desktop app's Batch tab (UI Automation) and reads the result back. |
| `new_parts.tsv` | The four part pairs added on 2026-12-06 (CAP BASE, CAP MAIN, DABO, RING). Each NX 12 save is listed with its original NX 10 working file as reference, and each NX 10 original is also listed on its own. |
| `corpus_v2.tsv` | `corpus.tsv` plus `new_parts.tsv`: 11 parts |
| `hashes_new_parts_before.txt` | SHA-256 of the eight new files before any run |
| `suite_v3.json` | **Current suite**: the same 11 parts, with the baseline from tool 0.6.1 (DABO: recovered with warnings, after the control measurement). `suite_v3.generated.json` is the file exactly as `regress-baseline` wrote it. |
| `suite_v2.json` | Regression suite over the 11 parts (baseline jobs: tool 0.6.0). Case names are edited to say which file is the NX 12 save and which is the NX 10 original, and the DABO case carries a note. `suite_v2.generated.json` is the file exactly as `regress-baseline` wrote it. |

**DABO (NX 12 save)** failed in tool 0.6.0: one body's volume was 1.26e-5 relative from the source (the limit is 1e-6), and `suite_v2.json` records that as a known failure. The cause is how NX measures a body inside its own part, not the recovery (`phase6/runs/20261206-dabo-diag/FINDINGS.md`). Tool 0.6.1 adds a **control measurement**: the original NX 10 body and the recovered body are measured after the same NX 10 transfer. DABO now passes on it and is reported as *recovered with warnings*. The tolerances are unchanged (`PHASE6_REPORT.md`, section 2b).

Re-run the suite after any change to the engine. `suite_v3.json` covers all 11 parts (about 35 minutes); `suite.json` covers the first three (about 3 minutes):

```powershell
dotnet run --project src\NxRecovery.Cli -- regress regression\suite_v3.json
```

The exit code is 0 when every case passes or improves. It is 1 when any case has a regression, cannot run, or the run is cancelled. The report is written to `jobs\batches\<id>-regression-<x>\batch_report.html`.

To add a case or accept a new baseline, recover the part, then build a new suite from finished jobs. An existing suite is never overwritten:

```powershell
dotnet run --project src\NxRecovery.Cli -- regress-baseline <job folder> <job folder> ... --out regression\suite_v4.json
```

When a case is marked IMPROVED (for example, more hybrid features), make a new baseline from that run's jobs.
