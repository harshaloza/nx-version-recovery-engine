# NX Version Recovery Engine

Recovers NX 10 parts that were saved in NX 12 (and so no longer open in NX 10) back into genuine NX 10 parts.

**Scope: geometry recovery.** Every live body is carried exactly, with free lines and arcs, names, layers, colours and attributes. An optional *hybrid* part also re-creates the last features of some bodies as real NX 10 features (extrude, blend, chamfer, Booleans, offset region, resize face, draft). That is partial feature recovery. **Full parametric recovery (the complete history, sketches, expressions) is not done and is never claimed.**

## How it works

| Step | What happens |
|---|---|
| Intake | The original is hashed (SHA-256) and copied. It is only ever read. |
| NX 10 precheck | If the part already opens in NX 10, nothing is done. |
| NX 12 inspect and export | NX 12 lists everything in the part and exports each live body as Parasolid v27.0. |
| NX 10 rebuild | NX 10 imports the bodies into a new part and saves it. |
| Verify | A fresh NX 10 process opens the result. |
| Compare | Each body is compared with the NX 12 source, and with the original NX 10 file if one is given: volume and area 1e-6 relative, bounding box 1e-4 mm. Names, layers, colours and attributes are compared too. |
| Control measurement | Runs only when a body fails on volume or area alone and the original NX 10 file is given. Both bodies are measured after the same NX 10 Parasolid transfer (see `PHASE6_REPORT.md`). |
| Hybrid (optional) | Some bodies' last features are re-created in a second NX 10 part, which is accepted only if it passes the same comparison. |
| Integrity and report | The original's hash is checked again, and an HTML/Markdown report and a JSON record are written for each job. |

Every NX process works on its own copy inside the job folder. Failed attempts and all logs are kept.

## Requirements

- Windows, with **NX 10.0** and **NX 12.0** installed (developed against NX 10.0.0.24 and NX 12.0.2.9) and a licence server (`SPLM_LICENSE_SERVER`).
- To build from source: .NET 8 SDK.

## Use

Desktop app: `NxRecovery.exe`. **Recover** tab for one part, **Batch** tab for a folder or a list. Command line:

```powershell
nxrecover env                                             # checks both NX installs, journals, licence
nxrecover recover "part saved in NX 12.prt" --reference "original NX 10.prt"
nxrecover batch "D:\parts" [--recursive] [--force] [--no-hybrid]
nxrecover regress regression\suite_v2.json                # regression suite
nxrecover history
```

Jobs go to `D:\NX CONVERTER\jobs` if that folder exists, otherwise to `Documents\NxRecovery\jobs`. Use `--jobs-root`, or the Jobs folder setting in the app, to choose another.

## Build

```powershell
dotnet build src\NxRecovery.sln
dotnet test src\NxRecovery.Tests
```

The NX journals (`src/Adapters/*/Journals/*.cs`) are compiled against the installed NX libraries when they are built, and run by NX's own `run_journal.exe`. They are copied next to the executables in `journals\`.

## Repository

| Path | Contents |
|---|---|
| `src/` | Engine (`NxRecovery.Core`), CLI, desktop app (WPF), NX 10/NX 12 journals, tests |
| `regression/` | Regression suites, corpus lists and run logs (part files are not in git) |
| `phase1/` | Phase 1 proof-of-concept journals and PowerShell tools (`Invoke-NxBatch.ps1`) |
| `PHASE*_REPORT.md` | What each phase built and proved, with its evidence |

Part files (`*.prt`), Parasolid files (`*.x_t`) and job folders are never committed.
