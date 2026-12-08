# Merged-build clipboard-invite smoke test.
# Flow: start workbench (--no-elevate) -> put a newlanvnc:// URI on the clipboard ->
#       workbench fills ConnectAddress and asks for confirmation -> dismiss with "No".
# We assert the address field got filled, which is the merged-build behaviour
# (the old control window showed a dedicated dialog; the merged workbench fills the
#  connect card and asks before connecting).
#
# Usage: powershell -ExecutionPolicy Bypass -File tests\invite_smoke.ps1
# NOTE: ASCII-only (Windows PowerShell 5.1 reads .ps1 as ANSI without BOM).

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$cand = Get-ChildItem (Join-Path $root "dist") -Filter *.exe -File -ErrorAction SilentlyContinue |
        Sort-Object Length -Descending | Select-Object -First 1
if (-not $cand) { Write-Host "ABORT: exe not found"; exit 2 }
$exe = $cand.FullName

# Clipboard access needs an interactive desktop (non-interactive/service sessions fail).
$clipAvailable = $false
try {
    Set-Clipboard -Value "nlv-clip-probe"
    $clipAvailable = ((Get-Clipboard) -eq "nlv-clip-probe")
} catch { $clipAvailable = $false }
if (-not $clipAvailable) {
    Write-Host "SKIP: clipboard unavailable in this session (needs an interactive desktop)"
    exit 0
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$rootEl = [System.Windows.Automation.AutomationElement]::RootElement
$winTitle = "SpanScreen " + [char]0x8DE8 + [char]0x5C4F

function Find-Window([string]$name, [int]$timeoutSec) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    while ((Get-Date) -lt $deadline) {
        $cond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)
        $el = $rootEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
        if ($el) { return $el }
        Start-Sleep -Milliseconds 400
    }
    return $null
}

function By-Id($scope, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $scope.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Value-Of($el) {
    if (-not $el) { return "" }
    try {
        $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        return $vp.Current.Value
    } catch { return "" }
}

$results = @()
function Check([string]$name, [bool]$ok, [string]$extra = "") {
    $script:results += $ok
    if ($ok) { Write-Host ("PASS " + $name + " " + $extra) }
    else { Write-Host ("FAIL " + $name + " " + $extra) }
}

$p = Start-Process -FilePath $exe -ArgumentList "--no-elevate" -PassThru
$win = Find-Window $winTitle 30
Check "workbench window" ($null -ne $win)
if (-not $win) { try { $p.Kill() } catch { }; exit 1 }
Start-Sleep -Milliseconds 1000

# Put an invite URI on the clipboard (never a real peer: port 1).
$pw = [Guid]::NewGuid().ToString("N").Substring(0, 8)
$uri = "spanscreen://connect?addr=127.0.0.1%3A1&pw=" + [Uri]::EscapeDataString($pw) + "&exp=test"
# The app polls the clipboard, so Set-Clipboard can transiently fail with "clipboard busy".
$clipOk = $false
for ($i = 0; $i -lt 12; $i++) {
    try { Set-Clipboard -Value $uri; $clipOk = $true; break }
    catch { Start-Sleep -Milliseconds 250 }
}
Check "clipboard set" $clipOk

# Wait for the workbench to pick it up and fill ConnectAddress.
$addrEl = By-Id $win "ConnectAddress"
$filled = $false
for ($i = 0; $i -lt 24; $i++) {
    $v = Value-Of $addrEl
    if ($v -match '^127\.0\.0\.1:1$') { $filled = $true; break }
    Start-Sleep -Milliseconds 500
}
Check "connect address filled from clipboard" $filled ("value=" + (Value-Of $addrEl))

# Dismiss the confirmation message box (Win32 dialog class #32770): click "No" (AutomationId 7).
$dlgCond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::ClassNameProperty, "#32770")
$dlg = $rootEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $dlgCond)
if ($dlg) {
    $noCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "7")
    $no = $dlg.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $noCond)
    if ($no) {
        try { $no.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { }
    }
    Write-Host "INFO: confirmation dialog shown and dismissed"
} else {
    Write-Host "INFO: confirmation dialog not observed (auto-detect may be disabled)"
}

try { & $exe --quit | Out-Null } catch { }
try { $p.WaitForExit(4000) | Out-Null } catch { }
try { if (-not $p.HasExited) { $p.Kill() } } catch { }

if ($results -notcontains $false) { Write-Host "INVITE_SMOKE_OK"; exit 0 }
Write-Host "INVITE_SMOKE_FAIL"
exit 1
