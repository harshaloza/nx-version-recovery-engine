# Phase 3 report: desktop application and automated workflow

Date: 2026-12-05. Builds on Phase 1 (`phase1/PHASE1_REPORT.md`), whose evidence is kept unchanged as a frozen snapshot.

## 1. Summary

The Phase 1 manual workflow is now a single automated job, available as a command-line tool (`nxrecover`) and as a WPF desktop app (`NxRecovery.exe`). One job:

1. Fingerprints the original.
2. Tests whether NX 10 can already open it.
3. Inspects it in NX 12 and exports Parasolid v27.0.
4. Rebuilds and saves it in NX 10.
5. Verifies the result in a fresh NX 10 process.
6. Compares geometry and properties against the source (and optionally against an original NX 10 file).
7. Proves the original is unchanged.
8. Writes a Markdown and HTML report.

On the real NX 12-saved test file this takes **83 s** end to end (Phase 1 needed several manual runs).

| Case | Input | Verdict | Time |
|---|---|---|---|
| A | `CREATED IN NX 10 SAVE IN NX 12.prt`, with `CREATED IN NX 10.prt` as reference | **Geometry recovered (not parametric)**: 16/16 bodies pass against both the NX 12 source and the true NX 10 original; 8/8 curves; names, layers, colours, attributes, 256 layer states and 6 categories identical | 83 s |
| B | `CREATED IN NX 10.prt` (the true NX 10 file) | **No recovery needed**: NX 10 opens it; nothing written | 15 s |
| C | Synthetic NX 12 part (attributes of all types, arcs, blanked body) | **Geometry recovered**: 2/2 bodies, 3/3 curves, MATERIAL→NX_Material rename listed | 12–20 s |
| C via GUI | Same, driven through the desktop app by UI Automation | **Geometry recovered**, shown in the app | 12 s |

The originals were unchanged after every run (SHA-256 `AE429135…4E11C6` and `CD59846E…6F826`, the same as at intake in Phase 1).

The scope is unchanged: **geometry recovery only.** Feature history, expressions, sketches, datums and points are not carried. Every result says so, `JobResult` hard-codes `recoveryScope: "Geometry"` and `parametricRecovered: false`, and no verdict value can express parametric recovery.

## 2. Solution layout (`src/NxRecovery.sln`, 7 projects)

| Project | Target | Role |
|---|---|---|
| `NxRecovery.Contracts` | net8.0 | JSON job contracts: `JobSpec`, `AdapterJob`, `AdapterResult`, `StepRecord`, `JobResult`, `Verdict`, summaries; atomic JSON writes (`.tmp` then move) |
| `NxRecovery.Core` | net8.0-windows | NX detection (registry), isolated NX batch runner, `PartSnapshot` parsing, geometry/property comparators, file integrity, SQLite `JobStore`, `OperationLog` (JSONL), `ReportWriter`, `RecoveryPipeline` |
| `NxRecovery.Cli` | net8.0-windows | `nxrecover env / recover / history` |
| `NxRecovery.Desktop` | net8.0-windows WPF | Desktop app |
| `NxRecovery.Tests` | net8.0-windows xUnit | 20 tests on real Phase 1 NX outputs |
| `Adapters/NxRecovery.Nx12Adapter` | net48, C# 5 | Compiles the NX 12 journals against **NX 12's** NXOpen DLLs |
| `Adapters/NxRecovery.Nx10Adapter` | net48, C# 5 | Compiles the NX 10 journals against **NX 10's** NXOpen DLLs |

