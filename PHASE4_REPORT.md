# Phase 4 report: feature extraction and reconstruction

Date: 2026-12-05. Builds on Phase 3 (`PHASE3_REPORT.md`). The Phase 3 geometry part is unchanged and remains the primary deliverable.

## 1. Summary

Each job now also produces, after the geometry part has passed, an optional **hybrid NX 10 part**. In it, the last features of each body are re-created as real NX 10 features (extrudes on new sketches, edge blends, chamfers, booleans), on top of the exact earlier geometry of that body. The hybrid part is accepted only if it passes the same geometry and property comparison as the geometry part. Otherwise it is not delivered, and the job verdict is unaffected either way.

On the real NX 12-saved file:

| | Result |
|---|---|
| Live bodies | 16 |
| Bodies whose last features are replayable | 9 (26 features) |
| Bodies whose features NX 10 reproduced exactly | **8** |
| NX 10 features re-created and kept | **24**: 15 EXTRUDE, 3 BLEND, 2 CHAMFER, 3 SUBTRACT, 1 UNITE |
| New sketches (exact extrude profiles) | 15 (121 curves) |
| Body rejected by the validation | 1: `Geometry Instance(238:1A:1A)` (volume off by 4.8e-5); its final geometry was imported instead |
| Hybrid part vs NX 12 source | **PASS**: 16/16 bodies, max relative volume difference 2.0e-10, max bbox difference 6.1e-13 mm; 8/8 curves; names, layers, colours, attributes identical |
| Hybrid part vs the true NX 10 original | **PASS**: 16/16 bodies, max relative volume difference 2.0e-10 |
| Feature tree after a fresh NX 10 open | 24 re-created features plus 15 sketches, none suppressed or in error |
| Original file | unchanged (SHA-256 `AE429135…4E11C6`) |

**What this is and is not.** The source has 690 features. The hybrid part re-creates 24 of them: the last few features of 8 bodies, with their parameters (distances, offsets, radii, chamfer sizes) and their formulas. Everything before those features arrives as exact but unparameterised geometry. The sketches hold the exact profiles but not the original dimensions and constraints. **This is partial feature recovery, not parametric recovery**, and every output says so:
- `JobResult.ParametricRecovered` is still `false`, and the geometry part's scope is still "Geometry".
- The hybrid's exact coverage is reported separately (`JobResult.Hybrid`, the report section "Hybrid part: partial feature recovery").

## 2. Why "seeded tail replay"

