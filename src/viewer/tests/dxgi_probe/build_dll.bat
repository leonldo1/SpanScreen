@echo off
call "D:\BuildTools\VS2022\VC\Auxiliary\Build\vcvars64.bat" >nul
cl /nologo /EHsc /std:c++17 /O2 /MT /utf-8 /LD NlvDxgiCapture.cpp /link dxgi.lib d3d11.lib windowscodecs.lib mfplat.lib mfuuid.lib ole32.lib oleaut32.lib uuid.lib gdi32.lib user32.lib strmiids.lib winmm.lib /OUT:NlvDxgiCapture.dll

