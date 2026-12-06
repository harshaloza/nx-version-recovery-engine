# Prints whether each Type.Member exists in an NX install's managed API, with signatures.
# Loads metadata only; never starts NX. Usage: Check-NxMembers.ps1 -ManagedDir <dir> -Names T.M,T.M
param([Parameter(Mandatory)][string]$ManagedDir, [Parameter(Mandatory)][string]$Names)   # comma-separated
foreach ($n in 'NXOpen.Utilities','NXOpen','NXOpen.UF') { [void][Reflection.Assembly]::LoadFrom((Join-Path $ManagedDir "$n.dll")) }
$asms = [AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -like 'NXOpen*' }
foreach ($full in ($Names -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $i = $full.LastIndexOf('.'); $tn = $full.Substring(0, $i); $mn = $full.Substring($i + 1)
    $t = $asms | ForEach-Object { $_.GetType($tn) } | Where-Object { $_ } | Select-Object -First 1
    if (-not $t) { "{0,-60} TYPE MISSING" -f $full; continue }
    $ms = @($t.GetMember($mn, [Reflection.BindingFlags]'Public,Instance,Static,FlattenHierarchy'))
    if ($t.IsEnum -and -not $ms.Count) { "{0,-60} ENUM VALUE MISSING" -f $full; continue }
    if (-not $ms.Count) { "{0,-60} MISSING" -f $full; continue }
    foreach ($m in $ms) { "{0,-60} {1}" -f $full, $m.ToString() }
}

