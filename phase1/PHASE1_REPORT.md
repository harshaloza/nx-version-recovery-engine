# NX Version Recovery Engine — Phase 1 report (environment + toolchain proof)

Date: 2026-12-05 · Status: **geometry recovery proven on the real NX 12-saved test file, including curves, layers, colours, names and attributes (sections 8–9). Parametric recovery not started.**

## 1. Installations found

| | NX 10 | NX 12 |
|---|---|---|
| Product | Siemens NX 10.0, 10.0.0.24 | Siemens NX 12.0.2, 12.0.2.9 |
| Folder | `C:\Program Files\Siemens\NX 10.0` | `C:\Program Files\Siemens\NX 12.0` |
| Binaries | `UGII\` | `NXBIN\` |
| Batch runner | `UGII\run_journal.exe` 10.0.0.24 | `NXBIN\run_journal.exe` 12.0.2.9 |
| NXOpen managed API | `UGII\managed\NXOpen.dll` 10.0.0.24 (+ `NXOpen.UF` 10.0.0.23, `NXOpenUI`, `Snap`) | `NXBIN\managed\NXOpen.dll` 12.0.2.9 (+ `NXOpen.UF`, `NXOpenUI`, `Snap`, `NXOpen.Guide`, ...) |
| CLR target of NXOpen | v4.0.30319 (MSIL) | v4.0.30319 (MSIL) |
| **Parasolid kernel** | **`pskernel.dll` 27.00.178** | **`pskernel.dll` 30.01.232** |
| Licence server | `SPLM_LICENSE_SERVER=28000@harshaloza` (shared) | same |

Build toolchain: .NET SDK 9.0.320 and 10.0.404 (both can build `net8.0`), .NET 8.0.33 runtime incl. WindowsDesktop (WPF), .NET Framework 4.8 targeting pack, VS 2022 Professional MSBuild.

**"Parasolid 27.0" is NX 10's own native kernel.** That makes it the right exchange format: NX 10 reads it with no translation.

## 2. Environment problems the adapters must handle

1. **Mixed system environment.** `UGII_BASE_DIR` points to NX 12 and `UGII_ROOT_DIR` points to NX 10\UGII. Launching either NX with the inherited environment is unsafe. `tools/Invoke-NxBatch.ps1` strips every `UGII_*` / `UGS_*` / `NX_*` variable and every other NX folder from `PATH`. It then sets only one version's variables and points `UGII_USER_DIR` at an empty per-run folder.
2. **NX 12 is running interactively** (ugraf PID 19136 at inspection time). Batch runs are separate processes and did not interact with it. Each batch run takes its own licence seat.
3. Each `run_journal` stderr starts with `*** ERROR system never initialised, sending output to stderr ***`. This is normal in batch mode (no listing window) and not a failure; the journals write their results to JSON instead.

## 3. API capabilities verified (reflection over each install's own DLLs)

All calls below exist with **identical signatures in NX 10 and NX 12**:

- `UFPs.ExportLinkedData(tags, n, file, version, link_fnc, out n_unexported, out unexported)`: explicit Parasolid version. `UGOPEN\uf_ps.h:408` documents `version=270` as v27.0 and `0` as the current kernel. It also warns that down-versioning "may not be possible" to every older version, so this must be proven per file.
- `UFPs.ImportData`, `UFPs.AskKernelVersion`, `UFPart.New/Open/Save/CloseAll/AskUnits`, `UFModl.AskMassProps3d`, `UFModl.AskBoundingBox`, `Part.Bodies`, `Body.IsSolidBody/IsSheetBody`.
- NX 12-only: `Body.IsConvergentBody`. Convergent (facet) bodies have no NX 10 equivalent, so the inspector must flag them as a known loss.

## 4. Toolchain proof (synthetic part)

Run folder: `runs/20261205-141112-synthetic/`

| Step | Process | Result |
|---|---|---|
| Build 2-body part (block 100×60×40 + cylinder Ø30×50), save as NX 12 native | NX 12 batch | OK. Volume 275,342.917 mm³, matches analytic value |
| Export Parasolid, version 0 (native) | NX 12 | OK. Data schema `SCH_3001232_30100` (v30.1), 0 unexported |
| Export Parasolid, version 270 | NX 12 | OK. Data schema **`SCH_2700000_261050`** (v27.0), 0 unexported |
| **Negative control:** open NX 12-saved part (copy) in NX 10 | NX 10 batch | **Refused: error 640150 "Not a part file"**. This reproduces the real problem. |
| Import v27 file into new NX 10 part, save, close, reopen, save, close, reopen | NX 10 batch | OK. 2 solids, mm units, identical metrics at every stage |
| Reopen recovered part in a **separate fresh NX 10 process** (read-only) | NX 10 batch | OK. `loadFailed=false`, file hash unchanged by the open |
| Geometric comparison (bodies matched by geometry) | `tools/Compare-Metrics.ps1` | **PASS.** Body count 2→2, ΔV = 0, ΔA = 0, max bbox Δ = 0 mm (tolerances: 1e-6 rel, 1e-4 mm) |
| Source NX 12 part after all runs | SHA-256 | Unchanged (`C4E7A7D7DB0F48EE…`) |

Note: both files' `PART2` header shows the *writing* kernel (`SCH_3001232_30100`). The schema actually used for the data is on the `PART3` line, and that is what the inspector must check.

### Findings that shape the design
- **Body order is not preserved** by export/import (block and cylinder swapped indices). The comparator matches bodies by geometry, never by index.
- **NX 10 also imported the native v30.1 file** for this simple geometry. This is most likely because of schema information embedded in the newer transmit file. It is not guaranteed for complex geometry. v27.0 stays the primary path; native export is kept only as a diagnostic fallback, and its use is always reported.
- **File container signatures** give a static, read-only classifier:
  - NX 12-saved `.prt` starts with `SPLMSSTR` (`53 50 4C 4D 53 53 54 52`), the NX 11+ container.
  - NX 10-saved `.prt` is an OLE compound file (`D0 CF 11 E0 A1 B1 1A E1`).
- **Not yet proven:** this test is analytic geometry only. B-surfaces, sheet bodies, tolerant edges, curves/wire bodies, assemblies, inch parts and convergent bodies all need the real file.

## 5. Scope honesty
This proves **geometry recovery** only. No feature history, sketches, expressions or dependencies were recovered or claimed. The NX 10 output is a dumb-solid (parameter-free) part.

## 6. Files
- `tools/Invoke-NxBatch.ps1`: isolated per-version batch launcher (clean env, logs, run record)
- `tools/Check-NxApi.ps1`: API reflection check per install
- `tools/Compare-Metrics.ps1`: tolerance-based body comparison
- `journals/Nx12ProbeExport.cs`: NX 12 side (create probe, export v0/v270, metrics)
- `journals/Nx10ImportSave.cs`: NX 10 side (negative control, import, save/reopen loop)
- `journals/Nx10Verify.cs`: NX 10 fresh-process read-only verification (reports the failing stage; measures each body separately)
- `journals/Nx12Inspect.cs`: **PRT Inspector** (NX 12, read-only): save history, load status, units, bodies with metrics and owning features, features with type/timestamp/parents/children/expressions/messages, expressions, sketches, datums, curves, points; optional v27 export of live bodies and non-sketch curves
- `tools/Show-Inspection.ps1`: renders `inspection.json` as a Markdown inspection report
- `tools/Run-RealRecovery.ps1`: end-to-end chain for one NX 12-saved part (inspect, export, rebuild, verify, compare)
- `journals/Nx10Rebuild.cs`: NX 10 rebuild from per-object v27 files + `manifest.tsv` (bodies via Parasolid; lines/arcs analytically with self-check; layers, colours, names, attributes, layer states, categories)
- `journals/Nx12MakeSynthetic.cs`: synthetic NX 12 test part for attributes, arcs, blanking and layer settings
- `journals/Nx10ProbeCurveImport.cs`: probe showing NX 10's Parasolid importer creates nothing from wire bodies
- `tools/Compare-Properties.ps1`: per-object property comparison (bodies paired geometrically; curves by length + position)
- `tools/Check-NxMembers.ps1`: per-install API presence check used before every new NX call

## 7. Test files received

Run folder: `runs/20261205-163031-real01/`. Both originals were hashed, then copied; only copies were ever opened. Both originals were re-hashed after every run and are **byte-for-byte unchanged**.

| | `CREATED IN NX 10.prt` (ground truth) | `CREATED IN NX 10 SAVE IN NX 12.prt` (damaged) |
|---|---|---|
| Size | 114,503,680 bytes | 119,084,350 bytes |
| SHA-256 | `CD59846E…82F6826` | `AE429135…C4E11C6` |
| Container (first 8 bytes) | `D0 CF 11 E0 A1 B1 1A E1` (OLE, NX 10) | `53 50 4C 4D 53 53 54 52` (`SPLMSSTR`, NX 11+) |
| Save history (inside the part) | 60 saves, all NX 10.0.0.24, last 2024-12-04 16:56 UTC | the same 60 NX 10 saves **+ one NX 12.0.2.9 save** (v61, 2026-12-05 11:02 UTC) |
| Opens in NX 10 | **Yes** | **No: `640150 "Not a part file"`** |
| Content seen by NX 12 | 690 features, 645 expressions, 34 sketches, 210 datums, 731 curves, 35 points | **identical counts and identical feature-type histogram**, 0 feature errors/warnings |

**The NX 12 save did not damage the model.** The complete NX 10 feature history is still present and readable through NX 12's API. What changed is the file container and version stamp, which NX 10 cannot read. That makes parametric reconstruction (Phase 4) feasible, because the full source data is there.

### Correction to an earlier intermediate result
An early run reported "NX 10 cannot open `CREATED IN NX 10.prt`: 875004 Unknown feature type". **That was a bug in my verification journal, not a property of the file.** The open succeeded. The error came afterwards, when measuring one of the 24 *non-live* bodies (bodies removed later in the history by `Delete Body` / `SPLIT BODY`); NX returns the same 875004 code for those in NX 12 too. The journal now records which stage failed and measures each body separately. The corrected run is in `nx10_open_original/`.

### Model facts relevant to recovery
- `Part.Bodies` lists **40 bodies, but only 16 are live geometry.** The other 24 are consumed or deleted by later features and have no geometry (zero bounding box, no mass properties). The exporter sends only the 16 live bodies and lists the 24 skipped ones with their reason.
- All solids, units **mm**, not an assembly, no sheet bodies, no convergent bodies.
- Live bodies are spread over layers 1, 10, 13, 50, 100, 101, 102, 105, 110 and 111.
- Feature types: EXTRACT_BODY 152, EXTRUDE 86, BLEND 69, REPLACE_FACE 45, DATUM_CSYS 35, SKETCH 34, SPLIT BODY 33, UNITE 31, DRAFT 28, MOVE_FACE 24, OFFSET_REGION 22, SUBTRACT 21, plus 17 other types (Mirror/Pattern Geometry, BREP, SCALE, SHELL, ...). Full list: `nx12saved_inspect/inspection_report.md`.

## 8. Real-file geometry recovery: result

Pipeline (`tools/Run-RealRecovery.ps1`), each NX in its own isolated process:

| Step | Result |
|---|---|
| NX 12: inspect working copy (read-only) | OK, 23 s. Working copy hash unchanged |
| NX 12: export live bodies, Parasolid **v27.0** | 16 bodies, **0 unexported**, 35.6 MB. Data schema line `SCH_2700000_261050` = v27.0 |
| NX 12: export 8 non-sketch curves to a separate v27 file | 0 unexported (**not yet imported**, see section 9) |
| NX 10: new part, import, save, close, reopen, save, close, reopen | 16 bodies at every stage, mm |
| NX 10: open in a **fresh process** (read-only) | opened, `loadFailed=false`, 16/16 bodies measurable. Output hash unchanged by the open |
| Output file | `nx10_recover/recovered_nx10.prt`, 16.9 MB, OLE container (NX 10 native) |

**Geometric comparison** (bodies matched by geometry; tolerances: 1e-6 relative volume/area, 1e-4 mm bounding box):

| Compared against | Bodies | Total volume mm³ (source → recovered) | Max per-body rel. volume Δ | Max rel. area Δ | Max bbox Δ | Result |
|---|---|---|---|---|---|---|
| NX 12-saved source (NX 12 measurement) | 16 → 16 | 31,193,405.37081 → 31,193,405.37081 | 2.0e-10 | 2.5e-12 | 6e-13 mm | **PASS** |
| **True NX 10 original** (NX 10 measurement) | 16 → 16 | 31,193,405.37084 → 31,193,405.37081 | 2.0e-10 | 2.5e-12 | 6e-13 mm | **PASS** |

Total area: 3,758,210.7907 mm² on both sides (Δ 9e-14 relative).

Against the acceptance criteria for **geometry recovery**: opens in NX 10 ✔, saves and reopens in NX 10 ✔, body count matches ✔, passes geometric comparison ✔, volume/area/bbox differences reported ✔, missing data identified ✔ (section 9).

## 9. Geometry-path gaps closed (curves, layers, colours, names, attributes)

### How
- **One v27 transmit file per live body.** Object k maps exactly to file k, so properties can't land on the wrong body, and one bad body can't stop the others.
- **`manifest.tsv` sidecar,** written by NX 12 and read by NX 10. It carries what Parasolid does not: each object's name, layer, colour, blank state and typed user attributes (Boolean/Integer/Real/String/Time/Reference, with category, unit and array index), plus part attributes, work layer, all 256 layer states and layer categories.
- **Curves are rebuilt analytically, not through Parasolid.** Tested: NX 10's `UF_PS_import_data` *and* its Parasolid importer both create nothing from a wire-body file, silently (`runs/...real02-props/probe_curve_import`). So lines (endpoints) and arcs (centre, axes, radius, angles) are recreated exactly with `CreateLine` / `CreateArc`. NX 10 **self-checks** every recreated curve against the source length (1e-9 relative) and bounding box (1e-6 mm), and deletes and reports any that don't match. Other curve types (splines, conics) are reported as "not supported yet", never approximated.

### Synthetic test (covers what the real file lacks)
`runs/20261205-171823-synthetic-props/`: an NX 12 part with 2 bodies (one blanked), Boolean/Integer/17-digit Real/String attributes (the string contains quotes and a tab), part attributes, a line, a **tilted arc**, a **full circle**, a custom layer category, a hidden layer, a visible-only layer and work layer 20.
**Result: PASS on every check.** Geometry exact, both bodies' layer/colour/name/blank/attributes match, 3/3 curves with length and bbox Δ = 0, both part attributes, all 256 layer states, work layer, both categories.
One documented NX 10 behaviour: the body attribute title `MATERIAL` is reserved in NX 10. It is stored as system attribute `NX_Material` with the **value byte-identical**. The comparator accepts only this listed alias, only with identical value/type/unit, and lists every occurrence in the report.

### Real file, full pipeline (`runs/20261205-171943-real03-full/`, 48 s end to end)

| Check | Result |
|---|---|
| Bodies exported (v27) / rebuilt in NX 10 | 16/16, 16/16 (24 non-live bodies skipped and listed) |
| Geometry vs NX 12 source and vs true NX 10 original | **PASS / PASS** (max rel. volume Δ 2.0e-10, bbox Δ 6e-13 mm) |
| Body name / layer / colour / blank / attributes | **16/16 match** (layers 1, 10, 13, 50, 100, 101, 102, 105, 110, 111, 10 different colours) |
| Free curves (8 lines on layer 3) | **8/8 rebuilt**, length and bbox Δ = 0, layer/colour/name match |
| Part attributes | 0 user attributes in source; 2 NX system attributes (`NX_MaterialMissingAssignments`, `NX_MaterialMultipleAssigned`) correctly *not* copied |
| Work layer + 256 layer states | **all match** |
| Layer categories | **6/6 match** (`ALL` already exists by default in NX 10 and was kept) |
| Fresh NX 10 process reopen | opened, `loadFailed=false`, file hash unchanged by the open |
| Both originals | byte-for-byte unchanged |

Recovered part: `runs/20261205-171943-real03-full/nx10_rebuild/recovered_nx10.prt` (16.9 MB).

## 10. What is NOT recovered (honest scope)

This is a **geometry recovery**, not a parametric recovery. The recovered NX 10 part has 16 unparameterised solids, 8 dumb lines and **no** history.

| Data | Present in source | In recovered NX 10 part |
|---|---|---|
| Live solid geometry | 16 bodies | ✔ exact |
| Body names, layers, colours, blank state, attributes | yes | ✔ all match |
| Free curves | 8 lines | ✔ exact, but as dumb curves (originally associative LINE features) |
| Work layer, layer states, layer categories | yes | ✔ all match |
| Feature history | 690 features | ✘ none (Phase 4) |
| Expressions | 645 | ✘ none (Phase 4) |
| Sketches | 34 (723 sketch curves) | ✘ none (Phase 4) |
| Datums (planes/axes/CSYS) | 210 | ✘ none (Phase 4) |
| Points | 35 (34 on internal layer 271, i.e. datum-CSYS sub-objects; 1 on layer 61) | ✘ not carried |
| Drawings / PMI | 0 / 0 | n/a for this file |
| Spline / conic curves | none in this file | ✘ not supported yet (would be reported, never approximated) |

## 11. Open issues
- **One unexplained 27-minute NX 12 batch startup** (run `real02-props`). The journal itself took 13 s. Not a licence shortage (`lmstat`: 500 seats each, 0 in use). NX wrote no syslog. Every other NX 12 batch run took 4–128 s, including the 48 s full run afterwards. Phase 3 should log the time from process start to journal start and apply a startup timeout.
- Datum/sketch/expression/feature reconstruction is Phase 4 work and is **not** claimed.

## 12. Proposed next steps
1. Phase 3: desktop app + controller + job contracts, wrapping these proven steps unchanged (`Invoke-NxBatch`, `Nx12Inspect`, `Nx10Rebuild`, `Nx10Verify`, the comparators). Add SQLite run history and a generated recovery report.
2. Phase 4: the complete NX 10 history is readable in NX 12, and the feature types are mostly mainstream (Extrude, Blend, Draft, Booleans, Offset Region, Replace Face, Extract Body). They are candidates for builder-based reconstruction in NX 10, always validated against the recovered geometry.
