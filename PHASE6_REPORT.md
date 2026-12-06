# Phase 6 report: regression, batch processing, production reporting

Date: 2026-12-05. Builds on Phase 5 (`PHASE5_REPORT.md`). Version 0.6.0; 0.6.1 adds the control measurement (section 2b). Apart from that step, the recovery engine is unchanged in this phase. Phase 6 adds the tools to run it on many parts and to show that a new version still gives the same results. Scope is unchanged: **geometry recovery**. Hybrid parts are partial feature recovery, never parametric recovery. Batch and regression reports say so at the top, and `batch.json` carries `recoveryScope: "Geometry"` and `parametricRecovered: false`.

## 1. Summary

| Capability | What was built | Shown on real data |
|---|---|---|
| **Batch processing** | `nxrecover batch <folder \| list.tsv>` and a **Batch** tab in the desktop app. Parts run one job each, one after the other. A failing part never stops the batch. | 3 parts in 277 s: 2 geometry recovered (one with an accepted 39-feature hybrid), 1 no recovery needed. Exit 0. |
| **Skip already-handled parts** | A part with the same SHA-256 that this tool version already recovered (with its output still on disk) is skipped. Duplicates within a batch are skipped too. `--force` re-runs. A new tool version always re-runs. | Second batch over the same list: 3/3 skipped in 1.3 s, each pointing at its earlier job |
| **Regression suite** | `regress-baseline` makes a suite from finished jobs, pinning each file by SHA-256. `regress` re-runs every case as a fresh job and grades it PASS, IMPROVED, REGRESSION or ERROR. | `regression/suite.json`: 3/3 PASS, exit 0. The negative control (wrong SHA-256) gives ERROR, exit 1. |
| **Production reporting** | Each batch folder `jobs\batches\<id>\` holds `batch.json` (machine-readable), `batch_summary.csv` (UTF-8 with BOM, opens in Excel) and `batch_report.md/.html`. They are rewritten after every part, so an interrupted batch still documents what finished. | Reports in `jobs\batches\20261205-233141-batch-2A08` and `...-233700-regression-98C6` |
| **Desktop batch** | The Batch tab, driven through the real window by UI Automation (`regression/gui_batch_check.ps1`) | 2 parts, re-run ticked: no recovery needed + geometry recovered in 22 s. The banner, row results and `jobs\batches\20261206-022238-batch-32A4` are complete, and the originals are unchanged. |
| **Interrupted jobs** | Every job holds `job.lock` in its folder open while it runs. A job with no end time whose lock is free is marked **Interrupted** in the history. A running job shows as **Running**. | Two real Phase 3 jobs stopped mid-run (`…-0A69`, `…-711F`) are now listed as Interrupted instead of Failed. A job running in another process was correctly left alone. |

The three originals were unchanged after every run: SHA-256 `AE429135…`, `CD59846E…`, `58A8C7A8…`.

## 2. Regression corpus and suite

`regression/corpus.tsv` lists the only real and synthetic parts available:

| Case | Expected (baseline job, tool 0.6.0) | Regression run |
|---|---|---|
| `CREATED IN NX 10 SAVE IN NX 12.prt`, with `CREATED IN NX 10.prt` as reference | Geometry recovered: 16/16 bodies, both comparisons PASS, properties PASS, hybrid accepted with ≥ 39 features | **PASS** (171 s) |
| `CREATED IN NX 10.prt` | No recovery needed | **PASS** (9 s) |
| `synthetic_nx12.prt` (Phase 3) | Geometry recovered: 2/2 bodies, properties PASS, hybrid not accepted (no supported features) | **PASS** (11 s) |

**What each case checks:**
- **Always:** the original was proven unchanged, and the result claims nothing beyond geometry.
- **The verdict:** "no recovery needed" must stay exactly that. A better verdict is an improvement.
- **Geometry:** the result passes, with the expected number of source and recovered bodies.
- **Properties:** they still pass.
- **Hybrid:** the hybrid part is accepted, and the number of re-created features is at least the baseline. Fewer is a regression; more is an improvement, so the baseline can be renewed.

A file whose SHA-256 differs from the suite is an error, never a pass. This catches a different file saved under a known name.

### 2a. Corpus v2: four more real parts (2026-12-06)

The user added four parts, each as an NX 12 save with its **original NX 10 working file** (`phase1/samples/incoming/nx12/` and `.../nx10/`). Each NX 12 save is recovered with its NX 10 original as the reference, and each NX 10 original is also run on its own. That makes 11 cases in `regression/suite_v2.json`; `suite.json` is kept unchanged.

| Case | Baseline (batch `20261206-074934-batch-734E`) | Regression run `20261206-085218-regression-3D5C` |
|---|---|---|
| CAP BASE (NX 12 save) | Geometry recovered, 32/32 bodies, hybrid accepted with 30 features | PASS (33 s) |
| CAP MAIN (NX 12 save) | Geometry recovered, 30/30 bodies, hybrid accepted with 16 features | PASS (274 s) |
| **DABO (NX 12 save)** | **Failed**: 15/15 bodies present, but body 2 volume differs by 1.26e-5 relative (limit 1e-6) | PASS: failed in the same way (689 s) |
| RING (NX 12 save) | Geometry recovered, 27/27 bodies, hybrid accepted with 30 features | PASS (49 s) |
| CAP BASE, CAP MAIN, DABO, RING (NX 10 originals) | No recovery needed | PASS (3 s, 50 s, 219 s, 6 s) |
| The three Phase 6 cases | as in the table above | PASS (173 s, 10 s, 11 s) |

**Result: 11/11 PASS, exit 0, 1517 s in all.** All eight new files had the same SHA-256 after both runs as before (`regression/hashes_new_parts_before.txt`).

**DABO, body 2 (UNPARAMETERIZED_FEATURE(1)): the cause of the failure.** Area (2.1e-7) and bounding box match, and so do all the other bodies. Only the volume differs:

| Body 2 measured… | Volume mm³ |
|---|---|
| in the original NX 10 part, by NX 10 | 108698.5378 |
| in the NX 12 save, by NX 12 | 108698.5350 |
| original NX 10 body, exported by **NX 10 itself** and imported into an empty part | **108697.1665** |
| recovered body (NX 12 Parasolid v27.0 export), imported into an empty part | **108697.1665** |

A diagnostic journal (`Nx10BodyDiff.cs`, run in NX 10 on a verified copy, saving nothing) compared the two transferred bodies:
- volume and area agree to about 1e-13;
- both have 1858 faces and 3775 edges, with the same face types;
- every face pairs 1:1 by type and bounding box within 1e-5 mm.

The 1.4 mm³ difference therefore comes from transferring this freeform body through Parasolid at all, even NX 10's own export. It is not caused by NX 12 or by the recovery. Evidence: `phase6/runs/20261206-dabo-diag/` (`FINDINGS.md`, `nx10_b/body_diff.json`). The first attempt, which subtracted the bodies, ran past 25 minutes; it is kept there with a note.

**Decision (2026-12-06): control measurement, tool 0.6.1.** With your agreement, the comparison gained a control step (section 2b). The tolerances are unchanged, and DABO is now reported as **recovered with warnings**, never as a plain pass.

### 2b. Control measurement (tool 0.6.1)

A new step, **ControlMeasure** (NX 10, journal `Nx10ControlMeasure.cs`), runs right after the geometry comparison. It runs only when every geometry failure is a body that fails on volume and/or area alone (matched, same type, bounding box within tolerance) and the original NX 10 file was given. For each such body:

1. NX 10 exports the body from a working copy of the original NX 10 part, and the recovered body from a working copy of the recovered part. Each body is found by its index and confirmed by its bounding box.
2. Both are imported into one new, unsaved part and measured the same way, at the same accuracy the verification uses.
3. The body passes only if the two agree within the **normal** tolerances (volume and area 1e-6 relative) **and** have the same number of faces and edges and the same face types.

**Never changed by the control:** missing or extra bodies, bounding-box or body-type differences, and any failure without an original NX 10 file. A problem in the control step itself leaves the direct result.

**How a control pass is reported:**
- the job is **"geometry recovered with warnings"**, never plain "recovered";
- the warning names each body and gives both measurements;
- the report has a **Control measurement** section with the in-part and after-transfer volumes;
- the comparison is labelled **"PASS on control measurement"**, and the direct differences (1.26e-5) are still shown.

The direct comparison files are kept, and the corrected ones are written next to them (`compare/*_after_control.json`). The exported bodies are kept in `control/xt/`.

The hybrid comparison applies the same control only to a hybrid body that measures *exactly* like the recovered body that passed. A body with re-created features measures differently and gets no control.

**On DABO** (job `20261206-144919-DABO-1506`, regression run `20261206-144040-regression-B501`):
- after the transfer, the original and recovered body 2 measure 108697.1665 mm³ each (3.75e-15 apart, area identical, 1858 faces and 3775 edges of the same types);
- the job is recovered with warnings: 15/15 bodies against both the NX 12 source and the original NX 10 file, properties PASS;
- the hybrid part is accepted with 1 re-created chamfer.

**Regression with 0.6.1** (suite v2): 10 PASS, DABO IMPROVED (verdict Failed → recovered with warnings, geometry now passes), exit 0. The original files were unchanged. The control step was skipped in 0.0 s for every other part ("not needed: geometry passed").

New baseline: `regression/suite_v3.json` (tool 0.6.1, the jobs of run B501). `suite_v2.json` is kept. Run with the final 0.6.1 code: **11/11 PASS**, exit 0, 2115 s (`jobs/batches/20261206-151516-regression-D13F`, console `regression/regress_v3_console.log`). All eleven original files had the same SHA-256 after the run as before.

## 3. How to run

```powershell
# a folder (every *.prt), or a list file: source[TAB original NX 10 reference] per line, # for comments
dotnet run --project src\NxRecovery.Cli -- batch "D:\parts\incoming" [--recursive] [--force] [--no-hybrid]
dotnet run --project src\NxRecovery.Cli -- batch regression\corpus.tsv

# regression
dotnet run --project src\NxRecovery.Cli -- regress regression\suite.json
dotnet run --project src\NxRecovery.Cli -- regress-baseline <job folder>... --out regression\suite_v2.json

# history (also marks interrupted jobs)
dotnet run --project src\NxRecovery.Cli -- history
```

| Command | Exit code |
|---|---|
| `batch` | 0 if every part was handled (recovered, no recovery needed or skipped); 2 if any part was recovered with warnings; 1 if any failed, could not run, or the batch was cancelled |
| `regress` | 0 only if every case passed or improved |

**Desktop app:** the new **Batch** tab takes a folder or a list file, with two options: include subfolders, and re-run parts already recovered. The rows are coloured by result, and double-clicking a row opens that part's job report. The Steps panel and the log follow the part that is running. Cancel stops the running NX process, and the remaining parts are marked "not run".

## 4. Problems found and fixed during Phase 6

| Problem | Fix |
|---|---|
| `--no-hybrid` was not registered as a flag, so it consumed the next argument as its value (Phase 4 bug) | Added to the flag list, with `--recursive` and `--force` |
| A running job showed as "Failed" (its placeholder verdict) in the history | It now shows as "Running" while its `job.lock` is held |
| A job stopped mid-run stayed "Failed" forever with pending steps (open since Phase 3) | Marked "Interrupted" when its process is gone. Only the history row changes; the job folder keeps everything. |
| `nxrecover env` and the desktop environment check did not check the features journal | Added |
| Baseline printout and skip message wording for a part that needed no recovery | Fixed |

## 5. Evidence

- `regression/`: `corpus.tsv`, `suite.json`, `hashes_before.txt`, `negative_control/`, console logs of the batch and regression runs, and a README.
- `jobs/batches/20261205-233141-batch-2A08`: first batch (3 jobs, tool 0.6.0). These are the baseline jobs.
- `jobs/batches/20261205-233645-batch-A9B9`: second batch (3/3 skipped).
- `jobs/batches/20261205-233700-regression-98C6`: regression run (3/3 PASS).
- `jobs/batches/20261205-234031-regression-1DCD`: negative control (ERROR, exit 1).
- `jobs/batches/20261206-022238-batch-32A4`: batch run from the desktop app by UI Automation. Script: `regression/gui_batch_check.ps1`; input: `regression/gui_check.tsv`; output: `regression/gui_batch_check.log`. The batch controls now have automation names for this.
- `jobs/batches/20261206-074934-batch-734E`: the four new part pairs (baseline jobs for corpus v2). `jobs/batches/20261206-085218-regression-3D5C`: suite v2, 11/11 PASS. Console logs: `regression/regress_v2_console.log`, `regression/suite_v2_baseline_console.log`.
- `phase6/runs/20261206-dabo-diag/`: DABO diagnosis (`FINDINGS.md`). `phase6/runs/20261206-control-test/`: first run of the control journal on its own, on copies of the DABO files (225 s; the result matched the diagnosis).
- `jobs/batches/20261206-144040-regression-B501`: suite v2 with tool 0.6.1 (10 PASS, DABO IMPROVED); these jobs are the `suite_v3.json` baseline. Console: `regression/regress_v2_tool061_console.log`.
- Tests: 57 of 57 pass (11 in `BatchTests.cs`, including the known-failure label; 5 in `ControlMeasureTests.cs`). They cover:
  - each regression grade;
  - baseline cases built from a job;
  - folder and list inputs;
  - errors and skips without NX;
  - CSV quoting and the batch report;
  - Interrupted and Running marking with a held lock.
- Builds: the whole solution builds with 0 warnings and 0 errors. The desktop window starts with the new tab, including while a CLI batch is running.

## 6. Not done / open

- **The corpus is 11 parts** (`suite_v2.json`): five real NX 12 saves, the five NX 10 originals they came from, and one synthetic part. Parts with sheet bodies, assemblies and other NX 12 builds would still add the most.
- **The control measurement needs the original NX 10 file.** Without a reference, a body that fails on volume or area alone still fails. Comparing the recovered body with its own NX 12 export would prove nothing, because the recovered body *is* that export. The control step adds one NX 10 run (212 s on DABO) and runs only when it is needed.
- **Parts run one at a time.** Running in parallel would need several NX licences and was not attempted. The real file takes 3–4 minutes, mostly NX start-up and the hybrid steps; the hybrid steps can be turned off with `--no-hybrid` for faster batches.
- **No resume command for a cancelled batch.** Re-running the same input skips every part already recovered, which gives the same effect.
- The BLEND(277) case and the other replay limits from Phase 5 are unchanged.
