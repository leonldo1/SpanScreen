# Capture the workbench window to a PNG for visual verification (ASCII-only).
# Uses PrintWindow(PW_RENDERFULLCONTENT) so the capture works even if the window is
# behind other apps; falls back to a screen copy when PrintWindow yields nothing.
# Usage: powershell -ExecutionPolicy Bypass -File tests\capture_workbench.ps1 [-Out <png>]

param([string]$Out = "")

$ErrorActionPreference = "Continue"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$cand = Get-ChildItem (Join-Path $root "dist") -Filter *.exe -File -ErrorAction SilentlyContinue |
        Sort-Object Length -Descending | Select-Object -First 1
if (-not $cand) { Write-Host "ABORT: exe not found"; exit 2 }
$exe = $cand.FullName
if ([string]::IsNullOrWhiteSpace($Out)) { $Out = Join-Path $env:TEMP "nlv_workbench.png" }

$procName = [System.IO.Path]::GetFileNameWithoutExtension($exe)
Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object {
    try { & $exe --quit | Out-Null } catch { }
}
Start-Sleep -Milliseconds 1200
Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object { try { $_.Kill() } catch { } }
Start-Sleep -Milliseconds 400

$p = Start-Process -FilePath $exe -ArgumentList "--no-elevate" -PassThru
Start-Sleep -Seconds 4

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class W32Cap {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

$h = [IntPtr]::Zero
for ($i = 0; $i -lt 25; $i++) {
    $proc = Get-Process -Id $p.Id -ErrorAction SilentlyContinue
    if (-not $proc) { break }
    $proc.Refresh()
    if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
    Start-Sleep -Milliseconds 400
}
if ($h -eq [IntPtr]::Zero) { Write-Host "FAIL: no main window handle"; exit 1 }

[W32Cap]::ShowWindow($h, 9) | Out-Null      # SW_RESTORE
[W32Cap]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 800

$r = New-Object W32Cap+RECT
[W32Cap]::GetWindowRect($h, [ref]$r) | Out-Null
$w = $r.Right - $r.Left
$hh = $r.Bottom - $r.Top
$bmp = New-Object System.Drawing.Bitmap $w, $hh
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [W32Cap]::PrintWindow($h, $hdc, 2)   # PW_RENDERFULLCONTENT
$g.ReleaseHdc($hdc)
if (-not $ok) {
    Write-Host "INFO: PrintWindow failed, falling back to screen copy"
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size $w, $hh))
}
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()

try { & $exe --quit | Out-Null } catch { }
try { $p.WaitForExit(4000) | Out-Null } catch { }
try { if (-not $p.HasExited) { $p.Kill() } } catch { }
Write-Host ("SAVED " + $Out + " " + $w + "x" + $hh + " printwindow=" + $ok)
