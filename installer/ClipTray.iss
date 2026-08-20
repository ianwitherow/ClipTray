; ClipTray installer - build with: installer\build-installer.cmd
; Requires Inno Setup 6 (winget install JRSoftware.InnoSetup)

#define AppName "ClipTray"
#define AppVersion "1.1.0"
#define AppPublisher "Ian Witherow"
#define AppExe "ClipTray.exe"

[Setup]
; Keep this GUID stable forever: it is how Windows recognises upgrades of the same app.
AppId={{4C0B2A4E-8E2D-4C64-9C2E-3F5B1D9A7E11}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
OutputDir=..\dist
OutputBaseFilename=ClipTray-Setup-{#AppVersion}
SetupIconFile=..\Assets\app.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; ClipTray runs elevated so its hotkey and paste work against admin apps, and its
; start-with-Windows task needs admin to register, so setup itself is elevated.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; No AppMutex: it makes Setup stop and ask the user to close ClipTray (and abort outright in
; silent mode). PrepareToInstall below shuts the running copy down by itself instead.
CloseApplications=yes
RestartApplications=no
ShowLanguageDialog=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "..\bin\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; Both of these appear as tick boxes on the last page of the wizard.
; runascurrentuser matters: Inno runs [Run] entries as the *unelevated* original user by
; default, and ClipTray's manifest asks for admin - CreateProcess then fails with code 740.
; It also means the startup task can actually be registered.
Filename: "{app}\{#AppExe}"; Parameters: "--enable-autostart"; \
    Description: "Start {#AppName} when I sign in to Windows"; \
    Flags: postinstall waituntilterminated runascurrentuser
Filename: "{app}\{#AppExe}"; \
    Description: "Run {#AppName} now"; \
    Flags: postinstall nowait skipifsilent runascurrentuser

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--disable-autostart"; RunOnceId: "ClearAutostart"; \
    Flags: waituntilterminated skipifdoesntexist runascurrentuser
Filename: "{app}\{#AppExe}"; Parameters: "--quit"; RunOnceId: "QuitApp"; \
    Flags: waituntilterminated skipifdoesntexist runascurrentuser

[Code]
const
  UninstallKey =
    'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{4C0B2A4E-8E2D-4C64-9C2E-3F5B1D9A7E11}_is1';

{ A previous install whose folder has since been deleted or moved leaves a dead entry in
  Apps & Features, and would also make the wizard offer a folder that no longer exists.
  Clear it out so this install starts from the normal default. }
function InitializeSetup(): Boolean;
var
  Location: String;
begin
  Result := True;

  if RegQueryStringValue(HKLM, UninstallKey, 'InstallLocation', Location)
     or RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', Location) then
  begin
    Location := RemoveBackslash(Location);
    if (Location <> '') and not FileExists(Location + '\{#AppExe}') then
    begin
      Log('Previous install at ' + Location + ' is gone - clearing its stale record.');
      RegDeleteKeyIncludingSubkeys(HKLM, UninstallKey);
      RegDeleteKeyIncludingSubkeys(HKCU, UninstallKey);
    end;
  end;
end;

{ Ask a copy that is already running to bow out, so we never fight over locked files. }
function PreviousExe(): String;
var
  Location: String;
begin
  Result := '';
  { The copy being replaced may live somewhere other than the folder chosen this time. }
  if RegQueryStringValue(HKLM, UninstallKey, 'InstallLocation', Location) or
     RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', Location) then
  begin
    Location := RemoveBackslash(Location);
    if FileExists(Location + '\{#AppExe}') then
      Result := Location + '\{#AppExe}';
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Candidate: String;
  ResultCode: Integer;
begin
  Result := '';

  Candidate := ExpandConstant('{app}\{#AppExe}');
  if not FileExists(Candidate) then
    Candidate := PreviousExe();

  { --quit signals whichever copy is running, wherever it was started from. }
  if (Candidate <> '') and FileExists(Candidate) then
  begin
    Log('Asking the running ClipTray to exit: ' + Candidate);
    Exec(Candidate, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(1200);
  end;
end;

{ Silent installs get autostart too - that is the sensible default for a deployment. }
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if (CurStep = ssPostInstall) and WizardSilent() then
  begin
    if Exec(ExpandConstant('{app}\{#AppExe}'), '--enable-autostart', '', SW_HIDE,
            ewWaitUntilTerminated, ResultCode) then
      Log('Silent install: autostart registered, exit code ' + IntToStr(ResultCode))
    else
      Log('Silent install: could not run --enable-autostart, error ' + IntToStr(ResultCode));
  end;
end;
