; SensorBridge installer: a small wizard around Velopack's one-click Setup.exe.
; It lets the user choose the install folder, start with Windows and install the PawnIO driver, then runs
; "SensorBridge-win-Setup.exe --silent --installto <folder>" and starts the app. Velopack owns the installed app: it registers the
; uninstaller, shortcuts and automatic updates, so this wizard installs nothing itself and has no uninstaller.
;
; Built by scripts/release.ps1 and the release workflow:
;   ISCC.exe /DAppVersion=2.1.0 /DVelopackSetup=releases\SensorBridge-win-Setup.exe /DPawnIOSetup=path\PawnIO_setup.exe /Oreleases installer\SensorBridge.iss

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PackId
  #define PackId "SensorBridge"
#endif
#ifndef VelopackSetup
  #error Pass /DVelopackSetup=<path to SensorBridge-win-Setup.exe>
#endif
#ifndef PawnIOSetup
  #error Pass /DPawnIOSetup=<path to PawnIO_setup.exe>
#endif

[Setup]
AppId=SensorBridge.Installer
AppName=SensorBridge
AppVersion={#AppVersion}
AppVerName=SensorBridge {#AppVersion}
AppPublisher=Nalin Mahi
DefaultDirName={code:DefaultInstallDir}
DisableDirPage=no
DisableProgramGroupPage=yes
DisableReadyPage=no
DirExistsWarning=no
UsePreviousAppDir=no
; Velopack installs per user; the wizard only elevates the steps that need it (PawnIO).
PrivilegesRequired=lowest
Uninstallable=no
CreateUninstallRegKey=no
OutputBaseFilename=SensorBridge-Setup
SetupIconFile=..\assets\icon.ico
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
Compression=lzma2
SolidCompression=yes

[Tasks]
Name: autostart; Description: "Start SensorBridge when I sign in (runs as administrator without a UAC prompt)"
Name: pawnio; Description: "Install the PawnIO driver (needed for CPU temperature and power; asks for administrator rights)"; Check: not PawnIOInstalled

[Files]
Source: "{#VelopackSetup}"; DestDir: "{tmp}"; DestName: "SensorBridge-win-Setup.exe"; Flags: ignoreversion deleteafterinstall
Source: "{#PawnIOSetup}"; DestDir: "{tmp}"; DestName: "PawnIO_setup.exe"; Flags: ignoreversion deleteafterinstall; Tasks: pawnio

[Run]
; PawnIO first, so SensorBridge finds the driver when it starts.
Filename: "{tmp}\PawnIO_setup.exe"; Parameters: "-install"; Verb: "runas"; Flags: shellexec waituntilterminated; Tasks: pawnio; StatusMsg: "Installing the PawnIO driver..."
Filename: "{tmp}\SensorBridge-win-Setup.exe"; Parameters: "--silent --installto ""{app}"""; Flags: waituntilterminated; StatusMsg: "Installing SensorBridge..."
; Velopack doesn't start the app after a silent install, so start it here (it registers the startup task when asked).
Filename: "{app}\current\SensorBridge.exe"; Parameters: "{code:AppArguments}"; WorkingDir: "{app}\current"; Flags: nowait; StatusMsg: "Starting SensorBridge..."

[Code]
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\';

function ExistingInstallDir(var Dir: String): Boolean;
begin
  Result := RegQueryStringValue(HKCU, UninstallKey + '{#PackId}', 'InstallLocation', Dir) and (Dir <> '');
  if Result then Dir := RemoveBackslashUnlessRoot(Dir);
end;

function DefaultInstallDir(Param: String): String;
begin
  if not ExistingInstallDir(Result) then
    Result := ExpandConstant('{localappdata}\{#PackId}');
end;

function PawnIOInstalled: Boolean;
var
  Version: String;
begin
  // Same check as SensorBridge: the driver service exists and the version is 2.0 or newer.
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\PawnIO');
  if Result and RegQueryStringValue(HKLM64, UninstallKey + 'PawnIO', 'DisplayVersion', Version) then
    Result := StrToIntDef(Copy(Version, 1, Pos('.', Version + '.') - 1), 0) >= 2;
end;

function AppArguments(Param: String): String;
begin
  Result := '';
  if WizardIsTaskSelected('autostart') then Result := '--enable-autostart';
end;

function IsEmptyDir(Dir: String): Boolean;
var
  Find: TFindRec;
begin
  Result := True;
  if FindFirst(AddBackslash(Dir) + '*', Find) then
  try
    repeat
      if (Find.Name <> '.') and (Find.Name <> '..') then
      begin
        Result := False;
        Exit;
      end;
    until not FindNext(Find);
  finally
    FindClose(Find);
  end;
end;

// Velopack replaces the folder's contents on install and deletes it on uninstall, so only allow an empty or
// missing folder, or the existing SensorBridge folder.
function CanWriteTo(Dir: String): Boolean;
var
  Probe: String;
  Created: Boolean;
begin
  Created := not DirExists(Dir);
  if Created and not ForceDirectories(Dir) then
  begin
    Result := False;
    Exit;
  end;
  Probe := AddBackslash(Dir) + '.sensorbridge-write-test';
  Result := SaveStringToFile(Probe, '', False);
  if Result then DeleteFile(Probe);
  if Created then RemoveDir(Dir);
end;

// Why the chosen folder can't be used, or '' if it's fine.
function InstallDirProblem: String;
var
  Dir, Existing: String;
begin
  Result := '';
  Dir := RemoveBackslashUnlessRoot(WizardDirValue);
  if ExistingInstallDir(Existing) and (CompareText(Existing, Dir) <> 0) then
    Result := 'SensorBridge is already installed in:' #13#10 + Existing + #13#10#13#10 +
      'To move it, uninstall it first (Settings > Apps), then run this installer again. Your settings are kept.'
  else if Length(Dir) <= 3 then
    Result := 'Choose a folder, not the root of a drive (for example ' + AddBackslash(Dir) + 'SensorBridge).'
  else if DirExists(Dir) and (CompareText(Existing, Dir) <> 0) and not IsEmptyDir(Dir) then
    Result := 'That folder isn''t empty. Choose an empty or new folder: SensorBridge replaces everything in it.'
  else if not CanWriteTo(Dir) then
    Result := 'SensorBridge installs for your user account and needs a folder you can write to without administrator rights.' #13#10#13#10 +
      'Folders like Program Files don''t work; choose one in your user folder or on another drive.';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Problem: String;
begin
  Result := True;
  // In silent mode a False here makes Setup retry forever; PrepareToInstall reports the problem instead.
  if (CurPageID <> wpSelectDir) or WizardSilent then Exit;
  Problem := InstallDirProblem;
  if Problem <> '' then
  begin
    MsgBox(Problem, mbError, MB_OK);
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := InstallDirProblem;
end;
