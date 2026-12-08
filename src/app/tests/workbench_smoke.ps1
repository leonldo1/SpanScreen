# Workbench UIA smoke test (no admin needed: --no-elevate never installs the service).
# Usage: powershell -ExecutionPolicy Bypass -File tests\workbench_smoke.ps1
# NOTE: keep this file ASCII-only (Windows PowerShell 5.1 reads .ps1 as ANSI).

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$cand = Get-ChildItem (Join-Path $root "dist") -Filter *.exe -File -ErrorAction SilentlyContinue |
        Sort-Object Length -Descending | Select-Object -First 1
if (-not $cand) { Write-Host "ABORT: exe not found under dist"; exit 2 }
$exe = $cand.FullName

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$results = @()
function Check([string]$name, [bool]$ok, [string]$extra = "") {
  $script:results += $ok
  if ($ok) { Write-Host ("PASS " + $name + " " + $extra) }
  else { Write-Host ("FAIL " + $name + " " + $extra) }
}

# Window title is "SpanScreen 跨屏"; build the two CJK chars from code points
# so this .ps1 stays ASCII-only.
$script:WinTitle = "SpanScreen " + [char]0x8DE8 + [char]0x5C4F

function Find-Window([int]$timeoutSec) {
  $deadline = (Get-Date).AddSeconds($timeoutSec)
  while ((Get-Date) -lt $deadline) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
      [System.Windows.Automation.AutomationElement]::NameProperty, $script:WinTitle)
    $el = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
      [System.Windows.Automation.TreeScope]::Children, $cond)
    if ($el) { return $el }
    Start-Sleep -Milliseconds 300
  }
  return $null
}

function By-Id($rootEl, [string]$id) {
  $cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
  return $rootEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Value-Of($el) {
  if (-not $el) { return "" }
  try {
    $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    return $vp.Current.Value
  } catch {
    try { return $el.Current.Name } catch { return "" }
  }
}

# ---- 1. launch ----
# A running instance would swallow the new process (single instance) and make the
# assertions read stale state. Abort unless -Force is given.
$procName = [System.IO.Path]::GetFileNameWithoutExtension($exe)
$existing = @(Get-Process -Name $procName -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    if ($Force) { $existing | ForEach-Object { try { $_.Kill() } catch { } }; Start-Sleep -Milliseconds 800 }
    else {
        Write-Host ("SKIP: {0} instance already running (use -Force to kill it first)" -f $procName)
        exit 0
    }
}

$p = Start-Process -FilePath $exe -ArgumentList "--no-elevate" -PassThru
$win = Find-Window 30
Check "window opens" ($null -ne $win)
if (-not $win) { try { $p.Kill() } catch { }; exit 1 }
Start-Sleep -Milliseconds 900

# ---- 2. automation ids ----
# The top-level window element is not included in Descendants: read its own AutomationId.
$winId = ""
try { $winId = $win.Current.AutomationId } catch { }
Check "WorkbenchWindow id" ($winId -eq "WorkbenchWindow") "id=$winId"

$addr  = By-Id $win "PrimaryAddress"
$pw    = By-Id $win "PrimaryPassword"
$port  = By-Id $win "PrimaryPort"
$start = By-Id $win "StartButton"
$caddr = By-Id $win "ConnectAddress"
$cpw   = By-Id $win "ConnectPassword"

Check "PrimaryAddress present"   ($null -ne $addr)
Check "PrimaryPassword present"  ($null -ne $pw)
Check "PrimaryPort present"      ($null -ne $port)
Check "StartButton present"      ($null -ne $start)
Check "ConnectAddress present"   ($null -ne $caddr)
Check "ConnectPassword present"  ($null -ne $cpw)

$portText = Value-Of $port
Check "port is 5 digits" ($portText -match '^\d{5}$') "port=$portText"

$btnText = ""
if ($start) { try { $btnText = $start.Current.Name } catch { } }
Check "start button labelled" ($btnText.Length -gt 0) "text=$btnText"

# Password reveal toggle: eye button switches to a plain textbox and back.
$eye = By-Id $win "ConnectPasswordEye"
$plain = By-Id $win "ConnectPasswordPlain"
Check "password eye present" ($null -ne $eye)
if ($eye -and $plain) {
    try { $eye.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { }
    Start-Sleep -Milliseconds 500
    Check "plaintext shown" ($plain.Current.IsOffscreen -eq $false)
    $eye2 = By-Id $win "ConnectPasswordEye"
    if ($eye2) { try { $eye2.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { } }
    Start-Sleep -Milliseconds 500
    $plain2 = By-Id $win "ConnectPasswordPlain"
    if ($plain2) {
        # Collapsed elements are not in the UIA tree, so lookup returning null also means hidden.
        $visible = $true
        try { $visible = -not $plain2.Current.IsOffscreen } catch { $visible = $false }
        Check "masked again" (-not $visible)
    } else { Check "masked again" $true }
}

# ---- 3. close -> tray (process stays alive) ----
try { $win.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
Start-Sleep -Milliseconds 1400
$alive = -not $p.HasExited
Check "process alive after close (tray)" $alive

# ---- 4. single instance ----
if ($alive) {
  $p2 = Start-Process -FilePath $exe -ArgumentList "--no-elevate" -PassThru
  $win2 = Find-Window 20
  Check "second launch restores window" ($null -ne $win2)
  if ($p2) {
    try { $p2.WaitForExit(6000) | Out-Null } catch { }
    Check "second process exits" ($p2.HasExited)
  }
  $name = [System.IO.Path]::GetFileNameWithoutExtension($exe)
  $n = @(Get-Process -Name $name -ErrorAction SilentlyContinue).Count
  Check "single exe process" ($n -eq 1) "count=$n"
}

# Graceful quit: disposes the tray icon (a hard Kill leaves a ghost icon in the tray).
try { & $exe --quit | Out-Null } catch { }
try { $p.WaitForExit(4000) | Out-Null } catch { }
try { if (-not $p.HasExited) { $p.Kill() } } catch { }

if ($results -notcontains $false) { Write-Host "WORKBENCH_SMOKE_OK"; exit 0 }
Write-Host "WORKBENCH_SMOKE_FAIL"
exit 1
