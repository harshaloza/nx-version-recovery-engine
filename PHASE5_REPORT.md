# Phase 5 report: expanded feature coverage (offset region, resize face, draft)

Date: 2026-12-05. Builds on Phase 4 (`PHASE4_REPORT.md`). Version 0.5.0. The Phase 3 geometry part is unchanged and remains the primary deliverable. Hybrid parts are still **partial feature recovery, never parametric recovery**: `ParametricRecovered` stays false and the verdict does not change.

## 1. Summary

Phase 5 adds three synchronous-modelling and detail features to seeded tail replay: **Offset Region**, **Resize Face** and **Draft**. All three are common in the source file (22, 8 and 28 features). They were also the features that ended several bodies' replayable tails in Phase 4.

Results on the real NX 12-saved file, end-to-end job `jobs/20261205-225458-CREATED_IN_NX_10_SAVE_IN_NX_12-CE6B` (244 s, exit 0):

| | Phase 4 job (FC3F) | Phase 5 job (CE6B) |
|---|---|---|
| Replayable tail features planned (9 bodies) | 26 | **42** |
| Groups (bodies) kept with re-created features | 8 of 9 scripted | 8 of 9 scripted |
| NX 10 features re-created and kept | 24 | **39** |
| New sketches (fixed geometry, no dimensions) | 15 | 20 |
| Geometry part | PASS, 16/16 bodies vs NX 12 and vs NX 10 | unchanged: PASS, 16/16 |
| Hybrid part | accepted | **accepted**: geometry PASS 16/16 vs both, properties PASS |
| Original and reference files | unchanged (SHA-256) | unchanged (SHA-256) |

The fresh NX 10 open of the hybrid part shows 280 features with no suppressed or failed features. The feature types are SKETCH 20, EXTRUDE 20, **Resize Face 5**, SUBTRACT 4, BLEND 3, CHAMFER 3, **OFFSET_REGION 2**, UNITE 1 and **DRAFT 1**, plus BREP and datum features.

Per body (features kept / sketches):

| Body | Phase 4 | Phase 5 | New in Phase 5 |
|---|---|---|---|
| SPLIT BODY(142)3 | 1 / 0 | 1 / 0 | |
| Pattern Geometry(210:1A) | 2 / 0 | 2 / 0 | |
| Geometry Instance(238:1A:1A) | undone | undone | OFFSET_REGION(275) now replays; the group still fails at BLEND(277) (see 5) |
| EXTRUDE(326) | 11 / 8 | 11 / 8 | |
| EXTRUDE(375) | 2 / 1 | **8 / 3** | Resize Face(384), (403), DRAFT(404), BLEND(405), EXTRUDE(402), (484) |
| EXTRUDE(406) | 4 / 3 | **12 / 6** | Resize Face(407), (408), OFFSET_REGION(409), (415), EXTRUDE(410–412), CHAMFER(413) |
| EXTRUDE(452) | 1 / 1 | 1 / 1 | |
| Geometry Instance(459:1A:1A) | 1 / 1 | **2 / 1** | Resize Face(476) |
| SPLIT BODY(467)1 | 2 / 1 | 2 / 1 | |

The other 8 live bodies still end in features that are not replayable (mostly REPLACE_FACE, MOVE_FACE and EXTRACT_BODY), so they are imported as their exact final geometry, as in Phase 3.

## 2. How the new features are replayed

**Face references.** Offset Region and Resize Face act on faces, which have no stable identity across NX versions. The NX 12 extractor (Nx12Features 1.2) records each face at the model state just before the feature as:
- the body it is on;
- its face type;
- its bounding box;
- the point and normal at the middle of its parameter range.

In NX 10 a face matches only if all of these hold:
- same type;
- bounding box within 0.001 mm;
- the recorded point projects onto it within 0.0001 mm;
- the normal there agrees (dot ≥ 0.9999).

Exactly one face must match. Otherwise the group fails and is undone.

**Builders.** These are synchronous-modelling features, so they need the `AdmOffsetRegionBuilder` and `AdmResizeFaceBuilder` builders. The older `OffsetRegionBuilder` and `ResizeFaceBuilder` fail on them in NX 12 (first extraction attempt, kept in `phase5/runs/20261205-p5-real/nx12`). Both Adm builders exist in NX 10 with the same members, and the journal is compiled against NX 10's DLLs.

**Face relations.** NX can add related faces automatically (coplanar, coaxial, tangent and others). The replay switches every relation off and selects exactly the recorded faces. The planner refuses a feature whose source had any relation switched on, because the replay would then move a different set of faces. In this file all 8 such features had every relation off.

**Offset Region on tool bodies.** OFFSET_REGION(275) offsets faces of the two tool bodies of SUBTRACT(276), not of the seed body. Each face reference therefore names its body. The replay accepts the seed body and any tool body it imports.