**Adapter design.** The journals in the adapter projects are the code NX actually runs: `run_journal.exe` compiles them in each NX's own process. The net48 adapter projects compile the same files at build time against that version's API, with the same constraints as the NX journal compiler (C# 5, no System.Core). So an NX 12-only call in an NX 10 journal, or a LINQ/HashSet use, breaks the build instead of failing at run time inside NX. Both negative tests were verified: building the NX 12 journal against NX 10 fails on `IsConvergentBody`, and a HashSet use fails with CS0234. Nothing is ever copied into an NX installation.

`dotnet build NxRecovery.sln`: 7 projects, 0 warnings, 0 errors. `dotnet test`: 20/20 pass.

## 3. Job workflow and safety

Each job gets `jobs/<local time>-<name>-<id>/`:

```
job.json  result.json            contracts (JobSpec, JobResult)
input/source.prt                 verified, read-only copy of the original (SHA-256 checked)
input/reference_nx10.prt         same for the optional NX 10 reference
precheck/  nx12/ (+ xt/*.x_t, manifest.tsv)  nx10_rebuild/  verify/  reference/
           each with nxN-<journal>.adapter_job.json / adapter_result.json / stdout / stderr
output/<name>_NX10.prt           the recovered NX 10 part
compare/geometry_vs_*.json  compare/properties.json
report/recovery_report.md  report/recovery_report.html
logs/operations.jsonl            every operation, flushed immediately
```

How the safety rules are met:

| Rule | Implementation |
|---|---|
| Originals byte-for-byte | The original is opened only for reading: one hash, one copy, one final re-hash. The `SourceIntegrity` step fails the job if the hash changed. The reference is treated the same way. |
| Work only on copies | Each NX process gets its own writable working copy, hash-checked against the input. A working copy is released only if it is still byte-identical; a changed one is kept for diagnosis. This brought the real-file job from 608 MB to 271 MB. |
| Never edit PRT headers | Nothing parses or writes PRT internals. The container signature is only read. |
| Never claim parametric recovery | Fixed contract fields; verdict text always says "not parametric"; the report has a "Parametric recovery: No" row and a "Not recovered" table. |
| Log every operation | `logs/operations.jsonl`, per-process contracts and stdout/stderr, plus SQLite `jobs`/`steps` history in `jobs/recovery.db`. |
| Keep failed attempts | No job folder is ever deleted. Failed and interrupted jobs stay (see section 6). |
| No experimental code in NX installs | NX runs with a private `UGII_USER_DIR`/`UGII_TMP_DIR` per run and a cleaned environment; journals run from the app folder. |

**Verdict rules:**
- **Failed** if any step fails, geometry fails against the source or the reference, there is no output, or the original changed.
- **Geometry recovered with warnings** if geometry passes but properties differ, an object was not carried, or a pipeline step warned.
- **Geometry recovered** otherwise.
- **No recovery needed** if NX 10 already opens the file.

Each NX step has a timeout (inspect and rebuild 40 min, verify 20 min). On timeout or cancel the whole NX process tree is stopped. The adapter result records the total time and the journal's own time, so a slow NX startup (the unexplained 27-minute stall seen once in Phase 1) shows up in the log as "startup ~N s".

## 4. Tests (20, all passing)

The C# comparators replace the Phase 1 PowerShell scripts. They are tested on the real NX JSON from Phase 1 and give the same figures. For example, total volume is 31,193,405.370835572 → 31,193,405.370810442 mm³, against both the NX 12 source and the true NX 10 original.

Negative tests:
- A missing body fails.
- A 1e-5 volume change fails.
- A 1 µm bounding-box shift fails.
- A changed layer or colour fails.
- A MATERIAL alias with a different value is rejected.
- Changed, missing and extra attributes are detected.
- System-owned and inherited attributes are ignored.

Other checks:
- Body matching does not depend on body order.
- Container classification is correct.
- A verified copy is identical and read-only, and never overwrites anything.
- The SQLite store round-trips.
- `result.json` serialises enums as text and never claims parametric recovery.
- The report escapes HTML.

## 5. Desktop app

- **Environment panel:** NX 10 and NX 12 status, Parasolid kernels, journals and licence server.
- **Inputs:** NX 12-saved part (browse or drag-and-drop), an optional original NX 10 reference, and the jobs folder.
- **Run:** an optional NX 10 precheck, then **Recover geometry** and **Cancel**. Cancel stops the running NX process.
- **Live display:** a step list with status, time and message, a coloured verdict banner, and a result panel showing geometry and property figures, "parametric: No", the original-unchanged check and the not-recovered list.
- **Buttons:** Open report, Show output part, Open job folder.
- **Live operation log** tab, and a **job history** tab from SQLite (double-click a job to open its report).
- UI exceptions go to `%LOCALAPPDATA%\NxRecovery\ui-errors.log`. Repeats are collapsed and the file is capped at 5 MB.

## 6. Problems found and fixed during Phase 3

1. **The solution file listed no projects.** It was created empty and the projects were never added. All 7 projects are added now, and `dotnet build NxRecovery.sln` builds everything.
2. **Wrong "with warnings" verdict.** The first real run said "with warnings" because the NX 10 rebuild's informational notes counted as warnings. The notes were two NX 12 system-owned material attributes (not copyable by design) and "category ALL already exists in NX 10". The property comparison checks those independently and passed, so the notes are now reported as info rows and do not downgrade the verdict. The original run (`…160424…A5B7`, 608 MB, before the working-copy release) is kept.
3. **Desktop app crash.** The log autoscroll called `ScrollIntoView` inside the `CollectionChanged` event, before the DataGrid had processed the Add, and WPF raised "ItemsControl is inconsistent with its items source". The error dialog then pumped messages, the next event threw again, and the nested dialogs overflowed the stack. In a second attempt the same loop wrote an 806 MB error log, which was deleted.
   - The scroll is now deferred.
   - The error handler shows only one dialog, collapses repeats and caps its log.
   - Afterwards a full recovery was driven through the GUI with no UI errors.
   - The two interrupted jobs (`…214009…0A69`, `…214458…711F`) are kept, as the rules require. They show `Failed` with steps still `Pending`, because the process died before writing more.

## 7. Not done / open

- **Interrupted jobs** (app killed mid-job) are left as `Failed` with pending steps. A startup check that marks them "interrupted" is not implemented.
- **Batch processing** (a folder of parts) and the **regression suite** over many real files are Phase 6.
- **Feature extraction and reconstruction** (Phases 4–5) has not started. The inspection already records features, parents and expressions, which is the input Phase 4 needs.
- **Only one real customer file** has been tested so far (plus the synthetic part). More NX 12-saved parts are needed, especially with sheet bodies, splines and conics (reported, not approximated), and with assemblies (not handled: one part per job).
- **The desktop UI** was checked at 1280×860. The step messages truncate in the narrow step panel (they show in full in the log and the report).
- **The 27-minute NX 12 startup stall** from Phase 1 did not recur in about 10 NX launches this phase. The timeout and the startup-time logging are in place if it does.

## 8. How to run

```powershell
cd "D:\NX CONVERTER\src"
dotnet build NxRecovery.sln
dotnet test NxRecovery.Tests
.\NxRecovery.Cli\bin\Debug\net8.0-windows\nxrecover.exe env
.\NxRecovery.Cli\bin\Debug\net8.0-windows\nxrecover.exe recover "<nx12-saved.prt>" --reference "<original nx10.prt>"
.\NxRecovery.Desktop\bin\Debug\net8.0-windows\NxRecovery.exe
```

`recover` exit codes: 0 recovered or no recovery needed, 2 recovered with warnings, 1 failed, 64 usage error.
