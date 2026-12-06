# Compares non-geometric data between the NX 12 inspection (source) and the NX 10 fresh-process
# verification (recovered): per-body name/layer/colour/blank/attributes (bodies paired by the
# geometric comparison), free curves, part attributes, work layer, layer states, layer categories.
param(
    [Parameter(Mandatory)][string]$InspectionJson,
    [Parameter(Mandatory)][string]$VerifyJson,
    [Parameter(Mandatory)][string]$GeometryCompareJson,   # output of Compare-Metrics.ps1 (body pairs)
    [Parameter(Mandatory)][string]$OutJson,
    [double]$CurveLenRelTol = 1e-6, [double]$CurvePosTolMm = 1e-4
)
$src = Get-Content $InspectionJson -Raw | ConvertFrom-Json
$rec = Get-Content $VerifyJson -Raw | ConvertFrom-Json
$geo = Get-Content $GeometryCompareJson -Raw | ConvertFrom-Json

function UserAttrs($list) {   # copyable attributes only, keyed by title[index]
    $h = @{}
    foreach ($a in @($list)) { if ($a -and -not $a.system -and -not $a.inherited) { $h["$($a.title)[$($a.index)]"] = "$($a.type)|$($a.value)|$($a.unit)" } }
    $h
}
# NX 10 stores some reserved attribute titles under its own name. These are accepted ONLY when
# the value, type and unit are identical, and every occurrence is listed in $script:renamed.
$knownAliases = @{ 'MATERIAL' = 'NX_Material' }
$script:renamed = New-Object System.Collections.Generic.List[string]
function AllAttrs($list) {   # every attribute incl. system-owned (NX 10 marks reserved aliases as system)
    $h = @{}
    foreach ($a in @($list)) { if ($a) { $h["$($a.title)[$($a.index)]"] = "$($a.type)|$($a.value)|$($a.unit)" } }
    $h
}
function DiffAttrs($s, $r) {
    $hs = UserAttrs $s; $hr = UserAttrs $r; $hrAll = AllAttrs $r; $d = @(); $consumed = @{}
    foreach ($k in $hs.Keys) {
        if ($hr.ContainsKey($k)) { if ($hs[$k] -ne $hr[$k]) { $d += "changed $k : '$($hs[$k])' -> '$($hr[$k])'" }; continue }
        $title = $k -replace '\[-?\d+\]$', ''; $idx = $k.Substring($title.Length)
        $alias = $knownAliases[$title]
        if ($alias -and $hrAll.ContainsKey("$alias$idx") -and $hrAll["$alias$idx"] -ceq $hs[$k]) {
            $consumed["$alias$idx"] = $true; $script:renamed.Add("$k -> $alias$idx (NX 10 reserved title; value identical)")
        } else { $d += "missing $k" }
    }
    foreach ($k in $hr.Keys) { if (-not $hs.ContainsKey($k) -and -not $consumed.ContainsKey($k)) { $d += "extra $k" } }
    ,$d
}
function Centre($bb) { if (-not $bb) { return $null }; @((($bb[0]+$bb[3])/2),(($bb[1]+$bb[4])/2),(($bb[2]+$bb[5])/2)) }

# ---- bodies ----
$bodyRows = foreach ($p in $geo.bodies) {
    if (-not $p.matched) { continue }
    $s = $src.bodies.items | Where-Object index -eq $p.sourceIndex | Select-Object -First 1
    $r = $rec.metrics.bodies | Where-Object index -eq $p.recoveredIndex | Select-Object -First 1
    $issues = @()
    if ("$($s.name)" -ne "$($r.name)") { $issues += "name '$($s.name)' -> '$($r.name)'" }
    if ($s.layer -ne $r.layer) { $issues += "layer $($s.layer) -> $($r.layer)" }
    if ($s.color -ne $r.color) { $issues += "color $($s.color) -> $($r.color)" }
    if ($s.blanked -ne $r.blanked) { $issues += "blanked $($s.blanked) -> $($r.blanked)" }
    $issues += DiffAttrs $s.attributes $r.attributes
    [ordered]@{ source = $s.journalId; sourceIndex = $s.index; recoveredIndex = $r.index; layer = $r.layer; color = $r.color; attributes = @(UserAttrs $s.attributes).Keys.Count; pass = ($issues.Count -eq 0); issues = $issues }
}

