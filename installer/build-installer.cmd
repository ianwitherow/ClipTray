@echo off
REM Builds the installer, dist\ClipTray-Setup.exe. Needs Inno Setup 6 for the last step.
REM
REM   build-installer.cmd           publish the app to bin\publish, then compile the installer
REM   build-installer.cmd publish   only publish the app
REM   build-installer.cmd package   only compile the installer from what is in bin\publish
REM
REM The release workflow runs the two halves separately, to sign ClipTray.exe in between.
setlocal
cd /d "%~dp0\.."

if /i "%~1"=="package" goto :package
if not "%~1"=="" if /i not "%~1"=="publish" (
  echo Unknown step "%~1": use publish, package, or nothing for both.
  goto :fail
)

echo === Publishing self-contained build (no .NET runtime needed on the target PC) ===
REM Start clean, so files left over from an older build never end up in the installer.
if exist bin\publish rmdir /s /q bin\publish
dotnet publish ClipTray.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:DebugType=none ^
  -p:SatelliteResourceLanguages=en -o bin\publish
if errorlevel 1 goto :fail
if /i "%~1"=="publish" exit /b 0

:package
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
echo Done: dist\ClipTray-Setup.exe
exit /b 0

:fail
echo.
echo BUILD FAILED
exit /b 1
