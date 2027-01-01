@echo off
rem Builds Images.ThumbnailProvider.dll into the folder given (default: bin\ beside this script).
rem Needs the MSVC x64 tools from Visual Studio 2022 or its Build Tools. The CRT is linked in, so
rem the DLL needs no Visual C++ redistributable.
setlocal
set "SRC=%~dp0"
set "OUT=%~1"
if "%OUT%"=="" set "OUT=%SRC%bin\"
if not "%OUT:~-1%"=="\" set "OUT=%OUT%\"

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" (
  echo build.cmd: error: vswhere.exe not found. Install Visual Studio 2022 Build Tools with the C++ workload.
  exit /b 1
)
set "VS="
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if "%VS%"=="" (
  echo build.cmd: error: no Visual Studio install has the MSVC x64 tools.
  exit /b 1
)

call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1 || exit /b 1
if not exist "%OUT%obj" mkdir "%OUT%obj" || exit /b 1

cl /nologo /std:c++17 /O2 /EHsc /W4 /WX /permissive- /sdl /guard:cf /MT /DUNICODE /D_UNICODE /DNOMINMAX ^
  /Fo"%OUT%obj\\" /c "%SRC%ThumbnailProvider.cpp" || exit /b 1
link /nologo /DLL /OUT:"%OUT%Images.ThumbnailProvider.dll" /DEF:"%SRC%Images.ThumbnailProvider.def" ^
  /IMPLIB:"%OUT%obj\Images.ThumbnailProvider.lib" /INCREMENTAL:NO /OPT:REF /OPT:ICF /DYNAMICBASE /NXCOMPAT /GUARD:CF /CETCOMPAT ^
  "%OUT%obj\ThumbnailProvider.obj" ole32.lib shell32.lib shlwapi.lib advapi32.lib gdi32.lib user32.lib windowscodecs.lib userenv.lib || exit /b 1
endlocal
