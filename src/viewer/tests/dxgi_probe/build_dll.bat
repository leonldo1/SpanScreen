@echo off
if defined VS_VCVARS (
    call "%VS_VCVARS%" >nul
) else if not defined VSCMD_VER (
    for %%P in (
        "%ProgramFiles%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat"
        "%ProgramFiles%\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvars64.bat"
    ) do (
        if exist %%P (
            call %%P >nul
            goto :compile
        )
    )
)
:compile
cl /nologo /EHsc /std:c++17 /O2 /MT /utf-8 /LD NlvDxgiCapture.cpp /link dxgi.lib d3d11.lib windowscodecs.lib mfplat.lib mfuuid.lib ole32.lib oleaut32.lib uuid.lib gdi32.lib user32.lib strmiids.lib winmm.lib /OUT:NlvDxgiCapture.dll
