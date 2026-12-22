@echo off
chcp 65001 >nul
cd /d "%~dp0"
if not defined NET48_REF set "NET48_REF=%USERPROFILE%\.nuget\packages\microsoft.netframework.referenceassemblies.net48\1.0.3\build\.NETFramework\v4.8"
set "REF=%NET48_REF%"
rem UI-13: 动态扫描本机已安装的 .NET SDK Roslyn csc.dll，不再硬编码单个版本号（如 8.0.427）；未找到自动回退 .NET 4.8 csc.exe。
if not defined DOTNET_CSC (
 for /d %%D in ("%ProgramFiles%\dotnet\sdk\*") do (
  if exist "%%~D\Roslyn\bincore\csc.dll" set "DOTNET_CSC=%%~D\Roslyn\bincore\csc.dll"
 )
)
if not exist dist mkdir dist
if exist "%REF%\mscorlib.dll" if defined DOTNET_CSC if exist "%DOTNET_CSC%" (
 dotnet "%DOTNET_CSC%" /langversion:5 /out:"dist\SpanScreen.exe" ^
  /reference:"%REF%\mscorlib.dll" /reference:"%REF%\System.dll" ^
  /reference:"%REF%\System.Core.dll" /reference:"%REF%\System.Windows.Forms.dll" ^
  /reference:"%REF%\System.Drawing.dll" ^
  /reference:"%REF%\WindowsBase.dll" /reference:"%REF%\PresentationCore.dll" ^
  /reference:"%REF%\PresentationFramework.dll" /reference:"%REF%\System.Xaml.dll" ^
  /reference:"%REF%\System.Security.dll" ^
  /reference:"%REF%\UIAutomationClient.dll" /reference:"%REF%\UIAutomationTypes.dll" ^
  /reference:"%REF%\System.IO.Compression.dll" /reference:"%REF%\System.IO.Compression.FileSystem.dll" ^
  @build.rsp
 if errorlevel 1 exit /b 1
 goto :done
)
set "FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" echo [ERROR] csc.exe and Roslyn not found & exit /b 1
"%FW%\csc.exe" /langversion:5 /out:"dist\SpanScreen.exe" ^
 /reference:"%FW%\mscorlib.dll" /reference:"%FW%\System.dll" ^
 /reference:"%FW%\System.Core.dll" /reference:"%FW%\System.Windows.Forms.dll" ^
 /reference:"%FW%\System.Drawing.dll" ^
 /reference:"%FW%\WPF\WindowsBase.dll" /reference:"%FW%\WPF\PresentationCore.dll" ^
 /reference:"%FW%\WPF\PresentationFramework.dll" /reference:"%FW%\System.Xaml.dll" ^
 /reference:"%FW%\System.Security.dll" ^
 /reference:"%FW%\WPF\UIAutomationClient.dll" /reference:"%FW%\WPF\UIAutomationTypes.dll" ^
 /reference:"%FW%\System.IO.Compression.dll" /reference:"%FW%\System.IO.Compression.FileSystem.dll" ^
 @build.rsp
if errorlevel 1 exit /b 1
:done
if exist "更新说明.txt" copy /y "更新说明.txt" "dist\更新说明.txt" >nul
echo BUILD_OK
