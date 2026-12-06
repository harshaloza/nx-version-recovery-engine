# Reflects over an NX install's NXOpen.UF.dll / NXOpen.dll and prints the signatures
# of the calls the Phase 1 journals depend on. Loads metadata only; never starts NX.
param([Parameter(Mandatory)][string]$ManagedDir)

foreach ($n in 'NXOpen.Utilities','NXOpen','NXOpen.UF') {
    [void][Reflection.Assembly]::LoadFrom((Join-Path $ManagedDir "$n.dll"))
}
$want = [ordered]@{
    'NXOpen.UF.UFPs'   = 'ImportData','ExportLinkedData','ExportData','AskKernelVersion'
    'NXOpen.UF.UFPart' = 'New','Open','Save','Close','AskUnits'
    'NXOpen.UF.UFModl' = 'CreateBlock1','CreateCyl1','AskMassProps3d','AskBoundingBox'
    'NXOpen.UF.UFObj'  = 'CycleObjsInPart','AskTypeAndSubtype'
}
$asms = [AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -like 'NXOpen*' }
foreach ($tn in $want.Keys) {
    $t = $asms | ForEach-Object { $_.GetType($tn) } | Where-Object { $_ } | Select-Object -First 1
    if (-not $t) { "$tn : TYPE MISSING"; continue }
    foreach ($m in $want[$tn]) {
        $ms = $t.GetMethods() | Where-Object Name -eq $m
        if (-not $ms) { "{0}.{1} : MISSING" -f $t.Name, $m; continue }
        foreach ($x in $ms) {
            "{0}.{1}({2})" -f $t.Name, $m, (($x.GetParameters() | ForEach-Object { "$($_.ParameterType.Name) $($_.Name)" }) -join ', ')
        }
    }
}
$nx = $asms | Where-Object { $_.GetName().Name -eq 'NXOpen' }
'NXOpen.Part.Bodies : ' + [bool]($nx.GetType('NXOpen.Part').GetProperty('Bodies'))
