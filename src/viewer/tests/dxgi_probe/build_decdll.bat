@echo off
call "D:\BuildTools\VS2022\VC\Auxiliary\Build\vcvars64.bat" >nul
cl /nologo /EHsc /std:c++17 /O2 /MT /utf-8 /LD NlvH264Decoder.cpp /link mfplat.lib mfuuid.lib ole32.lib /OUT:NlvH264Decoder.dll
