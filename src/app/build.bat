@echo off
chcp 65001 >nul
cd /d "%~dp0"
if not defined NET48_REF set "NET48_REF=%USERPROFILE%\.nuget\packages\microsoft.netframework.referenceassemblies.net48\1.0.3\build\.NETFramework\v4.8"
set "REF=%NET48_REF%"
if not exist "%REF%\mscorlib.dll" echo [ERROR] net48 ref assemblies missing & exit /b 1
if not defined DOTNET_CSC set "DOTNET_CSC=C:\Program Files\dotnet\sdk\8.0.427\Roslyn\bincore\csc.dll"
if not exist "%DOTNET_CSC%" echo [ERROR] csc.dll not found; set DOTNET_CSC & exit /b 1
if not exist dist mkdir dist
dotnet "%DOTNET_CSC%" @build.rsp ^
 /out:"dist\SpanScreen.exe" ^
 /reference:"%REF%\mscorlib.dll" /reference:"%REF%\System.dll" ^
 /reference:"%REF%\System.Core.dll" /reference:"%REF%\System.Windows.Forms.dll" ^
 /reference:"%REF%\System.Drawing.dll" ^
 /reference:"%REF%\WindowsBase.dll" /reference:"%REF%\PresentationCore.dll" ^
 /reference:"%REF%\PresentationFramework.dll" /reference:"%REF%\System.Xaml.dll" ^
 /reference:"%REF%\System.Security.dll" ^
 /reference:"%REF%\System.IO.Compression.dll" /reference:"%REF%\System.IO.Compression.FileSystem.dll"
if errorlevel 1 exit /b 1
if exist "更新说明.txt" copy /y "更新说明.txt" "dist\更新说明.txt" >nul
echo BUILD_OK
