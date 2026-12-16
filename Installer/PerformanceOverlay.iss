#define MyAppName "PerformanceOverlay"
#define MyAppVersion "1.3.2"
#define MyAppPublisher "LeoCvier"
#define MyAppExeName "PerformanceOverlay.exe"

[Setup]
AppId={{8D9D8F21-4D55-4DB5-8D4B-9E2B4B5B7A31}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
UsePreviousAppDir=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no
OutputDir=..\Output
OutputBaseFilename=PerformanceOverlay-Setup-v{#MyAppVersion}-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}

[Files]
Source: "..\Publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PerformanceOverlay"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue

[Icons]
Name: "{autoprograms}\PerformanceOverlay"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\PerformanceOverlay"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Code]
const
  PerformanceOverlayUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8D9D8F21-4D55-4DB5-8D4B-9E2B4B5B7A31}_is1';

function FindLegacyMachineInstall(var InstallDir: String): Boolean;
var
  CandidateDir: String;
  ProgramFiles64: String;
  ProgramFiles32: String;
begin
  Result := False;
  // This setup is per-user (PrivilegesRequired=lowest), so autopf resolves to
  // the user's Programs folder. Check legacy machine installs against common Program Files.
  ProgramFiles64 := AddBackslash(RemoveBackslashUnlessRoot(ExpandConstant('{commonpf64}')));
  ProgramFiles32 := AddBackslash(RemoveBackslashUnlessRoot(ExpandConstant('{commonpf32}')));

  if RegQueryStringValue(HKLM64, PerformanceOverlayUninstallKey, 'InstallLocation', CandidateDir) then
  begin
    CandidateDir := RemoveBackslashUnlessRoot(ExpandFileName(CandidateDir));
    if PathStartsWith(CandidateDir, ProgramFiles64, True) or PathStartsWith(CandidateDir, ProgramFiles32, True) then
    begin
      InstallDir := CandidateDir;
      Result := True;
      Exit;
    end;
  end;

  if IsWin64 and RegQueryStringValue(HKLM32, PerformanceOverlayUninstallKey, 'InstallLocation', CandidateDir) then
  begin
    CandidateDir := RemoveBackslashUnlessRoot(ExpandFileName(CandidateDir));
    if PathStartsWith(CandidateDir, ProgramFiles64, True) or PathStartsWith(CandidateDir, ProgramFiles32, True) then
    begin
      InstallDir := CandidateDir;
      Result := True;
    end;
  end;
end;
function FindCurrentUserInstall(var InstallDir: String): Boolean;
var
  CandidateDir: String;
  LocalAppDataDir: String;
begin
  Result := False;
  if not RegQueryStringValue(HKCU, PerformanceOverlayUninstallKey, 'InstallLocation', CandidateDir) then
    Exit;

  CandidateDir := RemoveBackslashUnlessRoot(ExpandFileName(CandidateDir));
  LocalAppDataDir := AddBackslash(RemoveBackslashUnlessRoot(ExpandConstant('{localappdata}')));
  if PathStartsWith(CandidateDir, LocalAppDataDir, True) then
  begin
    InstallDir := CandidateDir;
    Result := True;
  end;
end;

function RunPreviousUninstaller(const InstallDir: String; const Elevated: Boolean): Boolean;
var
  Uninstaller: String;
  Verb: String;
  ErrorCode: Integer;
begin
  Uninstaller := AddBackslash(InstallDir) + 'unins000.exe';
  if not FileExists(Uninstaller) then
  begin
    Result := False;
    Exit;
  end;

  Verb := '';
  if Elevated then
    Verb := 'runas';
  ErrorCode := -1;
  Result := ShellExec(Verb, Uninstaller, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS', InstallDir, SW_HIDE, ewWaitUntilTerminated, ErrorCode) and (ErrorCode = 0);
end;

function LegacyAutostartTaskExists(): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN "PerformanceOverlay" /FO LIST /NH', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function RemoveLegacyAutostartTask(const AllowElevation: Boolean): Boolean;
var
  ResultCode: Integer;
begin
  Result := not LegacyAutostartTaskExists();
  if Result then
    Exit;

  if Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "PerformanceOverlay" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
  begin
    Result := not LegacyAutostartTaskExists();
    if Result then
      Exit;
  end;

  if AllowElevation and ShellExec('runas', ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "PerformanceOverlay" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
    Result := not LegacyAutostartTaskExists();
end;

function InitializeSetup(): Boolean;
var
  LegacyInstallDir: String;
  CurrentUserInstallDir: String;
  HasLegacyInstall: Boolean;
  HasCurrentUserInstall: Boolean;
begin
  Result := True;
  HasLegacyInstall := FindLegacyMachineInstall(LegacyInstallDir);
  HasCurrentUserInstall := FindCurrentUserInstall(CurrentUserInstallDir);
  if not HasLegacyInstall and not HasCurrentUserInstall then
  begin
    if not RemoveLegacyAutostartTask(True) then
    begin
      MsgBox('A legacy PerformanceOverlay startup task could not be removed. Setup will stop so an older version cannot start over this installation.', mbError, MB_OK);
      Result := False;
    end;
    Exit;
  end;

  if HasLegacyInstall and not FileExists(AddBackslash(LegacyInstallDir) + 'unins000.exe') then
  begin
    MsgBox('A previous system-wide PerformanceOverlay installation was found, but its uninstaller is missing. Remove that installation from Windows Settings before continuing.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if HasCurrentUserInstall and not FileExists(AddBackslash(CurrentUserInstallDir) + 'unins000.exe') then
  begin
    MsgBox('An existing per-user PerformanceOverlay installation was found, but its uninstaller is missing. Remove it from Windows Settings before continuing.', mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if MsgBox('Setup will first uninstall the existing PerformanceOverlay version, then install this build. Your settings in AppData will be kept. Continue?', mbConfirmation, MB_YESNO) <> IDYES then
  begin
    Result := False;
    Exit;
  end;

  if HasLegacyInstall then
  begin
    MsgBox('Windows will ask for administrator permission to remove the older system-wide installation.', mbInformation, MB_OK);
    if not RunPreviousUninstaller(LegacyInstallDir, True) or RegKeyExists(HKLM64, PerformanceOverlayUninstallKey) or
       (IsWin64 and RegKeyExists(HKLM32, PerformanceOverlayUninstallKey)) then
    begin
      MsgBox('The old system-wide version could not be fully removed. Setup will stop so it cannot override the new version.', mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end;

  if HasCurrentUserInstall then
  begin
    if not RunPreviousUninstaller(CurrentUserInstallDir, False) or RegKeyExists(HKCU, PerformanceOverlayUninstallKey) then
    begin
      MsgBox('The existing per-user version could not be fully removed. Setup will stop.', mbError, MB_OK);
      Result := False;
      Exit;
    end;
  end;

  if not RemoveLegacyAutostartTask(True) then
  begin
    MsgBox('The legacy PerformanceOverlay startup task could not be removed. Setup will stop so an older version cannot start over this installation.', mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usUninstall) and not RemoveLegacyAutostartTask(True) then
    MsgBox('PerformanceOverlay was removed, but its legacy startup task could not be removed. Run schtasks /Delete /TN "PerformanceOverlay" /F from an elevated terminal to finish cleanup.', mbError, MB_OK);
end;
