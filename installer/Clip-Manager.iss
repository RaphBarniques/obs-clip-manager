#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif
#ifndef PackageRoot
  #define PackageRoot "..\release\Clip-Manager-1.1.0-windows-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\release"
#endif

[Setup]
AppId={{B8B58862-EA0F-4DD7-B8D2-122F663FB24C}
AppName=Clip Manager
AppVersion={#AppVersion}
AppPublisher=Clip Manager Contributors
VersionInfoVersion={#AppVersion}
VersionInfoProductName=Clip Manager
VersionInfoDescription=Clip Manager Setup
VersionInfoCompany=Clip Manager Contributors
VersionInfoCopyright=GPL-2.0
DefaultDirName={commonappdata}\obs-studio\plugins\clip-manager
DefaultGroupName=Clip Manager
DisableProgramGroupPage=yes
DisableReadyMemo=no
LicenseFile=..\LICENSE
InfoBeforeFile=..\README.md
OutputDir={#OutputDir}
OutputBaseFilename=Clip-Manager-{#AppVersion}-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=no
RestartApplications=no
Uninstallable=yes
UninstallDisplayName=Clip Manager {#AppVersion}
SetupLogging=yes

[Languages]
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PackageRoot}\clip-manager\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
Type: filesandordirs; Name: "{commonappdata}\obs-studio\plugins\obs-clip-manager"
; Remove only the installed application payload before an upgrade. User clips,
; trims, settings and export history live under {userappdata} and are preserved.
Type: filesandordirs; Name: "{app}\bin"
Type: filesandordirs; Name: "{app}\data"
Type: files; Name: "{app}\clip-manager.dll"

[Code]
function IsOBSRunning: Boolean;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{cmd}'),
    '/C tasklist /FI "IMAGENAME eq obs64.exe" | find /I "obs64.exe" >nul',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := ResultCode = 0;
end;

function NextVersionPart(var Version: string): Integer;
var
  DotPosition: Integer;
  Part: string;
begin
  DotPosition := Pos('.', Version);
  if DotPosition = 0 then
  begin
    Part := Version;
    Version := '';
  end
  else
  begin
    Part := Copy(Version, 1, DotPosition - 1);
    Delete(Version, 1, DotPosition);
  end;
  Result := StrToIntDef(Part, 0);
end;

function CompareVersions(LeftVersion, RightVersion: string): Integer;
var
  Index, LeftPart, RightPart: Integer;
begin
  Result := 0;
  for Index := 1 to 4 do
  begin
    LeftPart := NextVersionPart(LeftVersion);
    RightPart := NextVersionPart(RightVersion);
    if LeftPart > RightPart then
    begin
      Result := 1;
      Exit;
    end;
    if LeftPart < RightPart then
    begin
      Result := -1;
      Exit;
    end;
  end;
end;

function IsDowngrade: Boolean;
var
  InstalledVersion: string;
begin
  Result := False;
  if RegQueryStringValue(HKLM64,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B8B58862-EA0F-4DD7-B8D2-122F663FB24C}_is1',
    'DisplayVersion', InstalledVersion) then
    Result := CompareVersions(InstalledVersion, '{#AppVersion}') > 0;
end;

function InitializeSetup: Boolean;
begin
  Result := True;
  if IsDowngrade then
  begin
    MsgBox(
      'Une version plus récente de Clip Manager est déjà installée.' + #13#10 +
      'Désinstallez-la d''abord si vous souhaitez revenir à une ancienne version.',
      mbError, MB_OK);
    Result := False;
    Exit;
  end;
  if IsOBSRunning then
  begin
    MsgBox(
      'OBS Studio est encore ouvert, possiblement dans la zone de notification.' + #13#10 +
      'Fermez complètement OBS avant de poursuivre l''installation.',
      mbError, MB_OK);
    Result := False;
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
  if IsOBSRunning then
  begin
    MsgBox(
      'OBS Studio est encore ouvert. Fermez-le complètement avant de désinstaller Clip Manager.',
      mbError, MB_OK);
    Result := False;
  end;
end;

procedure InitializeWizard;
begin
  WizardForm.SelectDirLabel.Caption :=
    'Installation OBS normale : conservez le dossier proposé.' + #13#10 +
    'OBS portable : choisissez <dossier OBS>\plugins\clip-manager.';
end;
