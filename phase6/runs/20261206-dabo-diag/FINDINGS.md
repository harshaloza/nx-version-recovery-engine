# DABO body 2 (UNPARAMETERIZED_FEATURE(1)): why the geometry check failed

Job `jobs/20261206-075536-DABO-5141` failed with one body's volume 1.26e-5 relative from the source (limit 1e-6).
Area was 2.1e-7 relative, bounding box 1.4e-14 mm, and the other 14 bodies passed.

Diagnostic `Nx10BodyDiff 1.1`, run in NX 10 (`nx10_b/body_diff.json`, 459 s). The inputs were only read and nothing was saved:

| Body 2 | Volume mm3 | Faces / edges |
|---|---|---|
| Original NX 10 part, measured in its part (job ReferenceVerify) | 108698.53779 | |
| NX 12 save, measured in its part (job Nx12Inspect) | 108698.53500 | |
| Original NX 10 body exported by NX 10 itself (`nx10/ref_body.x_t`) and re-imported | 108697.16650 | 1858 / 3775 |
| Recovered body (NX 12 Parasolid v27.0 export), imported | 108697.16650 | 1858 / 3775 |

- The two transferred bodies are identical by every check made:
  - volume and area to about 1e-13 relative, at accuracies 0.999999 and 0.99999999;
  - face and edge counts;
  - the face-type histogram (16:3, 17:6, 19:62, 22:11, 23:1360, 43:208, 65:208);
  - all 1858 faces pair 1:1 by type and bounding box within 1e-5 mm, with no type changes.
- So the difference comes from transferring the body through Parasolid at all, even NX 10's own export. It is not caused by NX 12 or by the recovery.
- The failure is a property of the acceptance reference, which measures the body inside its original part. No Parasolid-based recovery of this body can meet it.

Attempt 1 (`nx10/`, NOTE.txt) also subtracted the bodies from each other. It ran past 25 minutes and was replaced by the face-by-face check.

## Outcome (tool 0.6.1)

The pipeline now has a control-measurement step (`Nx10ControlMeasure.cs`), which repeats this check automatically. It runs only for bodies that fail on volume or area alone, and only when the original NX 10 file is given.
In job `jobs/20261206-144919-DABO-1506`, body 2 measured 108697.1665 mm3 on both sides after the same NX 10 transfer (3.75e-15 apart, same 1858 faces and 3775 edges).
The job is "geometry recovered with warnings", and both the direct and the control measurements are in its report.
