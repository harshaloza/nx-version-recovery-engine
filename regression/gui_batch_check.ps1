# Phase 6 GUI check: drives a batch through the desktop app's Batch tab with UI Automation and reads the result back.
# Usage: powershell -NoProfile -File gui_batch_check.ps1 <exe> <list.tsv> [timeoutSec]
param([string]$Exe, [string]$List, [int]$TimeoutSec = 300)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]

function Find-Id($root, $id) {
    $c = New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id)
    $e = $root.FindFirst($TS::Descendants, $c); if (-not $e) { throw "element '$id' not found" }; $e
}
function Find-Name($root, $name, $type) {
    $c = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)),
        (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
    $e = $root.FindFirst($TS::Descendants, $c); if (-not $e) { throw "$name not found" }; $e
}

$p = Start-Process $Exe -PassThru
try {
    $deadline = (Get-Date).AddSeconds(30)
    while ($p.MainWindowHandle -eq 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300; $p.Refresh() }
    if ($p.MainWindowHandle -eq 0) { throw "window did not open" }
    $win = $AE::FromHandle($p.MainWindowHandle)

    $tab = Find-Name $win 'Batch' ([System.Windows.Automation.ControlType]::TabItem)
    $tab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 500
    (Find-Id $win 'BatchInputBox').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($List)
    $force = (Find-Id $win 'BatchForceBox').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($force.Current.ToggleState -ne 'On') { $force.Toggle() }

    $run = Find-Id $win 'RunBatchButton'
    $deadline = (Get-Date).AddSeconds(30)
    while (-not $run.Current.IsEnabled -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }   # environment detection
    if (-not $run.Current.IsEnabled) { throw "Run batch stayed disabled (environment not ready?)" }
    $t0 = Get-Date
    $run.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    "clicked Run batch"

    $verdict = Find-Id $win 'VerdictText'
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    do { Start-Sleep -Seconds 2; $v = $verdict.Current.Name } while ($v -notmatch '^Batch (finished|cancelled)|could not run' -and (Get-Date) -lt $deadline)
    "verdict banner: $v  ({0:N0} s)" -f ((Get-Date) - $t0).TotalSeconds
    "batch state:    " + (Find-Id $win 'BatchStateText').Current.Name

    $grid = (Find-Id $win 'BatchGrid').GetCurrentPattern([System.Windows.Automation.GridPattern]::Pattern)
    for ($r = 0; $r -lt $grid.Current.RowCount; $r++) {
        $cells = 0..($grid.Current.ColumnCount - 1) | ForEach-Object {
            $item = $grid.GetItem($r, $_)
            $txt = $item.FindFirst($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
            if ($txt) { $txt.Current.Name } else { $item.Current.Name }
        }
        "row: " + ($cells -join ' | ')
    }
}
finally {
    if (-not $p.HasExited) { [void]$p.CloseMainWindow(); Start-Sleep 2; if (-not $p.HasExited) { $p.Kill() } }
}
