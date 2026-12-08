# Extension-consent pill smoke test (ASCII-only).
# Flow: default = not allowed -> click pill -> confirm dialog (Yes/No + "don't ask again")
#       -> Yes -> AllowExtend becomes 1 -> click pill again -> back to 0.
#
# Usage: powershell -ExecutionPolicy Bypass -File tests\ext_consent_smoke.ps1 [-Force]

param([string]$Exe = "", [switch]$Force)

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
if ([string]::IsNullOrWhiteSpace($Exe)) {
    $cand = Get-ChildItem (Join-Path $root "dist") -Filter *.exe -File -ErrorAction SilentlyContinue |
            Sort-Object Length -Descending | Select-Object -First 1
    if ($cand) { $Exe = $cand.FullName }
}
if (-not (Test-Path $Exe)) { Write-Host "ABORT: exe not found"; exit 2 }

$procName = [System.IO.Path]::GetFileNameWithoutExtension($Exe)
$existing = @(Get-Process -Name $procName -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    if ($Force) { $existing | ForEach-Object { try { $_.Kill() } catch { } }; Start-Sleep -Milliseconds 800 }
    else { Write-Host "SKIP: instance already running (use -Force)"; exit 0 }
}

# Reset consent + "don't ask" so the dialog path is exercised.
$regPath = "HKCU:\Software\NewLanVNC\Display"
try {
    if (-not (Test-Path $regPath)) { New-Item -Path $regPath -Force | Out-Null }
    New-ItemProperty -Path $regPath -Name AllowExtend -Value 0 -PropertyType DWord -Force | Out-Null
} catch { }
$ini = Join-Path $env:APPDATA "NewLanVNC\viewer.ini"
if (Test-Path $ini) {
    $lines = Get-Content $ini | Where-Object { $_ -notmatch '^extskipask=' }
    Set-Content -Path $ini -Value $lines -Encoding UTF8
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
function AllowValue {
    try { return [int](Get-ItemProperty -Path $regPath -Name AllowExtend -ErrorAction Stop).AllowExtend }
    catch { return -1 }
}
function Invoke-El($el) {
    if ($el) { try { $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { } }
}

$results = @()
function Check([string]$name, [bool]$ok, [string]$extra = "") {
    $script:results += $ok
    if ($ok) { Write-Host ("PASS " + $name + " " + $extra) }
    else { Write-Host ("FAIL " + $name + " " + $extra) }
}

$p = Start-Process -FilePath $Exe -ArgumentList "--no-elevate" -PassThru
$win = Find-Window $winTitle 30
Check "workbench window" ($null -ne $win)
if (-not $win) { exit 1 }
Start-Sleep -Milliseconds 900

Check "default not allowed" ((AllowValue) -eq 0) ("AllowExtend=" + (AllowValue))

$pill = By-Id $win "ExtPill"
Check "extension pill present" ($null -ne $pill)

# First click -> confirm dialog.
Invoke-El $pill
$yes = $null
for ($i = 0; $i -lt 20; $i++) {
    $yes = By-Id $rootEl "ExtYes"
    if ($yes) { break }
    Start-Sleep -Milliseconds 300
}
Check "confirm dialog shown" ($null -ne $yes)
Check "dont-ask checkbox shown" ($null -ne (By-Id $rootEl "ExtDontAsk"))

Start-Sleep -Milliseconds 300
Invoke-El $yes
# Wait for the modal dialog to actually close before reading state.
for ($i = 0; $i -lt 20; $i++) {
    if (-not (By-Id $rootEl "ExtYes")) { break }
    Start-Sleep -Milliseconds 250
}
Start-Sleep -Milliseconds 600
Check "allowed after Yes" ((AllowValue) -eq 1) ("AllowExtend=" + (AllowValue))

# Second click -> revoke without dialog.
$pill2 = By-Id $win "ExtPill"
Invoke-El $pill2
Start-Sleep -Milliseconds 1200
Check "revoked on second click" ((AllowValue) -eq 0) ("AllowExtend=" + (AllowValue))

try { & $Exe --quit | Out-Null } catch { }
try { $p.WaitForExit(4000) | Out-Null } catch { }
try { if (-not $p.HasExited) { $p.Kill() } } catch { }

if ($results -notcontains $false) { Write-Host "EXT_CONSENT_SMOKE_OK"; exit 0 }
Write-Host "EXT_CONSENT_SMOKE_FAIL"
exit 1
