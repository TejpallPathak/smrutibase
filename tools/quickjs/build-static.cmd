@echo off
rem Compiles the QuickJS-ng amalgamation (tools\get-quickjs.mjs, through tools\quickjs\engine.c, which adds the helpers
rem that need the engine's internals) and tools\quickjs\glue.c into one static library
rem with MSVC, to link the JavaScript engine into Native AOT programs (src\SmrutiBase.Jsvm\build\SmrutiBase.Jsvm.targets).
rem The flags follow QuickJS-ng's own CMake build for MSVC (C11 with its atomics, QUICKJS_NG_BUILD). /Zl leaves the
rem choice of C runtime to the Native AOT link. Its C library part (quickjs-libc) is left out.
rem Visual Studio (or its Build Tools) with the C++ workload is found with vswhere.
rem Usage: tools\quickjs\build-static.cmd <dir with quickjs-amalgam.c and quickjs.h> <output .lib> <x64 or arm64>
setlocal
set "SRC=%~1"
set "OUT=%~2"
set "TARGET=%~3"
set "HERE=%~dp0"
if "%TARGET%"=="" (echo usage: build-static.cmd ^<src dir^> ^<out .lib^> ^<x64^|arm64^> 1>&2 & exit /b 2)

set "HOST=x64"
if /i "%PROCESSOR_ARCHITECTURE%"=="ARM64" set "HOST=arm64"
if /i "%PROCESSOR_ARCHITEW6432%"=="ARM64" set "HOST=arm64"
if "%HOST%"=="%TARGET%" (set "VCARGS=%TARGET%") else (set "VCARGS=%HOST%_%TARGET%")
set "COMPONENT=Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
if "%TARGET%"=="arm64" set "COMPONENT=Microsoft.VisualStudio.Component.VC.Tools.ARM64"

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" goto novswhere
set "VS="
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires %COMPONENT% -property installationPath`) do set "VS=%%i"
if "%VS%"=="" goto novs
rem vcvarsall runs vswhere by name.
for %%d in ("%VSWHERE%") do set "PATH=%PATH%;%%~dpd"
call "%VS%\VC\Auxiliary\Build\vcvarsall.bat" %VCARGS% >nul || exit /b 1

for %%f in ("%OUT%") do set "OUTDIR=%%~dpf"
if not exist "%OUTDIR%" mkdir "%OUTDIR%"
set "FLAGS=/nologo /c /O2 /Zl /std:c11 /experimental:c11atomics /W0 /DNDEBUG /DQUICKJS_NG_BUILD"
cl %FLAGS% /I"%SRC%" /Fo"%OUT%.quickjs.obj" "%HERE%engine.c" || exit /b 1
cl %FLAGS% /I"%SRC%" /Fo"%OUT%.glue.obj" "%HERE%glue.c" || exit /b 1
if exist "%OUT%" del "%OUT%"
lib /nologo /OUT:"%OUT%" "%OUT%.quickjs.obj" "%OUT%.glue.obj" || exit /b 1
del "%OUT%.quickjs.obj" "%OUT%.glue.obj"
for /f "tokens=3" %%v in ('findstr /b /c:"#define QJS_VERSION_MAJOR" "%SRC%\quickjs.h"') do set "MAJOR=%%v"
for /f "tokens=3" %%v in ('findstr /b /c:"#define QJS_VERSION_MINOR" "%SRC%\quickjs.h"') do set "MINOR=%%v"
for /f "tokens=3" %%v in ('findstr /b /c:"#define QJS_VERSION_PATCH" "%SRC%\quickjs.h"') do set "PATCH=%%v"
echo QuickJS-ng %MAJOR%.%MINOR%.%PATCH% -^> %OUT% ^(MSVC %VCToolsVersion%, %VCARGS%^)
exit /b 0

:novswhere
echo vswhere not found: %VSWHERE% 1>&2
exit /b 1
:novs
echo No Visual Studio with %COMPONENT% found 1>&2
exit /b 1
