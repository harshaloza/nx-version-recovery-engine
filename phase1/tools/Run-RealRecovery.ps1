# Phase 1 end-to-end recovery of one NX 12-saved part, on a working copy.
# NX 12: inspect + per-object Parasolid v27 export + manifest
# -> NX 10: rebuild (import, apply layers/colours/names/attributes/layer states), save, reopen
# -> NX 10 fresh-process verify -> geometry + property comparison (vs NX 12 source and,
#    optionally, vs the true NX 10 original).
param(
    [Parameter(Mandatory)][string]$RunDir,
    [Parameter(Mandatory)][string]$Nx12Copy,          # working copy of the NX 12-saved part
    [string]$Nx10OriginalOpenJson                     # Nx10Verify output for the true NX 10 original (optional)
)
$ErrorActionPreference = 'Stop'
$tools = $PSScriptRoot; $jr = Join-Path (Split-Path $tools) 'journals'
New-Item -ItemType Directory -Force $RunDir | Out-Null
$h0 = (Get-FileHash $Nx12Copy -Algorithm SHA256).Hash

$i = Join-Path $RunDir 'nx12_inspect'; New-Item -ItemType Directory -Force $i | Out-Null
& "$tools\Invoke-NxBatch.ps1" -Nx 12 -Journal "$jr\Nx12Inspect.cs" -LogDir $i -JournalArgs $Nx12Copy,$i,'export' -TimeoutSec 2400
"working copy unchanged by NX 12 inspection: " + ($h0 -eq (Get-FileHash $Nx12Copy -Algorithm SHA256).Hash)
if (-not (Test-Path "$i\inspection.json")) { 'NO inspection.json - see ' + $i; return }
$ins = Get-Content "$i\inspection.json" -Raw | ConvertFrom-Json
if ($ins.status -ne 'ok') { "inspection failed: $($ins.error)"; return }
& "$tools\Show-Inspection.ps1" -InspectionJson "$i\inspection.json" -OutMd "$i\inspection_report.md" -Title "PRT inspection: $(Split-Path $Nx12Copy -Leaf)"
"export: bodies $($ins.export.bodiesExported)/$($ins.export.bodiesRequested), curves $($ins.export.curvesExported)/$($ins.export.curvesRequested), skipped non-live $(@($ins.export.skippedNonLiveBodies).Count)"
$manifest = Join-Path $i 'manifest.tsv'
if (-not (Test-Path $manifest)) { 'NO manifest - stopping'; return }

$m = Join-Path $RunDir 'nx10_rebuild'; New-Item -ItemType Directory -Force $m | Out-Null
$prt = Join-Path $m 'recovered_nx10.prt'
& "$tools\Invoke-NxBatch.ps1" -Nx 10 -Journal "$jr\Nx10Rebuild.cs" -LogDir $m -JournalArgs $manifest,$prt,"$m\rebuild.json" -TimeoutSec 2400
if (Test-Path "$m\rebuild.json") { $rb = Get-Content "$m\rebuild.json" -Raw | ConvertFrom-Json; "rebuild: status=$($rb.status) bodies $($rb.bodies.imported)/$($rb.bodies.requested) curves $($rb.curves.imported)/$($rb.curves.requested) reopen bodies=$($rb.reopen.bodies) curves=$($rb.reopen.curves) warnings=$($rb.warningCount) $($rb.error)" }
if (-not (Test-Path $prt)) { 'NX 10 did not produce a part - stopping'; return }

$v = Join-Path $RunDir 'nx10_verify'; New-Item -ItemType Directory -Force $v | Out-Null
$hp = (Get-FileHash $prt -Algorithm SHA256).Hash
& "$tools\Invoke-NxBatch.ps1" -Nx 10 -Journal "$jr\Nx10Verify.cs" -LogDir $v -JournalArgs $prt,"$v\nx10_fresh_open.json" -TimeoutSec 1200
"recovered part unchanged by verify open: " + ($hp -eq (Get-FileHash $prt -Algorithm SHA256).Hash)

& "$tools\Compare-Metrics.ps1" -SourceJson "$i\inspection.json" -RecoveredJson "$v\nx10_fresh_open.json" -OutJson "$RunDir\compare_geometry_vs_nx12_source.json"
if ($Nx10OriginalOpenJson -and (Test-Path $Nx10OriginalOpenJson)) {
    & "$tools\Compare-Metrics.ps1" -SourceJson $Nx10OriginalOpenJson -RecoveredJson "$v\nx10_fresh_open.json" -OutJson "$RunDir\compare_geometry_vs_true_nx10_original.json"
}
& "$tools\Compare-Properties.ps1" -InspectionJson "$i\inspection.json" -VerifyJson "$v\nx10_fresh_open.json" -GeometryCompareJson "$RunDir\compare_geometry_vs_nx12_source.json" -OutJson "$RunDir\compare_properties.json"
