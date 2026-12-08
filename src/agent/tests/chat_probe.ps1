param(
    [Parameter(Mandatory=$true)][string]$Exe,
    [Parameter(Mandatory=$true)][string]$ReceiveDir
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Xaml
Add-Type -AssemblyName System.Drawing

$asm = [System.Reflection.Assembly]::LoadFrom($Exe)
$bf = [System.Reflection.BindingFlags]"Instance,Public,NonPublic"
$hubT = $asm.GetType("NewLanVnc.ChatHub", $true)
$sessT = $asm.GetType("NewLanVnc.ChatSession", $true)
$winT = $asm.GetType("NewLanVnc.ChatWindow", $true)

$hub = $hubT.GetConstructor($bf, $null, @([string]), $null).Invoke(@($ReceiveDir))
$ms = New-Object System.IO.MemoryStream
$sess = $sessT.GetConstructor($bf, $null, @($hubT, [System.IO.Stream]), $null).Invoke(@($hub, [System.IO.Stream]$ms))
$win = $winT.GetConstructor($bf, $null, @($hubT, $sessT, [string], [string]), $null).Invoke(@($hub, $sess, "测试控制端", $ReceiveDir))

# 直接触发 ChatHub 的事件字段（等价于对方发来一张图），避免依赖 UiDispatcher 的投递。

$win.Show()

# 造一张真实 PNG，模拟“对方发来图片”的完整卡片链路。
$img = Join-Path $ReceiveDir "photo.png"
$bmp = New-Object System.Drawing.Bitmap 8, 8
$bmp.Save($img, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
$hubT.GetField("ReceiveBegin", $bf).GetValue($hub).Invoke(7, "photo.png", [long]1234)
$hubT.GetField("ReceiveProgress", $bf).GetValue($hub).Invoke(7, "photo.png", 60)
$hubT.GetField("ReceiveDone", $bf).GetValue($hub).Invoke(7, "photo.png", $img)

# 8 秒后模拟对方断开：驱动脚本此时已完成气泡/卡片检查，开始验证断开态。
# 计时器放在 C# 里，避免 PowerShell 事件脚本块在 Dispatcher.Run 期间重入 runspace。
Add-Type -ReferencedAssemblies @("System.dll", [System.Windows.Threading.Dispatcher].Assembly.Location) -TypeDefinition @"
using System;
using System.Windows.Threading;
public static class ChatProbe {
    public static void Later(Dispatcher d, int ms, Action a) {
        DispatcherTimer t = new DispatcherTimer(DispatcherPriority.Normal, d);
        t.Interval = TimeSpan.FromMilliseconds(ms);
        t.Tick += delegate(object s, EventArgs e) { t.Stop(); try { a(); } catch (Exception) { } };
        t.Start();
    }
}
"@
$offline = $hubT.GetField("PeerClosed", $bf).GetValue($hub)
[ChatProbe]::Later($win.Dispatcher, 8000, [Action]$offline)

[System.Windows.Threading.Dispatcher]::Run()
