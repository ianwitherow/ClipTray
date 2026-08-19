@echo off
REM Builds a single-file installer in dist\. Needs Inno Setup 6 for the last step.
setlocal
cd /d "%~dp0\.."

echo === Publishing self-contained build (no .NET runtime needed on the target PC) ===
dotnet publish ClipTray.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:DebugType=none ^
  -p:SatelliteResourceLanguages=en -o bin\publish
if errorlevel 1 goto :fail

REM Inno Setup installs machine-wide or per-user depending on how it was installed.
set ISCC="%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not exist %ISCC% set ISCC="%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not exist %ISCC% set ISCC="%LocalAppData%\Programs\Inno Setup 6\ISCC.exe"
if not exist %ISCC% (
  echo.
  echo Inno Setup 6 was not found. Install it with:
  echo     winget install JRSoftware.InnoSetup
  goto :fail
)

echo === Compiling installer ===
%ISCC% installer\ClipTray.iss
if errorlevel 1 goto :fail

echo.
echo Done. Installer is in dist\
dir /b dist\*.exe
exit /b 0

:fail
echo.
echo BUILD FAILED
exit /b 1