**Draft.** Only edge drafts are replayed: one or more edge sets, each with its angle formula and flip flag, plus the draw direction, isocline or true-draft method, and the symmetric and all-instances flags. Face drafts, two-sided drafts and drafts with stationary references are refused with the reason given. DRAFT(404) is the only draft in a tail in this file.

**Closed edges.** A closed edge's start point depends on its parametrisation, and a replayed feature can change it. DRAFT(404) did this to the circle BLEND(405) uses. If the exact start/middle/end match fails, the replay accepts the one closed edge on which the recorded start and middle points both lie (closest-point evaluation, 0.0001 mm). It logs when it does this. If more than one closed edge qualifies, the group fails.

**Script lines** (`replay.tsv`, one field per tab):
```
OFFSET_REGION fid distanceRhs reverse overflow useFaceBrowse  face×N
RESIZE_FACE   fid diameterRhs angleRhs useFaceBrowse  face×N
DRAFT         fid body Edge method referencesMethod dx dy dz ox oy oz bothSides symmetricAngle allInstances angleRhs flip  edge×N   (one line per edge set)
face = body type bbox(6) point(3) normal(3)     edge = start(3) middle(3) end(3)
```

The safety net is unchanged from Phase 4. Each group runs under an undo mark and must match the final source body: volume and area within 1e-6 relative, bounding box within 1e-4 mm, and no extra bodies. Otherwise it is undone and the final body is imported. The whole hybrid part must then pass the full Phase 3 geometry and property comparison, and contain at least as many replayed-type features as were reported, before it is copied to `output/`.

## 3. Problems found and fixed during Phase 5

| Problem | Fix | Evidence kept |
|---|---|---|
| `OffsetRegionBuilder` / `ResizeFaceBuilder` on synchronous features fail with NullReference or "deleted or invalid class id" | Use the `Adm*` builders, with recognition flags read from `FaceRecognitionBuilder` | `phase5/runs/20261205-p5-real/nx12` (failed attempt) |
| First closed-edge matcher skipped the exact match for closed edges, and `AskCurveParm` on edges did not match, so 3 groups lost edges that Phase 4 found | Exact match first; closed-edge fallback via UF_EVAL closest point | `nx10_hybrid_b` + NOTE.txt |
| DRAFT(404): "Angle tolerance is too small" in batch | `DraftBuilder.AngleTolerance = 0.5`° (as the other builders) | `nx10_hybrid_c` + NOTE.txt |
| Desktop app (Phase 4 bug): the four hybrid steps had no titles, so the main window would throw on start | Titles added; unknown steps fall back to the step name; `Nx12Features.cs` added to the environment check | Desktop window started and closed normally after the fix |

## 4. Evidence

- `phase5/runs/20261205-p5-real/work/source_nx12.prt`: working copy (SHA-256 AE429135…, unchanged by every run).
- `nx12_b/features.json`: extractor 1.2 output with all 42 tail references and 9 seeds (157 s).
- `replay_b/replay.tsv`: 9 groups, 42 features (5 RESIZE_FACE, 3 OFFSET_REGION, 1 DRAFT lines).
- `nx10_hybrid_d/rebuild.json`: final standalone NX 10 replay, 8/9 groups kept with 39 features. This matches the pipeline run.
- `nx10_hybrid_b`, `nx10_hybrid_c`: failed attempts with NOTE.txt, kept as required.
- Job `jobs/20261205-225458-CREATED_IN_NX_10_SAVE_IN_NX_12-CE6B`: full pipeline, report, both output parts.
- Tests: 41 of 41 pass. The planner tests now use the v1.2 extraction of the real part (`Fixtures/real/features_v12.json`). Six new tests cover:
  - offset-region faces on tool bodies;
  - resize-face formulas and faces;
  - the edge-draft line;
  - refusal for a face relation that is on;
  - refusal for a face on an unknown body, or a datum instead of a face;
  - refusal for face and two-sided drafts.
- Builds: the solution and both NX adapters (compiled against NX 10 and NX 12 DLLs) build with 0 warnings and 0 errors.

## 5. Not done / open

- **BLEND(277)** on Geometry Instance(238) still holds 4 references to edges that later features replaced. NX 10's blend without them differs (volume 4.8e-5 relative), so the group is undone and that body is imported as final geometry. This is the same as Phase 4.
- **8 live bodies** end in REPLACE_FACE (45 in the file), MOVE_FACE (24) or EXTRACT_BODY (152). These are the next coverage candidates, in that order of value. REPLACE_FACE and MOVE_FACE can reuse the face-reference matching built here.
- Face drafts, two-sided drafts, drafts with stationary faces, and synchronous features with face relations switched on are refused, not replayed.
- Face matching uses bounding boxes within 0.001 mm. That held for every face here, including faces created by earlier replayed features. Other files may need a looser box with the point/normal test kept strict, but this will only be changed on evidence.
- Recreated sketches still hold fixed geometry without dimensions or constraints, and only the expressions of replayed features are recreated. Phase 6 covers regression across more files, batch processing and production reporting.