# ---- free curves ----
$sc = @($src.curves.items); $rc = @($rec.curves.items); $used = @{}
$curveRows = foreach ($c in $sc) {
    $cc = Centre $c.bbox_mm; $best = $null; $bd = [double]::MaxValue
    foreach ($r in $rc) {
        if ($used.ContainsKey($r.index)) { continue }
        $rcen = Centre $r.bbox_mm; if (-not $cc -or -not $rcen) { continue }
        $d = [math]::Sqrt([math]::Pow($cc[0]-$rcen[0],2)+[math]::Pow($cc[1]-$rcen[1],2)+[math]::Pow($cc[2]-$rcen[2],2)) + [math]::Abs($c.length_mm - $r.length_mm)
        if ($d -lt $bd) { $bd = $d; $best = $r }
    }
    if (-not $best) { [ordered]@{ source = $c.journalId; matched = $false; pass = $false; issues = @('no recovered curve') }; continue }
    $used[$best.index] = $true
    $issues = @()
    $lr = if ($c.length_mm) { [math]::Abs($best.length_mm - $c.length_mm) / $c.length_mm } else { 0 }
    if ($lr -gt $CurveLenRelTol) { $issues += "length rel diff $lr" }
    $pd = (0..5 | ForEach-Object { [math]::Abs($c.bbox_mm[$_] - $best.bbox_mm[$_]) } | Measure-Object -Maximum).Maximum
    if ($pd -gt $CurvePosTolMm) { $issues += "bbox diff $pd mm" }
    if ("$($c.name)" -ne "$($best.name)") { $issues += "name '$($c.name)' -> '$($best.name)'" }
    if ($c.layer -ne $best.layer) { $issues += "layer $($c.layer) -> $($best.layer)" }
    if ($c.color -ne $best.color) { $issues += "color $($c.color) -> $($best.color)" }
    if ($c.blanked -ne $best.blanked) { $issues += "blanked $($c.blanked) -> $($best.blanked)" }
    $issues += DiffAttrs $c.attributes $best.attributes
    [ordered]@{ source = $c.journalId; sourceClass = $c.class; recoveredClass = $best.class; matched = $true; length_relDiff = $lr; bbox_maxDiff_mm = $pd; pass = ($issues.Count -eq 0); issues = $issues }
}
$extraCurves = @($rc | Where-Object { -not $used.ContainsKey($_.index) }).Count

# ---- part / layers ----
$partAttrIssues = DiffAttrs $src.partAttributes $rec.partAttributes
$layerIssues = @()
if ($src.layers.workLayer -ne $rec.layers.workLayer) { $layerIssues += "work layer $($src.layers.workLayer) -> $($rec.layers.workLayer)" }
for ($i = 0; $i -lt 256; $i++) { if ($src.layers.states[$i] -ne $rec.layers.states[$i]) { $layerIssues += "layer $($i+1): $($src.layers.states[$i]) -> $($rec.layers.states[$i])" } }
$catIssues = @()
foreach ($c in @($src.layers.categories)) {
    $r = @($rec.layers.categories) | Where-Object name -eq $c.name | Select-Object -First 1
    if (-not $r) { $catIssues += "missing category '$($c.name)'" }
    elseif ((@($c.layers) -join ',') -ne (@($r.layers) -join ',')) { $catIssues += "category '$($c.name)' layers differ" }
}
$extraCats = @(@($rec.layers.categories) | Where-Object { $n = $_.name; -not (@($src.layers.categories) | Where-Object name -eq $n) } | ForEach-Object name)

$res = [ordered]@{
    bodies = [ordered]@{ compared = @($bodyRows).Count; pass = @($bodyRows | Where-Object pass).Count; rows = @($bodyRows) }
    curves = [ordered]@{ source = $sc.Count; recovered = $rc.Count; pass = @($curveRows | Where-Object pass).Count; extraRecovered = $extraCurves; rows = @($curveRows) }
    partAttributes = [ordered]@{ sourceCount = (UserAttrs $src.partAttributes).Count; recoveredCount = (UserAttrs $rec.partAttributes).Count; issues = @($partAttrIssues) }
    layers = [ordered]@{ workLayer = "$($src.layers.workLayer) -> $($rec.layers.workLayer)"; stateMismatches = @($layerIssues).Count; issues = @($layerIssues) }
    categories = [ordered]@{ source = @($src.layers.categories).Count; recovered = @($rec.layers.categories).Count; issues = @($catIssues); extraInRecovered = $extraCats }
    renamedAttributes = @($script:renamed)
}
$res.pass = ($res.bodies.pass -eq $res.bodies.compared) -and ($res.curves.pass -eq $sc.Count) -and ($extraCurves -eq 0) -and (@($partAttrIssues).Count -eq 0) -and (@($layerIssues).Count -eq 0) -and (@($catIssues).Count -eq 0)
$res | ConvertTo-Json -Depth 8 | Set-Content -Encoding utf8 $OutJson
"properties pass=$($res.pass) | bodies $($res.bodies.pass)/$($res.bodies.compared) | curves $($res.curves.pass)/$($sc.Count) (extra $extraCurves) | part attrs $($res.partAttributes.sourceCount)->$($res.partAttributes.recoveredCount) issues $(@($partAttrIssues).Count) | layer mismatches $(@($layerIssues).Count) | categories $($res.categories.source)->$($res.categories.recovered) issues $(@($catIssues).Count), extra $(@($extraCats).Count) | renamed attrs $($script:renamed.Count)"
foreach ($x in $script:renamed) { "  renamed: $x" }
