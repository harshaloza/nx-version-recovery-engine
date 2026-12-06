# Runs an NX journal in batch (run_journal.exe) for ONE NX version, in an isolated
# process with a clean environment: every inherited UGII_* variable and every other
# NX's folders on PATH are removed, so NX 10 and NX 12 never see each other's settings.
# Writes stdout/stderr and a run record next to the journal output. Never touches
# the NX installation folders.
param(
    [Parameter(Mandatory)][ValidateSet('10','12')][string]$Nx,
    [Parameter(Mandatory)][string]$Journal,
    [Parameter(Mandatory)][string]$LogDir,
    [string[]]$JournalArgs = @(),
    [int]$TimeoutSec = 900
)
$ErrorActionPreference = 'Stop'

$base = if ($Nx -eq '10') { 'C:\Program Files\Siemens\NX 10.0' } else { 'C:\Program Files\Siemens\NX 12.0' }
$bin  = if ($Nx -eq '10') { Join-Path $base 'UGII' } else { Join-Path $base 'NXBIN' }
$exe  = Join-Path $bin 'run_journal.exe'
if (-not (Test-Path $exe)) { throw "run_journal.exe not found for NX $Nx at $exe" }

New-Item -ItemType Directory -Force $LogDir | Out-Null
$userDir = Join-Path $LogDir "ugii_user_nx$Nx"          # empty, isolated user dir
New-Item -ItemType Directory -Force $userDir | Out-Null

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$quoted = @("`"$Journal`"")
if ($JournalArgs.Count) { $quoted += '-args'; $quoted += ($JournalArgs | ForEach-Object { "`"$_`"" }) }
$psi.Arguments = $quoted -join ' '
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.WorkingDirectory = $LogDir

# Clean environment: drop every NX variable, then set only this version's.
$envs = $psi.EnvironmentVariables
foreach ($k in @($envs.Keys)) { if ($k -match '^(UGII_|UGS_|NX_|UGOPEN)') { $envs.Remove($k) } }
$envs['UGII_BASE_DIR'] = $base
$envs['UGII_ROOT_DIR'] = (Join-Path $base 'UGII') + '\'
$envs['UGII_USER_DIR'] = $userDir
$envs['UGII_LANG']     = 'english'
$tmpDir = Join-Path $LogDir "ugii_tmp_nx$Nx"             # NX syslog + temp files land here
New-Item -ItemType Directory -Force $tmpDir | Out-Null
$envs['UGII_TMP_DIR']  = $tmpDir
$envs['TMP'] = $tmpDir; $envs['TEMP'] = $tmpDir
$cleanPath = ($envs['PATH'] -split ';' | Where-Object { $_ -and $_ -notmatch '\\Siemens\\NX ' }) -join ';'
$envs['PATH'] = "$bin;$(Join-Path $base 'UGII');$cleanPath"

$tag   = "nx$Nx-" + [IO.Path]::GetFileNameWithoutExtension($Journal)
$start = Get-Date
$p = [System.Diagnostics.Process]::Start($psi)
$outTask = $p.StandardOutput.ReadToEndAsync()
$errTask = $p.StandardError.ReadToEndAsync()
$finished = $p.WaitForExit($TimeoutSec * 1000)
if (-not $finished) { $p.Kill(); $p.WaitForExit() }
$elapsed = [math]::Round(((Get-Date) - $start).TotalSeconds, 1)

Set-Content -Encoding utf8 (Join-Path $LogDir "$tag.stdout.log") $outTask.Result
Set-Content -Encoding utf8 (Join-Path $LogDir "$tag.stderr.log") $errTask.Result
$record = [ordered]@{
    nx = $Nx; exe = $exe; journal = $Journal; args = $JournalArgs
    started = $start.ToString('o'); seconds = $elapsed
    timedOut = -not $finished; exitCode = $p.ExitCode
    UGII_BASE_DIR = $envs['UGII_BASE_DIR']; UGII_ROOT_DIR = $envs['UGII_ROOT_DIR']; UGII_USER_DIR = $userDir
}
$record | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $LogDir "$tag.run.json")
"[$tag] exit=$($p.ExitCode) timedOut=$(-not $finished) ${elapsed}s"
