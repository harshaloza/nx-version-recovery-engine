# Compares source metrics (NX 12) with recovered metrics (NX 10).
# Bodies are matched by geometry (nearest bbox centre + volume), never by index,
# because Parasolid import does not preserve body order.
param(
    [Parameter(Mandatory)][string]$SourceJson,     # nx12_probe.json  (uses .source)
    [Parameter(Mandatory)][string]$RecoveredJson,  # nx10_fresh_open.json (uses .metrics)
    [Parameter(Mandatory)][string]$OutJson,
    [double]$RelVolTol  = 1e-6,
    [double]$RelAreaTol = 1e-6,
    [double]$BboxTolMm  = 1e-4
)
# Accepts: Nx12ProbeExport (.source), Nx12Inspect (.bodies.items) or Nx10Verify (.metrics).
# Only LIVE bodies take part: bodies NX could not measure (e.g. removed by a later
# Delete Body / Split Body feature) are excluded on both sides and counted.
function Load-Live($path) {
    $j = Get-Content $path -Raw | ConvertFrom-Json
    if ($j.source) { $all = @($j.source.bodies) }
    elseif ($j.bodies -and $j.bodies.items) { $all = @($j.bodies.items) }
    elseif ($j.metrics) { $all = @($j.metrics.bodies) }
    else { throw "unrecognised metrics file: $path" }
    $live = @($all | Where-Object { $_.volume_mm3 -ne $null -and ($_.PSObject.Properties['measured'] -eq $null -or $_.measured) })
    $vol = ($live | Measure-Object volume_mm3 -Sum).Sum; $area = ($live | Measure-Object area_mm2 -Sum).Sum
    [pscustomobject]@{ bodies = $live; bodyCount = $live.Count; excluded = $all.Count - $live.Count; totalVolume_mm3 = $vol; totalArea_mm2 = $area }
}
$src = Load-Live $SourceJson
$rec = Load-Live $RecoveredJson

function Centre($b) { $x=$b.bbox_mm; @((($x[0]+$x[3])/2),(($x[1]+$x[4])/2),(($x[2]+$x[5])/2)) }
function Rel($a,$b) { if ($a -eq $null -or $b -eq $null) { return $null }; if ([math]::Abs($a) -lt 1e-12) { return [math]::Abs($b) }; [math]::Abs($b-$a)/[math]::Abs($a) }

$used = @{}
$pairs = foreach ($s in $src.bodies) {
    $cs = Centre $s
    $best = $null; $bestD = [double]::MaxValue
    foreach ($r in $rec.bodies) {
        if ($used.ContainsKey($r.index)) { continue }
        $cr = Centre $r
        $d = [math]::Sqrt(($cs[0]-$cr[0])*($cs[0]-$cr[0])+($cs[1]-$cr[1])*($cs[1]-$cr[1])+($cs[2]-$cr[2])*($cs[2]-$cr[2]))
        if ($d -lt $bestD) { $bestD = $d; $best = $r }
    }
    if (-not $best) { [ordered]@{ sourceIndex=$s.index; matched=$false; pass=$false }; continue }
    $used[$best.index] = $true
    $bb = 0..5 | ForEach-Object { [math]::Abs($s.bbox_mm[$_] - $best.bbox_mm[$_]) } | Measure-Object -Maximum
    $rv = Rel $s.volume_mm3 $best.volume_mm3; $ra = Rel $s.area_mm2 $best.area_mm2
    [ordered]@{
        sourceIndex = $s.index; recoveredIndex = $best.index; matched = $true
        volume_src = $s.volume_mm3; volume_rec = $best.volume_mm3; volume_relDiff = $rv
        area_src = $s.area_mm2; area_rec = $best.area_mm2; area_relDiff = $ra
        bbox_maxAbsDiff_mm = $bb.Maximum
        pass = (($rv -eq $null -or $rv -le $RelVolTol) -and ($ra -eq $null -or $ra -le $RelAreaTol) -and $bb.Maximum -le $BboxTolMm)
    }
}
$result = [ordered]@{
    tolerances = [ordered]@{ relVolume = $RelVolTol; relArea = $RelAreaTol; bboxAbs_mm = $BboxTolMm }
    sourceFile = $SourceJson; recoveredFile = $RecoveredJson
    bodyCount = [ordered]@{ source = $src.bodyCount; recovered = $rec.bodyCount; match = ($src.bodyCount -eq $rec.bodyCount); excludedNonLive_source = $src.excluded; excludedNonLive_recovered = $rec.excluded }
    totalVolume_mm3 = [ordered]@{ source = $src.totalVolume_mm3; recovered = $rec.totalVolume_mm3 }
    totalArea_mm2 = [ordered]@{ source = $src.totalArea_mm2; recovered = $rec.totalArea_mm2 }
    totalVolume_relDiff = Rel $src.totalVolume_mm3 $rec.totalVolume_mm3
    totalArea_relDiff   = Rel $src.totalArea_mm2 $rec.totalArea_mm2
    bodies = @($pairs)
    unmatchedRecovered = @($rec.bodies | Where-Object { -not $used.ContainsKey($_.index) } | ForEach-Object { $_.index })
}
$result.pass = $result.bodyCount.match -and (@($pairs | Where-Object { -not $_.pass }).Count -eq 0) -and ($result.unmatchedRecovered.Count -eq 0)
$result | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 $OutJson
"geometric comparison pass=$($result.pass)  bodies $($src.bodyCount)->$($rec.bodyCount)  dVol=$($result.totalVolume_relDiff)  dArea=$($result.totalArea_relDiff)"
