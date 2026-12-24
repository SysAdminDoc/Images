@echo off
rem Rebuilds ..\ImagesInvertTest.8bf. Needs the MSVC x64 tools (VS 2022 Build Tools) and Python.
setlocal
cd /d "%~dp0"
call "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
py -3 make_pipl.py pipl.bin || exit /b 1
rc /nologo /fo invert.res invert.rc || exit /b 1
cl /nologo /O2 /LD /GS- invert.c invert.res /Fe:..\ImagesInvertTest.8bf /link /NOLOGO /INCREMENTAL:NO /NOENTRY /NODEFAULTLIB /DYNAMICBASE /NXCOMPAT || exit /b 1
del /q invert.obj invert.res pipl.bin ..\ImagesInvertTest.exp ..\ImagesInvertTest.lib 2>nul
endlocal
