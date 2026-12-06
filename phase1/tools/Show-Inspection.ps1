# Renders Nx12Inspect's inspection.json as a Markdown inspection report.
param([Parameter(Mandatory)][string]$InspectionJson, [Parameter(Mandatory)][string]$OutMd, [string]$Title = 'PRT inspection report')
$j = Get-Content $InspectionJson -Raw | ConvertFrom-Json
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
$L = New-Object System.Collections.Generic.List[string]
$L.Add("# $Title"); $L.Add('')
$L.Add("Inspector: $($j.inspector), $($j.nxProcess), Parasolid $($j.parasolidKernel) - status **$($j.status)**, $([math]::Round($j.totalSeconds,1)) s")
$L.Add("File inspected (working copy): ``$($j.file)``"); $L.Add('')
$L.Add("Load: failed=$($j.load.failed), parts=$($j.load.nParts), $([math]::Round($j.load.seconds,1)) s; units **$($j.units)**; assembly: $($j.isAssembly)")
foreach ($m in $j.load.messages) { $L.Add("- load message: $($m.file): $($m.status) $($m.message)") }
$L.Add('')
$L.Add('## Save history (most recent first)'); $L.Add('')
$L.Add('| # | Program | Machine | Version | UTC | Kind |'); $L.Add('|---|---|---|---|---|---|')
foreach ($h in $j.saveHistory) { $L.Add("| $($h.index) | $($h.program) | $($h.machine) | $($h.version) | $($h.utc) | $($h.note) |") }
$L.Add('')
$b = $j.bodies
$L.Add('## Bodies'); $L.Add('')
$L.Add("$($b.bodyCount) bodies: $($b.solidCount) solid, $($b.sheetCount) sheet, $($b.convergentCount) convergent. Total solid volume $([math]::Round($b.totalSolidVolume_mm3,3)) mm3, total area $([math]::Round($b.totalArea_mm2,3)) mm2."); $L.Add('')
$L.Add('| # | Kind | Layer | Volume mm3 | Area mm2 | Bbox mm (min / max) | Owning features |'); $L.Add('|---|---|---|---|---|---|---|')
foreach ($x in $b.items) {
    $kind = if ($x.convergent) { 'CONVERGENT' } elseif ($x.solid) { 'solid' } else { 'sheet' }
    $bb = if ($x.bbox_mm) { '({0:N2}, {1:N2}, {2:N2}) / ({3:N2}, {4:N2}, {5:N2})' -f $x.bbox_mm[0],$x.bbox_mm[1],$x.bbox_mm[2],$x.bbox_mm[3],$x.bbox_mm[4],$x.bbox_mm[5] } else { '?' }
    $fe = @($x.features); $fs = if ($fe.Count -gt 4) { ($fe[0..3] -join ', ') + " ... (+$($fe.Count-4))" } else { $fe -join ', ' }
    $L.Add("| $($x.index) | $kind | $($x.layer) | $(if ($x.volume_mm3 -ne $null) { '{0:N3}' -f $x.volume_mm3 } else { '-' }) | $(if ($x.area_mm2 -ne $null) { '{0:N3}' -f $x.area_mm2 } else { '-' }) | $bb | $fs |")
}
$L.Add('')
$f = $j.features
$L.Add('## Feature history'); $L.Add('')
$L.Add("$($f.featureCount) features; suppressed $($f.suppressedCount); with errors $($f.withErrors); with warnings $($f.withWarnings)."); $L.Add('')
$L.Add('| Feature type | Count |'); $L.Add('|---|---|')
foreach ($p in ($f.typeHistogram.PSObject.Properties | Sort-Object Value -Descending)) { $L.Add("| $($p.Name) | $($p.Value) |") }
$L.Add('')
$flag = @($f.items | Where-Object { $_.errors.Count -or $_.warnings.Count })
if ($flag.Count) {
    $L.Add('### Features with errors / warnings'); $L.Add('')
    foreach ($x in $flag) { $L.Add("- ``$($x.journalId)`` ($($x.type)): " + ((@($x.errors) + @($x.warnings)) -join ' | ')) }
    $L.Add('')
}
$L.Add('## Other content'); $L.Add('')
$L.Add("- Expressions: $($j.expressions.count)")
$L.Add("- Sketches: $($j.sketches.count)")
$L.Add("- Datums: $($j.datums.count)")
$L.Add("- Curves (all, incl. sketch curves): $($j.curves.count)")
$L.Add("- Points: $($j.points.count)")
if ($j.export) {
    $L.Add(''); $L.Add('## Parasolid v27.0 export'); $L.Add('')
    foreach ($k in 'bodies','curves') { $e = $j.export.$k; $L.Add("- ${k}: requested $(if ($e.requested -ne $null) { $e.requested } else { $e.count }), file exists $($e.exists), $($e.bytes) bytes, unexported $($e.unexported), error: $($e.error)") }
}
$L | Set-Content -Encoding utf8 $OutMd
"wrote $OutMd"

