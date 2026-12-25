; Installs for the current user, so it never asks for administrator rights.
#ifndef Version
  #define Version "1.1.0"
#endif
[Setup]
AppId={{7B0B8E0C-6C0F-4B3E-9E4A-2F6B5D1C8A41}
AppName=Kumquat
AppVersion={#Version}
AppPublisher=Kumquat
AppPublisherURL=https://github.com/iandifilippo/Kumquat
AppSupportURL=https://github.com/iandifilippo/Kumquat/issues
LicenseFile=..\..\LICENSE
DefaultDirName={localappdata}\Programs\Kumquat
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\out
OutputBaseFilename=Kumquat-{#Version}-Windows-Setup
SetupIconFile=..\kumquat.ico
UninstallDisplayIcon={app}\KumquatApp.exe
UninstallDisplayName=Kumquat
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
ChangesEnvironment=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "pt"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "nl"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "path"; Description: "kumquat (PATH)"

[Files]
Source: "..\out\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\Kumquat"; Filename: "{app}\KumquatApp.exe"

[Run]
Filename: "{app}\KumquatApp.exe"; Flags: nowait postinstall skipifsilent; Description: "{cm:LaunchProgram,Kumquat}"

[UninstallRun]
Filename: "{app}\KumquatApp.exe"; Parameters: "--uninstall"; RunOnceId: "Integration"; Flags: runhidden

[Code]
const EnvKey = 'Environment';

procedure CurStepChanged(Step: TSetupStep);
var Path: String;
begin
  if (Step = ssPostInstall) and WizardIsTaskSelected('path') then begin
    if not RegQueryStringValue(HKCU, EnvKey, 'Path', Path) then Path := '';
    if Pos(';' + Lowercase(ExpandConstant('{app}')) + ';', ';' + Lowercase(Path) + ';') = 0 then begin
      if (Path <> '') and (Path[Length(Path)] <> ';') then Path := Path + ';';
      RegWriteExpandStringValue(HKCU, EnvKey, 'Path', Path + ExpandConstant('{app}'));
    end;
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var Path, Mine: String; At: Integer;
begin
  if (Step = usUninstall) and RegQueryStringValue(HKCU, EnvKey, 'Path', Path) then begin
    Mine := ';' + ExpandConstant('{app}');
    At := Pos(Lowercase(Mine) + ';', Lowercase(';' + Path + ';'));
    if At > 0 then begin
      Path := ';' + Path;
      Delete(Path, At, Length(Mine));
      if (Path <> '') and (Path[1] = ';') then Delete(Path, 1, 1);
      RegWriteExpandStringValue(HKCU, EnvKey, 'Path', Path);
    end;
  end;
end;
