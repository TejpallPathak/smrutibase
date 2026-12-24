@echo off
rem Compiles the SQLite amalgamation (tools\get-sqlite.mjs) into a static library with MSVC, to link SQLite into a
rem Native AOT program on Windows: dotnet publish ... -p:SqliteStaticLib=<the .lib this writes>. The program is then one
rem file, with no e_sqlite3.dll beside it. The compile options come from tools\sqlite\options.txt, as in
rem build-static.sh. /Zl leaves the choice of C runtime to the Native AOT link; /Gy and /Gw let the linker drop the
rem functions and data the program never calls. tools\sqlite\cipher-stubs.c is linked in too (see that file).
rem Visual Studio (or its Build Tools) with the C++ workload is found with vswhere.
rem Usage: tools\sqlite\build-static.cmd <dir with sqlite3.c and sqlite3.h> <output .lib> <x64 or arm64>
setlocal EnableDelayedExpansion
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

rem One /D flag per non-empty line of options.txt.
set "DEFINES="
for /f "usebackq tokens=* delims=" %%o in ("%HERE%options.txt") do set "DEFINES=!DEFINES! /D%%o"

for %%f in ("%OUT%") do set "OUTDIR=%%~dpf"
if not exist "%OUTDIR%" mkdir "%OUTDIR%"
set "FLAGS=/nologo /c /O2 /Zl /Gy /Gw /W0 /DNDEBUG"
cl %FLAGS% %DEFINES% /Fo"%OUT%.sqlite3.obj" "%SRC%\sqlite3.c" || exit /b 1
cl %FLAGS% /I"%SRC%" /Fo"%OUT%.cipher-stubs.obj" "%HERE%cipher-stubs.c" || exit /b 1
if exist "%OUT%" del "%OUT%"
lib /nologo /OUT:"%OUT%" "%OUT%.sqlite3.obj" "%OUT%.cipher-stubs.obj" || exit /b 1
del "%OUT%.sqlite3.obj" "%OUT%.cipher-stubs.obj"
for /f "tokens=3" %%v in ('findstr /b /c:"#define SQLITE_VERSION " "%SRC%\sqlite3.h"') do set "VERSION=%%~v"
echo SQLite %VERSION% -^> %OUT% ^(MSVC %VCToolsVersion%, %VCARGS%^)
exit /b 0

:novswhere
echo vswhere not found: %VSWHERE% 1>&2
exit /b 1
:novs
echo No Visual Studio with %COMPONENT% found 1>&2
exit /b 1