Rebuilding the whole history is not possible for this file, and probably for most real parts:
- **The history depends on direct modelling.** The dependency analysis (timestamp-aware, because referencing a body's edges depends on every feature that changed that body earlier) shows that **0 of 16 live bodies** can be rebuilt from scratch with the feature types NX Open can re-create reliably. Every body depends on REPLACE_FACE, MOVE_FACE, TRIM BODY, SHELL, EXTRACT_BODY, MOVE_OBJECT, Delete Body, BREP or UNPARAMETERIZED_FEATURE, often through dozens of features.
- **Expressions carry no design intent.** All 645 are `p###` with literal values. Only 9 have formulas, such as `12-1.5`, and none references another expression.

So the replay works backwards from each body's final state:

1. **Plan** (C#, `ReplayPlanner.PlanTails`). For each live body, take the longest suffix of its features ("tail") whose types are supported. Their parents must be the body's own earlier features (already contained in the seed), other tail members, or sketches and datums.
2. **Extract** (NX 12, `Nx12Features.cs`, read-only, never saves). Every feature gets its type, timestamp, parents, bodies and expressions.
   - **Tail features:** each is read with the model rolled back to just before it (`MakeCurrentFeature` on the previous feature, then checked with `AskCurrentFeature`). This gives the section output curves as exact lines and arcs, the direction, the limits with their formulas, offsets, the boolean type and target, blend chainsets and chamfer edges as positions, and boolean tools.
   - **Seed:** at the state before the tail, the body is exported as Parasolid v27, together with every boolean tool body of the tail that exists at that state.
3. **Script** (C#, `ReplayPlanner.WriteScript`). This turns the extraction into a replay script. A body whose tail uses anything unsupported is left out with its reason:
   - a draft, a symmetric or non-Value limit, or an offset other than none/single;
   - a section curve that is not a line or arc;
   - a target that is not the body itself, or an edge on another body;
   - a tool that is neither exported nor produced by the tail;
   - a failed seed.
4. **Replay** (NX 10, `Nx10Rebuild.cs` with the optional 4th argument; without it, Phase 3 behaviour is unchanged). Per body:
   - Set an undo mark.
   - Import the seed and the tools.
   - Create each feature through the NX 10 builders. Extrudes go on a new sketch (`UF_SKET`, CSYS from the profile plane). Edges are found by position (start, middle, end, within 1e-4 mm).
   - Measure the body against the source's final volume, area and bounding box (1e-6 relative, 1e-4 mm), and check that no other body made by the replay remains.
   - On any failure or difference, undo to the mark and import the final body exactly as in Phase 3. Geometry is never traded for features.
5. **Verify and compare**:
   - A fresh NX 10 process opens the saved hybrid part, measures it, and lists its feature tree and sketches.
   - The Phase 3 comparator then runs against the NX 12 source, and against the NX 10 reference when one is given.
   - Only a part that passes all of this is copied to `output/`.

## 3. Pipeline

New steps, all after `CompareProperties`. They run only if the geometry part passed, and they never fail the job: a problem in them is a warning. A job can be run without them with `--no-hybrid`.

| Step | Work | Output |
|---|---|---|
| FeatureExtract | plan tails; NX 12 extractor on its own working copy | `features/plan.tsv`, `features.json`, `seeds/*.x_t`, `replay.tsv`, `replay_groups.json` |
| HybridRebuild | NX 10 rebuild with replay | `hybrid/<name>_NX10_hybrid.prt`, `rebuild.json` (per body: kept, reason, NX 10 feature names) |
| HybridVerify | fresh NX 10 open | `hybrid_verify/nx10_fresh_open.json` (now with `features` and `sketches`) |
| HybridCompare | Phase 3 comparator | `compare/hybrid_*.json`; if accepted: `output/<name>_NX10_hybrid.prt` |

Result contract: `JobResult.Hybrid` (`HybridResult`, with one `HybridGroup` per body). The report has a new section, the CLI prints the hybrid output, and the desktop app shows it in the result panel.

New diagnostic commands (they never overwrite files):
- `nxrecover replay-plan <inspection.json> <out plan.tsv>`
- `nxrecover replay-script <inspection.json> <features.json> <manifest.tsv> <out replay.tsv>`
- `nxrecover compare <source.json> <verify.json>`

## 4. Problems found and fixed during Phase 4

1. **`SetEditWithRollbackFeature` does not roll the model back in a batch session.** In the first extractor run, every seed was the final body (volumes identical to the inspection), and every blend and chamfer edge read as dead. The extractor now uses `MakeCurrentFeature` on the previous feature and checks the result with `AskCurrentFeature`. If NX did not roll back, it raises an error instead of exporting wrong data.
2. **Sub-features.** A sketch inside an extrude (`SKETCH(457:1B)`) or a pattern instance (`Pattern Geometry(296:17A)`) is reported by NX as its owner (`SKETCH(457)`). The rollback check accepts the owner, which is the same model state.
3. **Stale edge references.** `BLEND(277)` keeps 8 edge references, 4 of them to edges that later features replaced. These have no geometry, so the writer drops them. In this case the 4 live edges were not enough: NX 10's blend differed by 4.8e-5 in volume. The validation rejected the body and imported its final geometry instead, so nothing wrong was kept.
4. **Sketch curves counted as free curves.** The NX 10 verify journal listed sketch curves as ordinary curves, which would have made every hybrid part fail the curve comparison (121 "extra" curves). Like the NX 12 inspector, it now lists them under `sketches`. It also reports the feature tree, as independent proof that the features survive save and reopen.
5. **A run wrote into the previous attempt's folder.** A folder rename failed because my shell's working directory was inside it. The extractor refused to overwrite seeds, but attempt 2's `features.json` and logs were replaced. The folder is kept as `phase4/runs/20261205-feat01-real/nx12_attempts2-3_mixed/` with a `NOTE.txt`. Later runs always go to a new folder.
6. **A replayed body was also handed to the curve path.** In the rebuild journal, a body whose replay was kept fell into the curve-recreation branch. This was fixed before the first NX 10 run.

## 5. Evidence

Hand-run proof (`phase4/runs/20261205-feat01-real/`):

| Folder | Run |
|---|---|
| `nx12_attempt1_no_rollback/` | extractor v1.0 with `SetEditWithRollbackFeature`: seeds equal to final bodies, dead edges (kept as a failed attempt) |
| `nx12_attempts2-3_mixed/` | see problem 5 |
| `nx12/` | v1.0 with real rollback: 9/9 seeds, 26/26 references, 85 s |
| `nx12_v11/` | v1.1 (offset values, exact curve specs, tool seeds): 9/9 seeds, 165 + 2 tool seeds, 85 s |
| `replay/` | `plan_cs.tsv` (C# planner, identical to the Python prototype's plan), `replay.tsv` (9 groups, 350 lines) |
| `nx10_hybrid1/` | NX 10 hybrid rebuild: 8/9 kept, 24 features, 51 s |
| `nx10_hybrid1_verify/` | fresh NX 10 open: 250 features, 15 sketches, 16 bodies, 7 s |

Pipeline run: see section 6.

Tests: 35 (20 from Phase 3 plus 15 new), all passing.
- 14 planner and writer tests on the real extraction (`ReplayPlannerTests`):
  - the tails and the plan;
  - all 9 groups scripted, with the manifest index, the seed and the final measurements;
  - booleans through replayed features or tool seeds;
  - extrude formulas, offsets and direction;
  - stale edges dropped.
  - **Negative cases** (each drops the group with its reason): a draft, a failed seed, a missing tool, an edge on another body, a line break in an expression, a spline section.
- One report test: an accepted hybrid is reported as partial and never as parametric.

All three journals compile against their own NX version's DLLs with 0 warnings (the adapter projects). `dotnet build NxRecovery.sln`: 0 warnings, 0 errors.

## 6. End-to-end pipeline run

`nxrecover recover "phase1/samples/incoming/CREATED IN NX 10 SAVE IN NX 12.prt" --reference "phase1/samples/incoming/CREATED IN NX 10.prt"`. This produced job `jobs/20261205-222322-CREATED_IN_NX_10_SAVE_IN_NX_12-FC3F` in **296 s** with exit code 0.

| Step | Status | Seconds | Message |
|---|---|---|---|
| Intake … CompareProperties | Succeeded | 90 | as in Phase 3: geometry PASS against both the NX 12 source and the NX 10 original; properties PASS |
| FeatureExtract | Succeeded | 150.4 | 9 of 16 live bodies end in supported features (26); seeds 9/9; 9 bodies (26 features) scripted |
| HybridRebuild | Warning | 47.4 | 8/9 bodies kept their re-created features (24 features, 15 sketches); bodies 16/16; reopen ok. This is a warning only because one body fell back to its final geometry. |
| HybridVerify | Succeeded | 6.9 | fresh NX 10 open: 16 bodies, 250 features, 15 sketches |
| HybridCompare | Succeeded | 0.1 | geometry PASS (16/16 against NX 12 and NX 10), properties PASS, 24 replayable-type features in the saved part: **accepted** |
| SourceIntegrity | Succeeded | 0.4 | original and reference unchanged |

- **Verdict:** "Geometry recovered (not parametric)", the same as Phase 3. The summary adds the hybrid result in the partial-recovery wording.
- **Outputs:**
  - `output/…_NX10.prt` (16.9 MB): the geometry part, as before.
  - `output/…_NX10_hybrid.prt` (24.9 MB). It is larger because it also stores the replayed features and the seed and tool bodies they consumed: NX lists these as 181 BREP features.

The hand-run figures in section 1 are reproduced exactly by the pipeline run.

## 7. Not done / open

- **Coverage is the last few features only.** On this file that is 24 of 690 features. Going further back means re-creating the direct-modelling features (REPLACE_FACE, MOVE_FACE, OFFSET_REGION, DRAFT, Resize Face, TRIM BODY, SHELL, …) and patterns. Each new type pushes the seed point earlier for the bodies that use it. Phase 5 should add the types that unlock the most features: OFFSET_REGION, DRAFT and Resize Face add 16 tail features on this file (set B in the analysis).
- **Sketch dimensions and constraints are not recreated.** The sketches hold the exact profile curves only. The source sketch data (curves and dimension expressions) is already extracted for every sketch.
- **Expression names differ.** The NX 10 features get new `p##` names; the values and formulas are the source's. A name map is not written yet.
- **`BLEND(277)`.** Blends whose edge references were partly replaced by later features need another way to find their edges, for example from the blend's own faces in the final model.
- **The synthetic parametric test part** (datum, sketch → extrude, formula, blend, chamfer, unite) was not built. The real file was used instead, which covers extrude, blend, chamfer, subtract and unite, but not intersect or blends with several chainsets.
- **Only one real file.** Phase 6 regression needs more NX 12-saved parts.
