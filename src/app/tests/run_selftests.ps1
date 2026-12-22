# Merged build self-tests: run each CLI check, fail if any exits non-zero.
# Usage: powershell -ExecutionPolicy Bypass -File tests\run_selftests.ps1 [-Exe <path>]
# NOTE: keep this file ASCII-only (Windows PowerShell 5.1 reads .ps1 as ANSI).

param([string]$Exe = "")

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
if ([string]::IsNullOrWhiteSpace($Exe)) {
    $cand = Get-ChildItem (Join-Path $root "dist") -Filter *.exe -File -ErrorAction SilentlyContinue |
            Sort-Object Length -Descending | Select-Object -First 1
    if ($cand) { $Exe = $cand.FullName }
}
if ([string]::IsNullOrWhiteSpace($Exe) -or -not (Test-Path $Exe)) {
    Write-Host "ABORT: exe not found under dist"
    exit 2
}

$tests = @(
  "--tightselftest",
  "--cliptest",
  "--vddselftest",
  "--hostengine-test",
  "--selftest",
  "--h264selftest",
  "--iconcheck",
  "--uicheck",
  "--wbcheck",
  "--viewercheck",
  "--invitecheck",
  "--assistcheck",
  "--collab-selftest",
  "--appshare-selftest",
  "--audio-selftest"
)

$fail = 0
foreach ($t in $tests) {
  $p = Start-Process -FilePath $Exe -ArgumentList $t -Wait -PassThru -WindowStyle Hidden
  if ($p.ExitCode -eq 0) { Write-Host ("PASS {0}" -f $t) }
  else { Write-Host ("FAIL {0} exit={1}" -f $t, $p.ExitCode); $fail++ }
}

if ($fail -eq 0) { Write-Host "SELFTESTS_OK ($($tests.Count))"; exit 0 }
Write-Host "SELFTESTS_FAIL ($fail)"
exit 1
