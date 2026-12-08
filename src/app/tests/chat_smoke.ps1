# Merged-build chat window smoke test.
# - Reflection: builds NewLanVnc.ChatHub / ChatSession / ChatWindow from the merged exe
#   (reuses the existing probe in the agent project, which only needs an exe path).
# - UIA: checks the chat window opens and its AutomationIds exist.
#
# Usage: powershell -ExecutionPolicy Bypass -File tests\chat_smoke.ps1
# NOTE: ASCII-only (Windows PowerShell 5.1 reads .ps1 as ANSI without BOM).

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$projRoot = Split-Path -Parent (Split-Path -Parent $root)
$probeItem = Get-ChildItem $projRoot -Filter chat_probe.ps1 -Recurse -File -ErrorAction SilentlyContinue |
             Select-Object -First 1
if (-not $probeItem) { Write-Host "SKIP: chat_probe.ps1 not found"; exit 0 }
$probe = $probeItem.FullName

$cand = Get-ChildItem (Join-Path $root "dist") -Filter *.exe -File -ErrorAction SilentlyContinue |
        Sort-Object Length -Descending | Select-Object -First 1
if (-not $cand) { Write-Host "ABORT: exe not found"; exit 2 }
$exe = $cand.FullName

$recv = Join-Path $env:TEMP ("nlv_chat_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $recv | Out-Null
$outLog = Join-Path $recv "probe.out.log"
$errLog = Join-Path $recv "probe.err.log"

$psArgs = @(
    "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass",
    "-File", "`"$probe`"", "-Exe", "`"$exe`"", "-ReceiveDir", "`"$recv`""
)
$p = Start-Process -FilePath "powershell.exe" -ArgumentList $psArgs -PassThru `
    -RedirectStandardOutput $outLog -RedirectStandardError $errLog

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$rootEl = [System.Windows.Automation.AutomationElement]::RootElement

function Find-ById($scope, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $scope.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

$win = $null
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "ChatWindow")
for ($i = 0; $i -lt 60; $i++) {
    $win = $rootEl.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
    if ($null -ne $win) { break }
    if ($p.HasExited) { break }
    Start-Sleep -Milliseconds 500
}

$results = @()
function Check([string]$name, [bool]$ok, [string]$extra = "") {
    $script:results += $ok
    if ($ok) { Write-Host ("PASS " + $name + " " + $extra) }
    else { Write-Host ("FAIL " + $name + " " + $extra) }
}

Check "chat window opens (reflection ok)" ($null -ne $win)
if ($win) {
    Check "ChatInput"      ($null -ne (Find-ById $win "ChatInput"))
    Check "ChatSend"       ($null -ne (Find-ById $win "ChatSend"))
    Check "ChatPickFile"   ($null -ne (Find-ById $win "ChatPickFile"))
    Check "ChatStatusLeft" ($null -ne (Find-ById $win "ChatStatusLeft"))
}

try { if (-not $p.HasExited) { $p.Kill() } } catch { }
if (-not $results.Contains($false)) { Write-Host "CHAT_SMOKE_OK"; exit 0 }
if (Test-Path $errLog) { Get-Content $errLog | Select-Object -Last 10 }
Write-Host "CHAT_SMOKE_FAIL"
exit 1
